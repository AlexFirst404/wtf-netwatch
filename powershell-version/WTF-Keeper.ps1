#Requires -Version 5.1
<#
    WTF-Keeper — сторож. Следит, чтобы сборщик и веб-дашборд всегда были запущены,
    и поднимает их обратно, если процесс упал, был закрыт или не пережил спящий режим.

    Сам по себе ничего не измеряет — только присматривает.

    Запускается либо из Start-Always.bat, либо задачей планировщика
    (Install-Always.bat ставит её на вход в Windows).
#>
[CmdletBinding()]
param(
    [int]    $CheckEverySeconds  = 20,
    [int]    $Port               = 8777,
    [int]    $StaleAfterSeconds  = 40,     # сборщик молчит дольше этого -> считаем мёртвым
    [switch] $Once                         # один проход и выход (для проверки)
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

$Root      = $PSScriptRoot
$Collector = Join-Path $Root 'WTF-NetWatch.ps1'
$Server    = Join-Path $Root 'WTF-Server.ps1'
$LogDir    = Join-Path $Root 'logs'
if (-not (Test-Path -LiteralPath $LogDir)) { New-Item -ItemType Directory -Path $LogDir -Force | Out-Null }
$KeeperLog = Join-Path $LogDir 'keeper.log'

foreach ($f in @($Collector, $Server)) {
    if (-not (Test-Path -LiteralPath $f)) { throw "Не найден $f — сторож должен лежать рядом со скриптами." }
}

function Say { param([string]$msg, [string]$color = 'Gray')
    $line = "[{0:yyyy-MM-dd HH:mm:ss}] {1}" -f (Get-Date), $msg
    Write-Host $line -ForegroundColor $color
    try { [System.IO.File]::AppendAllText($KeeperLog, $line + "`r`n", (New-Object System.Text.UTF8Encoding($true))) } catch { }
}

# Ищем именно наши процессы — по имени скрипта в командной строке.
#
# ВАЖНО: результат всегда оборачивать в @() НА МЕСТЕ ВЫЗОВА. PowerShell разворачивает
# массив из одного элемента в скаляр, а у CimInstance нет свойства Count — оно молча
# даёт $null, и тогда «$col.Count -eq 0» и «$col.Count -gt 0» одинаково ложны:
# сторож перестаёт замечать и падение, и дубли. Ровно на этом он и прокололся.
# Оборачивать здесь через «return ,$list» нельзя — пустой список превратится
# в массив из одного пустого массива, и Count станет 1 вместо 0.
function Get-Running { param([string]$ScriptName)
    $list = @()
    try {
        $list = @(Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" -ErrorAction Stop |
                  Where-Object { $_.CommandLine -and $_.CommandLine -match [regex]::Escape($ScriptName) -and $_.CommandLine -match '-File' })
    } catch { $list = @() }
    return $list
}

function Start-Piece { param([string]$Path, [string[]]$ExtraArgs = @())
    $argv = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $Path) + $ExtraArgs
    Start-Process -FilePath 'powershell.exe' -ArgumentList $argv -WindowStyle Minimized -WorkingDirectory $Root
}

# Жив ли процесс. Спрашиваем двумя способами: Get-Process иногда не видит процесс,
# который ещё присутствует в WMI, и наоборот. Живым считаем, если его видит хоть кто-то —
# иначе сторож «похоронит» работающий процесс и запустит второй такой же.
function Test-Alive { param([int]$ProcId)
    try { if (Get-Process -Id $ProcId -ErrorAction SilentlyContinue) { return $true } } catch { }
    try { if (Get-CimInstance Win32_Process -Filter "ProcessId=$ProcId" -ErrorAction SilentlyContinue) { return $true } } catch { }
    return $false
}

# Stop-Process возвращается ДО того, как процесс реально исчезнет. Ждём подтверждения,
# а если не дождались — добиваем через taskkill. Без этого сторож плодит дубли.
function Stop-Pieces { param($Procs, [int]$WaitMs = 8000)
    $ids = @()
    foreach ($p in $Procs) { if ($p -and $p.ProcessId) { $ids += [int]$p.ProcessId } }
    if ($ids.Count -eq 0) { return $true }

    foreach ($procId in $ids) {
        try { Stop-Process -Id $procId -Force -ErrorAction Stop }
        catch { Say ("  Stop-Process pid $procId не сработал: " + $_.Exception.Message) 'DarkYellow' }
    }
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $WaitMs) {
        $left = @($ids | Where-Object { Test-Alive $_ })
        if ($left.Count -eq 0) { return $true }
        Start-Sleep -Milliseconds 300
    }
    # не ушли по-хорошему — добиваем
    $stubborn = @($ids | Where-Object { Test-Alive $_ })
    foreach ($procId in $stubborn) {
        Say ("  pid $procId не завершился, добиваю taskkill") 'DarkYellow'
        try { & taskkill.exe /F /PID $procId /T 2>&1 | Out-Null } catch { }
    }
    Start-Sleep -Milliseconds 800
    $left = @($ids | Where-Object { Test-Alive $_ })
    if ($left.Count -gt 0) { Say ("  НЕ УДАЛОСЬ завершить: " + ($left -join ', ')) 'Red'; return $false }
    return $true
}

