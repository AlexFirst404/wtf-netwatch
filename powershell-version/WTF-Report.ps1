#Requires -Version 5.1
<#
    WTF-Report — собирает HTML-отчёт из CSV, который пишет WTF-NetWatch.ps1.
    Можно запускать когда угодно, даже пока сборщик работает.

    Примеры:
        .\WTF-Report.ps1
        .\WTF-Report.ps1 -Csv .\logs\netwatch_2026-07-30.csv -Out .\logs\report.html
#>
[CmdletBinding()]
param(
    [string] $Csv = '',
    [string] $Out = '',
    [switch] $Quiet
)

$ErrorActionPreference = 'Stop'
$INV = [System.Globalization.CultureInfo]::InvariantCulture
$Utf8Bom = New-Object System.Text.UTF8Encoding($true)

if ([string]::IsNullOrWhiteSpace($Csv)) {
    $logs = Join-Path $PSScriptRoot 'logs'
    $f = Get-ChildItem -LiteralPath $logs -Filter 'netwatch_*.csv' -ErrorAction SilentlyContinue |
         Where-Object { $_.Name -notmatch '_old\d+\.csv$' } |
         Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $f) { throw "Не найден ни один netwatch_*.csv в $logs — сначала погоняй WTF-NetWatch.ps1." }
    $Csv = $f.FullName
}
if (-not (Test-Path -LiteralPath $Csv)) { throw "Нет файла: $Csv" }
if ([string]::IsNullOrWhiteSpace($Out)) {
    $Out = Join-Path (Split-Path -Parent $Csv) (([System.IO.Path]::GetFileNameWithoutExtension($Csv) -replace '^netwatch', 'report') + '.html')
}

$rows = @(Import-Csv -LiteralPath $Csv)
if ($rows.Count -eq 0) { throw "В CSV нет данных: $Csv" }

