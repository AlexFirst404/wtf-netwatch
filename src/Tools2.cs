// Расширенные инструменты: подробная проверка сайта, трассировка с разбором
// узлов, тест стабильности пинга и замер скорости с проверкой на буферизацию.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace WtfNetWatch
{
    // ── Подробности проверки сайта: всё, что удалось узнать по пути
    class SiteDetail
    {
        public SiteResult Basic = new SiteResult();
        public List<string> AllIps = new List<string>();
        public string TlsProtocol = "", TlsCipher = "";
        public string CertSubject = "", CertIssuer = "";
        public DateTime? CertUntil;
        public bool CertValid;
        public string CertProblem = "";
        public List<string> Redirects = new List<string>();
        public string Server = "", ContentType = "";
        public long ContentLength = -1;
        public string FinalUrl = "";
    }

    // ── Один узел на пути до цели
    class PathNode
    {
        public int Hop;
        public string Ip = "";
        public double? Rtt;
        public string Role = "";      // этот компьютер / роутер / туннель / провайдер / интернет
        public string Note = "";
        public bool Responds = true;
    }

    // ── Результат теста стабильности
    class StabilityResult
    {
        public int Sent, Received;
        public double Min, Avg, Max, Jitter, P95;
        public double LossPct;
        public string Verdict = "";
        public string Advice = "";
        public List<double> Samples = new List<double>();
        public string Target = "";
        public string Method = "";
    }

    // ── Результат замера скорости
    class SpeedResult
    {
        public double Mbps;
        public double IdleLatency, LoadedLatency;
        public double Bufferbloat => LoadedLatency - IdleLatency;
        public long Bytes;
        public double Seconds;
        public List<double> Samples = new List<double>();   // мгновенная скорость
        public string Verdict = "";
    }

    static class Tools2
    {
        // ─────────────────────────────────────────────────────────────────────
        //  Подробная проверка сайта
        // ─────────────────────────────────────────────────────────────────────
        public static SiteDetail CheckSiteDetailed(string url, int timeoutMs)
        {
            var d = new SiteDetail();
            d.Basic = Tools.CheckSite(url, timeoutMs);
            d.FinalUrl = d.Basic.Url;
            try
            {
                var uri = new Uri(d.Basic.Url);

                // все адреса, а не только выбранный: полезно, когда часть отвечает
                try
                {
                    var ar = System.Net.Dns.BeginGetHostAddresses(uri.Host, null, null);
                    if (ar.AsyncWaitHandle.WaitOne(Math.Min(4000, timeoutMs)))
                        foreach (var a in System.Net.Dns.EndGetHostAddresses(ar))
                            d.AllIps.Add(a.ToString());
                }
                catch { }

                if (uri.Scheme == "https") ReadTls(uri, timeoutMs, d);
                ReadHttp(d.Basic.Url, timeoutMs, d);
            }
            catch { }
            return d;
        }

        static void ReadTls(Uri uri, int timeoutMs, SiteDetail d)
        {
            try
            {
                using var tcp = new TcpClient();
                var ar = tcp.BeginConnect(uri.Host, uri.IsDefaultPort ? 443 : uri.Port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return;
                tcp.EndConnect(ar);
                tcp.ReceiveTimeout = timeoutMs; tcp.SendTimeout = timeoutMs;

                X509Certificate2 cert = null;
                bool valid = false; string problem = "";
                var ns = tcp.GetStream(); ns.ReadTimeout = timeoutMs; ns.WriteTimeout = timeoutMs;
                using var ssl = new SslStream(ns, false, (o, c, ch, errors) =>
                {
                    if (c != null) cert = new X509Certificate2(c);
                    valid = errors == SslPolicyErrors.None;
                    if (!valid) problem = errors.ToString();
                    return true;   // проверяем, но не рвём — нам нужен сам факт
                });
                ssl.AuthenticateAsClient(uri.Host, null, SslProtocols.Tls12 | SslProtocols.Tls13, false);

                d.TlsProtocol = ssl.SslProtocol.ToString().Replace("Tls", "TLS ").Replace("12", "1.2").Replace("13", "1.3");
                try { d.TlsCipher = ssl.NegotiatedCipherSuite.ToString(); } catch { }
                d.CertValid = valid;
                d.CertProblem = problem;
                if (cert != null)
                {
                    d.CertSubject = Short(cert.Subject);
                    d.CertIssuer = Short(cert.Issuer);
                    d.CertUntil = cert.NotAfter;
                }
            }
            catch { }
        }

        static string Short(string dn)
        {
            if (string.IsNullOrEmpty(dn)) return "";
            var m = Regex.Match(dn, @"CN=([^,]+)");
            if (m.Success) return m.Groups[1].Value.Trim();
            var o = Regex.Match(dn, @"O=([^,]+)");
            return o.Success ? o.Groups[1].Value.Trim() : dn;
        }

        static void ReadHttp(string url, int timeoutMs, SiteDetail d)
        {
            string current = url;
            for (int i = 0; i < 6; i++)
            {
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(current);
                    req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs;
                    req.UserAgent = "WTF-NetWatch/4.0";
                    req.KeepAlive = false;
                    req.AllowAutoRedirect = false;   // ловим цепочку вручную
                    HttpWebResponse resp = null;
                    try { resp = (HttpWebResponse)req.GetResponse(); }
                    catch (WebException we) { resp = we.Response as HttpWebResponse; if (resp == null) return; }

                    using (resp)
                    {
                        int code = (int)resp.StatusCode;
                        d.Server = resp.Headers["Server"] ?? d.Server;
                        d.ContentType = resp.ContentType ?? d.ContentType;
                        if (resp.ContentLength > 0) d.ContentLength = resp.ContentLength;
                        string loc = resp.Headers["Location"];
                        if (code >= 300 && code < 400 && !string.IsNullOrEmpty(loc))
                        {
                            var next = new Uri(new Uri(current), loc).ToString();
                            d.Redirects.Add(code + " → " + next);
                            current = next;
                            continue;
                        }
                        d.FinalUrl = current;
                        return;
                    }
                }
                catch { return; }
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Узлы на пути: кто есть кто
        // ─────────────────────────────────────────────────────────────────────
        public static List<PathNode> PathTo(string target, int maxHops)
        {
            var list = new List<PathNode>();
            string gw = "", localIp = "", tunGw = "", exitIf = "";
            bool tunneling = false;
            lock (Store.Lock)
            {
                if (Store.Rows.Count > 0)
                {
                    var r = Store.Rows[^1];
                    gw = r.GwIp; localIp = r.LocalIp; tunGw = r.TunGwIp;
                    tunneling = r.VpnTunnel; exitIf = r.ExitIf;
                }
            }

            list.Add(new PathNode
            {
                Hop = 0,
                Ip = localIp,
                Role = "этот компьютер",
                Note = tunneling ? "трафик уходит в туннель «" + exitIf + "»" : "выход напрямую"
            });

            var hops = Probe.Trace(target, maxHops, 900);
            int n = 1;
            foreach (var h in hops)
            {
                var node = new PathNode { Hop = n++, Rtt = h.Rtt, Responds = h.Ip != null };
                node.Ip = h.Ip ?? "не ответил";
                if (h.Ip != null)
                {
                    if (h.Ip == gw) { node.Role = "твой роутер"; node.Note = "домашняя сеть"; }
                    else if (h.Ip == tunGw) { node.Role = "шлюз туннеля"; node.Note = "внутри VPN"; }
                    else if (Probe.IsPrivate(h.Ip))
                    { node.Role = "внутренний узел"; node.Note = "серый адрес — оборудование провайдера или туннеля"; }
                    else if (node.Hop <= 3 && !tunneling)
                    { node.Role = "узел провайдера"; node.Note = "первые хопы после роутера — это его сеть"; }
                    else node.Role = "магистраль";
                    if (h.Status == "Success") { node.Role = "цель"; node.Note = target; }
                }
                else node.Note = "узел скрыт (не отвечает на ICMP) — это нормально";
                list.Add(node);
            }
            return list;
        }

        // Текущее окружение: с кем компьютер связан прямо сейчас
        public static List<PathNode> CurrentNodes()
        {
            var list = new List<PathNode>();
            Sample r = null;
            lock (Store.Lock) if (Store.Rows.Count > 0) r = Store.Rows[^1];
            if (r == null) return list;

            list.Add(new PathNode { Hop = 0, Ip = r.LocalIp, Role = "этот компьютер", Note = r.Iface + " · " + r.IfaceType });
            if (r.GwIp != "")
                list.Add(new PathNode
                {
                    Hop = 1, Ip = r.GwIp, Role = "роутер",
                    Note = (r.GwAlive ?? false) ? "отвечает · проверка " + r.GwSrc : "НЕ ОТВЕЧАЕТ",
                    Responds = r.GwAlive ?? false, Rtt = r.GwRtt
                });
            if (r.Hop2Ip != "")
                list.Add(new PathNode { Hop = 2, Ip = r.Hop2Ip, Role = "первый узел провайдера", Note = "за ним начинается сеть оператора", Rtt = r.Hop2Rtt });
            if (r.VpnTunnel)
            {
                if (r.TunGwIp != "")
                    list.Add(new PathNode { Hop = 3, Ip = r.TunGwIp, Role = "шлюз туннеля", Note = "интерфейс " + r.ExitIf, Rtt = r.TunGwRtt });
                if (r.EpIp != "")
                    list.Add(new PathNode { Hop = 4, Ip = r.EpIp, Role = "сервер VPN", Note = "доступен мимо туннеля — по нему отличаем провайдера от VPN", Rtt = r.EpRtt });
            }
            if (r.DnsSysIp != "")
                list.Add(new PathNode { Hop = 5, Ip = r.DnsSysIp, Role = "DNS-сервер", Note = r.ResolverOk ? "имена резолвятся" : "НЕ РЕЗОЛВИТ", Responds = r.ResolverOk });
            if (r.EgressIp != "")
                list.Add(new PathNode
                {
                    Hop = 6, Ip = r.EgressIp, Role = "как тебя видит интернет",
                    Note = r.Colo != "" ? "точка входа " + r.Colo : ""
                });
            return list;
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Стабильность отклика
        // ─────────────────────────────────────────────────────────────────────
        public static StabilityResult Stability(string target, int count, bool useIcmp, Action<int, int> progress)
        {
            var r = new StabilityResult { Target = target, Sent = count };
            r.Method = useIcmp ? "ICMP-пинг" : "TCP+TLS до :443";
            for (int i = 0; i < count; i++)
            {
                double? ms = null;
                if (useIcmp)
                {
                    var p = Probe.Icmp(target, 1, 1500);
                    if (p.Ok) ms = p.Rtt;
                }
                else
                {
                    var t = Probe.TlsReach(target, 2500);
                    if (t.Ok) ms = t.Ms;
                }
                if (ms.HasValue) { r.Received++; r.Samples.Add(ms.Value); }
                if (progress != null) progress(i + 1, count);
                Thread.Sleep(120);
            }
            if (r.Samples.Count > 0)
            {
                var s = r.Samples.OrderBy(x => x).ToList();
                r.Min = s[0]; r.Max = s[^1]; r.Avg = Math.Round(r.Samples.Average(), 1);
                r.P95 = s[(int)Math.Floor(0.95 * (s.Count - 1))];
                double sum = 0;
                for (int i = 1; i < r.Samples.Count; i++) sum += Math.Abs(r.Samples[i] - r.Samples[i - 1]);
                r.Jitter = r.Samples.Count > 1 ? Math.Round(sum / (r.Samples.Count - 1), 1) : 0;
            }
            r.LossPct = Math.Round(100.0 * (r.Sent - r.Received) / Math.Max(1, r.Sent), 1);

            // Вердикт по совокупности: важны и потери, и разброс, а не только среднее
            if (r.Received == 0) { r.Verdict = "СВЯЗИ НЕТ"; r.Advice = "Ни один пакет не вернулся."; }
            else if (r.LossPct >= 10)
            { r.Verdict = "ПЛОХО: потери " + r.LossPct + "%"; r.Advice = "Потери рвут соединения. Проверь кабель и Wi-Fi, потом — к провайдеру."; }
            else if (r.Jitter > 150)
            { r.Verdict = "НЕСТАБИЛЬНО: разброс " + r.Jitter + " мс"; r.Advice = "Отклик скачет. В играх и звонках это заметно сильнее, чем высокий пинг."; }
            else if (r.Avg > 300)
            { r.Verdict = "МЕДЛЕННО: в среднем " + r.Avg + " мс"; r.Advice = "Высокая задержка. Если идёт через VPN — попробуй сервер ближе."; }
            else if (r.Jitter > 50)
            { r.Verdict = "ПРИЕМЛЕМО, но разброс " + r.Jitter + " мс"; r.Advice = "Связь рабочая, но не идеально ровная."; }
            else { r.Verdict = "СТАБИЛЬНО"; r.Advice = "Потерь нет, разброс небольшой."; }
            return r;
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Замер скорости с проверкой задержки под нагрузкой
        // ─────────────────────────────────────────────────────────────────────
        public static SpeedResult SpeedTest(int seconds, Action<double, double> progress)
        {
            var res = new SpeedResult();

            // 1. задержка на холостом ходу
            var idle = new List<double>();
            for (int i = 0; i < 4; i++)
            {
                var t = Probe.TlsReach("1.1.1.1", 2000);
                if (t.Ok && t.Ms.HasValue) idle.Add(t.Ms.Value);
            }
            res.IdleLatency = idle.Count > 0 ? Math.Round(idle.Average(), 0) : 0;

            // 2. качаем и параллельно меряем задержку — так видно буферизацию
            var loaded = new List<double>();
            var stop = new ManualResetEventSlim(false);
            var probe = new Thread(() =>
            {
                while (!stop.IsSet)
                {
                    var t = Probe.TlsReach("1.1.1.1", 3000);
                    if (t.Ok && t.Ms.HasValue) lock (loaded) loaded.Add(t.Ms.Value);
                    Thread.Sleep(300);
                }
            })
            { IsBackground = true };

            var sw = Stopwatch.StartNew();
            long total = 0;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(
                    "https://speed.cloudflare.com/__down?bytes=" + (200 * 1024 * 1024).ToString(Cfg.Inv));
                req.Timeout = 15000; req.ReadWriteTimeout = 15000;
                req.UserAgent = "WTF-NetWatch/4.0"; req.KeepAlive = false;
                using var resp = (HttpWebResponse)req.GetResponse();
                using var st = resp.GetResponseStream();
                probe.Start();
                var buf = new byte[131072];
                double lastTick = 0; long lastBytes = 0;
                while (sw.Elapsed.TotalSeconds < seconds)
                {
                    int n = st.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    total += n;
                    double el = sw.Elapsed.TotalSeconds;
                    if (el - lastTick >= 0.35)
                    {
                        double inst = (total - lastBytes) * 8.0 / (el - lastTick) / 1e6;
                        res.Samples.Add(Math.Round(inst, 2));
                        lastTick = el; lastBytes = total;
                        if (progress != null) progress(el / seconds, inst);
                    }
                }
            }
            catch { }
            finally { stop.Set(); sw.Stop(); }

            res.Bytes = total;
            res.Seconds = Math.Round(sw.Elapsed.TotalSeconds, 2);
            res.Mbps = res.Seconds > 0 ? Math.Round(total * 8.0 / res.Seconds / 1e6, 2) : 0;
            lock (loaded) res.LoadedLatency = loaded.Count > 0 ? Math.Round(loaded.Average(), 0) : 0;

            double bloat = res.Bufferbloat;
            if (res.Mbps <= 0) res.Verdict = "Замер не удался — скачать не получилось.";
            else if (bloat > 300) res.Verdict = "Скорость есть, но под нагрузкой задержка растёт на " + bloat + " мс — это буферизация. Во время загрузок всё будет тормозить.";
            else if (bloat > 100) res.Verdict = "Под нагрузкой задержка подрастает на " + bloat + " мс. Терпимо, но заметно в играх и звонках.";
            else res.Verdict = "Канал держит нагрузку ровно — задержка почти не меняется.";
            return res;
        }
    }
}
