#Requires -Version 5.1
<#
    WTF NetWatch — диагностика "какого хуя у меня инет ложится"
    Висит весь день, каждые N секунд простукивает сеть по слоям и пишет лог.
    В конце (или через WTF-Report.ps1) выдаёт вердикт: роутер / провайдер / VPN / DNS.

    Запуск:  Start-WTF.bat      (или)
             powershell -NoProfile -ExecutionPolicy Bypass -File .\WTF-NetWatch.ps1

    Остановка: Ctrl+C  (отчёт всё равно соберётся)  или создать файл logs\stop.flag

    ВАЖНО про пинг: TUN-клиенты (sing-box, xray, clash, warp...) отвечают на ICMP
    сами, не выпуская его наружу — ping показывает 0 мс "успех" даже когда инета нет.
    Поэтому основной признак "интернет жив" здесь — TCP-подключение к :443,
    а пинг используется только как метрика качества и только если он правдоподобен.
#>
[CmdletBinding()]
param(
    [int]    $IntervalSeconds   = 1,      # ПУЛЬС: как часто проверять «жив ли интернет»
    [int]    $FullEverySeconds  = 15,     # полный набор проб (он и выдаёт вердикт)
    [int]    $HeavyEveryMinutes = 5,      # период тяжёлых проверок (маршруты, трассировка)
    [int]    $MtuEveryMinutes   = 20,     # период замера MTU
    [int]    $DiagMinMinutes    = 3,      # не чаще одного глубокого снимка раз в N минут
    [string] $OutDir            = '',     # куда писать логи (по умолчанию .\logs)
    [double] $Hours             = 0,      # 0 = пока не остановят
    [int]    $MaxCycles         = 0,      # 0 = без ограничения (для тестов)
    [switch] $SpeedTest,                  # включить замер скорости (жрёт трафик)
    [int]    $SpeedEveryMinutes = 60,
    [switch] $NoUI,                       # без живой панели, просто строки
    [switch] $AsciiUI,                    # только ASCII (если консоль корёжит юникод)
    [switch] $NoReport                    # не собирать HTML-отчёт при выходе
)

$ErrorActionPreference = 'Stop'
$ProgressPreference    = 'SilentlyContinue'

# ─────────────────────────────────────────────────────────────────────────────
#  Инициализация
# ─────────────────────────────────────────────────────────────────────────────
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    try { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 12288 } catch { }
    [Net.ServicePointManager]::Expect100Continue = $false
    [Net.ServicePointManager]::DefaultConnectionLimit = 16
} catch { }
$SysProxy = $null
try { $SysProxy = [System.Net.WebRequest]::GetSystemWebProxy() } catch { }
$OemEnc = [System.Text.Encoding]::Default
try { $OemEnc = [System.Text.Encoding]::GetEncoding([System.Globalization.CultureInfo]::CurrentCulture.TextInfo.OEMCodePage) } catch { }

$INV = [System.Globalization.CultureInfo]::InvariantCulture

if ([string]::IsNullOrWhiteSpace($OutDir)) { $OutDir = Join-Path $PSScriptRoot 'logs' }
if (-not (Test-Path -LiteralPath $OutDir)) { New-Item -ItemType Directory -Path $OutDir -Force | Out-Null }
$DiagDir = Join-Path $OutDir 'diag'
if (-not (Test-Path -LiteralPath $DiagDir)) { New-Item -ItemType Directory -Path $DiagDir -Force | Out-Null }

$RunStart  = Get-Date
$DayTag    = $RunStart.ToString('yyyy-MM-dd')
$CsvPath   = Join-Path $OutDir ("netwatch_$DayTag.csv")
$IncPath   = Join-Path $OutDir ("incidents_$DayTag.log")
$IncJson   = Join-Path $OutDir ("incidents_$DayTag.jsonl")
$StopFlag  = Join-Path $OutDir 'stop.flag'
$Utf8Bom   = New-Object System.Text.UTF8Encoding($true)

# Цели: Cloudflare / Google / Яндекс. Все три держат и ICMP, и TCP:443.
$TARGETS = @(
    [pscustomobject]@{ Key='p1'; Tk='t1'; Ip='1.1.1.1';   Label='CF' },
    [pscustomobject]@{ Key='p2'; Tk='t2'; Ip='8.8.8.8';   Label='GOOG' },
    [pscustomobject]@{ Key='p3'; Tk='t3'; Ip='77.88.8.8'; Label='YA' }
)
$DNS_NAMES  = @('www.google.com','ya.ru','cloudflare.com','www.microsoft.com','github.com')
# Две независимые HTTPS-пробы по голому IP (без участия DNS).
# Именно они — главный признак живого интернета: TUN-прокси принимает TCP локально
# и сам отвечает на ICMP, а вот содержимое HTTPS-ответа подделать не может.
$HTTP_PROBE  = 'https://1.1.1.1/cdn-cgi/trace'                      # заодно отдаёт наш внешний IP
$HTTP_PROBE2 = 'https://8.8.8.8/resolve?name=example.com&type=A'    # второй провайдер, для перекрёстной проверки
$PRIVATE_RX = '^(10\.|172\.(1[6-9]|2[0-9]|3[01])\.|192\.168\.|127\.|169\.254\.|0\.|::)'

# всё, что похоже на туннель/VPN (запасной детектор — основной работает по списку железа)
$VPN_RX  = 'wireguard|wintun|tap-windows|tap-nord|nordlynx|openvpn|proton|mullvad|amnezia|warp|cloudflare|tailscale|zerotier|hamachi|softether|expressvpn|surfshark|windscribe|psiphon|outline|hiddify|xray|v2ray|sing-?box|sing-?tun|nekoray|nekobox|clash|hysteria|shadowsocks|tun2socks|anyconnect|forticlient|globalprotect|pangp|checkpoint|pulse|sonicwall|zscaler|radmin|vpn|tunnel|wan miniport \((ikev2|l2tp|pptp|sstp)'
# гипервизоры и прочая локальная виртуалка — не сеть и не VPN, игнорируем совсем
$VIRT_RX = 'vmware|virtualbox|hyper-v|vethernet|loopback|bluetooth|teredo|isatap|npcap|docker|wsl|kernel debug|vbox'

# ─────────────────────────────────────────────────────────────────────────────
#  Утилиты
# ─────────────────────────────────────────────────────────────────────────────
# Осторожно: в PowerShell "0 -eq ''" даёт True, поэтому проверять пустоту
# через -eq '' нельзя — иначе все нулевые значения (RTT 0 мс, потери 0%) пропадут.
function N { param($v, [int]$d = 1)
    if ($null -eq $v) { return '' }
    if ($v -is [string] -and $v.Length -eq 0) { return '' }
    return ([double]$v).ToString("F$d", $INV)
}
function B { param($v) if ($null -eq $v) { return '' } if ($v) { return '1' } else { return '0' } }
function CsvEsc { param($v)
    if ($null -eq $v) { return '' }
    $s = [string]$v
    if ($s -match '[",\r\n]') { return '"' + ($s -replace '"', '""') + '"' }
    return $s
}
function Append-Text { param([string]$Path, [string]$Text)
    try { [System.IO.File]::AppendAllText($Path, $Text, $Utf8Bom) } catch { }
}
function Median { param($a)
    $x = @($a | Where-Object { $null -ne $_ } | Sort-Object)
    if ($x.Count -eq 0) { return $null }
    return $x[[int]($x.Count / 2)]
}

# Запуск внешней утилиты С ЖЁСТКИМ ТАЙМАУТОМ.
# Без этого один зависший netsh/netstat вешает весь сторож — проверено на практике.
function Invoke-Tool {
    param([string]$File, [string]$Arguments = '', [int]$TimeoutMs = 6000)
    $p = $null
    try {
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName               = $File
        $psi.Arguments              = $Arguments
        $psi.UseShellExecute        = $false
        $psi.CreateNoWindow         = $true
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError  = $true
        try { $psi.StandardOutputEncoding = $OemEnc; $psi.StandardErrorEncoding = $OemEnc } catch { }
        $p = [System.Diagnostics.Process]::Start($psi)
        $task = $p.StandardOutput.ReadToEndAsync()
        if (-not $p.WaitForExit($TimeoutMs)) {
            try { $p.Kill() } catch { }
            return "(таймаут $TimeoutMs мс: $File $Arguments)"
        }
        try { return $task.Result } catch { return '' }
    } catch {
        return "(не удалось запустить $File : $($_.Exception.Message))"
    } finally { if ($p) { try { $p.Dispose() } catch { } } }
}

# ─────────────────────────────────────────────────────────────────────────────
#  ICMP
# ─────────────────────────────────────────────────────────────────────────────
function Test-Icmp {
    param([string]$Target, [int]$Count = 2, [int]$TimeoutMs = 800, [int]$Size = 32)
    $r = [pscustomobject]@{ Ok=$false; Sent=$Count; Recv=0; LossPct=100.0; Rtt=$null; Status='' }
    if ([string]::IsNullOrWhiteSpace($Target)) { return $r }
    $buf = New-Object byte[] $Size
    $p   = New-Object System.Net.NetworkInformation.Ping
    $rtts = @()
    try {
        for ($i = 0; $i -lt $Count; $i++) {
            try {
                $res = $p.Send($Target, $TimeoutMs, $buf)
                if ($res.Status -eq 'Success') { $r.Recv++; $rtts += [double]$res.RoundtripTime }
                else { $r.Status = $res.Status.ToString() }
            } catch { $r.Status = 'Error' }
        }
    } finally { $p.Dispose() }
    if ($r.Recv -gt 0) { $r.Ok = $true; $r.Rtt = ($rtts | Measure-Object -Minimum).Minimum; $r.Status = 'Success' }
    $r.LossPct = [math]::Round(100.0 * ($Count - $r.Recv) / $Count, 1)
    return $r
}

function Get-TraceHops {
    param([string]$Target, [int]$MaxHops = 8, [int]$TimeoutMs = 700)
    $hops = @()
    if ([string]::IsNullOrWhiteSpace($Target)) { return $hops }
    $buf = New-Object byte[] 32
    $p   = New-Object System.Net.NetworkInformation.Ping
    try {
        for ($ttl = 1; $ttl -le $MaxHops; $ttl++) {
            $opt = New-Object System.Net.NetworkInformation.PingOptions($ttl, $false)
            $ip = $null; $rtt = $null; $st = 'Timeout'
            try {
                $res = $p.Send($Target, $TimeoutMs, $buf, $opt)
                $st  = $res.Status.ToString()
                $rtt = $res.RoundtripTime
                if ($res.Address) {
                    $a = $res.Address.ToString()
                    if ($a -ne '0.0.0.0' -and $a -ne '::') { $ip = $a }
                }
            } catch { $st = 'Error' }
            $hops += [pscustomobject]@{ Ttl=$ttl; Ip=$ip; Rtt=$rtt; Status=$st }
            if ($st -eq 'Success') { break }
        }
    } finally { $p.Dispose() }
    return $hops
}

function Get-PathMtu {
    param([string]$Target = '1.1.1.1', [int]$TimeoutMs = 900)
    $p   = New-Object System.Net.NetworkInformation.Ping
    $opt = New-Object System.Net.NetworkInformation.PingOptions(64, $true)
    $best = 0
    try {
        $probe = { param($sz)
            $b = New-Object byte[] $sz
            try { return ($p.Send($Target, $TimeoutMs, $b, $opt).Status -eq 'Success') } catch { return $false }
        }
        if (-not (& $probe 1200)) { return 0 }   # цель режет крупные ICMP — замер недостоверен
        $best = 1200; $lo = 1200; $hi = 1472
        while ($lo -le $hi) {
            $mid = [int](($lo + $hi) / 2)
            if (& $probe $mid) { $best = $mid; $lo = $mid + 1 } else { $hi = $mid - 1 }
        }
    } catch { } finally { $p.Dispose() }
    if ($best -le 0) { return 0 }
    return ($best + 28)
}

