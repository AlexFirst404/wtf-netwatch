#Requires -Version 5.1
<#
    Включение и отключение автозапуска WTF NetWatch при входе в Windows.

    Кладёт ярлык на Start-Always.bat (сторож) в автозагрузку текущего пользователя.
    Прав администратора не требует — в отличие от задачи в планировщике.

    Вызывается из Install-Autostart.bat / Remove-Autostart.bat.
#>
[CmdletBinding()]
param(
    [switch] $Remove,
    [switch] $Status
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

$Target = Join-Path $PSScriptRoot 'Start-Always.bat'
$Link   = Join-Path ([Environment]::GetFolderPath('Startup')) 'WTF NetWatch.lnk'

function Show-Status {
    if (Test-Path -LiteralPath $Link) {
        $sc = (New-Object -ComObject WScript.Shell).CreateShortcut($Link)
        Write-Host '  Автозапуск: ВКЛЮЧЁН' -ForegroundColor Green
        Write-Host ("  Ярлык     : {0}" -f $Link) -ForegroundColor DarkGray
        Write-Host ("  Запускает : {0}" -f $sc.TargetPath) -ForegroundColor DarkGray
        if (-not (Test-Path -LiteralPath $sc.TargetPath)) {
            Write-Host '  ВНИМАНИЕ: файл, на который указывает ярлык, не найден!' -ForegroundColor Red
        }
    } else {
        Write-Host '  Автозапуск: выключен' -ForegroundColor DarkGray
    }
}

Write-Host ''
if ($Status) { Show-Status; Write-Host ''; return }

if ($Remove) {
    if (Test-Path -LiteralPath $Link) {
        Remove-Item -LiteralPath $Link -Force
        Write-Host '  Автозапуск отключён.' -ForegroundColor Green
        Write-Host '  Уже запущенные сборщик и сайт продолжат работать до перезагрузки.' -ForegroundColor DarkGray
    } else {
        Write-Host '  Автозапуск и не был включён.' -ForegroundColor DarkGray
    }
    Write-Host ''
    return
}

if (-not (Test-Path -LiteralPath $Target)) {
    Write-Host ("  Не найден {0} — автозапуск не настроен." -f $Target) -ForegroundColor Red
    Write-Host ''
    return
}

$sh = New-Object -ComObject WScript.Shell
$sc = $sh.CreateShortcut($Link)
$sc.TargetPath       = $Target
$sc.WorkingDirectory = $PSScriptRoot
$sc.WindowStyle      = 7          # свёрнутое окно
$sc.Description      = 'WTF NetWatch — мониторинг сети'
$sc.Save()

if (Test-Path -LiteralPath $Link) {
    Write-Host '  Автозапуск включён.' -ForegroundColor Green
    Write-Host ("  Ярлык: {0}" -f $Link) -ForegroundColor DarkGray
    Write-Host ''
    Write-Host '  При входе в Windows поднимется сторож, а он — сборщик и сайт.' -ForegroundColor Gray
    Write-Host '  Сайт: http://localhost:8777' -ForegroundColor Green
    Write-Host '  Отключить: Remove-Autostart.bat' -ForegroundColor DarkGray
} else {
    Write-Host '  НЕ УДАЛОСЬ создать ярлык в автозагрузке.' -ForegroundColor Red
}
Write-Host ''
