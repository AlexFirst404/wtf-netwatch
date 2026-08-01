// WTF NetWatch — диагностика "какого хуя ложится интернет", один самодостаточный .exe.
//
// Собирается штатным компилятором C# из .NET Framework, который есть на любой
// Windows 10/11 — поэтому язык здесь C# 5: без интерполяции строк ($"..."),
// без ?. и без прочего синтаксиса новее. Не трогай это без нужды.
//
// Внутри одного процесса живут три вещи:
//   1) пульс      — раз в секунду проверяет, проходит ли трафик наружу;
//   2) полный цикл — раз в 15 секунд (и сразу при смене пульса) простукивает
//                    все слои сети и выносит вердикт, кто виноват;
//   3) веб-панель  — локальный сайт http://localhost:8777 с живым состоянием.
//
// Правило для встроенного HTML/JS ниже: внутри него НЕ использовать двойные
// кавычки — только одинарные. Так строка остаётся читаемой в C#.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace WtfNetWatch
{
    // ─────────────────────────────────────────────────────────────────────────
    //  Настройки
    // ─────────────────────────────────────────────────────────────────────────
    static class Cfg
    {
        public static int Port = 8777;
        public static int PulseSeconds = 1;
        public static int FullSeconds = 15;
        public static int HeavyMinutes = 5;
        public static int MtuMinutes = 20;
        public static int DiagMinMinutes = 3;
        public static bool OpenBrowser = true;
        public static string BaseDir = "";
        public static string LogDir = "";

        public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // Всё, что похоже на туннель/VPN. Запасной детектор: основной определяет
        // туннелирование по факту — через какой интерфейс реально уходит трафик.
        public const string VpnRx =
            "wireguard|wintun|tap-windows|tap-nord|nordlynx|openvpn|proton|mullvad|amnezia|warp|" +
            "cloudflare|tailscale|zerotier|hamachi|softether|expressvpn|surfshark|windscribe|psiphon|" +
            "outline|hiddify|xray|v2ray|sing-?box|sing-?tun|nekoray|nekobox|clash|hysteria|shadowsocks|" +
            "tun2socks|anyconnect|forticlient|globalprotect|pangp|checkpoint|pulse|sonicwall|zscaler|" +
            "vpn|tunnel|ppp|wan miniport";

        // Гипервизоры и прочая локальная виртуалка — не сеть и не VPN, игнорируем.
        public const string VirtRx =
            "vmware|virtualbox|hyper-v|vethernet|loopback|bluetooth|teredo|isatap|npcap|docker|wsl|" +
            "kernel debug|vbox|microsoft wi-fi direct";
    }

    class Target
    {
        public string Key; public string Tk; public string Ip; public string Label;
        public Target(string k, string t, string ip, string lb) { Key = k; Tk = t; Ip = ip; Label = lb; }
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Мелкие утилиты
    // ─────────────────────────────────────────────────────────────────────────
    static class U
    {
        public static string Num(double? v, int digits)
        {
            if (!v.HasValue) return "";
            return v.Value.ToString("F" + digits.ToString(Cfg.Inv), Cfg.Inv);
        }
        public static string Flag(bool? b)
        {
            if (!b.HasValue) return "";
            return b.Value ? "1" : "0";
        }
        public static string CsvEsc(string s)
        {
            if (s == null) return "";
            if (s.IndexOf('"') >= 0 || s.IndexOf(',') >= 0 || s.IndexOf('\n') >= 0 || s.IndexOf('\r') >= 0)
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }
        public static string Html(string s)
        {
            if (s == null) return "";
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }
        public static string Json(string s)
        {
            if (s == null) return "";
            var sb = new StringBuilder();
            foreach (char c in s)
            {
                if (c == '"') sb.Append("\\\"");
                else if (c == '\\') sb.Append("\\\\");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c < 32) sb.Append("\\u").Append(((int)c).ToString("x4", Cfg.Inv));
                else sb.Append(c);
            }
            return sb.ToString();
        }
        public static double? Median(List<double> a)
        {
            if (a == null || a.Count == 0) return null;
            var s = new List<double>(a); s.Sort();
            return s[s.Count / 2];
        }
        public static void Append(string path, string text)
        {
            for (int i = 0; i < 3; i++)
            {
                try { File.AppendAllText(path, text, new UTF8Encoding(true)); return; }
                catch (IOException) { Thread.Sleep(60); }
                catch { return; }
            }
        }
        // Кодировку консоли определяем один раз. На .NET Core кодовые страницы
        // вроде 866 доступны только после регистрации провайдера.
        static Encoding oemEnc;
        public static Encoding Oem()
        {
            if (oemEnc != null) return oemEnc;
            try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
            try { oemEnc = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage); } catch { }
            if (oemEnc == null) { try { oemEnc = Encoding.GetEncoding(866); } catch { } }
            if (oemEnc == null) oemEnc = Encoding.UTF8;
            return oemEnc;
        }

        // Запуск внешней утилиты с жёстким таймаутом: один зависший netsh
        // не должен вешать весь сторож.
        public static string Run(string exe, string args, int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                // Консольные утилиты Windows пишут в OEM-кодировке (на русской системе
                // это 866), а .NET читает поток как UTF-8 — отсюда каша вместо русского
                // текста в снимках аварий.
                psi.StandardOutputEncoding = Oem();
                psi.StandardErrorEncoding = Oem();
                using (var p = Process.Start(psi))
                {
                    var sb = new StringBuilder();
                    p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) sb.AppendLine(e.Data); };
                    p.BeginOutputReadLine();
                    if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return "(таймаут: " + exe + " " + args + ")"; }
                    return sb.ToString();
                }
            }
            catch (Exception ex) { return "(не удалось запустить " + exe + ": " + ex.Message + ")"; }
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Результаты проб
    // ─────────────────────────────────────────────────────────────────────────
    class IcmpResult { public bool Ok; public double? Rtt; public double Loss = 100; }
    class TcpResult { public bool Ok; public bool Reachable; public double? Ms; public string Err = ""; }
    class DnsResult { public bool Ok; public double? Ms; public string Err = ""; }
    class HttpResult { public bool Ok; public double? Ms; public int Status; public string Body = ""; public string Err = ""; }
    class Hop { public int Ttl; public string Ip; public long? Rtt; public string Status; }

    static class Probe
    {
        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        static extern int SendARP(int destIp, int srcIp, byte[] macAddr, ref uint macAddrLen);

        // Жив ли шлюз на канальном уровне. ARP идёт по физическому интерфейсу,
        // туннель эту запись подделать не может — в отличие от ICMP.
        public static bool? GatewayArp(string gw)
        {
            if (string.IsNullOrEmpty(gw)) return null;
            try
            {
                IPAddress ip;
                if (!IPAddress.TryParse(gw, out ip)) return null;
                int dst = BitConverter.ToInt32(ip.GetAddressBytes(), 0);
                var mac = new byte[6];
                uint len = 6;
                return SendARP(dst, 0, mac, ref len) == 0;
            }
            catch { return null; }
        }

        public static IcmpResult Icmp(string ip, int count, int timeoutMs)
        {
            var r = new IcmpResult();
            if (string.IsNullOrEmpty(ip)) return r;
            var buf = new byte[32];
            var rtts = new List<double>();
            using (var p = new Ping())
            {
                for (int i = 0; i < count; i++)
                {
                    try
                    {
                        var res = p.Send(ip, timeoutMs, buf);
                        if (res.Status == IPStatus.Success) rtts.Add(res.RoundtripTime);
                    }
                    catch { }
                }
            }
            if (rtts.Count > 0) { r.Ok = true; r.Rtt = rtts.Min(); }
            r.Loss = Math.Round(100.0 * (count - rtts.Count) / count, 1);
            return r;
        }

        public static List<Hop> Trace(string target, int maxHops, int timeoutMs)
        {
            var hops = new List<Hop>();
            if (string.IsNullOrEmpty(target)) return hops;
            var buf = new byte[32];
            using (var p = new Ping())
            {
                for (int ttl = 1; ttl <= maxHops; ttl++)
                {
                    var h = new Hop(); h.Ttl = ttl; h.Status = "Timeout";
                    try
                    {
                        var res = p.Send(target, timeoutMs, buf, new PingOptions(ttl, false));
                        h.Status = res.Status.ToString();
                        h.Rtt = res.RoundtripTime;
                        if (res.Address != null)
                        {
                            string a = res.Address.ToString();
                            if (a != "0.0.0.0" && a != "::") h.Ip = a;
                        }
                    }
                    catch { h.Status = "Error"; }
                    hops.Add(h);
                    if (h.Status == "Success") break;
                }
            }
            return hops;
        }

        public static int PathMtu(string target, int timeoutMs)
        {
            try
            {
                using (var p = new Ping())
                {
                    var opt = new PingOptions(64, true);
                    Func<int, bool> probe = delegate(int size)
                    {
                        try { return p.Send(target, timeoutMs, new byte[size], opt).Status == IPStatus.Success; }
                        catch { return false; }
                    };
                    if (!probe(1200)) return 0;   // цель режет крупные ICMP — замер недостоверен
                    int best = 1200, lo = 1200, hi = 1472;
                    while (lo <= hi)
                    {
                        int mid = (lo + hi) / 2;
                        if (probe(mid)) { best = mid; lo = mid + 1; } else hi = mid - 1;
                    }
                    return best + 28;
                }
            }
            catch { return 0; }
        }

        public static TcpResult Tcp(string ip, int port, int timeoutMs)
        {
            var o = new TcpResult();
            if (string.IsNullOrEmpty(ip)) { o.Err = "no-ip"; return o; }
            var sw = Stopwatch.StartNew();
            var c = new TcpClient();
            try
            {
                var ar = c.BeginConnect(ip, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) { o.Err = "timeout"; return o; }
                c.EndConnect(ar);
                o.Ok = true; o.Reachable = true;
            }
            catch (SocketException se)
            {
                o.Err = se.SocketErrorCode.ToString();
                // RST означает, что хост жив, просто порт закрыт — для роутера это "жив"
                if (se.SocketErrorCode == SocketError.ConnectionRefused) o.Reachable = true;
            }
            catch (Exception) { o.Err = "err"; }
            finally { sw.Stop(); o.Ms = Math.Round(sw.Elapsed.TotalMilliseconds, 1); try { c.Close(); } catch { } }
            return o;
        }

        // ПУЛЬС. Голого TCP-connect недостаточно: TUN-прокси принимает соединение
        // локально за 1 мс, ещё не зная, дойдёт ли оно наружу. Доводим до TLS —
        // корректный ServerHello приходит только с настоящего сервера.
        // Сертификат намеренно не проверяем: тут вопрос достижимости, а не доверия
        // (подмену ловит отдельная проба в полном цикле).
        public static TcpResult TlsReach(string ip, int timeoutMs)
        {
            var o = new TcpResult();
            var sw = Stopwatch.StartNew();
            TcpClient c = new TcpClient();
            SslStream ssl = null;
            try
            {
                var ar = c.BeginConnect(ip, 443, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) { o.Err = "connect-timeout"; return o; }
                c.EndConnect(ar);
                c.ReceiveTimeout = timeoutMs; c.SendTimeout = timeoutMs;
                var ns = c.GetStream();
                ns.ReadTimeout = timeoutMs; ns.WriteTimeout = timeoutMs;
                ssl = new SslStream(ns, false, delegate(object s, X509Certificate cert, X509Chain ch, SslPolicyErrors e) { return true; });
                // Протокол задаём явно: у перегрузки AuthenticateAsClient(host) в .NET Framework
                // по умолчанию SSL3/TLS1.0, а их современные серверы уже не принимают —
                // рукопожатие молча падает, и пульс показывает «связи нет» при живом интернете.
                ssl.AuthenticateAsClient(ip, null, (System.Security.Authentication.SslProtocols)3072, false);
                if (ssl.IsAuthenticated) { o.Ok = true; o.Reachable = true; } else o.Err = "no-handshake";
            }
            catch (Exception ex)
            {
                o.Err = ex.InnerException != null ? ex.InnerException.GetType().Name : "tls-fail";
            }
            finally
            {
                sw.Stop(); o.Ms = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
                if (ssl != null) { try { ssl.Dispose(); } catch { } }
                try { c.Close(); } catch { }
            }
            return o;
        }

        // Сырой DNS-запрос по UDP: мимо кэша Windows и с точным таймаутом.
        public static DnsResult Dns(string server, string name, int timeoutMs)
        {
            var o = new DnsResult();
            if (string.IsNullOrEmpty(server)) { o.Err = "no-server"; return o; }
            UdpClient udp = null;
            try
            {
                var rnd = new Random(Environment.TickCount ^ name.GetHashCode());
                int id = rnd.Next(1, 65500);
                var pkt = new List<byte>();
                pkt.Add((byte)((id >> 8) & 0xFF)); pkt.Add((byte)(id & 0xFF));
                pkt.Add(1); pkt.Add(0);      // flags: RD
                pkt.Add(0); pkt.Add(1);      // QDCOUNT
                pkt.Add(0); pkt.Add(0);
                pkt.Add(0); pkt.Add(0);
                pkt.Add(0); pkt.Add(0);
                foreach (string lbl in name.Split('.'))
                {
                    var b = Encoding.ASCII.GetBytes(lbl);
                    pkt.Add((byte)b.Length);
                    pkt.AddRange(b);
                }
                pkt.Add(0);
                pkt.Add(0); pkt.Add(1);      // QTYPE A
                pkt.Add(0); pkt.Add(1);      // QCLASS IN
                var data = pkt.ToArray();

                udp = new UdpClient();
                udp.Client.ReceiveTimeout = timeoutMs;
                udp.Client.SendTimeout = timeoutMs;
                udp.Connect(server, 53);
                var sw = Stopwatch.StartNew();
                udp.Send(data, data.Length);
                IPEndPoint ep = new IPEndPoint(IPAddress.Any, 0);
                var resp = udp.Receive(ref ep);
                sw.Stop();
                o.Ms = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
                if (resp.Length >= 12)
                {
                    int rid = (resp[0] << 8) | resp[1];
                    if (rid != id) { o.Err = "id-mismatch"; return o; }
                    int rcode = resp[3] & 0x0F;
                    int ancount = (resp[6] << 8) | resp[7];
                    if (rcode == 0 && ancount > 0) o.Ok = true;
                    else if (rcode != 0) o.Err = "rcode" + rcode.ToString(Cfg.Inv);
                    else o.Err = "empty";
                }
                else o.Err = "short";
            }
            catch (SocketException) { o.Err = "timeout"; }
            catch { o.Err = "err"; }
            finally { if (udp != null) { try { udp.Close(); } catch { } } }
            return o;
        }

        // Системный резолвер — то, что видят браузер и приложения.
        public static DnsResult SystemResolve(string name, int timeoutMs)
        {
            var o = new DnsResult();
            var sw = Stopwatch.StartNew();
            try
            {
                var ar = System.Net.Dns.BeginGetHostAddresses(name, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) { o.Err = "timeout"; return o; }
                var addr = System.Net.Dns.EndGetHostAddresses(ar);
                o.Ok = addr != null && addr.Length > 0;
                if (!o.Ok) o.Err = "no-a";
            }
            catch { o.Err = "fail"; }
            finally { sw.Stop(); o.Ms = Math.Round(sw.Elapsed.TotalMilliseconds, 1); }
            return o;
        }

        public static HttpResult Http(string url, int timeoutMs)
        {
            var o = new HttpResult();
            var sw = Stopwatch.StartNew();
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.UserAgent = "WTF-NetWatch/2.0";
                req.KeepAlive = false;
                req.AllowAutoRedirect = true;
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    o.Status = (int)resp.StatusCode;
                    using (var sr = new StreamReader(resp.GetResponseStream()))
                    {
                        var buf = new char[2048];
                        int n = sr.Read(buf, 0, buf.Length);
                        if (n > 0) o.Body = new string(buf, 0, n);
                    }
                    o.Ok = true;
                }
            }
            catch (WebException we)
            {
                o.Err = we.Status.ToString();
                if (we.Response != null)
                {
                    try { o.Status = (int)((HttpWebResponse)we.Response).StatusCode; we.Response.Close(); } catch { }
                }
                if (we.Status == WebExceptionStatus.TrustFailure ||
                    (we.InnerException != null && Regex.IsMatch(we.InnerException.Message, "trust|certificat|SSL|TLS", RegexOptions.IgnoreCase)))
                    o.Err = "TrustFailure";
            }
            catch { o.Err = "Error"; }
            finally { sw.Stop(); o.Ms = Math.Round(sw.Elapsed.TotalMilliseconds, 1); }
            return o;
        }

        // Через какой адрес ОС пойдёт наружу. UDP-сокет ничего не отправляет,
        // но ядро выбирает маршрут — так узнаём реальный выходной интерфейс.
        public static string ExitLocalIp()
        {
            try
            {
                using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    s.Connect("1.1.1.1", 65530);
                    var ep = s.LocalEndPoint as IPEndPoint;
                    if (ep != null) return ep.Address.ToString();
                }
            }
            catch { }
            return "";
        }

        // Сколько живых соединений уходит наружу прямо с физического IP.
        // Это трафик самого VPN-клиента: пока он есть, канал провайдера работает.
        public static int? PhysConnCount(string localIp)
        {
            if (string.IsNullOrEmpty(localIp)) return null;
            try
            {
                var conns = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections();
                int n = 0;
                foreach (var c in conns)
                {
                    if (c.State != TcpState.Established) continue;
                    if (c.LocalEndPoint.Address.ToString() != localIp) continue;
                    if (IsPrivate(c.RemoteEndPoint.Address.ToString())) continue;
                    n++;
                }
                return n;
            }
            catch { return null; }
        }

        public static bool IsPrivate(string ip)
        {
            return Regex.IsMatch(ip, @"^(10\.|172\.(1[6-9]|2[0-9]|3[01])\.|192\.168\.|127\.|169\.254\.|0\.|::)");
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Снимок сети
    // ─────────────────────────────────────────────────────────────────────────
    class NetSnap
    {
        public string PhysName = "", PhysDesc = "", PhysType = "", LocalIp = "", Gateway = "";
        public bool PhysUp;
        public double? LinkMbps;
        public List<string> DnsServers = new List<string>();
        public Dictionary<string, List<string>> DnsByIface = new Dictionary<string, List<string>>();
        public List<string> Tunnels = new List<string>();
        public bool TunnelAdaptersPresent;
        public string ExitIfName = "", ExitIp = "";
        public bool Tunneling;
    }

    static class Net
    {
        public static NetSnap Snapshot()
        {
            var s = new NetSnap();
            NetworkInterface[] ifs;
            try { ifs = NetworkInterface.GetAllNetworkInterfaces(); } catch { return s; }

            var phys = new List<NetworkInterface>();
            var others = new List<NetworkInterface>();
            var ipOf = new Dictionary<string, NetworkInterface>();

            foreach (var i in ifs)
            {
                if (i.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                string tag = (i.Description + " " + i.Name).ToLowerInvariant();
                if (Regex.IsMatch(tag, Cfg.VirtRx)) continue;
                if (i.OperationalStatus != OperationalStatus.Up) continue;

                string v4 = "", gw = "";
                var dns = new List<string>();
                try
                {
                    var p = i.GetIPProperties();
                    foreach (var u in p.UnicastAddresses)
                        if (u.Address.AddressFamily == AddressFamily.InterNetwork && !u.Address.ToString().StartsWith("169.254"))
                        { v4 = u.Address.ToString(); break; }
                    foreach (var g in p.GatewayAddresses)
                        if (g.Address.AddressFamily == AddressFamily.InterNetwork && g.Address.ToString() != "0.0.0.0")
                        { gw = g.Address.ToString(); break; }
                    foreach (var d in p.DnsAddresses)
                        if (d.AddressFamily == AddressFamily.InterNetwork) dns.Add(d.ToString());
                }
                catch { }
                if (v4 == "") continue;

                ipOf[v4] = i;
                if (dns.Count > 0) s.DnsByIface[i.Name] = dns;

                bool looksVpn = Regex.IsMatch(tag, Cfg.VpnRx)
                    || i.NetworkInterfaceType == NetworkInterfaceType.Tunnel
                    || i.NetworkInterfaceType == NetworkInterfaceType.Ppp;
                bool looksPhys = !looksVpn &&
                    (i.NetworkInterfaceType == NetworkInterfaceType.Ethernet
                     || i.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet
                     || i.NetworkInterfaceType == NetworkInterfaceType.FastEthernetT
                     || i.NetworkInterfaceType == NetworkInterfaceType.FastEthernetFx
                     || i.NetworkInterfaceType == NetworkInterfaceType.Wireless80211);

                if (looksPhys) phys.Add(i); else { others.Add(i); s.Tunnels.Add(i.Name); }
            }
            s.TunnelAdaptersPresent = s.Tunnels.Count > 0;

            // физический интерфейс: тот, у кого есть шлюз
            NetworkInterface pick = null;
            foreach (var i in phys)
            {
                try
                {
                    foreach (var g in i.GetIPProperties().GatewayAddresses)
                        if (g.Address.AddressFamily == AddressFamily.InterNetwork && g.Address.ToString() != "0.0.0.0")
                        { pick = i; break; }
                }
                catch { }
                if (pick != null) break;
            }
            if (pick == null && phys.Count > 0) pick = phys[0];

            if (pick != null)
            {
                s.PhysName = pick.Name; s.PhysDesc = pick.Description;
                s.PhysType = pick.NetworkInterfaceType.ToString();
                s.PhysUp = true;
                try
                {
                    var p = pick.GetIPProperties();
                    foreach (var u in p.UnicastAddresses)
                        if (u.Address.AddressFamily == AddressFamily.InterNetwork && !u.Address.ToString().StartsWith("169.254"))
                        { s.LocalIp = u.Address.ToString(); break; }
                    foreach (var g in p.GatewayAddresses)
                        if (g.Address.AddressFamily == AddressFamily.InterNetwork && g.Address.ToString() != "0.0.0.0")
                        { s.Gateway = g.Address.ToString(); break; }
                    foreach (var d in p.DnsAddresses)
                        if (d.AddressFamily == AddressFamily.InterNetwork) s.DnsServers.Add(d.ToString());
                }
                catch { }
                try { if (pick.Speed > 0) s.LinkMbps = Math.Round(pick.Speed / 1000000.0, 0); } catch { }
            }

            // Куда реально уходит трафик: определяем по исходящему адресу, а не по
            // названию адаптера — названий VPN-клиентов сотни, все не перечислить.
            s.ExitIp = Probe.ExitLocalIp();
            if (s.ExitIp != "")
            {
                NetworkInterface ex;
                if (ipOf.TryGetValue(s.ExitIp, out ex)) s.ExitIfName = ex.Name;
                if (s.LocalIp != "" && s.ExitIp != s.LocalIp) s.Tunneling = true;
            }
            return s;
        }

        // Таблицу маршрутов читаем через route print: вывод числовой, от локали не зависит.
        // Нужны две вещи: шлюз туннеля и /32-маршрут до VPN-сервера через физический шлюз
        // (по нему можно пинговать сервер МИМО туннеля — это и разделяет ISP и VPN).
        public static void RouteFacts(string physGw, out string tunGw, out string vpnEndpoint)
        {
            tunGw = ""; vpnEndpoint = "";
            string txt = U.Run("route.exe", "print -4", 6000);
            if (string.IsNullOrEmpty(txt)) return;
            var rx = new Regex(@"^\s*(\d+\.\d+\.\d+\.\d+)\s+(\d+\.\d+\.\d+\.\d+)\s+(\S+)\s+(\d+\.\d+\.\d+\.\d+)\s+(\d+)", RegexOptions.Multiline);
            foreach (Match m in rx.Matches(txt))
            {
                string dest = m.Groups[1].Value, mask = m.Groups[2].Value, gw = m.Groups[3].Value;
                if (dest == "0.0.0.0" && mask == "0.0.0.0")
                {
                    if (tunGw == "" && gw != "0.0.0.0" && gw != physGw) tunGw = gw;
                }
                else if (mask == "255.255.255.255" && gw == physGw && dest != physGw)
                {
                    if (vpnEndpoint == "") vpnEndpoint = dest;
                }
            }
        }

        public static void Wifi(out string ssid, out string bssid, out int? signal)
        {
            ssid = ""; bssid = ""; signal = null;
            try
            {
                string txt = U.Run("netsh.exe", "wlan show interfaces", 4000);
                if (string.IsNullOrEmpty(txt)) return;
                var m = Regex.Match(txt, @"(?im)^\s*BSSID[^:]*:\s*([0-9a-fA-F]{2}(?::[0-9a-fA-F]{2}){5})");
                if (m.Success) bssid = m.Groups[1].Value.ToLowerInvariant();
                m = Regex.Match(txt, @"(?im)^\s*SSID[^:]*:\s*(\S.*?)\s*$");
                if (m.Success) ssid = m.Groups[1].Value.Trim();
                m = Regex.Match(txt, @"(\d{1,3})\s*%");
                if (m.Success) { int v; if (int.TryParse(m.Groups[1].Value, out v)) signal = v; }
            }
            catch { }
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Вердикты
    // ─────────────────────────────────────────────────────────────────────────
    class VInfo
    {
        public int Sev; public string Text; public string Fix;
        public VInfo(int s, string t, string f) { Sev = s; Text = t; Fix = f; }
    }

    static class Verdicts
    {
        public static readonly Dictionary<string, VInfo> All = new Dictionary<string, VInfo>(StringComparer.Ordinal);

        static Verdicts()
        {
            Add("OK", 0, "всё работает", "");
            Add("GAP", 0, "пропуск (компьютер спал)", "");
            Add("LOCAL_ADAPTER_DOWN", 3, "адаптер лёг — Wi-Fi или кабель отвалился на самом компе",
                "Драйвер сетевой карты или энергосбережение. Диспетчер устройств → адаптер → Управление электропитанием → снять «Разрешить отключение этого устройства».");
            Add("WIFI_WEAK", 3, "Wi-Fi: сигнал в пол, роутер не отвечает",
                "Слабый сигнал. Ближе к роутеру, сменить канал или диапазон. Если в отчёте несколько BSSID — виноват роуминг между точками.");
            Add("ROUTER_LAN", 3, "роутер не отвечает по локальной сети",
                "Роутер. Перезагрузить, обновить прошивку, проверить перегрев. Если по кабелю проблем нет, а по Wi-Fi есть — виноват радиомодуль роутера.");
            Add("ISP_LASTMILE", 3, "провайдер — роутер жив, канал за ним мёртв",
                "Провайдер, последняя миля. Железный аргумент для техподдержки: роутер отвечает, а дальше глухо. Показывай время инцидента и файлы из logs\\diag.");
            Add("ISP_UPSTREAM", 3, "провайдер — роутер жив, наружу ничего не проходит",
                "Провайдер выше по сети. Заявка в поддержку — в logs\\diag лежат трассировки, там видно, на каком узле всё умирает.");
            Add("VPN_DOWN", 3, "VPN — канал провайдера цел, туннель не пускает",
                "Канал провайдера в этот момент работал, а туннель наружу не пускал — виноват VPN: сервер, ключи или клиент. Смени сервер или протокол.");
            Add("VPN_CLIENT_DOWN", 3, "VPN-клиент — не отвечает даже собственный шлюз туннеля",
                "Сам VPN-клиент завис или перезапускался. Проверь его автозапуск и логи.");
            Add("VPN_SUSPECT", 3, "VPN (вероятно) — трафик в туннеле, сквозного обмена нет",
                "Отключи VPN и проверь — если инет появился, вопрос закрыт.");
            Add("LOCAL_BLOCK", 3, "этот компьютер — роутер в интернете, а комп нет",
                "Смотри файрвол, антивирус с сетевым экраном, VPN-килсвитч.");
            Add("ISP_PARTIAL", 2, "провайдер — часть направлений недоступна",
                "Проблемы маршрутизации. Обычно чинится само, но время фиксируй.");
            Add("VPN_PARTIAL", 2, "VPN — часть направлений недоступна",
                "VPN-сервер частично теряет маршруты. Смени локацию сервера.");
            Add("DNS_ROUTER", 2, "DNS роутера не отвечает (публичный работает)",
                "DNS-релей роутера. Пропиши в Windows напрямую 1.1.1.1 и 8.8.8.8 вместо «получить автоматически».");
            Add("DNS_SYSTEM", 2, "системный резолвер не работает (публичный отвечает)",
                "Резолвер, который выдала система (часто его подменяет VPN). Пропиши DNS вручную или проверь настройки VPN-клиента.");
            Add("DNS_UPSTREAM", 2, "DNS не работает нигде",
                "Похоже на фильтрацию. Попробуй DNS-over-HTTPS в браузере.");
            Add("TLS_MITM", 2, "TLS не проходит — подмена сертификата или прокси",
                "Между тобой и сайтом кто-то влез: антивирус с проверкой HTTPS, корпоративный прокси или кривой VPN.");
            Add("VPN_MTU", 2, "MTU мал — соединения есть, страницы не грузятся",
                "Классика: соединения устанавливаются, страницы висят. Уменьши MTU на туннельном интерфейсе (1420 → 1380 → 1280).");
            Add("HTTP_BLOCKED", 2, "TCP проходит, а HTTPS — нет",
                "Обычно это MTU, антивирус с проверкой трафика или прокси, который принимает соединение и не может отдать данные.");
            Add("ROUTER_LOSS", 1, "потери до роутера", "Помехи Wi-Fi или битый кабель. Проверь по кабелю, смени канал.");
            Add("VPN_LOSS", 1, "потери в туннеле VPN", "Перегружен VPN-сервер, смени локацию.");
            Add("ISP_LOSS", 1, "потери у провайдера", "Повод для заявки.");
            Add("ROUTER_SLOW", 1, "роутер тормозит", "Перегрев, много клиентов, торренты, слабое железо.");
            Add("VPN_SLOW", 1, "VPN тормозит", "VPN-сервер перегружен. Смени локацию или протокол.");
            Add("ISP_SLOW", 1, "провайдер тормозит", "Канал провайдера перегружен (классика вечернего часа пик).");
            Add("HTTP_SLOW", 1, "HTTPS отвечает медленно", "Обычно следствие потерь или перегруза канала.");
            Add("VPN_FLAP", 1, "VPN переподключился (сменился внешний IP)",
                "Каждый разрыв туннеля рвёт все открытые соединения — это и есть «моргания».");
            Add("VPN_FLAKY", 1, "VPN — рвутся одиночные соединения",
                "Выглядит как «сайт не открылся, обновил — заработало». Обычно перегружен VPN-сервер или клиент не тянет число соединений.");
            Add("ISP_FLAKY", 1, "провайдер — рвутся одиночные соединения",
                "Потери пакетов на этапе установки связи. Проверь кабель и Wi-Fi, а если по кабелю чисто — это к провайдеру.");
        }

        static void Add(string k, int sev, string text, string fix) { All[k] = new VInfo(sev, text, fix); }

        public static int Sev(string v) { VInfo i; return All.TryGetValue(v, out i) ? i.Sev : 2; }
        public static string Text(string v) { VInfo i; return All.TryGetValue(v, out i) ? i.Text : v; }
        public static string Fix(string v) { VInfo i; return All.TryGetValue(v, out i) ? i.Fix : ""; }

        public static string Culprit(string v)
        {
            if (Regex.IsMatch(v, "^(ROUTER|WIFI|LOCAL_ADAPTER)")) return "Роутер / локальная сеть";
            if (v.StartsWith("LOCAL_BLOCK")) return "Этот компьютер";
            if (v.StartsWith("ISP")) return "Провайдер";
            if (v.StartsWith("VPN")) return "VPN";
            if (v.StartsWith("DNS")) return "DNS";
            if (Regex.IsMatch(v, "^(TLS|HTTP)")) return "Прокси / MTU / TLS";
            return "Прочее";
        }

        public static string CulpritColor(string name)
        {
            switch (name)
            {
                case "Роутер / локальная сеть": return "#e0803c";
                case "Провайдер": return "#d8434f";
                case "VPN": return "#8b5cf6";
                case "DNS": return "#eab308";
                case "Прокси / MTU / TLS": return "#0ea5e9";
                case "Этот компьютер": return "#ec4899";
            }
            return "#94a3b8";
        }
    }
}