# ─────────────────────────────────────────────────────────────────────────────
#  TCP — главный признак "интернет действительно жив".
#  В отличие от ICMP, TCP-хендшейк туннель подделать не может: либо трафик
#  реально дошёл до 1.1.1.1:443 и вернулся, либо нет.
# ─────────────────────────────────────────────────────────────────────────────
function Test-TcpConnect {
    param([string]$Ip, [int]$Port = 443, [int]$TimeoutMs = 1500)
    $o = [pscustomobject]@{ Ok=$false; Reachable=$false; Ms=$null; Err='' }
    if ([string]::IsNullOrWhiteSpace($Ip)) { $o.Err = 'no-ip'; return $o }
    $c = New-Object System.Net.Sockets.TcpClient
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        $ar = $c.BeginConnect($Ip, $Port, $null, $null)
        if (-not $ar.AsyncWaitHandle.WaitOne($TimeoutMs)) { $sw.Stop(); $o.Err = 'timeout'; return $o }
        $c.EndConnect($ar)
        $sw.Stop()
        $o.Ok = $true; $o.Reachable = $true
        $o.Ms = [math]::Round($sw.Elapsed.TotalMilliseconds, 1)
    } catch {
        $sw.Stop()
        $o.Ms = [math]::Round($sw.Elapsed.TotalMilliseconds, 1)
        $se = ''
        try { if ($_.Exception.InnerException) { $se = [string]$_.Exception.InnerException.SocketErrorCode } } catch { }
        if (-not $se) { $se = 'err' }
        $o.Err = $se
        # RST в ответ означает, что хост жив, просто порт закрыт — для роутера это "жив"
        if ($se -eq 'ConnectionRefused') { $o.Reachable = $true }
    } finally { try { $c.Close() } catch { } }
    return $o
}

# ─────────────────────────────────────────────────────────────────────────────
#  ПУЛЬС — быстрая честная проба «интернет жив», раз в секунду.
#
#  Голого TCP-connect тут недостаточно: TUN-прокси принимает соединение локально
#  за 1 мс, ещё не зная, дойдёт ли оно наружу. Поэтому доводим до TLS-рукопожатия —
#  корректный ServerHello приходит только с настоящего сервера, подделать его
#  прокси не может. Замерено: ~290 мс против 1 мс у пустого connect.
#  Сертификат намеренно не проверяем: тут вопрос достижимости, а не доверия
#  (подмену сертификата ловит полный цикл отдельной пробой).
# ─────────────────────────────────────────────────────────────────────────────
function Test-TlsReach {
    param([string]$Ip, [int]$TimeoutMs = 1500)
    $o = [pscustomobject]@{ Ok=$false; Ms=$null; Err='' }
    $c = New-Object System.Net.Sockets.TcpClient
    $ssl = $null
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        $ar = $c.BeginConnect($Ip, 443, $null, $null)
        if (-not $ar.AsyncWaitHandle.WaitOne($TimeoutMs)) { $o.Err = 'connect-timeout'; return $o }
        $c.EndConnect($ar)
        $c.ReceiveTimeout = $TimeoutMs; $c.SendTimeout = $TimeoutMs
        $ns = $c.GetStream(); $ns.ReadTimeout = $TimeoutMs; $ns.WriteTimeout = $TimeoutMs
        $cb = [System.Net.Security.RemoteCertificateValidationCallback]{ param($a, $b, $d, $e) $true }
        $ssl = New-Object System.Net.Security.SslStream($ns, $false, $cb)
        $ssl.AuthenticateAsClient($Ip)
        if ($ssl.IsAuthenticated) { $o.Ok = $true } else { $o.Err = 'no-handshake' }
    } catch {
        $o.Err = 'tls-fail'
        try { if ($_.Exception.InnerException) { $o.Err = $_.Exception.InnerException.GetType().Name } } catch { }
    } finally {
        $sw.Stop()
        if ($ssl) { try { $ssl.Dispose() } catch { } }
        try { $c.Close() } catch { }
    }
    $o.Ms = [math]::Round($sw.Elapsed.TotalMilliseconds, 1)
    return $o
}

# Второй адрес трогаем только если первый молчит — чтобы не считать обрывом
# проблему одного-единственного сервиса.
function Test-Pulse {
    param([int]$TimeoutMs = 1500)
    $r = Test-TlsReach -Ip '1.1.1.1' -TimeoutMs $TimeoutMs
    if ($r.Ok) { return [pscustomobject]@{ Up=$true; Ms=$r.Ms; Src='1.1.1.1'; Err='' } }
    $r2 = Test-TlsReach -Ip '8.8.8.8' -TimeoutMs $TimeoutMs
    if ($r2.Ok) { return [pscustomobject]@{ Up=$true; Ms=$r2.Ms; Src='8.8.8.8'; Err='' } }
    return [pscustomobject]@{ Up=$false; Ms=$null; Src=''; Err=$r.Err }
}

# ─────────────────────────────────────────────────────────────────────────────
#  DNS — сырой UDP-запрос (мимо кэша Windows, с точным таймаутом)
# ─────────────────────────────────────────────────────────────────────────────
function Invoke-DnsQuery {
    param([string]$Server, [string]$Name, [int]$TimeoutMs = 1200)
    $out = [pscustomobject]@{ Ok=$false; Ms=$null; Rcode=$null; Answers=0; Err='' }
    if ([string]::IsNullOrWhiteSpace($Server)) { $out.Err = 'no-server'; return $out }
    $udp = $null
    try {
        $id = Get-Random -Minimum 1 -Maximum 65500
        $pkt = New-Object System.Collections.Generic.List[byte]
        $pkt.Add([byte](($id -shr 8) -band 0xFF)); $pkt.Add([byte]($id -band 0xFF))
        $pkt.Add(1); $pkt.Add(0)          # flags: RD
        $pkt.Add(0); $pkt.Add(1)          # QDCOUNT=1
        $pkt.Add(0); $pkt.Add(0)
        $pkt.Add(0); $pkt.Add(0)
        $pkt.Add(0); $pkt.Add(0)
        foreach ($lbl in $Name.Split('.')) {
            $bytes = [System.Text.Encoding]::ASCII.GetBytes($lbl)
            $pkt.Add([byte]$bytes.Length)
            foreach ($b in $bytes) { $pkt.Add($b) }
        }
        $pkt.Add(0)
        $pkt.Add(0); $pkt.Add(1)          # QTYPE = A
        $pkt.Add(0); $pkt.Add(1)          # QCLASS = IN
        $data = $pkt.ToArray()

        $udp = New-Object System.Net.Sockets.UdpClient
        $udp.Client.ReceiveTimeout = $TimeoutMs
        $udp.Client.SendTimeout    = $TimeoutMs
        $udp.Connect($Server, 53)
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        [void]$udp.Send($data, $data.Length)
        $ep   = New-Object System.Net.IPEndPoint([System.Net.IPAddress]::Any, 0)
        $resp = $udp.Receive([ref]$ep)
        $sw.Stop()
        $out.Ms = [math]::Round($sw.Elapsed.TotalMilliseconds, 1)
        if ($resp.Length -ge 12) {
            # ВАЖНО: [byte] -shl 8 в PowerShell даёт 0 (сдвиг внутри 8 бит).
            # Без явного [int] идентификатор ответа считается неверно и всё ломается.
            $rid = (([int]$resp[0]) -shl 8) -bor ([int]$resp[1])
            if ($rid -ne $id) { $out.Err = 'id-mismatch'; return $out }
            $out.Rcode   = ([int]$resp[3]) -band 0x0F
            $out.Answers = (([int]$resp[6]) -shl 8) -bor ([int]$resp[7])
            if ($out.Rcode -eq 0 -and $out.Answers -gt 0) { $out.Ok = $true }
            elseif ($out.Rcode -ne 0) { $out.Err = "rcode$($out.Rcode)" }
            else { $out.Err = 'empty' }
        } else { $out.Err = 'short' }
    } catch [System.Net.Sockets.SocketException] { $out.Err = 'timeout' }
      catch { $out.Err = 'err' }
      finally { if ($udp) { try { $udp.Close() } catch { } } }
    return $out
}

function Test-SystemResolver {
    param([string]$Name)
    $out = [pscustomobject]@{ Ok=$false; Ms=$null; Err='' }
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        $r = Resolve-DnsName -Name $Name -Type A -DnsOnly -QuickTimeout -ErrorAction Stop
        $sw.Stop(); $out.Ms = [math]::Round($sw.Elapsed.TotalMilliseconds, 1)
        if ($r | Where-Object { $_.Type -eq 'A' }) { $out.Ok = $true } else { $out.Err = 'no-a' }
    } catch {
        $sw.Stop(); $out.Ms = [math]::Round($sw.Elapsed.TotalMilliseconds, 1); $out.Err = 'fail'
    }
    return $out
}

# ─────────────────────────────────────────────────────────────────────────────
#  HTTPS
# ─────────────────────────────────────────────────────────────────────────────
function Invoke-HttpProbe {
    param([string]$Url, [int]$TimeoutMs = 6000, [switch]$HeadOnly)
    $out = [pscustomobject]@{ Ok=$false; Ms=$null; Status=''; Body=''; Err='' }
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        $req = [System.Net.HttpWebRequest]::Create($Url)
        $req.Timeout           = $TimeoutMs
        $req.ReadWriteTimeout  = $TimeoutMs
        $req.UserAgent         = 'WTF-NetWatch/1.0'
        $req.KeepAlive         = $false
        $req.AllowAutoRedirect = $true
        if ($SysProxy) { $req.Proxy = $SysProxy }
        if ($HeadOnly) { $req.Method = 'HEAD' }
        $resp = $req.GetResponse()
        try {
            $out.Status = [int]$resp.StatusCode
            if (-not $HeadOnly) {
                $sr = New-Object System.IO.StreamReader($resp.GetResponseStream())
                try {
                    $buf = New-Object char[] 2048
                    $n = $sr.Read($buf, 0, 2048)
                    if ($n -gt 0) { $out.Body = -join $buf[0..($n - 1)] }
                } finally { $sr.Dispose() }
            }
            $out.Ok = $true
        } finally { $resp.Close() }
    } catch [System.Net.WebException] {
        $we = $_.Exception
        $out.Err = $we.Status.ToString()
        if ($we.Response) { try { $out.Status = [int]$we.Response.StatusCode; $we.Response.Close() } catch { } }
        if ($we.InnerException -and $we.InnerException.Message -match 'trust|certificat|SSL|TLS|доверен|сертификат') { $out.Err = 'TrustFailure' }
    } catch { $out.Err = 'Error' }
      finally { $sw.Stop() }
    $out.Ms = [math]::Round($sw.Elapsed.TotalMilliseconds, 1)
    return $out
}

function Measure-Downlink {
    param([int]$Bytes = 3000000, [int]$TimeoutMs = 25000)
    try {
        $req = [System.Net.HttpWebRequest]::Create("https://speed.cloudflare.com/__down?bytes=$Bytes")
        $req.Timeout = $TimeoutMs; $req.ReadWriteTimeout = $TimeoutMs
        $req.UserAgent = 'WTF-NetWatch/1.0'; $req.KeepAlive = $false
        if ($SysProxy) { $req.Proxy = $SysProxy }
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $resp = $req.GetResponse()
        $total = 0
        try {
            $st = $resp.GetResponseStream()
            $buf = New-Object byte[] 65536
            while ($true) { $n = $st.Read($buf, 0, $buf.Length); if ($n -le 0) { break }; $total += $n }
        } finally { $resp.Close() }
        $sw.Stop()
        if ($sw.Elapsed.TotalSeconds -le 0 -or $total -le 0) { return $null }
        return [math]::Round(($total * 8) / $sw.Elapsed.TotalSeconds / 1000000.0, 2)
    } catch { return $null }
}

# ─────────────────────────────────────────────────────────────────────────────
#  Состояние сети
# ─────────────────────────────────────────────────────────────────────────────

# Настоящие железные адаптеры. Это основа всей логики: всё, что не здесь,
# но поднято с IP — туннель. Названий VPN-клиентов сотни, по имени их не переловить.
function Get-PhysicalAdapters {
    $list = @()
    try {
        foreach ($a in (Get-NetAdapter -Physical -ErrorAction Stop)) {
            $t = "$($a.Name) $($a.InterfaceDescription)"
            if ($t -match $VIRT_RX) { continue }
            if ($t -match $VPN_RX)  { continue }
            $list += [pscustomobject]@{ Name=$a.Name; Idx=[int]$a.ifIndex }
        }
    } catch { }
    return $list
}