# Живость сборщика меряем не наличием процесса, а тем, пишет ли он пульс.
# Зависший или умирающий процесс в списке ещё есть, а работы уже нет.
function Get-PulseAge {
    $p = Join-Path $LogDir ("pulse_" + (Get-Date).ToString('yyyy-MM-dd') + ".csv")
    if (-not (Test-Path -LiteralPath $p)) { return $null }
    try { return ((Get-Date) - (Get-Item -LiteralPath $p).LastWriteTime).TotalSeconds } catch { return $null }
}

# Сервер может быть жив как процесс, но не отвечать (например, завис на запросе).
# Поэтому проверяем не только процесс, но и сам порт.
function Test-SiteAlive {
    try {
        $req = [System.Net.HttpWebRequest]::Create("http://localhost:$Port/api/state")
        $req.Timeout = 4000; $req.ReadWriteTimeout = 4000; $req.Proxy = $null
        $resp = $req.GetResponse()
        try { return ([int]$resp.StatusCode -eq 200) } finally { $resp.Close() }
    } catch { return $false }
}

Say "сторож запущен (проверка раз в $CheckEverySeconds c, порт $Port)" 'Cyan'
Write-Host ''
Write-Host "  Сайт: http://localhost:$Port" -ForegroundColor Green
Write-Host '  Это окно можно свернуть. Ctrl+C — остановить сторожа (сборщик и сайт при этом останутся жить).' -ForegroundColor DarkGray
Write-Host ''

$firstPass = $true
$lastColStart = [datetime]::MinValue
try {
    while ($true) {
        # ── сборщик: здоров, если он ровно один И пульс свежий
        $col = @(Get-Running 'WTF-NetWatch.ps1')
        $age = Get-PulseAge
        $grace = (((Get-Date) - $lastColStart).TotalSeconds -lt ($StaleAfterSeconds + 20))
        $why = ''
        if ($col.Count -eq 0)                                  { $why = 'не запущен' }
        elseif ($col.Count -gt 1)                              { $why = "запущено {0} штук" -f $col.Count }
        elseif ($null -eq $age -and -not $grace)               { $why = 'не пишет лог пульса' }
        elseif ($null -ne $age -and $age -gt $StaleAfterSeconds -and -not $grace) { $why = "молчит {0} c" -f [int]$age }

        if ($why) {
            Say ("сборщик: $why — перезапускаю") 'Yellow'
            if ($col.Count -gt 0) { [void](Stop-Pieces $col) }
            Start-Piece $Collector
            $lastColStart = Get-Date
            Start-Sleep -Seconds 6
            # проверяем, что после всех манипуляций остался ровно один
            $now = @(Get-Running 'WTF-NetWatch.ps1')
            if ($now.Count -ne 1) { Say ("  после перезапуска сборщиков: {0} (жду следующей проверки)" -f $now.Count) 'DarkYellow' }
        }

        # ── сайт: здоров, если он ровно один И отвечает на запрос
        $srv = @(Get-Running 'WTF-Server.ps1')
        $whyS = ''
        if ($srv.Count -eq 0)          { $whyS = 'не запущен' }
        elseif ($srv.Count -gt 1)      { $whyS = "запущено {0} штук" -f $srv.Count }
        elseif (-not (Test-SiteAlive)) { $whyS = 'не отвечает на запросы' }

        if ($whyS) {
            Say ("сайт: $whyS — перезапускаю") 'Yellow'
            if ($srv.Count -gt 0) { [void](Stop-Pieces $srv) }
            Start-Piece $Server @('-NoOpen', '-Port', "$Port")
            Start-Sleep -Seconds 5
        }

        if ($firstPass) {
            $firstPass = $false
            Start-Sleep -Seconds 2
            if (Test-SiteAlive) { Say "всё поднято, сайт отвечает: http://localhost:$Port" 'Green' }
        }
        if ($Once) { break }
        Start-Sleep -Seconds $CheckEverySeconds
    }
} finally {
    Say 'сторож остановлен' 'DarkGray'
}