# ─────────────────────────────────────────────────────────────────────────────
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
    'ISP_PARTIAL'='провайдер — часть направлений недоступна (маршрутизация)'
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
$FIX = @{
    'LOCAL_ADAPTER_DOWN'='Драйвер сетевой карты или энергосбережение. Диспетчер устройств → адаптер → Управление электропитанием → снять «Разрешить отключение этого устройства для экономии энергии». Обновить драйвер.'
    'WIFI_WEAK'='Слабый сигнал. Ближе к роутеру, сменить канал или диапазон. Если в отчёте видно несколько BSSID — виноват роуминг между точками доступа.'
    'ROUTER_LAN'='Роутер. Перезагрузить, обновить прошивку, проверить перегрев и число подключённых устройств. Если по кабелю проблем нет, а по Wi-Fi есть — виноват радиомодуль роутера.'
    'ISP_LASTMILE'='Провайдер, последняя миля. Железный аргумент для техподдержки: роутер отвечает, а дальше глухо. Показывай им время инцидента и файлы из logs\diag.'
    'ISP_UPSTREAM'='Провайдер выше по сети. Тоже заявка в поддержку — в logs\diag лежат трассировки, там видно, на каком узле всё умирает.'
    'VPN_DOWN'='VPN. Канал провайдера в этот момент работал, а туннель наружу не пускал — виноват VPN: сервер, ключи или клиент. Смени сервер/протокол.'
    'VPN_CLIENT_DOWN'='Сам VPN-клиент. Не отвечал даже его внутренний шлюз — процесс завис или перезапускался. Проверь автозапуск и логи клиента.'
    'VPN_SUSPECT'='Похоже на VPN: трафик уходил в туннель, сквозного обмена не было. Отключи VPN и проверь — если инет появился, вопрос закрыт.'
    'LOCAL_BLOCK'='Роутер в интернете был, а комп — нет. Смотри файрвол, антивирус с сетевым экраном, VPN-килсвитч.'
    'ISP_PARTIAL'='Проблемы маршрутизации — часть направлений недоступна. Обычно чинится само, но время фиксируй.'
    'VPN_PARTIAL'='VPN-сервер частично теряет маршруты. Смени локацию сервера.'
    'DNS_ROUTER'='DNS-релей роутера. Пропиши в Windows напрямую 1.1.1.1 и 8.8.8.8 вместо «получить автоматически».'
    'DNS_SYSTEM'='Резолвер, который выдала система (часто его подменяет VPN). Пропиши DNS вручную или проверь настройки VPN-клиента.'
    'DNS_UPSTREAM'='DNS не работал нигде — похоже на фильтрацию. Попробуй DNS-over-HTTPS в браузере.'
    'TLS_MITM'='Сертификат не прошёл проверку — между тобой и сайтом кто-то влез: антивирус с проверкой HTTPS, корпоративный прокси или кривой VPN.'
    'VPN_MTU'='Классика: соединения устанавливаются, страницы висят. Уменьши MTU на туннельном интерфейсе (1420 → 1380 → 1280).'
    'HTTP_BLOCKED'='TCP проходил, а HTTPS — нет. Обычно это MTU, антивирус с проверкой трафика или прокси, который принимает соединение и не может отдать данные.'
    'ROUTER_LOSS'='Потери пакетов до роутера — помехи Wi-Fi или битый кабель. Проверь по кабелю, смени канал.'
    'VPN_LOSS'='Потери в туннеле — перегружен VPN-сервер, смени локацию.'
    'ISP_LOSS'='Потери у провайдера — повод для заявки.'
    'ROUTER_SLOW'='Роутер захлёбывается: перегрев, много клиентов, торренты, слабое железо.'
    'VPN_SLOW'='VPN-сервер перегружен. Смени локацию или протокол.'
    'ISP_SLOW'='Канал провайдера перегружен (классика вечернего часа пик).'
    'HTTP_SLOW'='Медленный TLS-обмен — обычно следствие потерь или перегруза канала.'
    'VPN_FLAP'='VPN переподключается и меняет внешний IP. Каждый разрыв туннеля рвёт все открытые соединения — это и есть твои «моргания».'
    'VPN_FLAKY'='Отдельные соединения не устанавливаются даже со второй попытки, хотя обмен в целом идёт. Для тебя это выглядит как «сайт не открылся, обновил — заработало». Обычно перегружен VPN-сервер или клиент не тянет число соединений: смени локацию, проверь лимиты в конфиге.'
    'ISP_FLAKY'='Отдельные соединения срываются при живом канале — потери пакетов на этапе установки связи. Проверь кабель и Wi-Fi, а если по кабелю чисто — это к провайдеру.'
}
function Culprit { param([string]$v)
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
$CULCOL = @{
    'Роутер / локальная сеть'='#e0803c'; 'Провайдер'='#d8434f'; 'VPN'='#8b5cf6'
    'DNS'='#eab308'; 'Прокси / MTU / TLS'='#0ea5e9'; 'Этот компьютер'='#ec4899'; 'Прочее'='#94a3b8'
}
function Esc { param($s) if ($null -eq $s) { return '' } return ([string]$s -replace '&','&amp;' -replace '<','&lt;' -replace '>','&gt;' -replace '"','&quot;') }
function D { param($s) if ([string]::IsNullOrWhiteSpace($s)) { return $null } try { return [double]::Parse($s, $INV) } catch { return $null } }
function Median { param($a) $x = @($a | Where-Object { $null -ne $_ } | Sort-Object); if ($x.Count -eq 0) { return $null } return $x[[int]($x.Count / 2)] }
function Pctl { param($a, [double]$p) $x = @($a | Where-Object { $null -ne $_ } | Sort-Object); if ($x.Count -eq 0) { return $null } return $x[[int][math]::Floor($p * ($x.Count - 1))] }

# ─────────────────────────────────────────────────────────────────────────────
#  Разбор
# ─────────────────────────────────────────────────────────────────────────────
$samples = New-Object System.Collections.ArrayList
foreach ($r in $rows) {
    $ts = $null; try { $ts = [datetime]::ParseExact($r.ts, 'yyyy-MM-dd HH:mm:ss', $INV) } catch { continue }
    [void]$samples.Add([pscustomobject]@{
        Ts=$ts; Sev=[int](D $r.severity); Verdict=$r.verdict; Detail=$r.detail
        GwAlive=($r.gw_alive -eq '1'); GwSrc=$r.gw_src; GwRtt=(D $r.gw_rtt); GwLoss=(D $r.gw_loss)
        TcpOkN=(D $r.tcp_ok_n); TcpMs=(D $r.tcp_ms)
        HttpsOkN=(D $r.https_ok_n); HttpsProbed=(D $r.https_probed)
        IcmpTrusted=($r.icmp_trusted -eq '1'); InetRtt=(D $r.inet_rtt); InetLoss=(D $r.inet_loss)
        HttpMs=(D $r.http_ms); WifiSignal=(D $r.wifi_signal); Bssid=$r.wifi_bssid; Ssid=$r.wifi_ssid
        Egress=$r.egress_ip; Colo=$r.colo
        VpnActive=($r.vpn_active -eq '1'); VpnTunnel=($r.vpn_tunnel -eq '1'); VpnName=$r.vpn_name; ExitIf=$r.exit_if
        Iface=$r.iface; IfaceType=$r.iface_type; GwIp=$r.gw_ip; Hop2=$r.hop2_ip; EpIp=$r.ep_ip; TunGw=$r.tun_gw
        PhysConns=(D $r.phys_conns); Mtu=(D $r.mtu); Speed=(D $r.speed_mbps)
        DnsSysIp=$r.dns_sys_ip; DnsSys=($r.dns_sys_ok -eq '1'); DnsGw=($r.dns_gw_ok -eq '1')
        DnsPub=($r.dns_pub_ok -eq '1'); Resolver=($r.resolver_ok -eq '1')
    })
}
if ($samples.Count -eq 0) { throw 'Не удалось разобрать ни одной строки CSV.' }

$first = $samples[0].Ts; $last = $samples[$samples.Count - 1].Ts
$stepSec = 15
if ($samples.Count -gt 2) {
    $deltas = @(); for ($i = 1; $i -lt [math]::Min(30, $samples.Count); $i++) { $deltas += ($samples[$i].Ts - $samples[$i - 1].Ts).TotalSeconds }
    $m = Median $deltas
    if ($m -ge 1 -and $m -le 300) { $stepSec = [int]$m }
}
$total = $samples.Count
$okN   = @($samples | Where-Object { $_.Sev -eq 0 }).Count
$okPct = [math]::Round(100.0 * $okN / $total, 2)

# инциденты
$incidents = New-Object System.Collections.ArrayList
$cur = $null
foreach ($s in $samples) {
    if ($s.Sev -ge 1 -and $s.Verdict -ne 'GAP') {
        if (-not $cur) { $cur = [pscustomobject]@{ Start=$s.Ts; Sev=$s.Sev; Verdicts=@{}; Detail=$s.Detail; N=0 } }
        $cur.N++
        if ($s.Sev -gt $cur.Sev) { $cur.Sev = $s.Sev; $cur.Detail = $s.Detail }
        if (-not $cur.Verdicts.ContainsKey($s.Verdict)) { $cur.Verdicts[$s.Verdict] = 0 }
        $cur.Verdicts[$s.Verdict]++
    } elseif ($cur) {
        $dom = ($cur.Verdicts.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 1).Key
        [void]$incidents.Add([pscustomobject]@{ Start=$cur.Start; Seconds=($cur.N * $stepSec); Verdict=$dom; Sev=$cur.Sev; Detail=$cur.Detail; Mix=$cur.Verdicts })
        $cur = $null
    }
}
if ($cur) {
    $dom = ($cur.Verdicts.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 1).Key
    [void]$incidents.Add([pscustomobject]@{ Start=$cur.Start; Seconds=($cur.N * $stepSec); Verdict=$dom; Sev=$cur.Sev; Detail=$cur.Detail; Mix=$cur.Verdicts })
}

$byVerdict = @{}
foreach ($s in $samples) {
    if ($s.Verdict -eq 'OK' -or $s.Verdict -eq 'GAP') { continue }
    if (-not $byVerdict.ContainsKey($s.Verdict)) { $byVerdict[$s.Verdict] = 0 }
    $byVerdict[$s.Verdict] += $stepSec
}
$byCulprit = @{}
foreach ($k in $byVerdict.Keys) {
    $c = Culprit $k
    if (-not $byCulprit.ContainsKey($c)) { $byCulprit[$c] = 0 }
    $byCulprit[$c] += $byVerdict[$k]
}
$badTotal = 0; foreach ($v in $byCulprit.Values) { $badTotal += $v }

function Fmt-Dur { param([int]$sec)
    if ($sec -lt 60) { return "$sec c" }
    if ($sec -lt 3600) {
        $mn = [int]($sec / 60); $sc = $sec % 60
        if ($sc -eq 0) { return "$mn мин" }
        return "$mn мин $sc c"
    }
    $hr = [int]($sec / 3600); $mn = [int](($sec % 3600) / 60)
    if ($mn -eq 0) { return "$hr ч" }
    return "$hr ч $mn мин"
}

$okSamples = @($samples | Where-Object { $_.Sev -eq 0 })
$tcpMss  = @($okSamples | ForEach-Object { $_.TcpMs })
$httpMss = @($okSamples | ForEach-Object { $_.HttpMs })
$tcpMed = Median $tcpMss;  $tcp95 = Pctl $tcpMss 0.95
$htMed  = Median $httpMss; $ht95  = Pctl $httpMss 0.95

$icmpTrustedN = @($samples | Where-Object { $_.IcmpTrusted }).Count
$icmpTrusted  = ($icmpTrustedN -gt ($total / 2))
$bssids   = @($samples | Where-Object { $_.Bssid } | ForEach-Object { $_.Bssid } | Select-Object -Unique)
$egresses = @($samples | Where-Object { $_.Egress } | ForEach-Object { $_.Egress } | Select-Object -Unique)
$colos    = @($samples | Where-Object { $_.Colo } | ForEach-Object { $_.Colo } | Select-Object -Unique)
$tunnelN  = @($samples | Where-Object { $_.VpnTunnel }).Count
$last1    = $samples[$samples.Count - 1]

# ─────────────────────────────────────────────────────────────────────────────
#  Таймлайн + графики
# ─────────────────────────────────────────────────────────────────────────────
$BucketCount = 240
$bSpanSec = [math]::Max(1, ($last - $first).TotalSeconds)
$buckets = @()
for ($i = 0; $i -lt $BucketCount; $i++) { $buckets += [pscustomobject]@{ Sev=-1; V=''; T=$first.AddSeconds($bSpanSec * $i / $BucketCount) } }
foreach ($s in $samples) {
    $idx = [int][math]::Floor((($s.Ts - $first).TotalSeconds / $bSpanSec) * ($BucketCount - 1))
    if ($idx -lt 0) { $idx = 0 }
    if ($idx -ge $BucketCount) { $idx = $BucketCount - 1 }
    if ($s.Sev -gt $buckets[$idx].Sev) { $buckets[$idx].Sev = $s.Sev; $buckets[$idx].V = $s.Verdict }
}
$SEVBG = @('#22c55e', '#eab308', '#f97316', '#dc2626')
$tlHtml = New-Object System.Text.StringBuilder
foreach ($b in $buckets) {
    if ($b.Sev -lt 0) { [void]$tlHtml.Append('<i class="b nd" title="нет данных"></i>'); continue }
    $ttl = "{0:HH:mm} — {1}" -f $b.T, $(if ($b.V) { $b.V } else { 'OK' })
    [void]$tlHtml.Append(('<i class="b" style="background:{0}" title="{1}"></i>' -f $SEVBG[$b.Sev], (Esc $ttl)))
}

function Squeeze { param($vals, [int]$target = 600)
    $a = @($vals)
    if ($a.Count -le $target) { return $a }
    $res = @(); $chunk = [double]$a.Count / $target
    for ($i = 0; $i -lt $target; $i++) {
        $s = [int][math]::Floor($i * $chunk); $e = [int][math]::Min($a.Count - 1, [math]::Floor(($i + 1) * $chunk) - 1)
        if ($e -lt $s) { $e = $s }
        $slice = @(); for ($j = $s; $j -le $e; $j++) { if ($null -ne $a[$j]) { $slice += $a[$j] } }
        if ($slice.Count -gt 0) { $res += ($slice | Measure-Object -Maximum).Maximum } else { $res += $null }
    }
    return $res
}
function Make-Svg {
    param($series, [int]$W = 1100, [int]$H = 150)
    $maxV = 1.0
    foreach ($s in $series) { foreach ($v in $s.Vals) { if ($null -ne $v -and $v -gt $maxV) { $maxV = $v } } }
    $maxV = [math]::Ceiling($maxV * 1.15)
    $n = 0; foreach ($s in $series) { if ($s.Vals.Count -gt $n) { $n = $s.Vals.Count } }
    if ($n -lt 2) { return '<div class="muted">мало данных для графика</div>' }
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append(('<svg viewBox="0 0 {0} {1}" preserveAspectRatio="none" class="chart">' -f $W, $H))
    for ($g = 0; $g -le 4; $g++) {
        $y = $H - ($H * $g / 4.0)
        [void]$sb.Append(('<line x1="0" y1="{0}" x2="{1}" y2="{0}" class="grid"/>' -f [math]::Round($y, 1), $W))
        [void]$sb.Append(('<text x="4" y="{0}" class="gt">{1}</text>' -f [math]::Max(10, [math]::Round($y - 3, 1)), [int]($maxV * $g / 4.0)))
    }
    foreach ($s in $series) {
        $pts = New-Object System.Text.StringBuilder
        for ($i = 0; $i -lt $s.Vals.Count; $i++) {
            $v = $s.Vals[$i]
            if ($null -eq $v) { continue }
            $x = [math]::Round($W * $i / [math]::Max(1, ($s.Vals.Count - 1)), 2)
            $y = [math]::Round($H - ($H * [math]::Min($v, $maxV) / $maxV), 2)
            [void]$pts.Append("$x,$y ")
        }
        [void]$sb.Append(('<polyline points="{0}" fill="none" stroke="{1}" stroke-width="1.6" vector-effect="non-scaling-stroke"/>' -f $pts.ToString().Trim(), $s.Color))
    }
    [void]$sb.Append('</svg>')
    return $sb.ToString()
}

$rttSeries = @(
    @{ Color='#22c55e'; Vals=(Squeeze ($samples | ForEach-Object { $_.TcpMs })) },
    @{ Color='#a855f7'; Vals=(Squeeze ($samples | ForEach-Object { $_.HttpMs })) }
)
$rttLegend = '<span><i style="background:#22c55e"></i>TCP-подключение к :443</span><span><i style="background:#a855f7"></i>полный HTTPS-запрос</span>'
if ($icmpTrusted) {
    $rttSeries += @{ Color='#0ea5e9'; Vals=(Squeeze ($samples | ForEach-Object { $_.GwRtt })) }
    $rttLegend += '<span><i style="background:#0ea5e9"></i>пинг до роутера</span>'
}
$svgRtt = Make-Svg -series $rttSeries

# недоступность целей в процентах — считается всегда, независимо от ICMP
$failPct = $samples | ForEach-Object {
    if ($null -eq $_.TcpOkN) { $null } else { [math]::Round(100.0 * (3 - $_.TcpOkN) / 3.0, 1) }
}
$lossSeries = @(@{ Color='#dc2626'; Vals=(Squeeze $failPct) })
$lossLegend = '<span><i style="background:#dc2626"></i>недоступных целей по TCP, %</span>'
if ($icmpTrusted) {
    $lossSeries += @{ Color='#f97316'; Vals=(Squeeze ($samples | ForEach-Object { $_.InetLoss })) }
    $lossLegend += '<span><i style="background:#f97316"></i>потери пакетов, %</span>'
}
$svgLoss = Make-Svg -series $lossSeries -H 110

$svgWifi = ''
if ($samples | Where-Object { $null -ne $_.WifiSignal }) {
    $svgWifi = Make-Svg -series @(@{ Color='#eab308'; Vals=(Squeeze ($samples | ForEach-Object { $_.WifiSignal })) }) -H 110
}

# ─────────────────────────────────────────────────────────────────────────────
#  Вывод
# ─────────────────────────────────────────────────────────────────────────────
$topCulprit = $null
if ($byCulprit.Count -gt 0) { $topCulprit = ($byCulprit.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 1) }

if (-not $topCulprit -or $badTotal -le 0) {
    $conclusion = 'За период наблюдения сеть вела себя ровно — ни одного отклонения. Если обрывы всё-таки случаются, погоняй сборщик дольше и обязательно захвати момент, когда «инет лёг»: именно в этот момент скрипт снимет трассировки и разложит вину по полочкам.'
} else {
    $share = [math]::Round(100.0 * $topCulprit.Value / $badTotal, 0)
    $conclusion = "Из {0} суммарного времени проблем {1}% приходится на «{2}». Это и есть основной подозреваемый." -f (Fmt-Dur $badTotal), $share, $topCulprit.Key
    if ($byCulprit.Count -gt 1) {
        $rest = ($byCulprit.GetEnumerator() | Sort-Object Value -Descending | Select-Object -Skip 1 | ForEach-Object { "{0} — {1}" -f $_.Key, (Fmt-Dur $_.Value) }) -join '; '
        $conclusion += " Остальное: $rest."
    }
}

$css = @'
*{box-sizing:border-box}
body{margin:0;background:#0d1117;color:#c9d1d9;font:14px/1.55 "Segoe UI",system-ui,sans-serif}
.wrap{max-width:1180px;margin:0 auto;padding:28px 20px 60px}
h1{font-size:24px;margin:0 0 4px;color:#f0f6fc;letter-spacing:-.3px}
h2{font-size:15px;margin:34px 0 12px;color:#f0f6fc;text-transform:uppercase;letter-spacing:.07em;font-weight:600}
.sub{color:#8b949e;font-size:13px;margin-bottom:22px}
.cards{display:grid;grid-template-columns:repeat(auto-fit,minmax(165px,1fr));gap:12px}
.card{background:#161b22;border:1px solid #21262d;border-radius:10px;padding:14px 16px}
.card .k{color:#8b949e;font-size:11px;text-transform:uppercase;letter-spacing:.07em}
.card .v{font-size:24px;font-weight:600;color:#f0f6fc;margin-top:4px;line-height:1.2}
.card .v small{font-size:13px;color:#8b949e;font-weight:400}
.verdict{background:linear-gradient(135deg,#1f2937,#161b22);border:1px solid #30363d;border-left:4px solid #d8434f;border-radius:10px;padding:18px 20px;margin:20px 0 6px}
.verdict .t{font-size:11px;letter-spacing:.12em;text-transform:uppercase;color:#8b949e}
.verdict .m{font-size:19px;color:#f0f6fc;margin-top:6px;font-weight:600}
.verdict .d{color:#a9b3bd;margin-top:8px;font-size:13.5px}
.note{background:#1c1a10;border:1px solid #3d3418;border-left:3px solid #eab308;border-radius:8px;padding:12px 15px;margin:16px 0;color:#cbbf95;font-size:13px}
.tl{display:flex;gap:1px;height:34px;border-radius:6px;overflow:hidden;background:#161b22;border:1px solid #21262d;padding:2px}
.tl .b{flex:1 1 0;min-width:0;border-radius:1px}
.tl .b.nd{background:#21262d}
.axis{display:flex;justify-content:space-between;color:#6e7681;font-size:11px;margin-top:5px}
.scroll{overflow-x:auto}
table{width:100%;border-collapse:collapse;font-size:13px}
th{text-align:left;color:#8b949e;font-weight:600;font-size:11px;text-transform:uppercase;letter-spacing:.06em;padding:8px 10px;border-bottom:1px solid #21262d}
td{padding:9px 10px;border-bottom:1px solid #1b2027;vertical-align:top}
tr:hover td{background:#12171e}
.pill{display:inline-block;padding:2px 9px;border-radius:20px;font-size:11.5px;font-weight:600;color:#0d1117;white-space:nowrap}
.bar{height:9px;border-radius:5px;background:#21262d;overflow:hidden;min-width:90px}
.bar i{display:block;height:100%}
.chart{width:100%;height:auto;background:#161b22;border:1px solid #21262d;border-radius:10px;display:block}
.grid{stroke:#21262d;stroke-width:1;vector-effect:non-scaling-stroke}
.gt{fill:#4d5661;font-size:9px}
.leg{display:flex;gap:16px;flex-wrap:wrap;color:#8b949e;font-size:12px;margin-top:8px}
.leg i{display:inline-block;width:11px;height:11px;border-radius:3px;margin-right:5px;vertical-align:-1px}
.muted{color:#6e7681;font-size:12.5px}
.nw{white-space:nowrap}
.fix{color:#8b949e;font-size:12.5px;margin-top:3px}
code{background:#1c2129;padding:1px 6px;border-radius:4px;font-size:12px;color:#d2a8ff}
.footer{margin-top:40px;color:#4d5661;font-size:11.5px;border-top:1px solid #21262d;padding-top:14px}
'@

$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine('<!doctype html><html lang="ru"><head><meta charset="utf-8">')
[void]$sb.AppendLine('<meta name="viewport" content="width=device-width,initial-scale=1">')
[void]$sb.AppendLine("<title>WTF NetWatch — отчёт $($first.ToString('yyyy-MM-dd'))</title>")
[void]$sb.AppendLine("<style>$css</style></head><body><div class=""wrap"">")

[void]$sb.AppendLine('<h1>Какого хуя ложится интернет — отчёт</h1>')
[void]$sb.AppendLine(("<div class=""sub"">Наблюдение: <b>{0:dd.MM.yyyy HH:mm:ss}</b> — <b>{1:dd.MM.yyyy HH:mm:ss}</b> &nbsp;·&nbsp; {2} замеров каждые {3} c &nbsp;·&nbsp; <code>{4}</code> ({5}), роутер <code>{6}</code></div>" -f `
    $first, $last, $total, $stepSec, (Esc $last1.Iface), (Esc $last1.IfaceType), (Esc $last1.GwIp)))

[void]$sb.AppendLine('<div class="cards">')
[void]$sb.AppendLine("<div class=""card""><div class=""k"">Время в норме</div><div class=""v"">$okPct<small> %</small></div></div>")
[void]$sb.AppendLine("<div class=""card""><div class=""k"">Инцидентов</div><div class=""v"">$($incidents.Count)</div></div>")
[void]$sb.AppendLine(("<div class=""card""><div class=""k"">Суммарно проблем</div><div class=""v"" style=""font-size:19px"">{0}</div></div>" -f (Fmt-Dur $badTotal)))
$longest = if ($incidents.Count -gt 0) { ($incidents | Sort-Object Seconds -Descending | Select-Object -First 1) } else { $null }
[void]$sb.AppendLine(("<div class=""card""><div class=""k"">Самый долгий обрыв</div><div class=""v"" style=""font-size:19px"">{0}</div></div>" -f $(if ($longest) { Fmt-Dur $longest.Seconds } else { '—' })))
[void]$sb.AppendLine(("<div class=""card""><div class=""k"">TCP-отклик (медиана)</div><div class=""v"" style=""font-size:19px"">{0}<small> мс</small></div></div>" -f $(if ($null -ne $tcpMed) { [int]$tcpMed } else { '—' })))
[void]$sb.AppendLine(("<div class=""card""><div class=""k"">HTTPS: медиана / 95%</div><div class=""v"" style=""font-size:19px"">{0}<small> / </small>{1}<small> мс</small></div></div>" -f `
    $(if ($null -ne $htMed) { [int]$htMed } else { '—' }), $(if ($null -ne $ht95) { [int]$ht95 } else { '—' })))
[void]$sb.AppendLine('</div>')

$vcol = if ($topCulprit) { $CULCOL[$topCulprit.Key] } else { '#22c55e' }
[void]$sb.AppendLine(("<div class=""verdict"" style=""border-left-color:{0}"">" -f $vcol))
[void]$sb.AppendLine('<div class="t">Главный подозреваемый</div>')
[void]$sb.AppendLine(("<div class=""m"">{0}</div>" -f $(if ($topCulprit) { Esc $topCulprit.Key } else { 'Проблем не зафиксировано' })))
[void]$sb.AppendLine(("<div class=""d"">{0}</div>" -f (Esc $conclusion)))
[void]$sb.AppendLine('</div>')

if (-not $icmpTrusted -and $tunnelN -gt 0) {
    [void]$sb.AppendLine('<div class="note"><b>Почему здесь нет привычного «пинга».</b> Твой трафик идёт через туннель (' +
        (Esc $last1.ExitIf) + '), а такие клиенты отвечают на ping сами, не выпуская пакет наружу — отсюда «0 мс» и бодрый вид даже при мёртвом интернете. ' +
        'Поэтому доступность здесь измерена настоящим HTTPS-запросом и TCP-подключением к :443: их туннель подделать не может.</div>')
}

[void]$sb.AppendLine('<h2>Лента дня</h2>')
[void]$sb.AppendLine('<div class="tl">' + $tlHtml.ToString() + '</div>')
[void]$sb.AppendLine(("<div class=""axis""><span>{0:HH:mm}</span><span>{1:HH:mm}</span><span>{2:HH:mm}</span></div>" -f $first, $first.AddSeconds($bSpanSec / 2), $last))
[void]$sb.AppendLine('<div class="leg"><span><i style="background:#22c55e"></i>норма</span><span><i style="background:#eab308"></i>деградация</span><span><i style="background:#f97316"></i>частичный отказ</span><span><i style="background:#dc2626"></i>полный обрыв</span><span><i style="background:#21262d"></i>нет данных</span></div>')

if ($byCulprit.Count -gt 0) {
    [void]$sb.AppendLine('<h2>Кто виноват и сколько времени</h2><div class="scroll"><table><tr><th style="width:28%">Виновник</th><th style="width:15%">Время</th><th style="width:10%">Доля</th><th>&nbsp;</th></tr>')
    foreach ($e in ($byCulprit.GetEnumerator() | Sort-Object Value -Descending)) {
        $pc = [math]::Round(100.0 * $e.Value / $badTotal, 1)
        $c = $CULCOL[$e.Key]
        [void]$sb.AppendLine(("<tr><td><span class=""pill"" style=""background:{0}"">{1}</span></td><td class=""nw"">{2}</td><td class=""nw"">{3}%</td><td><div class=""bar""><i style=""width:{3}%;background:{0}""></i></div></td></tr>" -f $c, (Esc $e.Key), (Fmt-Dur $e.Value), $pc))
    }
    [void]$sb.AppendLine('</table></div>')

    [void]$sb.AppendLine('<h2>Диагнозы подробно</h2><div class="scroll"><table><tr><th style="width:20%">Код</th><th style="width:13%">Время</th><th>Что это и что делать</th></tr>')
    foreach ($e in ($byVerdict.GetEnumerator() | Sort-Object Value -Descending)) {
        $c = $CULCOL[(Culprit $e.Key)]
        $txt = if ($VT.ContainsKey($e.Key)) { $VT[$e.Key] } else { $e.Key }
        $fx  = if ($FIX.ContainsKey($e.Key)) { $FIX[$e.Key] } else { '' }
        [void]$sb.AppendLine(("<tr><td><span class=""pill"" style=""background:{0}"">{1}</span></td><td>{2}</td><td>{3}<div class=""fix"">{4}</div></td></tr>" -f $c, (Esc $e.Key), (Fmt-Dur $e.Value), (Esc $txt), (Esc $fx)))
    }
    [void]$sb.AppendLine('</table></div>')
}

if ($incidents.Count -gt 0) {
    [void]$sb.AppendLine('<h2>Все инциденты (' + $incidents.Count + ')</h2><div class="scroll"><table><tr><th style="width:15%">Начало</th><th style="width:12%">Длилось</th><th style="width:18%">Диагноз</th><th>Подробности</th></tr>')
    foreach ($i in ($incidents | Sort-Object Start -Descending)) {
        $c = $CULCOL[(Culprit $i.Verdict)]
        $txt = if ($VT.ContainsKey($i.Verdict)) { $VT[$i.Verdict] } else { $i.Verdict }
        $mix = ''
        if ($i.Mix.Count -gt 1) { $mix = ' <span class="muted">(' + (($i.Mix.GetEnumerator() | Sort-Object Value -Descending | ForEach-Object { "$($_.Key)x$($_.Value)" }) -join ', ') + ')</span>' }
        [void]$sb.AppendLine(("<tr><td class=""nw"">{0:dd.MM HH:mm:ss}</td><td class=""nw"">{1}</td><td><span class=""pill"" style=""background:{2}"">{3}</span></td><td>{4}<div class=""fix"">{5}</div>{6}</td></tr>" -f `
            $i.Start, (Fmt-Dur $i.Seconds), $c, (Esc $i.Verdict), (Esc $txt), (Esc $i.Detail), $mix))
    }
    [void]$sb.AppendLine('</table></div>')
}

[void]$sb.AppendLine('<h2>Отклик, мс</h2>' + $svgRtt)
[void]$sb.AppendLine('<div class="leg">' + $rttLegend + '</div>')
[void]$sb.AppendLine('<h2>Недоступность, %</h2>' + $svgLoss)
[void]$sb.AppendLine('<div class="leg">' + $lossLegend + '</div>')
if ($svgWifi) {
    [void]$sb.AppendLine('<h2>Уровень сигнала Wi-Fi, %</h2>' + $svgWifi)
    [void]$sb.AppendLine('<div class="leg"><span><i style="background:#eab308"></i>сигнал</span></div>')
}

[void]$sb.AppendLine('<h2>Факты о подключении</h2><div class="scroll"><table>')
[void]$sb.AppendLine(("<tr><td style=""width:32%"">Интерфейс</td><td><code>{0}</code> ({1}), IP <code>{2}</code></td></tr>" -f (Esc $last1.Iface), (Esc $last1.IfaceType), (Esc $last1.DnsSysIp)))
[void]$sb.AppendLine(("<tr><td>Роутер</td><td><code>{0}</code> — проверялся через {1}</td></tr>" -f (Esc $last1.GwIp), (Esc $last1.GwSrc)))
[void]$sb.AppendLine(("<tr><td>Первый узел провайдера</td><td>{0}</td></tr>" -f $(if ($last1.Hop2) { "<code>$(Esc $last1.Hop2)</code>" } else { '<span class="muted">не виден (трафик уходит в туннель)</span>' })))
if ($last1.Ssid) { [void]$sb.AppendLine(("<tr><td>Wi-Fi сеть</td><td><code>{0}</code></td></tr>" -f (Esc $last1.Ssid))) }
if ($bssids.Count -gt 0) {
    $warn = if ($bssids.Count -gt 1) { ' <span class="muted">— точка доступа менялась, возможны обрывы из-за роуминга</span>' } else { '' }
    [void]$sb.AppendLine(("<tr><td>Точек доступа (BSSID)</td><td>{0}{1}<div class=""fix"">{2}</div></td></tr>" -f $bssids.Count, $warn, (Esc ($bssids -join ', '))))
}
[void]$sb.AppendLine(("<tr><td>Туннель / VPN</td><td>{0}</td></tr>" -f $(
    if ($tunnelN -gt 0) { "трафик шёл через <code>$(Esc $last1.ExitIf)</code> в {0} из {1} замеров ({2}%). Туннельные адаптеры: <code>{3}</code>" -f $tunnelN, $total, [math]::Round(100.0 * $tunnelN / $total, 0), (Esc $last1.VpnName) }
    elseif ($last1.VpnActive) { "адаптеры есть (<code>$(Esc $last1.VpnName)</code>), но трафик шёл напрямую через <code>$(Esc $last1.ExitIf)</code>" }
    else { '<span class="muted">не обнаружен</span>' })))
if ($last1.TunGw) { [void]$sb.AppendLine(("<tr><td>Шлюз туннеля</td><td><code>{0}</code></td></tr>" -f (Esc $last1.TunGw))) }
if ($last1.EpIp)  { [void]$sb.AppendLine(("<tr><td>Сервер VPN</td><td><code>{0}</code> <span class=""muted"">— доступен мимо туннеля, по нему и отличаем «упал провайдер» от «упал VPN»</span></td></tr>" -f (Esc $last1.EpIp))) }
if ($egresses.Count -gt 0) {
    $warn = if ($egresses.Count -gt 1) { ' <span class="muted">— внешний IP менялся, значит соединение переустанавливалось</span>' } else { '' }
    [void]$sb.AppendLine(("<tr><td>Внешних IP за период</td><td>{0}{1}<div class=""fix"">{2}</div></td></tr>" -f $egresses.Count, $warn, (Esc ($egresses -join ', '))))
}
if ($colos.Count -gt 0) { [void]$sb.AppendLine(("<tr><td>Точка входа в Cloudflare</td><td><code>{0}</code></td></tr>" -f (Esc ($colos -join ', ')))) }
[void]$sb.AppendLine(("<tr><td>Пинг (ICMP)</td><td>{0}</td></tr>" -f $(
    if ($icmpTrusted) { 'правдоподобен, использовался как метрика качества' }
    else { '<span class="muted">не использовался: на ICMP отвечал туннель, а не интернет</span>' })))
$conns = @($samples | Where-Object { $null -ne $_.PhysConns } | ForEach-Object { $_.PhysConns })
if ($conns.Count -gt 0) {
    [void]$sb.AppendLine(("<tr><td>Соединений с физического IP</td><td>мин {0} / медиана {1} / макс {2} <span class=""muted"">— это трафик самого VPN-клиента: пока он есть, канал провайдера жив</span></td></tr>" -f `
        [int](($conns | Measure-Object -Minimum).Minimum), [int](Median $conns), [int](($conns | Measure-Object -Maximum).Maximum)))
}
if ($last1.Mtu -gt 0) {
    $mw = if ($last1.Mtu -lt 1400) { ' <span class="muted">— маловат, вероятны залипания HTTPS</span>' } else { '' }
    [void]$sb.AppendLine(("<tr><td>MTU пути</td><td>{0}{1}</td></tr>" -f [int]$last1.Mtu, $mw))
}
$speeds = @($samples | Where-Object { $null -ne $_.Speed -and $_.Speed -gt 0 } | ForEach-Object { $_.Speed })
if ($speeds.Count -gt 0) {
    [void]$sb.AppendLine(("<tr><td>Скорость (замеров {0})</td><td>мин {1} / медиана {2} / макс {3} Мбит/с</td></tr>" -f `
        $speeds.Count, ($speeds | Measure-Object -Minimum).Minimum, (Median $speeds), ($speeds | Measure-Object -Maximum).Maximum))
}
[void]$sb.AppendLine('</table></div>')

[void]$sb.AppendLine(("<div class=""footer"">Сформировано {0:dd.MM.yyyy HH:mm:ss} из {1}<br>Снимки состояния в момент аварий лежат в папке <code>logs\diag</code> — именно их показывай техподдержке.</div>" -f (Get-Date), (Esc $Csv)))
[void]$sb.AppendLine('</div></body></html>')

[System.IO.File]::WriteAllText($Out, $sb.ToString(), $Utf8Bom)
if (-not $Quiet) {
    Write-Host ''
    Write-Host ("Отчёт готов: {0}" -f $Out) -ForegroundColor Green
    Write-Host ("  замеров {0}, норма {1}%, инцидентов {2}" -f $total, $okPct, $incidents.Count) -ForegroundColor Gray
    if ($topCulprit) { Write-Host ("  главный подозреваемый: {0}" -f $topCulprit.Key) -ForegroundColor Yellow }
    try { Start-Process $Out } catch { }
}