function Get-NetSnapshot {
    param($PhysAdapters)
    $snap = [pscustomobject]@{
        PhysName=''; PhysDesc=''; PhysType=''; PhysUp=$false; PhysIdx=$null
        LinkMbps=$null; LocalIp=''; Gateway=''; DnsServers=@(); DnsMap=@{}
        Vpns=@(); VpnActive=$false; VpnName=''
    }
    $physNames = @($PhysAdapters | ForEach-Object { $_.Name })
    $havePhys  = ($physNames.Count -gt 0)
    $cands = @(); $vpns = @()
    try { $ifs = [System.Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces() } catch { return $snap }
    foreach ($i in $ifs) {
        if ($i.NetworkInterfaceType -eq 'Loopback') { continue }
        $tag = "$($i.Description) $($i.Name)"
        if ($tag -match $VIRT_RX) { continue }
        $up = ($i.OperationalStatus -eq 'Up')
        $gw = ''; $v4 = ''; $dns = @()
        try {
            $ipp = $i.GetIPProperties()
            foreach ($g in $ipp.GatewayAddresses) {
                if ($g.Address.AddressFamily -eq 'InterNetwork' -and $g.Address.ToString() -ne '0.0.0.0') { $gw = $g.Address.ToString(); break }
            }
            foreach ($u in $ipp.UnicastAddresses) {
                if ($u.Address.AddressFamily -eq 'InterNetwork' -and -not $u.Address.ToString().StartsWith('169.254')) { $v4 = $u.Address.ToString(); break }
            }
            foreach ($d in $ipp.DnsAddresses) { if ($d.AddressFamily -eq 'InterNetwork') { $dns += $d.ToString() } }
        } catch { }

        if ($havePhys) { $isPhys = ($physNames -contains $i.Name) }
        else { $isPhys = (-not ($tag -match $VPN_RX)) -and ($i.NetworkInterfaceType -match 'Ethernet|Wireless') }

        if (-not ($up -and $v4)) { continue }
        if ($dns.Count -gt 0) { $snap.DnsMap[$i.Name] = $dns }
        $obj = [pscustomobject]@{
            Name=$i.Name; Desc=$i.Description; Type=$i.NetworkInterfaceType.ToString()
            Gw=$gw; Ip=$v4; Dns=$dns; Speed=$i.Speed
        }
        if ($isPhys) { $cands += $obj } else { $vpns += $obj }
    }
    $phys = $cands | Where-Object { $_.Gw } |
            Sort-Object @{ E = { if ($_.Type -match 'Wireless|Ethernet') { 0 } else { 1 } } } |
            Select-Object -First 1
    if (-not $phys) { $phys = $cands | Select-Object -First 1 }
    if ($phys) {
        $snap.PhysName = $phys.Name; $snap.PhysDesc = $phys.Desc; $snap.PhysType = $phys.Type
        $snap.PhysUp = $true; $snap.LocalIp = $phys.Ip; $snap.Gateway = $phys.Gw; $snap.DnsServers = $phys.Dns
        if ($phys.Speed -gt 0) { $snap.LinkMbps = [math]::Round($phys.Speed / 1000000.0, 0) }
        $m = $PhysAdapters | Where-Object { $_.Name -eq $phys.Name } | Select-Object -First 1
        if ($m) { $snap.PhysIdx = $m.Idx }
    }
    $snap.Vpns = $vpns
    if ($vpns.Count -gt 0) { $snap.VpnActive = $true; $snap.VpnName = ($vpns | ForEach-Object { $_.Name }) -join ',' }
    return $snap
}

function Get-WifiInfo {
    $o = [pscustomobject]@{ Ssid=''; Bssid=''; Signal=$null; Channel=''; Radio='' }
    try {
        $txt = Invoke-Tool -File 'netsh.exe' -Arguments 'wlan show interfaces' -TimeoutMs 4000
        if (-not $txt) { return $o }
        $m = [regex]::Match($txt, '(?im)^\s*BSSID[^:]*:\s*([0-9a-fA-F]{2}(?::[0-9a-fA-F]{2}){5})')
        if ($m.Success) { $o.Bssid = $m.Groups[1].Value.ToLower() }
        $m = [regex]::Match($txt, '(?im)^\s*SSID[^:]*:\s*(\S.*?)\s*$')
        if ($m.Success) { $o.Ssid = $m.Groups[1].Value }
        $m = [regex]::Match($txt, '(\d{1,3})\s*%')
        if ($m.Success) { $o.Signal = [int]$m.Groups[1].Value }
        $m = [regex]::Match($txt, '(?im)^\s*(?:channel|канал)\s*:\s*(\d+)')
        if ($m.Success) { $o.Channel = $m.Groups[1].Value }
        $m = [regex]::Match($txt, '(?im)^\s*(?:radio type|тип радио)\s*:\s*(\S.*?)\s*$')
        if ($m.Success) { $o.Radio = $m.Groups[1].Value }
    } catch { }
    return $o
}

# Жив ли роутер на канальном уровне. ARP работает на физическом адаптере,
# туннель эту запись подделать не может — в отличие от ICMP.
function Test-GatewayArp {
    param([string]$Gw, $IfIndex)
    if (-not $Gw) { return $null }
    try {
        $n = Get-NetNeighbor -IPAddress $Gw -ErrorAction Stop
        if ($null -ne $IfIndex) { $n = $n | Where-Object { $_.ifIndex -eq $IfIndex } }
        $n = $n | Select-Object -First 1
        if (-not $n) { return $null }
        if ($n.State -match 'Unreachable|Incomplete') { return $false }
        return $true
    } catch { return $null }
}

# Сколько живых TCP-соединений уходит наружу прямо с физического IP.
# Это трафик самого VPN-клиента (и приложений в обход туннеля):
# если он есть — канал провайдера точно работает.
function Get-PhysConnCount {
    param([string]$LocalIp)
    if (-not $LocalIp) { return $null }
    try {
        $c = @(Get-NetTCPConnection -State Established -ErrorAction Stop |
               Where-Object { $_.LocalAddress -eq $LocalIp -and $_.RemoteAddress -notmatch $PRIVATE_RX })
        return $c.Count
    } catch { return $null }
}

# Куда реально уходит трафик. Туннелирование определяем не по названию адаптера,
# а по факту: выходной интерфейс для 1.1.1.1 — не из списка железа.
function Get-RouteFacts {
    param([string]$Gateway, $PhysAdapters)
    $f = [pscustomobject]@{ Tunneling=$false; ExitIf=''; ExitIdx=$null; TunGw=''; VpnEndpoint='' }
    $physNames = @($PhysAdapters | ForEach-Object { $_.Name })
    try {
        try {
            $fr = Find-NetRoute -RemoteIPAddress '1.1.1.1' -ErrorAction Stop | Select-Object -First 1
            if ($fr) {
                $f.ExitIdx = [int]$fr.InterfaceIndex
                try { $f.ExitIf = (Get-NetAdapter -InterfaceIndex $f.ExitIdx -ErrorAction Stop).Name } catch { $f.ExitIf = "if$($f.ExitIdx)" }
            }
        } catch { }
        if ($f.ExitIf -and $physNames.Count -gt 0) { $f.Tunneling = (-not ($physNames -contains $f.ExitIf)) }
        $routes = @()
        try { $routes = @(Get-NetRoute -AddressFamily IPv4 -ErrorAction Stop) } catch { }
        if ($routes.Count -gt 0) {
            if ($null -ne $f.ExitIdx) {
                $d = $routes | Where-Object { $_.DestinationPrefix -eq '0.0.0.0/0' -and $_.ifIndex -eq $f.ExitIdx } | Select-Object -First 1
                if ($d -and $d.NextHop -ne '0.0.0.0') { $f.TunGw = $d.NextHop }
            }
            # /32 через физический шлюз = адрес VPN-сервера, его можно пинговать МИМО туннеля
            if ($Gateway) {
                $ep = $routes | Where-Object {
                    $_.NextHop -eq $Gateway -and $_.DestinationPrefix -match '/32$' -and
                    $_.DestinationPrefix -ne "$Gateway/32"
                } | Select-Object -First 1
                if ($ep) { $f.VpnEndpoint = ($ep.DestinationPrefix -replace '/32$', '') }
            }
        }
    } catch { }
    return $f
}

# ─────────────────────────────────────────────────────────────────────────────
#  Вердикт
# ─────────────────────────────────────────────────────────────────────────────
$VERDICTS = @{
    'OK'                 = @{ Sev=0; Text='всё работает' }
    'GAP'                = @{ Sev=0; Text='пропуск (сон/гибернация)' }
    'LOCAL_ADAPTER_DOWN' = @{ Sev=3; Text='АДАПТЕР ЛЁГ — Wi-Fi/кабель отвалился на самом компе' }
    'WIFI_WEAK'          = @{ Sev=3; Text='WI-FI: сигнал в пол, роутер не отвечает' }
    'ROUTER_LAN'         = @{ Sev=3; Text='РОУТЕР — не отвечает по локальной сети' }
    'ISP_LASTMILE'       = @{ Sev=3; Text='ПРОВАЙДЕР — роутер жив, канал за ним мёртв' }
    'ISP_UPSTREAM'       = @{ Sev=3; Text='ПРОВАЙДЕР — сеть провайдера жива, интернета нет' }
    'VPN_DOWN'           = @{ Sev=3; Text='VPN — канал провайдера цел, туннель не пускает' }
    'VPN_CLIENT_DOWN'    = @{ Sev=3; Text='VPN-КЛИЕНТ — не отвечает даже собственный шлюз туннеля' }
    'VPN_SUSPECT'        = @{ Sev=3; Text='VPN (вероятно) — трафик в туннеле, интернета нет' }
    'LOCAL_BLOCK'        = @{ Sev=3; Text='ЭТОТ КОМП — роутер в интернете, а комп нет (файрвол/антивирус)' }
    'ISP_PARTIAL'        = @{ Sev=2; Text='ПРОВАЙДЕР — часть направлений недоступна (маршрутизация)' }
    'VPN_PARTIAL'        = @{ Sev=2; Text='VPN — часть направлений недоступна' }
    'DNS_ROUTER'         = @{ Sev=2; Text='DNS РОУТЕРА не отвечает (публичный — работает)' }
    'DNS_SYSTEM'         = @{ Sev=2; Text='DNS системы/VPN не работает (публичный — работает)' }
    'DNS_UPSTREAM'       = @{ Sev=2; Text='DNS не работает нигде (блокировка/фильтрация)' }
    'TLS_MITM'           = @{ Sev=2; Text='TLS не проходит — подмена сертификата / прокси' }
    'VPN_MTU'            = @{ Sev=2; Text='MTU мал (VPN) — соединения есть, страницы не грузятся' }
    'HTTP_BLOCKED'       = @{ Sev=2; Text='HTTPS не проходит при живых TCP и DNS' }
    'ROUTER_LOSS'        = @{ Sev=1; Text='потери до роутера (Wi-Fi/кабель)' }
    'VPN_LOSS'           = @{ Sev=1; Text='потери в туннеле VPN' }
    'ISP_LOSS'           = @{ Sev=1; Text='потери у провайдера' }
    'ROUTER_SLOW'        = @{ Sev=1; Text='роутер тормозит (пинг до шлюза вырос)' }
    'VPN_SLOW'           = @{ Sev=1; Text='VPN тормозит' }
    'ISP_SLOW'           = @{ Sev=1; Text='провайдер тормозит' }
    'HTTP_SLOW'          = @{ Sev=1; Text='HTTPS отвечает медленно' }
    'VPN_FLAKY'          = @{ Sev=1; Text='VPN — рвутся одиночные соединения (обмен в целом идёт)' }
    'ISP_FLAKY'          = @{ Sev=1; Text='провайдер — рвутся одиночные соединения (обмен в целом идёт)' }
    'VPN_FLAP'           = @{ Sev=1; Text='VPN переподключился (сменился внешний IP)' }
}
function Sev  { param($v) if ($VERDICTS.ContainsKey($v)) { return $VERDICTS[$v].Sev } return 2 }
function VTxt { param($v) if ($VERDICTS.ContainsKey($v)) { return $VERDICTS[$v].Text } return $v }

function Get-Verdict {
    param($s, $base, [bool]$RouterDnsUsable)

    if (-not $s.PhysUp -or -not $s.LocalIp) { return @('LOCAL_ADAPTER_DOWN', 'нет активного железного адаптера с IPv4') }

    if ($s.GwAlive -eq $false) {
        if ($null -ne $s.WifiSignal -and $s.WifiSignal -lt 35) { return @('WIFI_WEAK', "сигнал $($s.WifiSignal)%, роутер $($s.GwIp) не отвечает (проверка: $($s.GwSrc))") }
        return @('ROUTER_LAN', "роутер $($s.GwIp) не отвечает (проверка: $($s.GwSrc))")
    }

    # Разделитель "провайдер vs VPN" — по убыванию надёжности:
    #  1) DNS-релей роутера: запрос идёт по физическому каналу мимо туннеля,
    #     а ответить роутер может, только если сам достаёт до интернета;
    #  2) пинг VPN-сервера по /32-маршруту через физический шлюз;
    #  3) живые TCP-соединения с физического IP наружу.
    $ispPathOk = $null; $ispSrc = ''
    if ($RouterDnsUsable)                          { $ispPathOk = [bool]$s.DnsGwOk;  $ispSrc = 'DNS роутера' }
    elseif ($s.EpIp -and $s.IcmpTrusted)           { $ispPathOk = [bool]$s.EpOk;     $ispSrc = 'пинг VPN-сервера' }
    elseif ($null -ne $s.PhysConns)                { $ispPathOk = ($s.PhysConns -gt 0); $ispSrc = "живых соединений: $($s.PhysConns)" }

    # Сквозной обмен = сколько HTTPS-проб реально вернули содержимое.
    # TCP здесь только вспомогательный: прокси может принять соединение локально,
    # ещё не зная, дойдёт ли оно наружу — поэтому "TCP есть, HTTPS нет" это отдельный диагноз.
    $endToEnd = [int]$s.HttpsOkN
    $probed   = [int]$s.HttpsProbed
    $tcpUp    = [int]$s.TcpOkN

    if ($endToEnd -eq 0) {
        if ($s.VpnTunnel) {
            if ($s.TunGwIp -and $s.IcmpTrusted -and $s.TunGwOk -eq $false) { return @('VPN_CLIENT_DOWN', "шлюз туннеля $($s.TunGwIp) не отвечает — упал сам VPN-клиент") }
            if ($ispPathOk -eq $true)  { return @('VPN_DOWN', "канал провайдера жив ($ispSrc), а туннель '$($s.ExitIf)' наружу не пускает") }
            if ($ispPathOk -eq $false) { return @('ISP_LASTMILE', "наружу не выходит и мимо туннеля тоже ($ispSrc)") }
            return @('VPN_SUSPECT', "трафик идёт через '$($s.ExitIf)', сквозного обмена нет")
        }
        if ($tcpUp -eq 0) {
            if ($ispPathOk -eq $true) { return @('LOCAL_BLOCK', "роутер в интернете ($ispSrc), а комп — нет") }
            if ($s.Hop2Ip -and $s.IcmpTrusted -and -not $s.Hop2Ok) { return @('ISP_LASTMILE', "роутер жив, первый узел провайдера $($s.Hop2Ip) не отвечает") }
            return @('ISP_UPSTREAM', 'роутер жив, наружу не проходит ни TCP, ни HTTPS')
        }
        if ($s.HttpErr -eq 'TrustFailure')      { return @('TLS_MITM', 'HTTPS рвётся на проверке сертификата') }
        if ($s.Mtu -gt 0 -and $s.Mtu -lt 1400)  { return @('VPN_MTU', "MTU пути = $($s.Mtu): соединения есть, данные не идут") }
        return @('HTTP_BLOCKED', "TCP проходит, а HTTPS — нет ($($s.HttpErr))")
    }
    # Частичный отказ засчитываем, только если он подтверждён: провалилась HTTPS-проба
    # или лежат минимум два адреса из трёх. Один сорвавшийся TCP при живом HTTPS —
    # это моргание отдельных соединений, оно разбирается ниже как деградация.
    if (($probed -ge 2 -and $endToEnd -lt $probed) -or $tcpUp -le ($TARGETS.Count - 2)) {
        $dead = ((@($s.TcpDead) + @($s.HttpsDead)) | Where-Object { $_ } | Select-Object -Unique) -join ', '
        if ($s.VpnTunnel) { return @('VPN_PARTIAL', "не отвечают: $dead") }
        return @('ISP_PARTIAL', "не отвечают: $dead")
    }

    # Резолвинг имён меряем системным резолвером — именно его видят браузер и приложения.
    # Прямой запрос к конкретному серверу нужен лишь чтобы понять, КТО из резолверов сломан
    # (многие роутеры вообще не держат DNS, и это норма, а не авария).
    if (-not $s.ResolverOk) {
        if ($s.DnsPubOk) {
            if ($RouterDnsUsable -and -not $s.DnsGwOk) { return @('DNS_ROUTER', "DNS роутера $($s.DnsGwIp) молчит, 1.1.1.1 отвечает") }
            return @('DNS_SYSTEM', "системный резолвер не работает (сервер $($s.DnsSysIp)), а 1.1.1.1 отвечает") }
        return @('DNS_UPSTREAM', 'ни системный резолвер, ни прямой запрос к 1.1.1.1 не проходят')
    }

    # Качество. Метрики ICMP используем только если пинг правдоподобен.
    if ($s.IcmpTrusted) {
        if ($s.GwLoss -ge 50)   { return @('ROUTER_LOSS', "потери до роутера $($s.GwLoss)%") }
        if ($s.InetLoss -ge 50) { if ($s.VpnTunnel) { return @('VPN_LOSS', "потери $($s.InetLoss)%") } else { return @('ISP_LOSS', "потери $($s.InetLoss)%") } }
        if ($base.GwRtt -and $s.GwRtt -gt [math]::Max(3 * $base.GwRtt, $base.GwRtt + 40)) {
            return @('ROUTER_SLOW', "пинг до роутера $(N $s.GwRtt 0) мс против нормы $(N $base.GwRtt 0) мс")
        }
    }
    if ($base.TcpMs -and $s.TcpMs -gt [math]::Max(3 * $base.TcpMs, $base.TcpMs + 120)) {
        if ($s.VpnTunnel) { return @('VPN_SLOW', "TCP-отклик $(N $s.TcpMs 0) мс против нормы $(N $base.TcpMs 0) мс") }
        return @('ISP_SLOW', "TCP-отклик $(N $s.TcpMs 0) мс против нормы $(N $base.TcpMs 0) мс")
    }
    if ($s.HttpMs -gt 4000) { return @('HTTP_SLOW', "HTTPS $(N $s.HttpMs 0) мс") }

    # Одиночное соединение не установилось, хотя сквозной обмен идёт.
    # Для пользователя это «сайт не открылся, обновил — заработало».
    if ($tcpUp -lt $TARGETS.Count) {
        $dead = ($s.TcpDead -join ', ')
        if ($s.VpnTunnel) { return @('VPN_FLAKY', "соединение с $dead не установилось со второй попытки, HTTPS при этом работает") }
        return @('ISP_FLAKY', "соединение с $dead не установилось со второй попытки, HTTPS при этом работает")
    }

    return @('OK', '')
}

# ─────────────────────────────────────────────────────────────────────────────
#  Глубокая диагностика (снимок в момент аварии)
# ─────────────────────────────────────────────────────────────────────────────
function Save-Diag {
    param([string]$Tag, $s, [string]$Verdict, [string]$Detail)
    $file = Join-Path $DiagDir ((Get-Date).ToString('yyyyMMdd_HHmmss') + "_${Tag}_${Verdict}.txt")
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine("=== WTF NetWatch: снимок '$Tag' ===")
    [void]$sb.AppendLine("Время:    $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')")
    [void]$sb.AppendLine("Вердикт:  $Verdict — $(VTxt $Verdict)")
    [void]$sb.AppendLine("Детали:   $Detail")
    [void]$sb.AppendLine("Адаптер:  $($s.Iface) [$($s.IfaceType)]  IP $($s.LocalIp)  роутер $($s.GwIp)")
    [void]$sb.AppendLine("Wi-Fi:    SSID '$($s.WifiSsid)' BSSID $($s.WifiBssid) сигнал $($s.WifiSignal)%")
    [void]$sb.AppendLine("Выход:    через '$($s.ExitIf)', туннелирование=$($s.VpnTunnel), шлюз туннеля=$($s.TunGwIp)")
    [void]$sb.AppendLine("Туннели:  '$($s.VpnName)', эндпоинт=$($s.EpIp)")
    [void]$sb.AppendLine("Внешний:  $($s.EgressIp) colo=$($s.Colo)")
    [void]$sb.AppendLine("Пробы:    роутер=$($s.GwAlive)($($s.GwSrc))  TCP наружу=$($s.TcpOkN)/$($TARGETS.Count)  ICMP-доверие=$($s.IcmpTrusted)")
    [void]$sb.AppendLine("          dns(сис/роутер/публ/резолвер)=$($s.DnsSysOk)/$($s.DnsGwOk)/$($s.DnsPubOk)/$($s.ResolverOk)  https=$($s.HttpOk)  соединений с физ.IP=$($s.PhysConns)")
    [void]$sb.AppendLine('')

    $traceTargets = @()
    if ($s.GwIp)    { $traceTargets += @{ n='роутер';       ip=$s.GwIp } }
    if ($s.TunGwIp) { $traceTargets += @{ n='шлюз туннеля'; ip=$s.TunGwIp } }
    if ($s.EpIp)    { $traceTargets += @{ n='VPN-сервер';   ip=$s.EpIp } }
    $traceTargets += @{ n='интернет'; ip='1.1.1.1' }
    foreach ($t in $traceTargets) {
        [void]$sb.AppendLine("--- трассировка до $($t.ip) ($($t.n)) ---")
        foreach ($h in (Get-TraceHops -Target $t.ip -MaxHops 6 -TimeoutMs 500)) {
            [void]$sb.AppendLine(("  {0,2}  {1,-16} {2,5} мс  {3}" -f $h.Ttl, $(if ($h.Ip) { $h.Ip } else { '*' }), $(if ($null -ne $h.Rtt) { $h.Rtt } else { '' }), $h.Status))
        }
        [void]$sb.AppendLine('')
    }

    [void]$sb.AppendLine('--- TCP-проверка ключевых адресов ---')
    foreach ($t in $TARGETS) {
        $r = Test-TcpConnect -Ip $t.Ip -Port 443 -TimeoutMs 2000
        [void]$sb.AppendLine(("  {0,-14}:443  ok={1,-5} {2,6} мс  {3}" -f $t.Ip, $r.Ok, $(if ($null -ne $r.Ms) { [int]$r.Ms } else { '' }), $r.Err))
    }
    [void]$sb.AppendLine('')

    [void]$sb.AppendLine('--- ARP-соседи (жив ли роутер на канальном уровне) ---')
    try { [void]$sb.AppendLine((Get-NetNeighbor -AddressFamily IPv4 -ErrorAction Stop | Where-Object { $_.State -ne 'Permanent' } | Select-Object -First 25 ifIndex, IPAddress, LinkLayerAddress, State | Format-Table -AutoSize | Out-String -Width 120)) } catch { [void]$sb.AppendLine("(нет данных: $($_.Exception.Message))") }

    # ВАЖНО: только утилиты с числовым выводом и жёстким таймаутом.
    # netstat без -n делает обратные DNS-запросы и намертво виснет при обрыве связи.
    [void]$sb.AppendLine('--- ipconfig /all ---');  [void]$sb.AppendLine((Invoke-Tool -File 'ipconfig.exe' -Arguments '/all'     -TimeoutMs 6000)); [void]$sb.AppendLine('')
    [void]$sb.AppendLine('--- route print -4 ---'); [void]$sb.AppendLine((Invoke-Tool -File 'route.exe'    -Arguments 'print -4' -TimeoutMs 6000)); [void]$sb.AppendLine('')
    if ($s.IfaceType -match 'Wireless') {
        [void]$sb.AppendLine('--- netsh wlan show interfaces ---')
        [void]$sb.AppendLine((Invoke-Tool -File 'netsh.exe' -Arguments 'wlan show interfaces' -TimeoutMs 5000)); [void]$sb.AppendLine('')
    }
    [void]$sb.AppendLine('--- адаптеры ---')
    try { [void]$sb.AppendLine((Get-NetAdapter | Sort-Object ifIndex | Format-Table ifIndex, Name, Status, LinkSpeed, InterfaceDescription -AutoSize | Out-String -Width 160)) } catch { [void]$sb.AppendLine("(нет данных: $($_.Exception.Message))") }

    [void]$sb.AppendLine('--- журнал System за последние 15 минут (сеть/питание) ---')
    try {
        $ev = Get-WinEvent -FilterHashtable @{ LogName='System'; StartTime=(Get-Date).AddMinutes(-15) } -MaxEvents 120 -ErrorAction Stop |
              Where-Object { $_.ProviderName -match 'Tcpip|Dhcp|NDIS|netwtw|Wlan|WLAN|RasClient|RasMan|Kernel-Power|nwifi|Winsock|mtkwl|e1[a-z]' }
        foreach ($e in ($ev | Select-Object -First 40)) {
            $msg = ($e.Message -replace '\s+', ' ')
            [void]$sb.AppendLine(("[{0:HH:mm:ss}] {1} {2} id={3}: {4}" -f $e.TimeCreated, $e.LevelDisplayName, $e.ProviderName, $e.Id, $msg.Substring(0, [math]::Min(220, $msg.Length))))
        }
    } catch { [void]$sb.AppendLine("(журнал недоступен: $($_.Exception.Message))") }

    try { [System.IO.File]::WriteAllText($file, $sb.ToString(), $Utf8Bom) } catch { }
    return $file
}

# ─────────────────────────────────────────────────────────────────────────────
#  CSV
# ─────────────────────────────────────────────────────────────────────────────
$CsvCols = @('ts','elapsed_s','severity','verdict','detail','iface','iface_type','iface_up','link_mbps',
             'wifi_ssid','wifi_bssid','wifi_signal','local_ip','gw_ip','gw_alive','gw_src','gw_rtt','gw_loss',
             'tcp_ok_n','tcp_ms','t1_ok','t1_ms','t2_ok','t2_ms','t3_ok','t3_ms',
             'icmp_trusted','inet_ok_n','inet_rtt','inet_loss','p1_ok','p1_rtt','p2_ok','p2_rtt','p3_ok','p3_rtt',
             'hop2_ip','hop2_ok','hop2_rtt','ep_ip','ep_ok','ep_rtt','tun_gw','tun_gw_ok','tun_gw_rtt','phys_conns',
             'dns_sys_ip','dns_sys_ok','dns_sys_ms','dns_gw_ok','dns_gw_ms','dns_pub_ok','dns_pub_ms',
             'resolver_ok','resolver_ms','http_ok','http_ms','http_status','http_err',
             'https_ok_n','https_probed','http2_ok','http2_ms',
             'egress_ip','colo','warp','vpn_active','vpn_name','vpn_tunnel','exit_if','mtu','speed_mbps','note')
$CsvHeader = $CsvCols -join ','

# если формат лога изменился — отложим старый файл, чтобы не смешивать колонки
if (Test-Path -LiteralPath $CsvPath) {
    $old = ''
    try { $old = [string](Get-Content -LiteralPath $CsvPath -TotalCount 1 -Encoding UTF8) } catch { }
    $old = $old -replace "^﻿", ''
    if ($old.Trim() -ne $CsvHeader) {
        $bak = Join-Path $OutDir ("netwatch_${DayTag}_old" + (Get-Date).ToString('HHmmss') + '.csv')
        try { Move-Item -LiteralPath $CsvPath -Destination $bak -Force } catch { }
    }
}
if (-not (Test-Path -LiteralPath $CsvPath)) {
    [System.IO.File]::WriteAllText($CsvPath, $CsvHeader + "`r`n", $Utf8Bom)
}
function Write-Sample { param($row)
    $vals = foreach ($c in $CsvCols) { CsvEsc $row[$c] }
    Append-Text -Path $CsvPath -Text (($vals -join ',') + "`r`n")
}

# Пульс пишем отдельным файлом: он мелкий (4 колонки), но частый — раз в секунду.
# Держать его в общем логе нельзя, иначе отчёт будет разбирать десятки тысяч строк.
$PulsePath = Join-Path $OutDir ("pulse_$DayTag.csv")
if (-not (Test-Path -LiteralPath $PulsePath)) {
    [System.IO.File]::WriteAllText($PulsePath, "ts,up,ms,src`r`n", $Utf8Bom)
}
function Write-Pulse { param($p)
    $line = "{0},{1},{2},{3}" -f (Get-Date).ToString('HH:mm:ss'), $(if ($p.Up) { 1 } else { 0 }), (N $p.Ms 0), $p.Src
    Append-Text -Path $PulsePath -Text ($line + "`r`n")
}

# ─────────────────────────────────────────────────────────────────────────────
#  UI
# ─────────────────────────────────────────────────────────────────────────────
$UseUnicode = -not $AsciiUI
try { if ([Console]::OutputEncoding.CodePage -ne 65001) { $UseUnicode = $false } } catch { $UseUnicode = $false }
$BLOCKS = if ($UseUnicode) { @([string][char]0x2588, [string][char]0x2593, [string][char]0x2592, [string][char]0x2591) } else { @('#','+','-','.') }
$HR     = if ($UseUnicode) { [string][char]0x2500 } else { '-' }
$SEVCOL = @('Green','Yellow','Magenta','Red')
$script:CanCursor = $false
if (-not $NoUI) {
    try { $null = [Console]::WindowWidth; $null = [Console]::CursorTop; $script:CanCursor = $true } catch { $script:CanCursor = $false }
    try { if ([Console]::WindowHeight -lt 30) { $script:CanCursor = $false } } catch { }
}
function Bar { param([double]$loss)
    $ok = [int][math]::Round((100 - $loss) / 10)
    if ($ok -lt 0) { $ok = 0 }
    if ($ok -gt 10) { $ok = 10 }
    return ($BLOCKS[0] * $ok) + ($BLOCKS[3] * (10 - $ok))
}
function Get-Width {
    $w = 118
    try { $w = [math]::Max(60, [Console]::WindowWidth - 1) } catch { }
    return $w
}
function Write-Frame { param($lines)
    $w = Get-Width
    if ($script:CanCursor) { try { [Console]::SetCursorPosition(0, 0) } catch { $script:CanCursor = $false } }
    foreach ($l in $lines) {
        $t = [string]$l.T
        if ($t.Length -gt $w) { $t = $t.Substring(0, $w) }
        Write-Host $t.PadRight($w) -ForegroundColor $l.C
    }
}
# Перерисовка одной строки на месте — этим обновляем пульс и часы каждую секунду,
# не трогая остальную панель (её данные приходят только с полным циклом).
function Write-FrameLine { param([int]$Row, [string]$Text, [string]$Color = 'Gray')
    if (-not $script:CanCursor) { return }
    $w = Get-Width
    $t = $Text
    if ($t.Length -gt $w) { $t = $t.Substring(0, $w) }
    try {
        $save = [Console]::CursorTop
        [Console]::SetCursorPosition(0, $Row)
        Write-Host $t.PadRight($w) -ForegroundColor $Color -NoNewline
        [Console]::SetCursorPosition(0, $save)
    } catch { $script:CanCursor = $false }
}
function L { param([string]$t, [string]$c = 'Gray') return [pscustomobject]@{ T=$t; C=$c } }

# ─────────────────────────────────────────────────────────────────────────────
#  Состояние прогона
# ─────────────────────────────────────────────────────────────────────────────
$stats = @{
    Cycles=0; OkCycles=0
    Incidents=New-Object System.Collections.ArrayList
    GwRtts=New-Object System.Collections.ArrayList
    TcpMss=New-Object System.Collections.ArrayList
}
$base       = [pscustomobject]@{ GwRtt=$null; TcpMs=$null }
$hist       = New-Object System.Collections.ArrayList
$events     = New-Object System.Collections.ArrayList
$cur        = $null
$lastEgress = ''
$hop2Ip = ''; $epIp = ''; $tunGwIp = ''; $exitIf = ''
$vpnTunnel  = $false
$mtu        = 0
$speedMbps  = $null
$physAd     = @()
$physConns  = $null
$icmpTrusted = $false
$routerDnsUsable = $false
$lastHeavy = [datetime]::MinValue
$lastMtu   = [datetime]::MinValue
$lastSpeed = [datetime]::MinValue
$lastDiag  = [datetime]::MinValue
$lastCycle = Get-Date
$dnsIdx    = 0
$lastFull      = [datetime]::MinValue
$pulseUp       = $null            # предыдущее состояние пульса ($null = ещё не мерили)
$pulseHist     = New-Object System.Collections.ArrayList
$pulseDownFrom = $null            # когда именно пропал сквозной обмен, с точностью до секунды
$pulseTicks    = 0
$pulseDownTicks= 0
$pulseRowIdx   = -1               # номер строки пульса в панели, для точечной перерисовки
$pulseMs       = $null

function Add-Event { param([string]$txt, [int]$sev)
    [void]$events.Add([pscustomobject]@{ Time=(Get-Date); T=$txt; S=$sev })
    while ($events.Count -gt 8) { $events.RemoveAt(0) }
}

# Пинг правдоподобен? RTT до публичного адреса физически не может быть 0-1 мс.
# TUN-клиенты (sing-box, xray, clash) отвечают на ICMP локально и врут.
function Test-IcmpTrust {
    $rtts = @()
    foreach ($ip in @('1.1.1.1', '8.8.8.8')) {
        $r = Test-Icmp -Target $ip -Count 3 -TimeoutMs 900
        if ($r.Ok) { $rtts += $r.Rtt }
    }
    if ($rtts.Count -eq 0) { return [pscustomobject]@{ Works=$false; Trusted=$false; Rtt=$null } }
    $max = ($rtts | Measure-Object -Maximum).Maximum
    return [pscustomobject]@{ Works=$true; Trusted=($max -ge 2); Rtt=(Median $rtts) }
}

# ─────────────────────────────────────────────────────────────────────────────
#  Стартовая калибровка
# ─────────────────────────────────────────────────────────────────────────────
Clear-Host
Write-Host ''
Write-Host '  WTF NetWatch — калибровка...' -ForegroundColor Cyan
$physAd = Get-PhysicalAdapters
Write-Host ("  железо  : {0}" -f $(if ($physAd.Count) { ($physAd | ForEach-Object { $_.Name }) -join ', ' } else { '(не определено, работаю по названиям)' })) -ForegroundColor DarkGray
$snap0 = Get-NetSnapshot -PhysAdapters $physAd
Write-Host ("  адаптер : {0} [{1}]  IP {2}  роутер {3}" -f $snap0.PhysName, $snap0.PhysType, $snap0.LocalIp, $snap0.Gateway) -ForegroundColor Gray
if ($snap0.VpnActive) { Write-Host ("  туннели : {0}" -f $snap0.VpnName) -ForegroundColor Yellow } else { Write-Host '  туннели : не обнаружены' -ForegroundColor Gray }

$rf0 = Get-RouteFacts -Gateway $snap0.Gateway -PhysAdapters $physAd
$vpnTunnel = $rf0.Tunneling; $epIp = $rf0.VpnEndpoint; $exitIf = $rf0.ExitIf; $tunGwIp = $rf0.TunGw
if ($vpnTunnel) {
    Write-Host ("  выход   : через '{0}' — ТРАФИК В ТУННЕЛЕ (шлюз туннеля {1})" -f $exitIf, $(if ($tunGwIp) { $tunGwIp } else { '?' })) -ForegroundColor Yellow
} else {
    Write-Host ("  выход   : через '{0}' — напрямую, мимо туннелей" -f $exitIf) -ForegroundColor Gray
}
if ($epIp) { Write-Host ("  VPN-сервер: {0} — доступен мимо туннеля" -f $epIp) -ForegroundColor Gray }

$it = Test-IcmpTrust
$icmpTrusted = $it.Trusted
if (-not $it.Works) {
    Write-Host '  пинг    : ICMP не проходит вообще — определять обрывы буду по TCP' -ForegroundColor DarkYellow
} elseif (-not $icmpTrusted) {
    Write-Host ("  пинг    : ВРЁТ (RTT {0} мс до публичного IP) — на ICMP отвечает туннель, а не интернет." -f $it.Rtt) -ForegroundColor DarkYellow
    Write-Host '            Обрывы буду ловить TLS-рукопожатием — его подделать нельзя.' -ForegroundColor DarkYellow
} else {
    Write-Host ("  пинг    : правдоподобен ({0} мс до публичного IP), беру в метрики качества" -f $it.Rtt) -ForegroundColor Gray
}

$tc0 = Test-TcpConnect -Ip '1.1.1.1' -Port 443 -TimeoutMs 2500
Write-Host ("  TCP     : 1.1.1.1:443 -> {0}{1}" -f $(if ($tc0.Ok) { 'подключение есть' } else { "НЕТ ($($tc0.Err))" }), $(if ($tc0.Ok) { " за $([int]$tc0.Ms) мс" } else { '' })) -ForegroundColor $(if ($tc0.Ok) { 'Gray' } else { 'Red' })
if ($tc0.Ok -and $tc0.Ms -lt 3 -and $vpnTunnel) {
    Write-Host '            (подключение мгновенное — его принимает локальный прокси, а не сам сайт;' -ForegroundColor DarkGray
    Write-Host '             поэтому решающей пробой будет HTTPS с реальным ответом)' -ForegroundColor DarkGray
}
$h0 = Invoke-HttpProbe -Url $HTTP_PROBE -TimeoutMs 8000
Write-Host ("  HTTPS   : {0} -> {1}" -f $HTTP_PROBE, $(if ($h0.Ok) { "ответ получен за $([int]$h0.Ms) мс" } else { "НЕТ ($($h0.Err))" })) -ForegroundColor $(if ($h0.Ok) { 'Green' } else { 'Red' })
if ($h0.Ok -and $h0.Body) {
    $m = [regex]::Match($h0.Body, 'ip=([^\s]+)'); $e0 = if ($m.Success) { $m.Groups[1].Value } else { '?' }
    $m = [regex]::Match($h0.Body, 'colo=([^\s]+)'); $c0 = if ($m.Success) { $m.Groups[1].Value } else { '' }
    Write-Host ("            внешний IP {0}, точка входа {1}" -f $e0, $c0) -ForegroundColor Gray
}

$probe1 = Invoke-DnsQuery -Server $snap0.Gateway -Name 'ya.ru'          -TimeoutMs 1500
$probe2 = Invoke-DnsQuery -Server $snap0.Gateway -Name 'www.google.com' -TimeoutMs 1500
$routerDnsUsable = ($probe1.Ok -or $probe2.Ok)
$physConns = Get-PhysConnCount -LocalIp $snap0.LocalIp
if ($routerDnsUsable) {
    Write-Host ("  детектор: DNS роутера {0} — самый надёжный способ отличить 'лёг провайдер' от 'лёг VPN'" -f $snap0.Gateway) -ForegroundColor Green
} elseif ($epIp -and $icmpTrusted) {
    Write-Host '  детектор: пинг VPN-сервера мимо туннеля' -ForegroundColor Green
} elseif ($null -ne $physConns) {
    Write-Host ("  детектор: живые соединения с физического IP (сейчас {0}) — роутер молчит на DNS" -f $physConns) -ForegroundColor Yellow
} else {
    Write-Host '  детектор: нет надёжного — VPN от провайдера отличу лишь приблизительно' -ForegroundColor DarkYellow
}

$traceTarget = if ($epIp -and $vpnTunnel) { $epIp } elseif ($vpnTunnel) { '' } elseif ($icmpTrusted) { '1.1.1.1' } else { '' }
if ($traceTarget) {
    $hops = Get-TraceHops -Target $traceTarget -MaxHops 5 -TimeoutMs 900
    $h1 = $hops | Where-Object { $_.Ip } | Select-Object -First 1
    if ($h1 -and $snap0.Gateway -and $h1.Ip -eq $snap0.Gateway) {
        $h2 = $hops | Where-Object { $_.Ip -and $_.Ip -ne $snap0.Gateway } | Select-Object -First 1
        if ($h2) { $hop2Ip = $h2.Ip }
    }
}
if ($hop2Ip) { Write-Host ("  1-й узел провайдера: {0}" -f $hop2Ip) -ForegroundColor Gray }

if ($icmpTrusted) {
    $mtu = Get-PathMtu
    if ($mtu -gt 0) { Write-Host ("  MTU пути: {0}" -f $mtu) -ForegroundColor Gray }
}
$p0 = Test-Pulse -TimeoutMs 2500
Write-Host ("  пульс   : TLS-рукопожатие раз в {0} c -> {1}" -f $IntervalSeconds, $(if ($p0.Up) { "проходит за $([int]$p0.Ms) мс (через $($p0.Src))" } else { "НЕ ПРОХОДИТ ($($p0.Err))" })) -ForegroundColor $(if ($p0.Up) { 'Green' } else { 'Red' })
Write-Host ("            полный набор проб — раз в {0} c и сразу при смене состояния" -f $FullEverySeconds) -ForegroundColor DarkGray
Write-Host ''
Write-Host ("  Лог    : {0}" -f $CsvPath) -ForegroundColor DarkGray
Write-Host ("  Пульс  : {0}" -f $PulsePath) -ForegroundColor DarkGray
Write-Host '  Ctrl+C — остановить и получить отчёт.' -ForegroundColor DarkGray
Start-Sleep -Seconds 2
Clear-Host

$deadline = if ($Hours -gt 0) { $RunStart.AddHours($Hours) } else { [datetime]::MaxValue }

# ─────────────────────────────────────────────────────────────────────────────
#  Главный цикл
# ─────────────────────────────────────────────────────────────────────────────
try {
    while ($true) {
        if ((Get-Date) -ge $deadline) { break }
        if (Test-Path -LiteralPath $StopFlag) { break }
        if ($MaxCycles -gt 0 -and $stats.Cycles -ge $MaxCycles) { break }

        $tickStart = Get-Date

        # ── ПУЛЬС: раз в секунду, дёшево и честно
        $pulse = Test-Pulse -TimeoutMs 1500
        Write-Pulse $pulse
        $pulseTicks++
        $pulseMs = $pulse.Ms
        if (-not $pulse.Up) { $pulseDownTicks++ }
        [void]$pulseHist.Add($(if ($pulse.Up) { 1 } else { 0 }))
        while ($pulseHist.Count -gt 90) { $pulseHist.RemoveAt(0) }

        # Смена состояния — повод немедленно снять полный набор проб и вердикт,
        # не дожидаясь планового цикла. Именно так ловится короткий обрыв.
        $needFull = $false
        if ($null -ne $pulseUp -and $pulse.Up -ne $pulseUp) {
            $needFull = $true
            if ($pulse.Up) {
                $wasDown = 0
                if ($pulseDownFrom) { $wasDown = [int]((Get-Date) - $pulseDownFrom).TotalSeconds }
                Add-Event ("связь восстановилась, лежала $wasDown c") 0
                $pulseDownFrom = $null
            } else {
                $pulseDownFrom = Get-Date
                Add-Event ("СКВОЗНОЙ ОБМЕН ПРОПАЛ ($($pulse.Err))") 3
            }
        }
        if ($null -eq $pulseUp -and -not $pulse.Up) { $pulseDownFrom = Get-Date; $needFull = $true }
        $pulseUp = $pulse.Up
        if (((Get-Date) - $lastFull).TotalSeconds -ge $FullEverySeconds) { $needFull = $true }

        if (-not $needFull) {
            # лёгкий такт: обновляем только часы и полосу пульса
            if (-not $NoUI -and $pulseRowIdx -ge 0) {
                $ps = -join $(foreach ($p in $pulseHist) { if ($p -eq 1) { $BLOCKS[3] } else { $BLOCKS[0] } })
                $pcol = 'DarkCyan'
                if (-not $pulse.Up) { $pcol = 'Red' }
                $downFor = 0
                if ($pulseDownFrom) { $downFor = [int]((Get-Date) - $pulseDownFrom).TotalSeconds }
                Write-FrameLine $pulseRowIdx ("  пульс    $ps  " + $(if ($pulse.Up) { "$(N $pulse.Ms 0) мс" } else { "НЕТ СВЯЗИ УЖЕ $downFor c" })) $pcol
            }
            $spentTick = ((Get-Date) - $tickStart).TotalSeconds
            $sleepTick = $IntervalSeconds - $spentTick
            if ($sleepTick -gt 0) { Start-Sleep -Milliseconds ([int]($sleepTick * 1000)) }
            continue
        }

        $lastFull = Get-Date
        $cycleStart = Get-Date
        $note = ''
        $gap = ($cycleStart - $lastCycle).TotalSeconds
        if ($stats.Cycles -gt 0 -and $gap -gt ($FullEverySeconds * 3)) {
            $note = "GAP:$([int]$gap)s"
            Add-Event ("пропуск {0} мин — комп спал?" -f [int]($gap / 60)) 0
        }

        try {
            $doHeavy = ((Get-Date) - $lastHeavy).TotalMinutes -ge $HeavyEveryMinutes
            if ($doHeavy) { $physAd = Get-PhysicalAdapters }

            $snap = Get-NetSnapshot -PhysAdapters $physAd
            $wifi = if ($snap.PhysType -match 'Wireless') { Get-WifiInfo } else { [pscustomobject]@{ Ssid=''; Bssid=''; Signal=$null; Channel=''; Radio='' } }

            if ($doHeavy) {
                $lastHeavy = Get-Date
                $rf = Get-RouteFacts -Gateway $snap.Gateway -PhysAdapters $physAd
                $vpnTunnel = $rf.Tunneling; $exitIf = $rf.ExitIf; $tunGwIp = $rf.TunGw
                if ($rf.VpnEndpoint) { $epIp = $rf.VpnEndpoint } elseif (-not $snap.VpnActive) { $epIp = '' }
                $it = Test-IcmpTrust
                if ($it.Trusted -ne $icmpTrusted) {
                    Add-Event ("доверие к пингу изменилось: {0}" -f $(if ($it.Trusted) { 'ICMP снова правдоподобен' } else { 'ICMP врёт, перехожу на TCP' })) 1
                }
                $icmpTrusted = $it.Trusted
                $physConns = Get-PhysConnCount -LocalIp $snap.LocalIp
                if ($icmpTrusted) {
                    $tt = if ($epIp -and $vpnTunnel) { $epIp } elseif ($vpnTunnel) { '' } else { '1.1.1.1' }
                    if ($tt) {
                        $hh = Get-TraceHops -Target $tt -MaxHops 4 -TimeoutMs 700
                        $a1 = $hh | Where-Object { $_.Ip } | Select-Object -First 1
                        if ($a1 -and $snap.Gateway -and $a1.Ip -eq $snap.Gateway) {
                            $a2 = $hh | Where-Object { $_.Ip -and $_.Ip -ne $snap.Gateway } | Select-Object -First 1
                            if ($a2) { $hop2Ip = $a2.Ip }
                        }
                    }
                }
            }
            if ($icmpTrusted -and ((Get-Date) - $lastMtu).TotalMinutes -ge $MtuEveryMinutes) { $lastMtu = Get-Date; $mtu = Get-PathMtu }
            if ($SpeedTest -and ((Get-Date) - $lastSpeed).TotalMinutes -ge $SpeedEveryMinutes) {
                $lastSpeed = Get-Date; $speedMbps = Measure-Downlink
                if ($speedMbps) { Add-Event ("замер скорости: {0} Мбит/с" -f $speedMbps) 0 }
            }

            # ── TCP наружу: главный признак "интернет жив"
            $tres = @{}; $tcpOkN = 0; $tcpMss = @(); $tcpDead = @()
            foreach ($t in $TARGETS) {
                $r = Test-TcpConnect -Ip $t.Ip -Port 443 -TimeoutMs 2000
                # одиночный сбой TCP — обычное дело, тревогу поднимаем только после повтора
                if (-not $r.Ok) { $r = Test-TcpConnect -Ip $t.Ip -Port 443 -TimeoutMs 2500 }
                $tres[$t.Tk] = $r
                if ($r.Ok) { $tcpOkN++; $tcpMss += $r.Ms } else { $tcpDead += $t.Label }
            }
            $tcpMs = if ($tcpMss.Count -gt 0) { ($tcpMss | Measure-Object -Minimum).Minimum } else { $null }

            # ── роутер: пинг если ему можно верить, иначе ARP, иначе TCP
            $gw = Test-Icmp -Target $snap.Gateway -Count 2 -TimeoutMs 700
            $gwAlive = $null; $gwSrc = ''
            if ($icmpTrusted) { $gwAlive = $gw.Ok; $gwSrc = 'пинг' }
            else {
                $arp = Test-GatewayArp -Gw $snap.Gateway -IfIndex $snap.PhysIdx
                if ($null -ne $arp) { $gwAlive = $arp; $gwSrc = 'ARP' }
                else {
                    $tg = Test-TcpConnect -Ip $snap.Gateway -Port 80 -TimeoutMs 700
                    if ($tg.Reachable) { $gwAlive = $true; $gwSrc = 'TCP' }
                    else { $gwAlive = $gw.Ok; $gwSrc = 'пинг(?)' }
                }
            }

            # ── ICMP как метрика качества
            $pres = @{}; $okN = 0; $rtts = @(); $losses = @()
            foreach ($t in $TARGETS) {
                $r = Test-Icmp -Target $t.Ip -Count 2 -TimeoutMs 800
                $pres[$t.Key] = $r
                if ($r.Ok) { $okN++; $rtts += $r.Rtt }
                $losses += $r.LossPct
            }
            $inetRtt  = if ($rtts.Count -gt 0) { ($rtts | Measure-Object -Minimum).Minimum } else { $null }
            $inetLoss = [math]::Round((($losses | Measure-Object -Average).Average), 1)

            $hop2  = if ($hop2Ip -and $icmpTrusted)  { Test-Icmp -Target $hop2Ip  -Count 2 -TimeoutMs 800 } else { $null }
            $ep    = if ($epIp -and $icmpTrusted)    { Test-Icmp -Target $epIp    -Count 2 -TimeoutMs 900 } else { $null }
            $tunGw = if ($tunGwIp -and $icmpTrusted) { Test-Icmp -Target $tunGwIp -Count 2 -TimeoutMs 700 } else { $null }

            # ── DNS
            $dnsName  = $DNS_NAMES[$dnsIdx % $DNS_NAMES.Count]; $dnsIdx++
            # системным считаем DNS того интерфейса, через который реально уходит трафик:
            # при активном туннеле Windows берёт резолвер именно оттуда, а не с Ethernet
            $dnsCand = @()
            if ($exitIf -and $snap.DnsMap.ContainsKey($exitIf)) { $dnsCand += $snap.DnsMap[$exitIf] }
            $dnsCand += $snap.DnsServers
            $dnsCand = @($dnsCand | Where-Object { $_ } | Select-Object -Unique)
            $dnsSysIp = if ($dnsCand.Count -gt 0) { $dnsCand[0] } else { '' }
            $dSys = Invoke-DnsQuery -Server $dnsSysIp     -Name $dnsName -TimeoutMs 1200
            $dGw  = Invoke-DnsQuery -Server $snap.Gateway -Name $dnsName -TimeoutMs 1200
            $dPub = Invoke-DnsQuery -Server '1.1.1.1'     -Name $dnsName -TimeoutMs 1500
            $rsv  = Test-SystemResolver -Name $dnsName
            if ($dGw.Ok) { $routerDnsUsable = $true }   # роутер разговорился — включаем детектор

            $http = Invoke-HttpProbe -Url $HTTP_PROBE -TimeoutMs 6000
            $egress = ''; $colo = ''; $warp = ''
            if ($http.Ok -and $http.Body) {
                $m = [regex]::Match($http.Body, 'ip=([^\s]+)');   if ($m.Success) { $egress = $m.Groups[1].Value }
                $m = [regex]::Match($http.Body, 'colo=([^\s]+)'); if ($m.Success) { $colo   = $m.Groups[1].Value }
                $m = [regex]::Match($http.Body, 'warp=([^\s]+)'); if ($m.Success) { $warp   = $m.Groups[1].Value }
            }
            # вторую пробу гоняем не каждый цикл: при сбое первой — чтобы подтвердить,
            # и раз в 4 цикла — чтобы поймать "лёг один провайдер, а не интернет"
            $http2 = $null
            if ((-not $http.Ok) -or ($stats.Cycles % 4 -eq 0)) { $http2 = Invoke-HttpProbe -Url $HTTP_PROBE2 -TimeoutMs 6000 }
            $httpsProbed = 1; $httpsOkN = 0; $httpsDead = @()
            if ($http.Ok) { $httpsOkN++ } else { $httpsDead += 'CF' }
            if ($http2) { $httpsProbed = 2; if ($http2.Ok) { $httpsOkN++ } else { $httpsDead += 'GOOG' } }

            # если интернета нет — свежие данные о физическом канале нужны прямо сейчас
            if ($tcpOkN -eq 0) { $physConns = Get-PhysConnCount -LocalIp $snap.LocalIp }

            $s = [pscustomobject]@{
                PhysUp=$snap.PhysUp; Iface=$snap.PhysName; IfaceType=$snap.PhysType; LocalIp=$snap.LocalIp
                LinkMbps=$snap.LinkMbps; WifiSsid=$wifi.Ssid; WifiBssid=$wifi.Bssid; WifiSignal=$wifi.Signal
                GwIp=$snap.Gateway; GwAlive=$gwAlive; GwSrc=$gwSrc; GwRtt=$gw.Rtt; GwLoss=$gw.LossPct
                TcpOkN=$tcpOkN; TcpMs=$tcpMs; TcpDead=$tcpDead
                IcmpTrusted=$icmpTrusted; InetOkN=$okN; InetRtt=$inetRtt; InetLoss=$inetLoss
                Hop2Ip=$hop2Ip; Hop2Ok=$(if ($hop2) { $hop2.Ok } else { $null })
                EpIp=$epIp; EpOk=$(if ($ep) { $ep.Ok } else { $null })
                TunGwIp=$tunGwIp; TunGwOk=$(if ($tunGw) { $tunGw.Ok } else { $null })
                PhysConns=$physConns
                DnsSysIp=$dnsSysIp; DnsSysOk=$dSys.Ok; DnsGwIp=$snap.Gateway; DnsGwOk=$dGw.Ok
                DnsPubOk=$dPub.Ok; ResolverOk=$rsv.Ok
                HttpOk=$http.Ok; HttpMs=$http.Ms; HttpStatus=$http.Status; HttpErr=$http.Err
                HttpsOkN=$httpsOkN; HttpsProbed=$httpsProbed; HttpsDead=$httpsDead
                EgressIp=$egress; Colo=$colo
                VpnActive=$snap.VpnActive; VpnName=$snap.VpnName; VpnTunnel=$vpnTunnel; ExitIf=$exitIf
                Mtu=$mtu
            }

            $vr = Get-Verdict -s $s -base $base -RouterDnsUsable $routerDnsUsable
            $verdict = $vr[0]; $detail = $vr[1]
            $sev = Sev $verdict
            if ($note -like 'GAP*') { $verdict = 'GAP'; $sev = 0; $detail = 'компьютер спал' }

            if ($egress -and $lastEgress -and $egress -ne $lastEgress) {
                Add-Event ("внешний IP сменился: $lastEgress -> $egress") 1
                if ($verdict -eq 'OK') { $verdict = 'VPN_FLAP'; $sev = 1; $detail = "$lastEgress -> $egress" }
            }
            if ($egress) { $lastEgress = $egress }

            $stats.Cycles++
            if ($verdict -eq 'OK') {
                $stats.OkCycles++
                if ($icmpTrusted -and $null -ne $gw.Rtt) { [void]$stats.GwRtts.Add([double]$gw.Rtt); while ($stats.GwRtts.Count -gt 200) { $stats.GwRtts.RemoveAt(0) } }
                if ($null -ne $tcpMs) { [void]$stats.TcpMss.Add([double]$tcpMs); while ($stats.TcpMss.Count -gt 200) { $stats.TcpMss.RemoveAt(0) } }
                if ($stats.GwRtts.Count -ge 8) { $base.GwRtt = Median $stats.GwRtts }
                if ($stats.TcpMss.Count -ge 8) { $base.TcpMs = Median $stats.TcpMss }
            }
            [void]$hist.Add($sev); while ($hist.Count -gt 60) { $hist.RemoveAt(0) }

            # ── инциденты
            if ($sev -ge 1) {
                if (-not $cur) {
                    $cur = [pscustomobject]@{ Start=(Get-Date); End=$null; Verdict=$verdict; Detail=$detail; Sev=$sev; Samples=1; Verdicts=@{ $verdict = 1 }; Diag='' }
                    Add-Event ("НАЧАЛО: $verdict — $(VTxt $verdict)") $sev
                    if ($sev -ge 2 -and ((Get-Date) - $lastDiag).TotalMinutes -ge $DiagMinMinutes) {
                        $lastDiag = Get-Date
                        $cur.Diag = Save-Diag -Tag 'start' -s $s -Verdict $verdict -Detail $detail
                    }
                } else {
                    $cur.Samples++
                    if (-not $cur.Verdicts.ContainsKey($verdict)) { $cur.Verdicts[$verdict] = 0 }
                    $cur.Verdicts[$verdict]++
                    if ($sev -gt $cur.Sev) { $cur.Sev = $sev; $cur.Verdict = $verdict; $cur.Detail = $detail }
                }
            } elseif ($cur) {
                $cur.End = Get-Date
                $dur = [int]($cur.End - $cur.Start).TotalSeconds
                $dom = ($cur.Verdicts.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 1).Key
                Append-Text -Path $IncPath -Text (("[{0:yyyy-MM-dd HH:mm:ss}] {1,5} c  {2,-18} {3}  |  {4}" -f $cur.Start, $dur, $dom, (VTxt $dom), $cur.Detail) + "`r`n")
                $json = [pscustomobject]@{
                    start=$cur.Start.ToString('o'); end=$cur.End.ToString('o'); seconds=$dur
                    verdict=$dom; text=(VTxt $dom); detail=$cur.Detail; severity=$cur.Sev
                    samples=$cur.Samples; verdicts=$cur.Verdicts; diag=$cur.Diag
                } | ConvertTo-Json -Compress -Depth 5
                Append-Text -Path $IncJson -Text ($json + "`r`n")
                [void]$stats.Incidents.Add([pscustomobject]@{ Start=$cur.Start; Seconds=$dur; Verdict=$dom; Detail=$cur.Detail; Sev=$cur.Sev })
                Add-Event ("КОНЕЦ: $dom, длилось $dur c") 0
                $cur = $null
            }

            # ── лог
            $row = @{}
            foreach ($c in $CsvCols) { $row[$c] = '' }
            $row['ts']=(Get-Date).ToString('yyyy-MM-dd HH:mm:ss'); $row['elapsed_s']=[int]((Get-Date) - $RunStart).TotalSeconds
            $row['severity']=$sev; $row['verdict']=$verdict; $row['detail']=$detail
            $row['iface']=$s.Iface; $row['iface_type']=$s.IfaceType; $row['iface_up']=(B $s.PhysUp); $row['link_mbps']=$s.LinkMbps
            $row['wifi_ssid']=$s.WifiSsid; $row['wifi_bssid']=$s.WifiBssid; $row['wifi_signal']=$s.WifiSignal
            $row['local_ip']=$s.LocalIp; $row['gw_ip']=$s.GwIp; $row['gw_alive']=(B $gwAlive); $row['gw_src']=$gwSrc
            $row['gw_rtt']=(N $gw.Rtt 0); $row['gw_loss']=(N $gw.LossPct 0)
            $row['tcp_ok_n']=$tcpOkN; $row['tcp_ms']=(N $tcpMs 0)
            foreach ($t in $TARGETS) { $row[($t.Tk + '_ok')]=(B $tres[$t.Tk].Ok); $row[($t.Tk + '_ms')]=(N $tres[$t.Tk].Ms 0) }
            $row['icmp_trusted']=(B $icmpTrusted); $row['inet_ok_n']=$okN; $row['inet_rtt']=(N $inetRtt 0); $row['inet_loss']=(N $inetLoss 0)
            foreach ($t in $TARGETS) { $row[($t.Key + '_ok')]=(B $pres[$t.Key].Ok); $row[($t.Key + '_rtt')]=(N $pres[$t.Key].Rtt 0) }
            $row['hop2_ip']=$hop2Ip;  if ($hop2)  { $row['hop2_ok']=(B $hop2.Ok);    $row['hop2_rtt']=(N $hop2.Rtt 0) }
            $row['ep_ip']=$epIp;      if ($ep)    { $row['ep_ok']=(B $ep.Ok);        $row['ep_rtt']=(N $ep.Rtt 0) }
            $row['tun_gw']=$tunGwIp;  if ($tunGw) { $row['tun_gw_ok']=(B $tunGw.Ok); $row['tun_gw_rtt']=(N $tunGw.Rtt 0) }
            $row['phys_conns']=$physConns
            $row['dns_sys_ip']=$dnsSysIp; $row['dns_sys_ok']=(B $dSys.Ok); $row['dns_sys_ms']=(N $dSys.Ms 0)
            $row['dns_gw_ok']=(B $dGw.Ok); $row['dns_gw_ms']=(N $dGw.Ms 0)
            $row['dns_pub_ok']=(B $dPub.Ok); $row['dns_pub_ms']=(N $dPub.Ms 0)
            $row['resolver_ok']=(B $rsv.Ok); $row['resolver_ms']=(N $rsv.Ms 0)
            $row['http_ok']=(B $http.Ok); $row['http_ms']=(N $http.Ms 0); $row['http_status']=$http.Status; $row['http_err']=$http.Err
            $row['https_ok_n']=$httpsOkN; $row['https_probed']=$httpsProbed
            if ($http2) { $row['http2_ok']=(B $http2.Ok); $row['http2_ms']=(N $http2.Ms 0) }
            $row['egress_ip']=$egress; $row['colo']=$colo; $row['warp']=$warp
            $row['vpn_active']=(B $snap.VpnActive); $row['vpn_name']=$snap.VpnName; $row['vpn_tunnel']=(B $vpnTunnel); $row['exit_if']=$exitIf
            $row['mtu']=$mtu; $row['speed_mbps']=$speedMbps; $row['note']=$note
            Write-Sample $row

            # ── панель
            if ($NoUI) {
                Write-Host ("[{0:HH:mm:ss}] {1,-18} роутер {2,-4} TCP {3}/{4} https {5}/{6} {7,5}мс  dns {8}{9}{10}{11}  {12}" -f `
                    (Get-Date), $verdict, $(if ($gwAlive) { 'жив' } else { 'НЕТ' }), $tcpOkN, $TARGETS.Count, $httpsOkN, $httpsProbed, (N $http.Ms 0),
                    $(if ($dSys.Ok) { '+' } else { '-' }), $(if ($dGw.Ok) { '+' } else { '-' }), $(if ($dPub.Ok) { '+' } else { '-' }), $(if ($rsv.Ok) { '+' } else { '-' }),
                    $detail) -ForegroundColor $SEVCOL[$sev]
            } else {
                $spark = -join $(foreach ($h in $hist) { if ($h -eq 0) { $BLOCKS[3] } elseif ($h -eq 1) { $BLOCKS[2] } elseif ($h -eq 2) { $BLOCKS[1] } else { $BLOCKS[0] } })
                $up = (Get-Date) - $RunStart
                $okPct = if ($stats.Cycles -gt 0) { [math]::Round(100.0 * $stats.OkCycles / $stats.Cycles, 1) } else { 0 }
                $rule = '  ' + ($HR * 100)
                $lines = @()
                $lines += L ("  WTF NetWatch   {0:HH:mm:ss}   в работе {1:hh\:mm\:ss}   норма {2}%   инцидентов: {3}" -f (Get-Date), $up, $okPct, $stats.Incidents.Count) 'Cyan'
                $lines += L $rule 'DarkGray'
                $lines += L ("  адаптер  {0,-22} {1,-11} {2,6} Мбит  IP {3}" -f $s.Iface, $s.IfaceType, $(if ($s.LinkMbps) { $s.LinkMbps } else { '?' }), $s.LocalIp) 'Gray'
                if ($s.WifiSsid) {
                    $sigCol = if ($s.WifiSignal -ge 60) { 'Green' } elseif ($s.WifiSignal -ge 35) { 'Yellow' } else { 'Red' }
                    $lines += L ("  wi-fi    SSID '{0}'  BSSID {1}  сигнал {2}%" -f $s.WifiSsid, $s.WifiBssid, $s.WifiSignal) $sigCol
                } else { $lines += L '' 'Gray' }
                $lines += L ("  роутер   {0,-16} {1}   проверка: {2}{3}" -f $s.GwIp, $(if ($gwAlive) { 'ЖИВ' } else { 'НЕ ОТВЕЧАЕТ' }), $gwSrc,
                    $(if ($icmpTrusted) { "   пинг $(N $gw.Rtt 0) мс, потери $(N $gw.LossPct 0)%" } else { '' })) $(if ($gwAlive) { 'Green' } else { 'Red' })
                $lines += L ("  интернет TCP :443   {0}/{1}   {2,5} мс  {3}{4}" -f $tcpOkN, $TARGETS.Count, (N $tcpMs 0), (Bar (100.0 * ($TARGETS.Count - $tcpOkN) / $TARGETS.Count)),
                    $(if ($tcpDead.Count) { "   нет: $($tcpDead -join ',')" } else { '' })) $(if ($tcpOkN -eq $TARGETS.Count) { 'Green' } elseif ($tcpOkN -gt 0) { 'Yellow' } else { 'Red' })
                if ($icmpTrusted) {
                    $lines += L ("  пинг     {0}/{1} целей  {2,5} мс  потери {3}%  {4}" -f $okN, $TARGETS.Count, (N $inetRtt 0), (N $inetLoss 0), (Bar $inetLoss)) $(if ($okN -eq $TARGETS.Count) { 'Green' } else { 'Yellow' })
                } else {
                    $lines += L '  пинг     не используется: на ICMP отвечает туннель, а не интернет' 'DarkGray'
                }
                $lines += L ("  dns      система {0,-8} роутер {1,-8} 1.1.1.1 {2,-8} резолвер {3,-8} ({4})" -f `
                    $(if ($dSys.Ok) { "$(N $dSys.Ms 0)мс" } else { 'НЕТ' }),
                    $(if ($dGw.Ok)  { "$(N $dGw.Ms 0)мс"  } else { 'нет' }),
                    $(if ($dPub.Ok) { "$(N $dPub.Ms 0)мс" } else { 'НЕТ' }),
                    $(if ($rsv.Ok)  { "$(N $rsv.Ms 0)мс"  } else { 'НЕТ' }), $dnsName) $(if ($dSys.Ok -and $dPub.Ok -and $rsv.Ok) { 'Green' } else { 'Red' })
                $lines += L ("  https    {0}/{1} проб  {2,5} мс  внешний IP {3} {4} {5}" -f $httpsOkN, $httpsProbed, (N $http.Ms 0), $(if ($egress) { $egress } else { '?' }), $(if ($colo) { "colo=$colo" } else { '' }), $http.Err) $(if ($httpsOkN -eq $httpsProbed) { 'Green' } elseif ($httpsOkN -gt 0) { 'Yellow' } else { 'Red' })
                if ($vpnTunnel) {
                    $lines += L ("  туннель  выход через '{0}'  шлюз {1}  сервер {2}  соединений с физ.IP: {3}" -f `
                        $exitIf, $(if ($tunGwIp) { $tunGwIp } else { '?' }), $(if ($epIp) { $epIp } else { '-' }), $(if ($null -ne $physConns) { $physConns } else { '?' })) 'Yellow'
                } elseif ($snap.VpnActive) {
                    $lines += L ("  туннель  адаптеры есть ({0}), но трафик идёт напрямую через '{1}'" -f $snap.VpnName, $exitIf) 'DarkGray'
                } else { $lines += L "  туннель  не активен, выход напрямую через '$exitIf'" 'DarkGray' }
                $lines += L ("  прочее   MTU {0}   разделитель ISP/VPN: {1}   {2}" -f `
                    $(if ($mtu -gt 0) { $mtu } else { 'н/д' }),
                    $(if ($routerDnsUsable) { 'DNS роутера' } elseif ($epIp -and $icmpTrusted) { 'пинг VPN-сервера' } elseif ($null -ne $physConns) { 'соединения с физ.IP' } else { 'нет' }),
                    $(if ($speedMbps) { "скорость $speedMbps Мбит/с" } else { '' })) 'DarkGray'
                $lines += L $rule 'DarkGray'
                $ps = -join $(foreach ($p in $pulseHist) { if ($p -eq 1) { $BLOCKS[3] } else { $BLOCKS[0] } })
                $pulseRowIdx = $lines.Count      # запоминаем, чтобы обновлять её каждую секунду
                $lines += L ("  пульс    $ps  " + $(if ($pulse.Up) { "$(N $pulse.Ms 0) мс" } else { 'НЕТ СВЯЗИ' })) $(if ($pulse.Up) { 'DarkCyan' } else { 'Red' })
                $lines += L ("  циклы    $spark") 'DarkCyan'
                $lines += L ("  ВЕРДИКТ: {0} — {1}" -f $verdict, (VTxt $verdict)) $SEVCOL[$sev]
                $lines += L ("           {0}" -f $detail) 'DarkGray'
                $lines += L $rule 'DarkGray'
                $lines += L '  последние события:' 'DarkGray'
                for ($i = 0; $i -lt 8; $i++) {
                    if ($i -lt $events.Count) {
                        $e = $events[$events.Count - 1 - $i]
                        $lines += L ("   {0:HH:mm:ss}  {1}" -f $e.Time, $e.T) $SEVCOL[$e.S]
                    } else { $lines += L '' 'Gray' }
                }
                $lines += L ('  лог: ' + $CsvPath) 'DarkGray'
                $lines += L '  Ctrl+C — стоп и отчёт' 'DarkGray'
                Write-Frame $lines
            }
        } catch {
            Add-Event ("сбой цикла: " + $_.Exception.Message) 1
        }

        $lastCycle = Get-Date
        # полный цикл сам по себе длится ~1-2 с (а при обрывах дольше из-за таймаутов),
        # поэтому досыпаем только остаток такта, а если не уложились — идём сразу дальше
        $spentTick = ((Get-Date) - $tickStart).TotalSeconds
        $sleepTick = $IntervalSeconds - $spentTick
        if ($sleepTick -gt 0) { Start-Sleep -Milliseconds ([int]($sleepTick * 1000)) }
    }
}
finally {
    if ($cur) {
        $cur.End = Get-Date
        $dur = [int]($cur.End - $cur.Start).TotalSeconds
        $dom = ($cur.Verdicts.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 1).Key
        Append-Text -Path $IncPath -Text (("[{0:yyyy-MM-dd HH:mm:ss}] {1,5} c  {2,-18} {3}  |  {4}" -f $cur.Start, $dur, $dom, (VTxt $dom), $cur.Detail) + "`r`n")
        [void]$stats.Incidents.Add([pscustomobject]@{ Start=$cur.Start; Seconds=$dur; Verdict=$dom; Detail=$cur.Detail; Sev=$cur.Sev })
    }

    try { Clear-Host } catch { }
    Write-Host ''
    Write-Host '=============== ИТОГИ НАБЛЮДЕНИЯ ===============' -ForegroundColor Cyan
    Write-Host ("  период    : {0:HH:mm:ss} - {1:HH:mm:ss}  ({2:hh\:mm\:ss})" -f $RunStart, (Get-Date), ((Get-Date) - $RunStart))
    Write-Host ("  полных проб: {0}" -f $stats.Cycles)
    if ($stats.Cycles -gt 0) { Write-Host ("  норма      : {0}%" -f [math]::Round(100.0 * $stats.OkCycles / $stats.Cycles, 1)) }
    if ($pulseTicks -gt 0) {
        Write-Host ("  пульс      : {0} тактов по {1} c, связь была {2}% времени, без связи {3} c" -f `
            $pulseTicks, $IntervalSeconds, [math]::Round(100.0 * ($pulseTicks - $pulseDownTicks) / $pulseTicks, 2), ($pulseDownTicks * $IntervalSeconds))
    }
    Write-Host ("  инцидентов : {0}" -f $stats.Incidents.Count)
    Write-Host ''

    if ($stats.Incidents.Count -gt 0) {
        $byCulprit = @{}
        foreach ($i in $stats.Incidents) {
            $k = switch -Regex ($i.Verdict) {
                '^(ROUTER|WIFI|LOCAL_ADAPTER)' { 'РОУТЕР/LAN' }
                '^LOCAL_BLOCK'                 { 'ЭТОТ КОМП' }
                '^ISP'                         { 'ПРОВАЙДЕР' }
                '^VPN'                         { 'VPN' }
                '^DNS'                         { 'DNS' }
                default                        { 'ПРОЧЕЕ' }
            }
            if (-not $byCulprit.ContainsKey($k)) { $byCulprit[$k] = 0 }
            $byCulprit[$k] += $i.Seconds
        }
        Write-Host '  ВРЕМЯ ПРОБЛЕМ ПО ВИНОВНИКАМ:' -ForegroundColor Yellow
        foreach ($k in ($byCulprit.GetEnumerator() | Sort-Object Value -Descending)) {
            Write-Host ("    {0,-12} {1,6} c   ({2} мин)" -f $k.Key, $k.Value, [math]::Round($k.Value / 60.0, 1))
        }
        Write-Host ''
        $top = ($byCulprit.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 1)
        Write-Host ("  >>> ГЛАВНЫЙ ПОДОЗРЕВАЕМЫЙ: {0}" -f $top.Key) -ForegroundColor Red
        Write-Host ''
        Write-Host '  ПОСЛЕДНИЕ ИНЦИДЕНТЫ:' -ForegroundColor Yellow
        foreach ($i in ($stats.Incidents | Select-Object -Last 15)) {
            Write-Host ("    {0:HH:mm:ss}  {1,5} c  {2,-18} {3}" -f $i.Start, $i.Seconds, $i.Verdict, (VTxt $i.Verdict)) -ForegroundColor $SEVCOL[$i.Sev]
        }
    } else {
        Write-Host '  Проблем не зафиксировано.' -ForegroundColor Green
    }

    Write-Host ''
    Write-Host ("  CSV      : {0}" -f $CsvPath) -ForegroundColor DarkGray
    Write-Host ("  Инциденты: {0}" -f $IncPath) -ForegroundColor DarkGray
    Write-Host ("  Снимки   : {0}" -f $DiagDir) -ForegroundColor DarkGray

    $rep = Join-Path $PSScriptRoot 'WTF-Report.ps1'
    if (-not $NoReport -and (Test-Path -LiteralPath $rep)) {
        try {
            $html = Join-Path $OutDir ("report_$DayTag.html")
            & $rep -Csv $CsvPath -Out $html -Quiet
            Write-Host ("  ОТЧЁТ    : {0}" -f $html) -ForegroundColor Green
            try { Start-Process $html } catch { }
        } catch { Write-Host ("  (отчёт не собрался: {0})" -f $_.Exception.Message) -ForegroundColor DarkYellow }
    }
    Write-Host ''
    if (Test-Path -LiteralPath $StopFlag) { Remove-Item -LiteralPath $StopFlag -Force -ErrorAction SilentlyContinue }
}
