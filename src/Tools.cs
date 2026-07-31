// Инструменты «по кнопке»: проверка сайта, замер скорости, трассировка,
// сбор диагностики в один файл. Всё синхронное — вызывается из фоновых потоков UI.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace WtfNetWatch
{
    // Разложенная по этапам проверка сайта: видно, ЧТО именно тормозит или падает —
    // резолвинг имени, установка соединения, TLS или уже сам ответ сервера.
    class SiteResult
    {
        public string Url = "";
        public string Host = "";
        public bool Ok;
        public string Stage = "";        // на каком этапе умерло
        public string Error = "";
        public int Status;
        public double? DnsMs, ConnectMs, TlsMs, TtfbMs, TotalMs;
        public string Ip = "";
        public DateTime At;

        public string Summary()
        {
            if (Ok) return "OK " + Status + " · " + (TotalMs.HasValue ? ((int)TotalMs.Value) + " мс" : "");
            return "ОШИБКА на этапе «" + Stage + "»: " + Error;
        }
    }

    static class Tools
    {
        public static SiteResult CheckSite(string url, int timeoutMs)
        {
            var r = new SiteResult();
            r.At = DateTime.Now;
            r.Url = url;
            var total = Stopwatch.StartNew();
            try
            {
                if (url.IndexOf("://", StringComparison.Ordinal) < 0) url = "https://" + url;
                r.Url = url;
                Uri uri;
                if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) { r.Stage = "адрес"; r.Error = "не разобрал адрес"; return r; }
                r.Host = uri.Host;
                bool https = uri.Scheme == "https";
                int port = uri.IsDefaultPort ? (https ? 443 : 80) : uri.Port;

                // 1. DNS
                var sw = Stopwatch.StartNew();
                IPAddress[] addrs;
                try
                {
                    var ar = System.Net.Dns.BeginGetHostAddresses(uri.Host, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) { r.Stage = "DNS"; r.Error = "таймаут резолвинга"; return r; }
                    addrs = System.Net.Dns.EndGetHostAddresses(ar);
                }
                catch (Exception ex) { r.Stage = "DNS"; r.Error = ex.Message; return r; }
                sw.Stop(); r.DnsMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
                var v4 = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs.FirstOrDefault();
                if (v4 == null) { r.Stage = "DNS"; r.Error = "имя не разрешилось"; return r; }
                r.Ip = v4.ToString();

                // 2. TCP
                sw = Stopwatch.StartNew();
                using (var tcp = new TcpClient())
                {
                    var ar = tcp.BeginConnect(v4, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) { r.Stage = "соединение"; r.Error = "таймаут подключения к " + r.Ip + ":" + port; return r; }
                    try { tcp.EndConnect(ar); }
                    catch (Exception ex) { r.Stage = "соединение"; r.Error = ex.Message; return r; }
                    sw.Stop(); r.ConnectMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1);

                    // 3. TLS
                    if (https)
                    {
                        sw = Stopwatch.StartNew();
                        try
                        {
                            tcp.ReceiveTimeout = timeoutMs; tcp.SendTimeout = timeoutMs;
                            var ns = tcp.GetStream(); ns.ReadTimeout = timeoutMs; ns.WriteTimeout = timeoutMs;
                            using (var ssl = new System.Net.Security.SslStream(ns, false,
                                delegate(object o, System.Security.Cryptography.X509Certificates.X509Certificate c,
                                         System.Security.Cryptography.X509Certificates.X509Chain ch,
                                         System.Net.Security.SslPolicyErrors e) { return true; }))
                            {
                                ssl.AuthenticateAsClient(uri.Host, null, (System.Security.Authentication.SslProtocols)3072, false);
                            }
                        }
                        catch (Exception ex)
                        {
                            r.Stage = "TLS";
                            r.Error = ex.InnerException != null ? ex.InnerException.Message : ex.Message;
                            return r;
                        }
                        sw.Stop(); r.TlsMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
                    }
                }

                // 4. HTTP — отдельным запросом, чтобы получить честный код ответа
                sw = Stopwatch.StartNew();
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs;
                    req.UserAgent = "WTF-NetWatch/3.0";
                    req.KeepAlive = false;
                    req.AllowAutoRedirect = true;
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    {
                        r.Status = (int)resp.StatusCode;
                        using (var st = resp.GetResponseStream())
                        {
                            var buf = new byte[4096];
                            st.Read(buf, 0, buf.Length);
                        }
                    }
                    r.Ok = true;
                }
                catch (WebException we)
                {
                    if (we.Response is HttpWebResponse)
                    {
                        r.Status = (int)((HttpWebResponse)we.Response).StatusCode;
                        // сервер ответил — сайт доступен, просто код не 200
                        r.Ok = r.Status > 0 && r.Status < 500;
                        try { we.Response.Close(); } catch { }
                        if (!r.Ok) { r.Stage = "ответ"; r.Error = "сервер вернул " + r.Status; }
                    }
                    else { r.Stage = "ответ"; r.Error = we.Status.ToString(); }
                }
                catch (Exception ex) { r.Stage = "ответ"; r.Error = ex.Message; }
                sw.Stop(); r.TtfbMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
            }
            catch (Exception ex) { r.Stage = "общий"; r.Error = ex.Message; }
            finally { total.Stop(); r.TotalMs = Math.Round(total.Elapsed.TotalMilliseconds, 1); }
            return r;
        }

        // Скорость скачивания. Тянем поток и меряем — с ограничением по времени,
        // чтобы на медленном канале не висеть бесконечно.
        public static double? DownloadMbps(int bytes, int timeoutMs)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(
                    "https://speed.cloudflare.com/__down?bytes=" + bytes.ToString(Cfg.Inv));
                req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs;
                req.UserAgent = "WTF-NetWatch/3.0"; req.KeepAlive = false;
                var sw = Stopwatch.StartNew();
                long total = 0;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var st = resp.GetResponseStream())
                {
                    var buf = new byte[65536];
                    while (true)
                    {
                        int n = st.Read(buf, 0, buf.Length);
                        if (n <= 0) break;
                        total += n;
                        if (sw.Elapsed.TotalMilliseconds > timeoutMs) break;
                    }
                }
                sw.Stop();
                if (total <= 0 || sw.Elapsed.TotalSeconds <= 0) return null;
                return Math.Round(total * 8.0 / sw.Elapsed.TotalSeconds / 1000000.0, 2);
            }
            catch { return null; }
        }

        public static string TraceText(string target, int maxHops)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Трассировка до " + target);
            sb.AppendLine();
            foreach (var h in Probe.Trace(target, maxHops, 900))
            {
                sb.AppendLine(string.Format(Cfg.Inv, "{0,3}.  {1,-16} {2,6} мс   {3}",
                    h.Ttl, h.Ip == null ? "*" : h.Ip,
                    h.Rtt.HasValue ? h.Rtt.Value.ToString(Cfg.Inv) : "—", h.Status));
            }
            return sb.ToString();
        }

        // Один файл со всем, что нужно техподдержке.
        public static string ExportDiagnostics()
        {
            string file = Path.Combine(Cfg.LogDir,
                "diagnostics_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", Cfg.Inv) + ".txt");
            var sb = new StringBuilder();
            sb.AppendLine("═══ WTF NetWatch — диагностика ═══");
            sb.AppendLine("Собрано: " + DateTime.Now.ToString("dd.MM.yyyy HH:mm:ss", Cfg.Inv));
            sb.AppendLine("Версия:  " + App.Version);
            sb.AppendLine();

            lock (Store.Lock)
            {
                sb.AppendLine("── Итоги наблюдения ──");
                sb.AppendLine("Полных замеров: " + Store.Rows.Count);
                sb.AppendLine("Тактов пульса:  " + Store.PulseTicks + ", из них без связи: " + Store.PulseDownTicks);
                if (Store.PulseTicks > 0)
                    sb.AppendLine("Связь была:     " +
                        Math.Round(100.0 * (Store.PulseTicks - Store.PulseDownTicks) / Store.PulseTicks, 2).ToString("0.##", Cfg.Inv) + "%");
                sb.AppendLine("Инцидентов:     " + Store.Incidents.Count);
                sb.AppendLine();

                if (Store.Rows.Count > 0)
                {
                    var last = Store.Rows[Store.Rows.Count - 1];
                    sb.AppendLine("── Подключение ──");
                    sb.AppendLine("Адаптер:   " + last.Iface + " [" + last.IfaceType + "]  IP " + last.LocalIp);
                    sb.AppendLine("Роутер:    " + last.GwIp + " (проверка: " + last.GwSrc + ")");
                    sb.AppendLine("Провайдер: первый узел " + (last.Hop2Ip == "" ? "не определён" : last.Hop2Ip));
                    sb.AppendLine("Туннель:   " + (last.VpnTunnel ? "да, через " + last.ExitIf : "нет") + "  адаптеры: " + last.VpnName);
                    sb.AppendLine("Внешний:   " + last.EgressIp + " colo=" + last.Colo);
                    sb.AppendLine("MTU:       " + (last.Mtu > 0 ? last.Mtu.ToString(Cfg.Inv) : "н/д"));
                    sb.AppendLine("Пинг ICMP: " + (last.IcmpTrusted ? "правдоподобен" : "врёт (отвечает туннель) — в вердикте не учитывается"));
                    sb.AppendLine();
                }

                if (Store.Incidents.Count > 0)
                {
                    sb.AppendLine("── Инциденты ──");
                    foreach (var i in Store.Incidents)
                    {
                        string dom = i.Verdict; int best = -1;
                        foreach (var kv in i.Mix) if (kv.Value > best) { best = kv.Value; dom = kv.Key; }
                        sb.AppendLine(string.Format(Cfg.Inv, "[{0:dd.MM HH:mm:ss}] {1,5} c  {2,-18} {3}",
                            i.Start, i.Seconds, dom, Verdicts.Text(dom)));
                        if (i.Detail != "") sb.AppendLine("             " + i.Detail);
                    }
                    sb.AppendLine();
                }
            }

            sb.AppendLine("── Трассировки ──");
            sb.AppendLine(TraceText("1.1.1.1", 12));
            sb.AppendLine();
            sb.AppendLine("── ipconfig /all ──");
            sb.AppendLine(U.Run("ipconfig.exe", "/all", 8000));
            sb.AppendLine("── route print -4 ──");
            sb.AppendLine(U.Run("route.exe", "print -4", 8000));
            sb.AppendLine("── arp -a ──");
            sb.AppendLine(U.Run("arp.exe", "-a", 6000));
            sb.AppendLine("── netsh wlan show interfaces ──");
            sb.AppendLine(U.Run("netsh.exe", "wlan show interfaces", 6000));

            File.WriteAllText(file, sb.ToString(), new UTF8Encoding(true));
            return file;
        }

        // Чистка старых логов, чтобы папка не росла бесконечно.
        public static int CleanOldLogs(int keepDays)
        {
            if (keepDays <= 0) return 0;
            int removed = 0;
            try
            {
                var cutoff = DateTime.Now.AddDays(-keepDays);
                foreach (string f in Directory.GetFiles(Cfg.LogDir, "*.csv"))
                    if (File.GetLastWriteTime(f) < cutoff) { try { File.Delete(f); removed++; } catch { } }
                string diag = Path.Combine(Cfg.LogDir, "diag");
                if (Directory.Exists(diag))
                    foreach (string f in Directory.GetFiles(diag, "*.txt"))
                        if (File.GetLastWriteTime(f) < cutoff) { try { File.Delete(f); removed++; } catch { } }
            }
            catch { }
            return removed;
        }
    }
}
