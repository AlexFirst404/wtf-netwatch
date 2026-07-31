#Requires -Version 5.1
<#
    WTF-Server — живой веб-дашборд поверх логов WTF-NetWatch.

    Поднимает локальный сайт (по умолчанию http://localhost:8777) и показывает
    текущее состояние сети в реальном времени. Читает тот же CSV, что пишет
    сборщик, поэтому работает и параллельно с ним, и после него.

    Права администратора не нужны: слушаем только localhost.

    Запуск:  Start-Web.bat      (поднимет и сборщик, и сайт)
             powershell -NoProfile -ExecutionPolicy Bypass -File .\WTF-Server.ps1
#>
[CmdletBinding()]
param(
    [int]    $Port    = 8777,
    [string] $OutDir  = '',
    [switch] $NoOpen          # не открывать браузер автоматически
)

$ErrorActionPreference = 'Stop'
$ProgressPreference    = 'SilentlyContinue'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

$INV = [System.Globalization.CultureInfo]::InvariantCulture
if ([string]::IsNullOrWhiteSpace($OutDir)) { $OutDir = Join-Path $PSScriptRoot 'logs' }
if (-not (Test-Path -LiteralPath $OutDir)) { New-Item -ItemType Directory -Path $OutDir -Force | Out-Null }

# Коды вердиктов -> человеческий текст и виновник.
# Если сборщик выдаст код, которого тут нет, покажем сам код — не упадём.
$VT = @{
    'OK'='всё работает'; 'GAP'='пропуск (компьютер спал)'
    'LOCAL_ADAPTER_DOWN'='адаптер лёг — Wi-Fi/кабель отвалился на самом компе'
    'WIFI_WEAK'='Wi-Fi: сигнал в пол, роутер не отвечает'
    'ROUTER_LAN'='роутер не отвечает по локальной сети'
    'ISP_LASTMILE'='провайдер — роутер жив, канал за ним мёртв'
    'ISP_UPSTREAM'='провайдер — роутер жив, наружу ничего не проходит'
    'VPN_DOWN'='VPN — канал провайдера цел, туннель не пускает'
    'VPN_CLIENT_DOWN'='VPN-клиент — не отвечает даже собственный шлюз туннеля'
    'VPN_SUSPECT'='VPN (вероятно) — трафик в туннеле, сквозного обмена нет'
    'LOCAL_BLOCK'='этот комп — роутер в интернете, а комп нет (файрвол/антивирус)'
    'ISP_PARTIAL'='провайдер — часть направлений недоступна'
    'VPN_PARTIAL'='VPN — часть направлений недоступна'
    'DNS_ROUTER'='DNS роутера не отвечает (публичный работает)'
    'DNS_SYSTEM'='системный резолвер не работает (публичный отвечает)'
    'DNS_UPSTREAM'='DNS не работает нигде (блокировка/фильтрация)'
    'TLS_MITM'='TLS не проходит — подмена сертификата / прокси'
    'VPN_MTU'='MTU мал — соединения есть, страницы не грузятся'
    'HTTP_BLOCKED'='TCP проходит, а HTTPS — нет'
    'ROUTER_LOSS'='потери до роутера (Wi-Fi/кабель)'
    'VPN_LOSS'='потери в туннеле VPN'; 'ISP_LOSS'='потери у провайдера'
    'ROUTER_SLOW'='роутер тормозит'; 'VPN_SLOW'='VPN тормозит'; 'ISP_SLOW'='провайдер тормозит'
    'HTTP_SLOW'='HTTPS отвечает медленно'; 'VPN_FLAP'='VPN переподключился (сменился внешний IP)'
    'VPN_FLAKY'='VPN — рвутся одиночные соединения (обмен в целом идёт)'
    'ISP_FLAKY'='провайдер — рвутся одиночные соединения (обмен в целом идёт)'
}
function VerdictText { param([string]$v) if ($VT.ContainsKey($v)) { return $VT[$v] } return $v }
function CulpritOf { param([string]$v)
    switch -Regex ($v) {
        '^(ROUTER|WIFI|LOCAL_ADAPTER)' { return 'Роутер / локальная сеть' }
        '^LOCAL_BLOCK'                 { return 'Этот компьютер' }
        '^ISP'                         { return 'Провайдер' }
        '^VPN'                         { return 'VPN' }
        '^DNS'                         { return 'DNS' }
        '^(TLS|HTTP)'                  { return 'Прокси / MTU / TLS' }
        default                        { return 'Прочее' }
    }
}

# ─────────────────────────────────────────────────────────────────────────────
#  Чтение CSV «хвостом»: за один запрос дочитываем только дописанные байты
# ─────────────────────────────────────────────────────────────────────────────
$script:CsvFile = ''
$script:Pos     = 0
$script:Cols    = @()
$script:Rows    = New-Object System.Collections.ArrayList
$script:Tail    = ''
$script:LastRaw = $null

function Split-CsvLine { param([string]$line)
    $res = New-Object System.Collections.ArrayList
    $sb  = New-Object System.Text.StringBuilder
    $inq = $false
    for ($i = 0; $i -lt $line.Length; $i++) {
        $ch = $line[$i]
        if ($inq) {
            if ($ch -eq '"') {
                if (($i + 1) -lt $line.Length -and $line[$i + 1] -eq '"') { [void]$sb.Append('"'); $i++ }
                else { $inq = $false }
            } else { [void]$sb.Append($ch) }
        } else {
            if ($ch -eq '"') { $inq = $true }
            elseif ($ch -eq ',') { [void]$res.Add($sb.ToString()); [void]$sb.Clear() }
            else { [void]$sb.Append($ch) }
        }
    }
    [void]$res.Add($sb.ToString())
    return $res.ToArray()
}

# Пульс читаем хвостом файла: он растёт на строку в секунду, целиком его
# разбирать незачем — для живой полосы хватает последних пары минут.
function Get-PulseTail {
    param([int]$Want = 150)
    $path = Join-Path $OutDir ("pulse_" + (Get-Date).ToString('yyyy-MM-dd') + ".csv")
    $res = [ordered]@{ have=$false; strip=@(); up=$null; ms=$null; downSince=$null; ticks=0; downTicks=0 }
    if (-not (Test-Path -LiteralPath $path)) { return $res }
    $fs = $null; $text = ''
    try {
        $fi = New-Object System.IO.FileInfo $path
        $take = [int][math]::Min($fi.Length, 40000)
        $fs = New-Object System.IO.FileStream($path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        [void]$fs.Seek(($fi.Length - $take), [System.IO.SeekOrigin]::Begin)
        $buf = New-Object byte[] $take
        $got = $fs.Read($buf, 0, $take)
        $text = [System.Text.Encoding]::UTF8.GetString($buf, 0, $got)
    } catch { return $res } finally { if ($fs) { $fs.Dispose() } }

    $lines = @($text -split "`r?`n" | Where-Object { $_ -match '^\d\d:\d\d:\d\d,' })
    if ($lines.Count -eq 0) { return $res }
    $lines = @($lines | Select-Object -Last $Want)
    $strip = @(); $lastUp = $null; $lastMs = $null; $down = 0
    $downFrom = $null
    foreach ($ln in $lines) {
        $p = $ln -split ','
        $u = ($p[1] -eq '1')
        $strip += $(if ($u) { 1 } else { 0 })
        if (-not $u) { $down++ }
        $lastUp = $u
        if ($p.Count -gt 2 -and $p[2]) { $lastMs = Num $p[2] }
    }
    # ищем, с какого такта держится текущее состояние «нет связи»
    if ($lastUp -eq $false) {
        for ($i = $strip.Count - 1; $i -ge 0; $i--) {
            if ($strip[$i] -eq 1) { break }
            $downFrom = $strip.Count - $i
        }
    }
    $res.have = $true
    $res.strip = $strip
    $res.up = $lastUp
    $res.ms = $lastMs
    $res.downSince = $downFrom
    $res.ticks = $lines.Count
    $res.downTicks = $down
    return $res
}

function Get-CurrentCsv {
    $today = Join-Path $OutDir ("netwatch_" + (Get-Date).ToString('yyyy-MM-dd') + ".csv")
    if (Test-Path -LiteralPath $today) { return $today }
    $f = Get-ChildItem -LiteralPath $OutDir -Filter 'netwatch_*.csv' -ErrorAction SilentlyContinue |
         Where-Object { $_.Name -notmatch '_old\d+\.csv$' } |
         Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($f) { return $f.FullName }
    return ''
}

function Num { param($s)
    if ($null -eq $s) { return $null }
    if ($s -is [string] -and $s.Length -eq 0) { return $null }
    try { return [double]::Parse([string]$s, $INV) } catch { return $null }
}
function Flag { param($s) return ([string]$s -eq '1') }

function Reset-Reader { param([string]$path)
    $script:CsvFile = $path
    $script:Pos = 0
    $script:Cols = @()
    $script:Tail = ''
    $script:LastRaw = $null
    $script:Rows = New-Object System.Collections.ArrayList
}

function Update-Data {
    $path = Get-CurrentCsv
    if (-not $path) { return }
    if ($path -ne $script:CsvFile) { Reset-Reader $path }
    $fi = New-Object System.IO.FileInfo $path
    if (-not $fi.Exists) { return }
    if ($fi.Length -lt $script:Pos) { Reset-Reader $path; $fi.Refresh() }
    if ($fi.Length -eq $script:Pos) { return }

    $text = ''
    $fs = $null
    try {
        $fs = New-Object System.IO.FileStream($path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        [void]$fs.Seek($script:Pos, [System.IO.SeekOrigin]::Begin)
        $len = [int]($fi.Length - $script:Pos)
        $buf = New-Object byte[] $len
        $got = $fs.Read($buf, 0, $len)
        $script:Pos += $got
        $text = [System.Text.Encoding]::UTF8.GetString($buf, 0, $got)
    } catch { return } finally { if ($fs) { $fs.Dispose() } }

    $text = $script:Tail + $text
    $lines = $text -split "`r?`n"
    $script:Tail = $lines[$lines.Count - 1]      # хвост может быть недописанной строкой
    if ($lines.Count -lt 2) { return }

    for ($i = 0; $i -lt ($lines.Count - 1); $i++) {
        $ln = $lines[$i]
        if ([string]::IsNullOrWhiteSpace($ln)) { continue }
        $ln = $ln -replace "^\xEF\xBB\xBF", ''
        $vals = Split-CsvLine $ln
        if ($script:Cols.Count -eq 0) { $script:Cols = $vals; continue }
        if ($vals.Count -lt 3) { continue }
        $row = @{}
        for ($c = 0; $c -lt $script:Cols.Count -and $c -lt $vals.Count; $c++) { $row[$script:Cols[$c]] = $vals[$c] }
        $ts = $null
        try { $ts = [datetime]::ParseExact($row['ts'], 'yyyy-MM-dd HH:mm:ss', $INV) } catch { continue }
        [void]$script:Rows.Add([pscustomobject]@{
            Ts      = $ts
            Sev     = [int](Num $row['severity'])
            Verdict = $row['verdict']
            Detail  = $row['detail']
            TcpMs   = Num $row['tcp_ms']
            HttpMs  = Num $row['http_ms']
        })
        $script:LastRaw = $row
    }
}

# ─────────────────────────────────────────────────────────────────────────────
#  Состояние для дашборда
# ─────────────────────────────────────────────────────────────────────────────
# Тяжёлая часть — пересчёт статистики по всему дневному логу.
# Вынесена отдельно и кешируется по числу строк: страница опрашивается раз в
# секунду, и перемалывать тысячи замеров на каждый запрос ни к чему.
function Build-Aggregate {
    $st = [ordered]@{ ready = $false; csv = $script:CsvFile; message = '' }
    if ($script:Rows.Count -eq 0) {
        $st.message = 'Сборщик ещё не записал ни одного полного замера — подожди пару секунд. Пульс при этом уже идёт.'
        return $st
    }
    $rows = $script:Rows
    $lastRow = $rows[$rows.Count - 1]
    $raw = $script:LastRaw
    $script:LastTs = $lastRow.Ts
    $ageSec = [int]((Get-Date) - $lastRow.Ts).TotalSeconds

    $total = $rows.Count
    $okN = 0; $badSec = 0; $stepSec = 15
    if ($total -gt 2) {
        $d = @()
        for ($i = 1; $i -lt [math]::Min(30, $total); $i++) { $d += ($rows[$i].Ts - $rows[$i - 1].Ts).TotalSeconds }
        $ds = @($d | Sort-Object)
        $md = $ds[[int]($ds.Count / 2)]
        if ($md -ge 1 -and $md -le 300) { $stepSec = [int]$md }
    }
    $byCul = @{}
    foreach ($r in $rows) {
        if ($r.Sev -eq 0) { $okN++; continue }
        if ($r.Verdict -eq 'GAP') { continue }
        $badSec += $stepSec
        $k = CulpritOf $r.Verdict
        if (-not $byCul.ContainsKey($k)) { $byCul[$k] = 0 }
        $byCul[$k] += $stepSec
    }

    # инциденты (подряд идущие плохие замеры)
    $inc = New-Object System.Collections.ArrayList
    $cur = $null
    foreach ($r in $rows) {
        if ($r.Sev -ge 1 -and $r.Verdict -ne 'GAP') {
            if (-not $cur) { $cur = @{ Start = $r.Ts; N = 0; V = @{}; Detail = $r.Detail; Sev = $r.Sev } }
            $cur.N++
            if ($r.Sev -gt $cur.Sev) { $cur.Sev = $r.Sev; $cur.Detail = $r.Detail }
            if (-not $cur.V.ContainsKey($r.Verdict)) { $cur.V[$r.Verdict] = 0 }
            $cur.V[$r.Verdict]++
        } elseif ($cur) {
            $dom = ($cur.V.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 1).Key
            [void]$inc.Add([ordered]@{ start=$cur.Start.ToString('HH:mm:ss'); sec=($cur.N * $stepSec); verdict=$dom; text=(VerdictText $dom); detail=$cur.Detail; sev=$cur.Sev; open=$false })
            $cur = $null
        }
    }
    if ($cur) {
        $dom = ($cur.V.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 1).Key
        [void]$inc.Add([ordered]@{ start=$cur.Start.ToString('HH:mm:ss'); sec=($cur.N * $stepSec); verdict=$dom; text=(VerdictText $dom); detail=$cur.Detail; sev=$cur.Sev; open=$true })
    }

    # лента дня: 180 корзин
    $bn = 180
    $span = [math]::Max(1, ($rows[$total - 1].Ts - $rows[0].Ts).TotalSeconds)
    $bs = @(); for ($i = 0; $i -lt $bn; $i++) { $bs += -1 }
    $bt = @(); for ($i = 0; $i -lt $bn; $i++) { $bt += $rows[0].Ts.AddSeconds($span * $i / $bn).ToString('HH:mm') }
    foreach ($r in $rows) {
        $idx = [int][math]::Floor((($r.Ts - $rows[0].Ts).TotalSeconds / $span) * ($bn - 1))
        if ($idx -lt 0) { $idx = 0 }
        if ($idx -ge $bn) { $idx = $bn - 1 }
        if ($r.Sev -gt $bs[$idx]) { $bs[$idx] = $r.Sev }
    }

    $sparkN = [math]::Min(90, $total)
    $spark = @()
    for ($i = $total - $sparkN; $i -lt $total; $i++) { $spark += $rows[$i].Sev }

    $topCul = ''
    if ($byCul.Count -gt 0) { $topCul = ($byCul.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 1).Key }

    $st.ready = $true
    $st.age = $ageSec
    $st.live = ($ageSec -le ($stepSec * 3 + 10))
    $st.step = $stepSec
    $st.verdict = $lastRow.Verdict
    $st.verdictText = VerdictText $lastRow.Verdict
    $st.sev = $lastRow.Sev
    $st.detail = $lastRow.Detail
    $st.at = $lastRow.Ts.ToString('HH:mm:ss')
    $st.since = $rows[0].Ts.ToString('HH:mm:ss')
    $st.total = $total
    $st.okPct = [math]::Round(100.0 * $okN / $total, 2)
    $st.badSec = $badSec
    $st.incidents = @($inc | Select-Object -Last 40)
    $st.incCount = $inc.Count
    $st.byCulprit = @($byCul.GetEnumerator() | Sort-Object Value -Descending | ForEach-Object { [ordered]@{ name=$_.Key; sec=$_.Value } })
    $st.topCulprit = $topCul
    $st.spark = $spark
    $st.timeline = $bs
    $st.timelabels = $bt

    $st.iface      = $raw['iface']
    $st.ifaceType  = $raw['iface_type']
    $st.localIp    = $raw['local_ip']
    $st.linkMbps   = $raw['link_mbps']
    $st.gwIp       = $raw['gw_ip']
    $st.gwAlive    = Flag $raw['gw_alive']
    $st.gwSrc      = $raw['gw_src']
    $st.tcpOkN     = Num $raw['tcp_ok_n']
    $st.tcpMs      = Num $raw['tcp_ms']
    $st.httpsOkN   = Num $raw['https_ok_n']
    $st.httpsProbed= Num $raw['https_probed']
    $st.httpMs     = Num $raw['http_ms']
    $st.dnsSys     = Flag $raw['dns_sys_ok']
    $st.dnsGw      = Flag $raw['dns_gw_ok']
    $st.dnsPub     = Flag $raw['dns_pub_ok']
    $st.resolver   = Flag $raw['resolver_ok']
    $st.resolverMs = Num $raw['resolver_ms']
    $st.egress     = $raw['egress_ip']
    $st.colo       = $raw['colo']
    $st.vpnTunnel  = Flag $raw['vpn_tunnel']
    $st.vpnName    = $raw['vpn_name']
    $st.exitIf     = $raw['exit_if']
    $st.tunGw      = $raw['tun_gw']
    $st.epIp       = $raw['ep_ip']
    $st.physConns  = Num $raw['phys_conns']
    $st.icmpTrust  = Flag $raw['icmp_trusted']
    $st.mtu        = Num $raw['mtu']
    $st.wifiSsid   = $raw['wifi_ssid']
    $st.wifiSignal = Num $raw['wifi_signal']
    return $st
}

$script:AggKey = -1
$script:Agg    = $null
$script:LastTs = $null

function Build-State {
    Update-Data
    $key = $script:Rows.Count
    if ($key -ne $script:AggKey -or $null -eq $script:Agg) {
        $script:AggKey = $key
        $script:Agg = Build-Aggregate
    }
    $st = [ordered]@{}
    foreach ($k in $script:Agg.Keys) { $st[$k] = $script:Agg[$k] }
    $st['now'] = (Get-Date).ToString('HH:mm:ss')

    # пульс и свежесть зависят от текущего времени — их считаем на каждый запрос
    $pz = Get-PulseTail
    $st['pulseHave']      = $pz.have
    $st['pulseStrip']     = $pz.strip
    $st['pulseUp']        = $pz.up
    $st['pulseMs']        = $pz.ms
    $st['pulseDown']      = $pz.downSince
    $st['pulseTicks']     = $pz.ticks
    $st['pulseDownTicks'] = $pz.downTicks
    if ($st['ready'] -and $script:LastTs) {
        $age = [int]((Get-Date) - $script:LastTs).TotalSeconds
        $st['age']  = $age
        $st['live'] = ($age -le ([int]$st['step'] * 3 + 10))
    }
    return $st
}

# ─────────────────────────────────────────────────────────────────────────────
#  Страница
# ─────────────────────────────────────────────────────────────────────────────
$PAGE = @'
<!doctype html><html lang="ru"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>WTF NetWatch — живой статус</title>
<style>
*{box-sizing:border-box}
body{margin:0;background:#0d1117;color:#c9d1d9;font:14px/1.55 "Segoe UI",system-ui,sans-serif}
.wrap{max-width:1120px;margin:0 auto;padding:22px 18px 60px}
.top{display:flex;align-items:center;gap:12px;flex-wrap:wrap;margin-bottom:6px}
h1{font-size:20px;margin:0;color:#f0f6fc;letter-spacing:-.2px}
.dot{width:9px;height:9px;border-radius:50%;display:inline-block;margin-right:6px}
.live{background:#22c55e;box-shadow:0 0 0 0 rgba(34,197,94,.7);animation:p 2s infinite}
@keyframes p{0%{box-shadow:0 0 0 0 rgba(34,197,94,.6)}70%{box-shadow:0 0 0 7px rgba(34,197,94,0)}100%{box-shadow:0 0 0 0 rgba(34,197,94,0)}}
.dead{background:#6e7681}
.chip{font-size:12px;color:#8b949e;border:1px solid #21262d;background:#161b22;border-radius:20px;padding:3px 11px}
.sub{color:#8b949e;font-size:12.5px;margin-bottom:18px}
.banner{border-radius:12px;padding:18px 20px;margin:14px 0 18px;border:1px solid #30363d;border-left:5px solid #22c55e;background:linear-gradient(135deg,#1f2937,#161b22)}
.banner .code{font-size:11px;letter-spacing:.12em;text-transform:uppercase;color:#8b949e}
.banner .txt{font-size:22px;font-weight:600;color:#f0f6fc;margin-top:5px;line-height:1.25}
.banner .det{color:#a9b3bd;font-size:13px;margin-top:7px}
.grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(215px,1fr));gap:11px}
.tile{background:#161b22;border:1px solid #21262d;border-radius:10px;padding:13px 15px}
.tile .k{color:#8b949e;font-size:10.5px;text-transform:uppercase;letter-spacing:.08em}
.tile .v{font-size:17px;font-weight:600;color:#f0f6fc;margin-top:4px;line-height:1.3;word-break:break-word}
.tile .n{color:#6e7681;font-size:12px;margin-top:3px}
.ok{color:#22c55e}.warn{color:#eab308}.bad{color:#f87171}.dim{color:#6e7681}
h2{font-size:13px;margin:28px 0 10px;color:#8b949e;text-transform:uppercase;letter-spacing:.09em;font-weight:600}
.spark{display:flex;gap:2px;height:40px;align-items:flex-end}
.spark i{flex:1 1 0;border-radius:2px 2px 0 0;min-width:2px}
.pulsebox{border:1px solid #21262d;background:#161b22;border-radius:12px;padding:15px 17px;margin:14px 0}
.pulsehead{display:flex;align-items:baseline;gap:10px;flex-wrap:wrap;margin-bottom:10px}
.pulsehead .big{font-size:19px;font-weight:600;color:#f0f6fc}
.pulsehead .sm{color:#8b949e;font-size:12.5px}
.pulse{display:flex;gap:1px;height:44px;align-items:flex-end}
.pulse i{flex:1 1 0;min-width:1px;border-radius:1px}
.pulse i.u{height:38%;background:#22c55e}
.pulse i.d{height:100%;background:#dc2626}
.pulse i.n{height:10%;background:#21262d}
.downbig{font-size:19px;font-weight:700;color:#f87171}
.tl{display:flex;gap:1px;height:30px;border-radius:6px;overflow:hidden;background:#161b22;border:1px solid #21262d;padding:2px}
.tl i{flex:1 1 0;min-width:0;border-radius:1px}
.axis{display:flex;justify-content:space-between;color:#6e7681;font-size:11px;margin-top:5px}
.scroll{overflow-x:auto}
table{width:100%;border-collapse:collapse;font-size:13px}
th{text-align:left;color:#8b949e;font-weight:600;font-size:10.5px;text-transform:uppercase;letter-spacing:.06em;padding:7px 9px;border-bottom:1px solid #21262d}
td{padding:8px 9px;border-bottom:1px solid #1b2027;vertical-align:top}
.nw{white-space:nowrap}
.pill{display:inline-block;padding:2px 9px;border-radius:20px;font-size:11.5px;font-weight:600;color:#0d1117;white-space:nowrap}
.bar{height:8px;border-radius:4px;background:#21262d;overflow:hidden;min-width:80px}
.bar i{display:block;height:100%}
a{color:#58a6ff;text-decoration:none}a:hover{text-decoration:underline}
.foot{margin-top:34px;padding-top:14px;border-top:1px solid #21262d;color:#4d5661;font-size:11.5px}
.empty{background:#161b22;border:1px dashed #30363d;border-radius:10px;padding:26px;text-align:center;color:#8b949e}
code{background:#1c2129;padding:1px 6px;border-radius:4px;font-size:12px;color:#d2a8ff}
</style></head><body><div class="wrap">
<div class="top">
  <h1>WTF NetWatch</h1>
  <span class="chip"><span id="dot" class="dot dead"></span><span id="livetxt">подключаюсь…</span></span>
  <span class="chip" id="clock">--:--:--</span>
  <a class="chip" href="/report" target="_blank">полный отчёт →</a>
</div>
<div class="sub" id="sub">&nbsp;</div>
<div id="body"></div>
<div class="foot">Обновляется само раз в секунду. Страница читает те же логи, что пишет сборщик — можно держать открытой весь день.<br><span id="csvpath"></span></div>
</div>
<script>
const SEV = ['#22c55e','#eab308','#f97316','#dc2626'];
const CUL = {'Роутер / локальная сеть':'#e0803c','Провайдер':'#d8434f','VPN':'#8b5cf6','DNS':'#eab308','Прокси / MTU / TLS':'#0ea5e9','Этот компьютер':'#ec4899','Прочее':'#94a3b8'};
function esc(s){return (s==null?'':String(s)).replace(/[&<>"]/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));}
function dur(s){if(s==null)return'—';if(s<60)return s+' c';if(s<3600){const m=Math.floor(s/60),x=s%60;return x?m+' мин '+x+' c':m+' мин';}const h=Math.floor(s/3600),m=Math.floor((s%3600)/60);return m?h+' ч '+m+' мин':h+' ч';}
function ms(v){return v==null?'—':Math.round(v)+' мс';}
function yn(b,good,bad){return b?'<span class="ok">'+good+'</span>':'<span class="bad">'+bad+'</span>';}

// Пульс — проверка «жив ли сквозной обмен» раз в секунду.
// Это самое ценное на странице: короткий обрыв виден сразу, а не через 15 секунд.
function pulseBox(d){
  if(!d.pulseHave) return '<div class="pulsebox"><div class="pulsehead"><span class="big">Пульс</span><span class="sm">файл пульса ещё не создан — сборщик только запустился</span></div></div>';
  const n=d.pulseStrip.length, sec=n;
  const upPct = n? (100*(n-d.pulseDownTicks)/n) : 0;
  let head;
  if(d.pulseUp===false){
    head='<span class="downbig">СВЯЗИ НЕТ УЖЕ '+(d.pulseDown||1)+' с</span>';
  } else {
    head='<span class="big ok">связь есть</span><span class="sm">TLS-рукопожатие за '+(d.pulseMs==null?'?':Math.round(d.pulseMs))+' мс</span>';
  }
  let bars='';
  for(let i=0;i<n;i++) bars+='<i class="'+(d.pulseStrip[i]?'u':'d')+'"></i>';
  return '<div class="pulsebox"><div class="pulsehead">'+head+
    '<span class="sm">· за последние '+sec+' с связь была '+upPct.toFixed(1)+'% времени</span></div>'+
    '<div class="pulse">'+bars+'</div>'+
    '<div class="axis"><span>−'+sec+' с</span><span>сейчас</span></div></div>';
}

function render(d){
  document.getElementById('clock').textContent = d.now;
  const dot=document.getElementById('dot'), lt=document.getElementById('livetxt');
  if(!d.ready){
    // пульс идёт с первой секунды, поэтому показываем его даже без полных замеров
    if(d.pulseHave){dot.className='dot live';lt.textContent='пульс идёт';}
    else{dot.className='dot dead';lt.textContent='нет данных';}
    document.getElementById('body').innerHTML=pulseBox(d)+'<div class="empty">'+esc(d.message)+'</div>';
    document.getElementById('sub').textContent='';
    return;
  }
  if(d.live){dot.className='dot live';lt.textContent='сборщик пишет';}
  else{dot.className='dot dead';lt.textContent='сборщик молчит '+dur(d.age);}
  document.getElementById('sub').innerHTML='наблюдение с '+d.since+' · '+d.total+' замеров каждые '+d.step+' c · <code>'+esc(d.iface)+'</code> '+esc(d.localIp)+' · роутер <code>'+esc(d.gwIp)+'</code>';
  document.getElementById('csvpath').textContent='лог: '+d.csv;

  let h='';
  h+='<div class="banner" style="border-left-color:'+SEV[d.sev]+'"><div class="code">состояние на '+d.at+' — '+esc(d.verdict)+'</div><div class="txt">'+esc(d.verdictText)+'</div>'+(d.detail?'<div class="det">'+esc(d.detail)+'</div>':'')+'</div>';
  h+=pulseBox(d);

  const tiles=[];
  tiles.push(['Роутер', (d.gwAlive?'<span class="ok">жив</span>':'<span class="bad">НЕ ОТВЕЧАЕТ</span>'), esc(d.gwIp)+' · проверка: '+esc(d.gwSrc)]);
  tiles.push(['Интернет (TCP :443)', (d.tcpOkN==3?'<span class="ok">3/3</span>':'<span class="'+(d.tcpOkN>0?'warn':'bad')+'">'+d.tcpOkN+'/3</span>'), 'отклик '+ms(d.tcpMs)]);
  tiles.push(['Сквозной обмен (HTTPS)', (d.httpsOkN==d.httpsProbed?'<span class="ok">'+d.httpsOkN+'/'+d.httpsProbed+'</span>':'<span class="'+(d.httpsOkN>0?'warn':'bad')+'">'+d.httpsOkN+'/'+d.httpsProbed+'</span>'), 'запрос '+ms(d.httpMs)]);
  tiles.push(['DNS', (d.resolver?'<span class="ok">имена резолвятся</span>':'<span class="bad">НЕ РЕЗОЛВЯТСЯ</span>'), 'система '+(d.dnsSys?'+':'−')+' · роутер '+(d.dnsGw?'+':'−')+' · 1.1.1.1 '+(d.dnsPub?'+':'−')+' · '+ms(d.resolverMs)]);
  tiles.push(['Внешний IP', esc(d.egress||'—'), d.colo?('точка входа '+esc(d.colo)):'']);
  if(d.vpnTunnel) tiles.push(['Туннель', '<span class="warn">'+esc(d.exitIf)+'</span>', 'шлюз '+esc(d.tunGw||'?')+(d.physConns!=null?(' · соединений с физ.IP: '+d.physConns):'')]);
  else tiles.push(['Туннель', '<span class="dim">не используется</span>', 'выход напрямую через '+esc(d.exitIf||'?')]);
  if(d.wifiSsid) tiles.push(['Wi-Fi', esc(d.wifiSsid), 'сигнал '+(d.wifiSignal==null?'?':d.wifiSignal+'%')]);
  tiles.push(['Пинг (ICMP)', d.icmpTrust?'<span class="ok">честный</span>':'<span class="dim">врёт, не учитываю</span>', d.icmpTrust?'используется как метрика качества':'на ICMP отвечает туннель, а не интернет']);
  h+='<div class="grid">'+tiles.map(t=>'<div class="tile"><div class="k">'+t[0]+'</div><div class="v">'+t[1]+'</div><div class="n">'+t[2]+'</div></div>').join('')+'</div>';

  h+='<h2>последние '+d.spark.length+' замеров</h2><div class="spark">'+d.spark.map(s=>'<i style="height:'+(s===0?25:(s===1?50:(s===2?75:100)))+'%;background:'+SEV[s]+'"></i>').join('')+'</div>';

  h+='<h2>лента наблюдения</h2><div class="tl">'+d.timeline.map((s,i)=>'<i title="'+d.timelabels[i]+'" style="background:'+(s<0?'#21262d':SEV[s])+'"></i>').join('')+'</div>';
  h+='<div class="axis"><span>'+d.since+'</span><span>'+d.at+'</span></div>';

  h+='<h2>итого: норма '+d.okPct+'% · проблем '+dur(d.badSec)+' · инцидентов '+d.incCount+'</h2>';
  if(d.byCulprit.length){
    h+='<div class="scroll"><table><tr><th style="width:32%">виновник</th><th style="width:16%">время</th><th></th></tr>';
    const mx=Math.max(...d.byCulprit.map(c=>c.sec));
    d.byCulprit.forEach(c=>{const col=CUL[c.name]||'#94a3b8';
      h+='<tr><td><span class="pill" style="background:'+col+'">'+esc(c.name)+'</span></td><td class="nw">'+dur(c.sec)+'</td><td><div class="bar"><i style="width:'+Math.round(100*c.sec/mx)+'%;background:'+col+'"></i></div></td></tr>';});
    h+='</table></div>';
  }

  if(d.incidents.length){
    h+='<h2>инциденты</h2><div class="scroll"><table><tr><th class="nw">начало</th><th class="nw">длилось</th><th>диагноз</th></tr>';
    d.incidents.slice().reverse().forEach(i=>{const col=SEV[i.sev];
      h+='<tr><td class="nw">'+i.start+(i.open?' <span class="bad">● идёт</span>':'')+'</td><td class="nw">'+dur(i.sec)+'</td><td><span class="pill" style="background:'+col+'">'+esc(i.verdict)+'</span> '+esc(i.text)+(i.detail?'<div class="n dim">'+esc(i.detail)+'</div>':'')+'</td></tr>';});
    h+='</table></div>';
  } else {
    h+='<h2>инциденты</h2><div class="empty">Пока ни одного обрыва. Оставь страницу открытой — когда инет ляжет, он появится здесь.</div>';
  }
  document.getElementById('body').innerHTML=h;
}

async function tick(){
  try{
    const r=await fetch('/api/state',{cache:'no-store'});
    render(await r.json());
  }catch(e){
    document.getElementById('dot').className='dot dead';
    document.getElementById('livetxt').textContent='сервер не отвечает';
  }
}
tick(); setInterval(tick, 1000);
</script></body></html>
'@

# ─────────────────────────────────────────────────────────────────────────────
#  HTTP
# ─────────────────────────────────────────────────────────────────────────────
function Send-Text { param($ctx, [string]$body, [string]$type = 'text/html; charset=utf-8', [int]$code = 200)
    try {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($body)
        $ctx.Response.StatusCode = $code
        $ctx.Response.ContentType = $type
        $ctx.Response.Headers['Cache-Control'] = 'no-store'
        $ctx.Response.ContentLength64 = $bytes.Length
        $ctx.Response.OutputStream.Write($bytes, 0, $bytes.Length)
    } catch { } finally { try { $ctx.Response.OutputStream.Close() } catch { } }
}

$script:LastReport = [datetime]::MinValue
function Get-ReportHtml {
    $rep = Join-Path $PSScriptRoot 'WTF-Report.ps1'
    $csv = Get-CurrentCsv
    if (-not $csv) { return '<h3 style="font:16px sans-serif;color:#888">Данных пока нет — сборщик ещё ничего не записал.</h3>' }
    $htmlPath = Join-Path $OutDir ("report_" + [System.IO.Path]::GetFileNameWithoutExtension($csv).Replace('netwatch_', '') + ".html")
    if (((Get-Date) - $script:LastReport).TotalSeconds -gt 5 -or -not (Test-Path -LiteralPath $htmlPath)) {
        $script:LastReport = Get-Date
        try { & $rep -Csv $csv -Out $htmlPath -Quiet } catch {
            return ("<h3 style=""font:16px sans-serif;color:#c66"">Отчёт не собрался: " + $_.Exception.Message + "</h3>")
        }
    }
    return [System.IO.File]::ReadAllText($htmlPath)
}

$listener = New-Object System.Net.HttpListener
$bound = 0
foreach ($p in @($Port, ($Port + 1), ($Port + 2), ($Port + 3))) {
    try {
        $listener.Prefixes.Clear()
        $listener.Prefixes.Add("http://localhost:$p/")
        $listener.Start()
        $bound = $p
        break
    } catch { }
}
if ($bound -eq 0) { throw "Не удалось занять порт $Port (и три следующих). Укажи другой: -Port 9000" }

$url = "http://localhost:$bound/"
Clear-Host
Write-Host ''
Write-Host '  WTF NetWatch — веб-дашборд' -ForegroundColor Cyan
Write-Host ''
Write-Host "  Открой в браузере:  $url" -ForegroundColor Green
Write-Host ''
Write-Host ("  логи: {0}" -f $OutDir) -ForegroundColor DarkGray
Write-Host '  Ctrl+C — остановить сервер.' -ForegroundColor DarkGray
Write-Host ''
if (-not $NoOpen) { try { Start-Process $url } catch { } }

$reqs = 0
try {
    while ($listener.IsListening) {
        $ctx = $null
        try { $ctx = $listener.GetContext() } catch { break }
        if (-not $ctx) { continue }
        $reqs++
        $path = $ctx.Request.Url.AbsolutePath
        try {
            switch -Regex ($path) {
                '^/api/state/?$' {
                    $json = Build-State | ConvertTo-Json -Depth 6 -Compress
                    Send-Text $ctx $json 'application/json; charset=utf-8'
                    break
                }
                '^/report/?$' {
                    Send-Text $ctx (Get-ReportHtml)
                    break
                }
                '^/favicon\.ico$' { Send-Text $ctx '' 'image/x-icon' 204; break }
                '^/?$'            { Send-Text $ctx $PAGE; break }
                default           { Send-Text $ctx 'not found' 'text/plain; charset=utf-8' 404 }
            }
        } catch {
            try { Send-Text $ctx ("ошибка: " + $_.Exception.Message) 'text/plain; charset=utf-8' 500 } catch { }
        }
        if ($reqs % 40 -eq 1) {
            Write-Host ("  [{0:HH:mm:ss}] запросов обслужено: {1}" -f (Get-Date), $reqs) -ForegroundColor DarkGray
        }
    }
} finally {
    try { $listener.Stop() } catch { }
    try { $listener.Close() } catch { }
    Write-Host ''
    Write-Host '  Сервер остановлен.' -ForegroundColor DarkGray
}
