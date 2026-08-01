// Движок: полный цикл проб, вердикт, пульс, хранилище и запись логов.
// Формат CSV намеренно совпадает с PowerShell-версией — чтобы старый
// генератор отчёта WTF-Report.ps1 продолжал понимать эти файлы.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace WtfNetWatch
{
    class Sample
    {
        public DateTime Ts;
        public int Sev;
        public string Verdict = "OK", Detail = "";
        public string Iface = "", IfaceType = "", LocalIp = "", GwIp = "", GwSrc = "";
        public bool PhysUp;
        public double? LinkMbps;
        public string WifiSsid = "", WifiBssid = "";
        public int? WifiSignal;
        public bool? GwAlive;
        public double? GwRtt; public double GwLoss;
        public int TcpOkN; public double? TcpMs; public List<string> TcpDead = new List<string>();
        public bool IcmpTrusted;
        public int InetOkN; public double? InetRtt; public double InetLoss;
        public string Hop2Ip = ""; public bool? Hop2Ok; public double? Hop2Rtt;
        public string EpIp = ""; public bool? EpOk; public double? EpRtt;
        public string TunGwIp = ""; public bool? TunGwOk; public double? TunGwRtt;
        public int? PhysConns;
        public string DnsSysIp = "";
        public bool DnsSysOk, DnsGwOk, DnsPubOk, ResolverOk;
        public double? DnsSysMs, DnsGwMs, DnsPubMs, ResolverMs;
        public bool HttpOk; public double? HttpMs; public int HttpStatus; public string HttpErr = "";
        public int HttpsOkN, HttpsProbed; public List<string> HttpsDead = new List<string>();
        public bool? Http2Ok; public double? Http2Ms;
        public string EgressIp = "", Colo = "", Warp = "";
        public bool VpnActive, VpnTunnel;
        public string VpnName = "", ExitIf = "";
        public int Mtu;
        public string Note = "";

        // Отдельные результаты по целям — для CSV
        public bool[] TcpOk = new bool[3]; public double?[] TcpMsEach = new double?[3];
        public bool[] PingOk = new bool[3]; public double?[] PingRtt = new double?[3];
    }

    class Incident
    {
        public DateTime Start, End;
        public int Seconds, Sev;
        public string Verdict = "", Detail = "";
        public bool Open;
        public Dictionary<string, int> Mix = new Dictionary<string, int>();
    }

    class PulseTick
    {
        public DateTime Ts; public bool Up; public double? Ms; public string Src = "";
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Хранилище
    // ─────────────────────────────────────────────────────────────────────────
    static class Store
    {
        public static readonly object Lock = new object();
        public static readonly List<Sample> Rows = new List<Sample>();
        public static readonly List<PulseTick> Pulse = new List<PulseTick>();
        public static readonly List<Incident> Incidents = new List<Incident>();
        public static Incident Current;
        public static DateTime StartedAt = DateTime.Now;
        public static string LastEgress = "";
        public static int PulseTicks, PulseDownTicks;
        public static DateTime? DownSince;

        // Результаты проверки сайтов: по одному последнему на каждый адрес.
        public static readonly Dictionary<string, SiteResult> Sites = new Dictionary<string, SiteResult>(StringComparer.OrdinalIgnoreCase);
        // История замеров скорости (время + Мбит/с).
        public static readonly List<KeyValuePair<DateTime, double>> Speed = new List<KeyValuePair<DateTime, double>>();
        public static double? LastSpeed;
        // Событие для UI: пришли новые данные.
        public static event Action Changed;
        public static void RaiseChanged() { var h = Changed; if (h != null) { try { h(); } catch { } } }

        // ── Свои уведомления. Движок кладёт их в очередь, интерфейс забирает.
        // Так ядро не зависит от того, чем именно их показывают.
        public class Alert
        {
            public string Kind = "", Title = "", Body = "";
            public int Sev;
            public DateTime At = DateTime.Now;
        }
        public static readonly Queue<Alert> Pending = new Queue<Alert>();
        static readonly Dictionary<string, DateTime> lastAlert = new Dictionary<string, DateTime>();

        // Пауза между одинаковыми уведомлениями: без неё при затяжной проблеме
        // экран за минуту забивается десятком одинаковых плашек.
        public static void Raise(string kind, string title, string body, int sev, int cooldownSec = 120)
        {
            lock (Lock)
            {
                DateTime prev;
                if (lastAlert.TryGetValue(kind, out prev) && (DateTime.Now - prev).TotalSeconds < cooldownSec) return;
                lastAlert[kind] = DateTime.Now;
                Pending.Enqueue(new Alert { Kind = kind, Title = title, Body = body, Sev = sev });
                while (Pending.Count > 8) Pending.Dequeue();
            }
        }
        public static Alert TakeAlert()
        {
            lock (Lock) return Pending.Count > 0 ? Pending.Dequeue() : null;
        }

        // Потери по пульсу за последнюю минуту — то, что реально ощущается.
        public static double RecentLossPct(int seconds = 60)
        {
            int take = Math.Min(Pulse.Count, Math.Max(5, seconds / Math.Max(1, Cfg.PulseSeconds)));
            if (take < 5) return 0;
            int bad = 0;
            for (int i = Pulse.Count - take; i < Pulse.Count; i++) if (!Pulse[i].Up) bad++;
            return Math.Round(100.0 * bad / take, 1);
        }

        // Разброс задержки пульса (джиттер) — по последним тактам.
        public static double? PulseJitter()
        {
            var v = new List<double>();
            for (int i = Math.Max(0, Pulse.Count - 60); i < Pulse.Count; i++)
                if (Pulse[i].Up && Pulse[i].Ms.HasValue) v.Add(Pulse[i].Ms.Value);
            if (v.Count < 4) return null;
            double avg = v.Average();
            double sum = 0;
            foreach (double x in v) sum += (x - avg) * (x - avg);
            return Math.Round(Math.Sqrt(sum / v.Count), 1);
        }

        // Средняя наработка между обрывами — насколько часто рвётся.
        public static string Mtbf()
        {
            if (Incidents.Count < 1) return "—";
            double mins = (DateTime.Now - StartedAt).TotalMinutes;
            int hard = Incidents.Count(i => i.Sev >= 3);
            if (hard < 1) return "обрывов не было";
            double per = mins / hard;
            if (per >= 60) return "раз в " + Math.Round(per / 60, 1).ToString("0.#", Cfg.Inv) + " ч";
            return "раз в " + Math.Round(per).ToString("0", Cfg.Inv) + " мин";
        }

        public static readonly string[] Cols = new string[] {
            "ts","elapsed_s","severity","verdict","detail","iface","iface_type","iface_up","link_mbps",
            "wifi_ssid","wifi_bssid","wifi_signal","local_ip","gw_ip","gw_alive","gw_src","gw_rtt","gw_loss",
            "tcp_ok_n","tcp_ms","t1_ok","t1_ms","t2_ok","t2_ms","t3_ok","t3_ms",
            "icmp_trusted","inet_ok_n","inet_rtt","inet_loss","p1_ok","p1_rtt","p2_ok","p2_rtt","p3_ok","p3_rtt",
            "hop2_ip","hop2_ok","hop2_rtt","ep_ip","ep_ok","ep_rtt","tun_gw","tun_gw_ok","tun_gw_rtt","phys_conns",
            "dns_sys_ip","dns_sys_ok","dns_sys_ms","dns_gw_ok","dns_gw_ms","dns_pub_ok","dns_pub_ms",
            "resolver_ok","resolver_ms","http_ok","http_ms","http_status","http_err",
            "https_ok_n","https_probed","http2_ok","http2_ms",
            "egress_ip","colo","warp","vpn_active","vpn_name","vpn_tunnel","exit_if","mtu","speed_mbps","note"
        };

        static string Day() { return DateTime.Now.ToString("yyyy-MM-dd", Cfg.Inv); }
        public static string CsvPath() { return Path.Combine(Cfg.LogDir, "netwatch_" + Day() + ".csv"); }
        public static string PulsePath() { return Path.Combine(Cfg.LogDir, "pulse_" + Day() + ".csv"); }
        public static string IncPath() { return Path.Combine(Cfg.LogDir, "incidents_" + Day() + ".log"); }
        public static string DiagDir() { return Path.Combine(Cfg.LogDir, "diag"); }

        public static void EnsureFiles()
        {
            Directory.CreateDirectory(Cfg.LogDir);
            Directory.CreateDirectory(DiagDir());
            string csv = CsvPath();
            string header = string.Join(",", Cols);
            if (File.Exists(csv))
            {
                // если формат лога изменился — откладываем старый, чтобы не смешивать колонки
                string first = "";
                try { using (var sr = new StreamReader(csv)) first = (sr.ReadLine() ?? "").TrimStart('﻿'); } catch { }
                if (first.Trim() != header)
                {
                    try { File.Move(csv, Path.Combine(Cfg.LogDir, "netwatch_" + Day() + "_old" + DateTime.Now.ToString("HHmmss", Cfg.Inv) + ".csv")); }
                    catch { }
                }
            }
            if (!File.Exists(csv)) File.WriteAllText(csv, header + "\r\n", new UTF8Encoding(true));
            if (!File.Exists(PulsePath())) File.WriteAllText(PulsePath(), "ts,up,ms,src\r\n", new UTF8Encoding(true));
        }

        public static void WritePulse(PulseTick p)
        {
            U.Append(PulsePath(), string.Format(Cfg.Inv, "{0},{1},{2},{3}\r\n",
                p.Ts.ToString("HH:mm:ss", Cfg.Inv), p.Up ? 1 : 0, U.Num(p.Ms, 0), p.Src));
        }

        public static void WriteSample(Sample s)
        {
            var v = new Dictionary<string, string>();
            foreach (string c in Cols) v[c] = "";
            v["ts"] = s.Ts.ToString("yyyy-MM-dd HH:mm:ss", Cfg.Inv);
            v["elapsed_s"] = ((int)(s.Ts - StartedAt).TotalSeconds).ToString(Cfg.Inv);
            v["severity"] = s.Sev.ToString(Cfg.Inv);
            v["verdict"] = s.Verdict; v["detail"] = s.Detail;
            v["iface"] = s.Iface; v["iface_type"] = s.IfaceType; v["iface_up"] = s.PhysUp ? "1" : "0";
            v["link_mbps"] = U.Num(s.LinkMbps, 0);
            v["wifi_ssid"] = s.WifiSsid; v["wifi_bssid"] = s.WifiBssid;
            v["wifi_signal"] = s.WifiSignal.HasValue ? s.WifiSignal.Value.ToString(Cfg.Inv) : "";
            v["local_ip"] = s.LocalIp; v["gw_ip"] = s.GwIp;
            v["gw_alive"] = U.Flag(s.GwAlive); v["gw_src"] = s.GwSrc;
            v["gw_rtt"] = U.Num(s.GwRtt, 0); v["gw_loss"] = U.Num(s.GwLoss, 0);
            v["tcp_ok_n"] = s.TcpOkN.ToString(Cfg.Inv); v["tcp_ms"] = U.Num(s.TcpMs, 0);
            for (int i = 0; i < 3; i++)
            {
                v["t" + (i + 1) + "_ok"] = s.TcpOk[i] ? "1" : "0";
                v["t" + (i + 1) + "_ms"] = U.Num(s.TcpMsEach[i], 0);
                v["p" + (i + 1) + "_ok"] = s.PingOk[i] ? "1" : "0";
                v["p" + (i + 1) + "_rtt"] = U.Num(s.PingRtt[i], 0);
            }
            v["icmp_trusted"] = s.IcmpTrusted ? "1" : "0";
            v["inet_ok_n"] = s.InetOkN.ToString(Cfg.Inv);
            v["inet_rtt"] = U.Num(s.InetRtt, 0); v["inet_loss"] = U.Num(s.InetLoss, 0);
            v["hop2_ip"] = s.Hop2Ip; v["hop2_ok"] = U.Flag(s.Hop2Ok); v["hop2_rtt"] = U.Num(s.Hop2Rtt, 0);
            v["ep_ip"] = s.EpIp; v["ep_ok"] = U.Flag(s.EpOk); v["ep_rtt"] = U.Num(s.EpRtt, 0);
            v["tun_gw"] = s.TunGwIp; v["tun_gw_ok"] = U.Flag(s.TunGwOk); v["tun_gw_rtt"] = U.Num(s.TunGwRtt, 0);
            v["phys_conns"] = s.PhysConns.HasValue ? s.PhysConns.Value.ToString(Cfg.Inv) : "";
            v["dns_sys_ip"] = s.DnsSysIp;
            v["dns_sys_ok"] = s.DnsSysOk ? "1" : "0"; v["dns_sys_ms"] = U.Num(s.DnsSysMs, 0);
            v["dns_gw_ok"] = s.DnsGwOk ? "1" : "0"; v["dns_gw_ms"] = U.Num(s.DnsGwMs, 0);
            v["dns_pub_ok"] = s.DnsPubOk ? "1" : "0"; v["dns_pub_ms"] = U.Num(s.DnsPubMs, 0);
            v["resolver_ok"] = s.ResolverOk ? "1" : "0"; v["resolver_ms"] = U.Num(s.ResolverMs, 0);
            v["http_ok"] = s.HttpOk ? "1" : "0"; v["http_ms"] = U.Num(s.HttpMs, 0);
            v["http_status"] = s.HttpStatus > 0 ? s.HttpStatus.ToString(Cfg.Inv) : ""; v["http_err"] = s.HttpErr;
            v["https_ok_n"] = s.HttpsOkN.ToString(Cfg.Inv); v["https_probed"] = s.HttpsProbed.ToString(Cfg.Inv);
            v["http2_ok"] = U.Flag(s.Http2Ok); v["http2_ms"] = U.Num(s.Http2Ms, 0);
            v["egress_ip"] = s.EgressIp; v["colo"] = s.Colo; v["warp"] = s.Warp;
            v["vpn_active"] = s.VpnActive ? "1" : "0"; v["vpn_name"] = s.VpnName;
            v["vpn_tunnel"] = s.VpnTunnel ? "1" : "0"; v["exit_if"] = s.ExitIf;
            v["mtu"] = s.Mtu > 0 ? s.Mtu.ToString(Cfg.Inv) : "";
            v["note"] = s.Note;

            var sb = new StringBuilder();
            for (int i = 0; i < Cols.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(U.CsvEsc(v[Cols[i]]));
            }
            sb.Append("\r\n");
            U.Append(CsvPath(), sb.ToString());
        }

        public static void CloseIncident()
        {
            if (Current == null) return;
            Current.End = DateTime.Now;
            Current.Seconds = (int)(Current.End - Current.Start).TotalSeconds;
            string dom = Current.Verdict;
            int best = -1;
            foreach (var kv in Current.Mix) if (kv.Value > best) { best = kv.Value; dom = kv.Key; }
            Current.Verdict = dom;
            Current.Open = false;
            U.Append(IncPath(), string.Format(Cfg.Inv, "[{0:yyyy-MM-dd HH:mm:ss}] {1,5} c  {2,-18} {3}  |  {4}\r\n",
                Current.Start, Current.Seconds, dom, Verdicts.Text(dom), Current.Detail));
            Incidents.Add(Current);
            Current = null;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Сборщик
    // ─────────────────────────────────────────────────────────────────────────
    static class Collector
    {
        public static readonly Target[] Targets = new Target[] {
            new Target("p1","t1","1.1.1.1","CF"),
            new Target("p2","t2","8.8.8.8","GOOG"),
            new Target("p3","t3","77.88.8.8","YA")
        };
        static readonly string[] DnsNames = { "www.google.com", "ya.ru", "cloudflare.com", "www.microsoft.com", "github.com" };
        const string HttpProbe = "https://1.1.1.1/cdn-cgi/trace";
        const string HttpProbe2 = "https://8.8.8.8/resolve?name=example.com&type=A";

        public static volatile bool Stop;
        public static string StatusLine = "запуск...";

        static bool icmpTrusted, routerDnsUsable;
        static string hop2Ip = "", epIp = "", tunGwIp = "", exitIf = "";
        static int mtu;
        static int? physConns;
        static int dnsIdx;
        static DateTime lastHeavy = DateTime.MinValue, lastMtu = DateTime.MinValue, lastDiag = DateTime.MinValue;
        static int fullRunning;   // 1 = полный цикл уже выполняется в фоне
        static readonly List<double> baseGw = new List<double>(), baseTcp = new List<double>();

        // Пинг правдоподобен? RTT до публичного адреса физически не может быть 0-1 мс.
        // TUN-клиенты отвечают на ICMP сами и врут.
        static bool CheckIcmpTrust()
        {
            var rtts = new List<double>();
            foreach (string ip in new string[] { "1.1.1.1", "8.8.8.8" })
            {
                var r = Probe.Icmp(ip, 3, 900);
                if (r.Ok && r.Rtt.HasValue) rtts.Add(r.Rtt.Value);
            }
            if (rtts.Count == 0) return false;
            return rtts.Max() >= 2;
        }

        public static void Run()
        {
            Store.EnsureFiles();
            Calibrate();

            bool? prevUp = null;
            DateTime lastFull = DateTime.MinValue;
            DateTime lastTick = DateTime.Now;

            while (!Stop)
            {
                DateTime tickStart = DateTime.Now;
                try
                {
                    // ── ПУЛЬС
                    var pulse = Pulse();
                    lock (Store.Lock)
                    {
                        Store.Pulse.Add(pulse);
                        while (Store.Pulse.Count > 3600) Store.Pulse.RemoveAt(0);
                        Store.PulseTicks++;
                        if (!pulse.Up) Store.PulseDownTicks++;
                    }
                    Store.WritePulse(pulse);

                    CheckThresholds(pulse);

                    bool needFull = false;
                    if (prevUp.HasValue && pulse.Up != prevUp.Value)
                    {
                        // смена состояния — снимаем полный набор проб немедленно
                        needFull = true;
                        lock (Store.Lock) { Store.DownSince = pulse.Up ? (DateTime?)null : DateTime.Now; }
                    }
                    if (!prevUp.HasValue && !pulse.Up) { needFull = true; lock (Store.Lock) { Store.DownSince = DateTime.Now; } }
                    prevUp = pulse.Up;
                    if ((DateTime.Now - lastFull).TotalSeconds >= Cfg.FullSeconds) needFull = true;

                    // Полный цикл уводим в отдельный поток. Он длится 1-3 секунды, а при
                    // обрывах до 15 — ждёт таймаутов. Если выполнять его прямо здесь, пульс
                    // замолкает ровно в момент аварии, когда посекундная точность и нужна.
                    // Флагом гарантируем, что одновременно идёт не больше одного цикла.
                    if (needFull && Interlocked.CompareExchange(ref fullRunning, 1, 0) == 0)
                    {
                        double gapSec = (DateTime.Now - lastFull).TotalSeconds;
                        int gap = (lastFull != DateTime.MinValue && gapSec > Cfg.FullSeconds * 3) ? (int)gapSec : 0;
                        lastFull = DateTime.Now;
                        ThreadPool.QueueUserWorkItem(delegate(object st)
                        {
                            try { FullCycle(gap); }
                            catch (Exception e) { StatusLine = "сбой полного цикла: " + e.Message; }
                            finally { Interlocked.Exchange(ref fullRunning, 0); }
                        });
                    }
                    lastTick = DateTime.Now;
                }
                catch (Exception ex) { StatusLine = "сбой цикла: " + ex.Message; }

                double spent = (DateTime.Now - tickStart).TotalSeconds;
                int sleepMs = (int)((Cfg.PulseSeconds - spent) * 1000);
                if (sleepMs > 0) Thread.Sleep(sleepMs);
            }
            lock (Store.Lock) { Store.CloseIncident(); }
        }

        // Проверка сайтов и замер скорости живут отдельным потоком: они долгие
        // и не должны сбивать ритм ни пульса, ни полного цикла.
        public static void RunExtras()
        {
            DateTime lastSites = DateTime.MinValue, lastSpeed = DateTime.MinValue, lastClean = DateTime.MinValue;
            while (!Stop)
            {
                try
                {
                    var st = App.Cfg2;
                    if (st.SiteCheckEnabled && (DateTime.Now - lastSites).TotalMinutes >= st.SiteCheckMinutes)
                    {
                        lastSites = DateTime.Now;
                        CheckAllSites();
                    }
                    if (st.SpeedTestEnabled && (DateTime.Now - lastSpeed).TotalMinutes >= st.SpeedTestMinutes)
                    {
                        lastSpeed = DateTime.Now;
                        RunSpeedTest();
                    }
                    if ((DateTime.Now - lastClean).TotalHours >= 6)
                    {
                        lastClean = DateTime.Now;
                        Tools.CleanOldLogs(st.LogKeepDays);
                    }
                }
                catch { }
                for (int i = 0; i < 20 && !Stop; i++) Thread.Sleep(500);
            }
        }

        public static void CheckAllSites()
        {
            var list = new List<string>(App.Cfg2.Sites);
            foreach (string url in list)
            {
                if (Stop) return;
                var r = Tools.CheckSite(url, 8000);
                lock (Store.Lock) { Store.Sites[url] = r; }
            }
            Store.RaiseChanged();
        }

        public static void RunSpeedTest()
        {
            var mbps = Tools.DownloadMbps(4000000, 25000);
            if (mbps.HasValue)
            {
                lock (Store.Lock)
                {
                    Store.LastSpeed = mbps;
                    Store.Speed.Add(new KeyValuePair<DateTime, double>(DateTime.Now, mbps.Value));
                    while (Store.Speed.Count > 500) Store.Speed.RemoveAt(0);
                }
                Store.RaiseChanged();
            }
        }

        // Постоянный контроль качества связи: не только «есть/нет», но и насколько
        // она пригодна для работы. Пороги задаются в настройках.
        static void CheckThresholds(PulseTick p)
        {
            var s = App.Cfg2;
            if (!s.NotifyOnLatency) return;

            if (p.Up && p.Ms.HasValue && p.Ms.Value >= s.AlertLatencyMs)
                Store.Raise("latency", "Задержка выросла",
                    "Отклик " + (int)p.Ms.Value + " мс при пороге " + s.AlertLatencyMs +
                    " мс. Страницы и звонки будут ощутимо тормозить.", 2);

            var j = Store.PulseJitter();
            if (j.HasValue && j.Value >= s.AlertJitterMs)
                Store.Raise("jitter", "Связь скачет",
                    "Разброс отклика " + (int)j.Value + " мс. Для игр и звонков это хуже, чем ровный высокий пинг.", 1);

            double loss = Store.RecentLossPct();
            if (loss >= s.AlertLossPct)
                Store.Raise("loss", "Потери пакетов",
                    "За последнюю минуту связь пропадала " + loss + "% времени.", 2);
        }

        static PulseTick Pulse()
        {
            var t = new PulseTick(); t.Ts = DateTime.Now;
            var r = Probe.TlsReach("1.1.1.1", 1500);
            if (r.Ok) { t.Up = true; t.Ms = r.Ms; t.Src = "1.1.1.1"; return t; }
            // второй адрес трогаем только если первый молчит — чтобы не считать
            // обрывом проблему одного-единственного сервиса
            var r2 = Probe.TlsReach("8.8.8.8", 1500);
            if (r2.Ok) { t.Up = true; t.Ms = r2.Ms; t.Src = "8.8.8.8"; return t; }
            t.Up = false; t.Src = ""; return t;
        }

        static void Calibrate()
        {
            var snap = Net.Snapshot();
            exitIf = snap.ExitIfName;
            icmpTrusted = CheckIcmpTrust();
            Net.RouteFacts(snap.Gateway, out tunGwIp, out epIp);
            var d1 = Probe.Dns(snap.Gateway, "ya.ru", 1500);
            var d2 = Probe.Dns(snap.Gateway, "www.google.com", 1500);
            routerDnsUsable = d1.Ok || d2.Ok;
            physConns = Probe.PhysConnCount(snap.LocalIp);
            if (icmpTrusted)
            {
                mtu = Probe.PathMtu("1.1.1.1", 900);
                string tt = (epIp != "" && snap.Tunneling) ? epIp : (snap.Tunneling ? "" : "1.1.1.1");
                if (tt != "") DiscoverHop2(tt, snap.Gateway);
            }
        }

        static void DiscoverHop2(string target, string gw)
        {
            var hops = Probe.Trace(target, 5, 900);
            var withIp = hops.Where(h => h.Ip != null).ToList();
            if (withIp.Count > 0 && gw != "" && withIp[0].Ip == gw)
            {
                var h2 = withIp.FirstOrDefault(h => h.Ip != gw);
                if (h2 != null) hop2Ip = h2.Ip;
            }
        }

        static void FullCycle(int gapSeconds)
        {
            var s = new Sample();
            s.Ts = DateTime.Now;

            var snap = Net.Snapshot();
            s.Iface = snap.PhysName; s.IfaceType = snap.PhysType; s.PhysUp = snap.PhysUp;
            s.LocalIp = snap.LocalIp; s.GwIp = snap.Gateway; s.LinkMbps = snap.LinkMbps;
            s.VpnActive = snap.TunnelAdaptersPresent;
            s.VpnName = string.Join(",", snap.Tunnels.ToArray());
            s.VpnTunnel = snap.Tunneling;
            exitIf = snap.ExitIfName;
            s.ExitIf = exitIf;

            if (snap.PhysType.IndexOf("Wireless", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string ssid, bssid; int? sig;
                Net.Wifi(out ssid, out bssid, out sig);
                s.WifiSsid = ssid; s.WifiBssid = bssid; s.WifiSignal = sig;
            }

            bool heavy = (DateTime.Now - lastHeavy).TotalMinutes >= Cfg.HeavyMinutes;
            if (heavy)
            {
                lastHeavy = DateTime.Now;
                Net.RouteFacts(snap.Gateway, out tunGwIp, out epIp);
                icmpTrusted = CheckIcmpTrust();
                physConns = Probe.PhysConnCount(snap.LocalIp);
                if (icmpTrusted)
                {
                    string tt = (epIp != "" && snap.Tunneling) ? epIp : (snap.Tunneling ? "" : "1.1.1.1");
                    if (tt != "") DiscoverHop2(tt, snap.Gateway);
                }
            }
            if (icmpTrusted && (DateTime.Now - lastMtu).TotalMinutes >= Cfg.MtuMinutes)
            {
                lastMtu = DateTime.Now;
                mtu = Probe.PathMtu("1.1.1.1", 900);
            }
            s.Mtu = mtu; s.IcmpTrusted = icmpTrusted;
            s.TunGwIp = tunGwIp; s.EpIp = epIp; s.Hop2Ip = hop2Ip;

            // ── TCP наружу
            var tcpMs = new List<double>();
            for (int i = 0; i < Targets.Length; i++)
            {
                var r = Probe.Tcp(Targets[i].Ip, 443, 2000);
                // одиночный сбой TCP — обычное дело, тревогу поднимаем после повтора
                if (!r.Ok) r = Probe.Tcp(Targets[i].Ip, 443, 2500);
                s.TcpOk[i] = r.Ok; s.TcpMsEach[i] = r.Ms;
                if (r.Ok) { s.TcpOkN++; if (r.Ms.HasValue) tcpMs.Add(r.Ms.Value); }
                else s.TcpDead.Add(Targets[i].Label);
            }
            if (tcpMs.Count > 0) s.TcpMs = tcpMs.Min();

            // ── роутер: пинг если ему можно верить, иначе ARP, иначе TCP
            var gwPing = Probe.Icmp(snap.Gateway, 2, 700);
            s.GwRtt = gwPing.Rtt; s.GwLoss = gwPing.Loss;
            if (icmpTrusted) { s.GwAlive = gwPing.Ok; s.GwSrc = "пинг"; }
            else
            {
                bool? arp = Probe.GatewayArp(snap.Gateway);
                if (arp.HasValue) { s.GwAlive = arp.Value; s.GwSrc = "ARP"; }
                else
                {
                    var tg = Probe.Tcp(snap.Gateway, 80, 700);
                    if (tg.Reachable) { s.GwAlive = true; s.GwSrc = "TCP"; }
                    else { s.GwAlive = gwPing.Ok; s.GwSrc = "пинг(?)"; }
                }
            }

            // ── ICMP как метрика качества
            var rtts = new List<double>(); var losses = new List<double>();
            for (int i = 0; i < Targets.Length; i++)
            {
                var r = Probe.Icmp(Targets[i].Ip, 2, 800);
                s.PingOk[i] = r.Ok; s.PingRtt[i] = r.Rtt;
                if (r.Ok) { s.InetOkN++; if (r.Rtt.HasValue) rtts.Add(r.Rtt.Value); }
                losses.Add(r.Loss);
            }
            if (rtts.Count > 0) s.InetRtt = rtts.Min();
            s.InetLoss = Math.Round(losses.Average(), 1);

            if (hop2Ip != "" && icmpTrusted) { var r = Probe.Icmp(hop2Ip, 2, 800); s.Hop2Ok = r.Ok; s.Hop2Rtt = r.Rtt; }
            if (epIp != "" && icmpTrusted) { var r = Probe.Icmp(epIp, 2, 900); s.EpOk = r.Ok; s.EpRtt = r.Rtt; }
            if (tunGwIp != "" && icmpTrusted) { var r = Probe.Icmp(tunGwIp, 2, 700); s.TunGwOk = r.Ok; s.TunGwRtt = r.Rtt; }

            // ── DNS
            string dnsName = DnsNames[dnsIdx % DnsNames.Length]; dnsIdx++;
            // системным считаем DNS того интерфейса, через который реально уходит трафик:
            // при активном туннеле Windows берёт резолвер именно оттуда
            var cand = new List<string>();
            if (exitIf != "" && snap.DnsByIface.ContainsKey(exitIf)) cand.AddRange(snap.DnsByIface[exitIf]);
            cand.AddRange(snap.DnsServers);
            s.DnsSysIp = cand.Count > 0 ? cand[0] : "";

            var dSys = Probe.Dns(s.DnsSysIp, dnsName, 1200);
            var dGw = Probe.Dns(snap.Gateway, dnsName, 1200);
            var dPub = Probe.Dns("1.1.1.1", dnsName, 1500);
            var rsv = Probe.SystemResolve(dnsName, 2500);
            s.DnsSysOk = dSys.Ok; s.DnsSysMs = dSys.Ms;
            s.DnsGwOk = dGw.Ok; s.DnsGwMs = dGw.Ms;
            s.DnsPubOk = dPub.Ok; s.DnsPubMs = dPub.Ms;
            s.ResolverOk = rsv.Ok; s.ResolverMs = rsv.Ms;
            if (dGw.Ok) routerDnsUsable = true;   // роутер разговорился — включаем детектор

            // ── HTTPS
            var http = Probe.Http(HttpProbe, 6000);
            s.HttpOk = http.Ok; s.HttpMs = http.Ms; s.HttpStatus = http.Status; s.HttpErr = http.Err;
            if (http.Ok && http.Body != "")
            {
                var m = Regex.Match(http.Body, @"ip=([^\s]+)"); if (m.Success) s.EgressIp = m.Groups[1].Value;
                m = Regex.Match(http.Body, @"colo=([^\s]+)"); if (m.Success) s.Colo = m.Groups[1].Value;
                m = Regex.Match(http.Body, @"warp=([^\s]+)"); if (m.Success) s.Warp = m.Groups[1].Value;
            }
            s.HttpsProbed = 1; s.HttpsOkN = http.Ok ? 1 : 0;
            if (!http.Ok) s.HttpsDead.Add("CF");
            // вторую пробу гоняем не каждый раз: при сбое первой — чтобы подтвердить,
            // и раз в 4 цикла — чтобы поймать "лёг один провайдер, а не интернет"
            int rowCount; lock (Store.Lock) { rowCount = Store.Rows.Count; }
            if (!http.Ok || rowCount % 4 == 0)
            {
                var h2 = Probe.Http(HttpProbe2, 6000);
                s.HttpsProbed = 2; s.Http2Ok = h2.Ok; s.Http2Ms = h2.Ms;
                if (h2.Ok) s.HttpsOkN++; else s.HttpsDead.Add("GOOG");
            }

            if (s.TcpOkN == 0 || s.HttpsOkN == 0) physConns = Probe.PhysConnCount(snap.LocalIp);
            s.PhysConns = physConns;

            // ── вердикт
            string verdict, detail;
            Judge(s, out verdict, out detail);
            s.Verdict = verdict; s.Detail = detail; s.Sev = Verdicts.Sev(verdict);
            if (gapSeconds > 0) { s.Verdict = "GAP"; s.Sev = 0; s.Detail = "компьютер спал"; s.Note = "GAP:" + gapSeconds + "s"; }

            // смена внешнего IP = VPN переподключился
            if (s.EgressIp != "" && Store.LastEgress != "" && s.EgressIp != Store.LastEgress && s.Verdict == "OK")
            {
                s.Verdict = "VPN_FLAP"; s.Sev = 1;
                s.Detail = Store.LastEgress + " -> " + s.EgressIp;
            }
            if (s.EgressIp != "") Store.LastEgress = s.EgressIp;

            // базовые линии по здоровым замерам
            if (s.Verdict == "OK")
            {
                if (icmpTrusted && s.GwRtt.HasValue) { baseGw.Add(s.GwRtt.Value); if (baseGw.Count > 200) baseGw.RemoveAt(0); }
                if (s.TcpMs.HasValue) { baseTcp.Add(s.TcpMs.Value); if (baseTcp.Count > 200) baseTcp.RemoveAt(0); }
            }

            lock (Store.Lock)
            {
                Store.Rows.Add(s);
                if (s.Sev >= 1 && s.Verdict != "GAP")
                {
                    if (Store.Current == null)
                    {
                        Store.Current = new Incident();
                        Store.Current.Start = s.Ts; Store.Current.Verdict = s.Verdict;
                        Store.Current.Detail = s.Detail; Store.Current.Sev = s.Sev; Store.Current.Open = true;
                    }
                    if (s.Sev > Store.Current.Sev) { Store.Current.Sev = s.Sev; Store.Current.Detail = s.Detail; }
                    int c; Store.Current.Mix.TryGetValue(s.Verdict, out c);
                    Store.Current.Mix[s.Verdict] = c + 1;
                    Store.Current.Seconds = (int)(DateTime.Now - Store.Current.Start).TotalSeconds;
                }
                else if (Store.Current != null) Store.CloseIncident();
            }

            Store.WriteSample(s);
            StatusLine = string.Format(Cfg.Inv, "{0:HH:mm:ss}  {1} — {2}", s.Ts, s.Verdict, Verdicts.Text(s.Verdict));

            if (s.Sev >= 2 && (DateTime.Now - lastDiag).TotalMinutes >= Cfg.DiagMinMinutes)
            {
                lastDiag = DateTime.Now;
                try { SaveDiag(s); } catch { }
            }
        }

        // Порядок проверок принципиален: сначала то, что ближе к компьютеру.
        // Обрыв виден там, где цепочка рвётся первой.
        static void Judge(Sample s, out string verdict, out string detail)
        {
            if (!s.PhysUp || s.LocalIp == "")
            { verdict = "LOCAL_ADAPTER_DOWN"; detail = "нет активного адаптера с IPv4"; return; }

            if (s.GwAlive.HasValue && !s.GwAlive.Value)
            {
                if (s.WifiSignal.HasValue && s.WifiSignal.Value < 35)
                { verdict = "WIFI_WEAK"; detail = "сигнал " + s.WifiSignal.Value + "%, роутер " + s.GwIp + " не отвечает"; return; }
                verdict = "ROUTER_LAN"; detail = "роутер " + s.GwIp + " не отвечает (проверка: " + s.GwSrc + ")"; return;
            }

            // Разделитель "провайдер vs VPN" по убыванию надёжности:
            //  1) DNS-релей роутера — запрос идёт мимо туннеля, а ответить роутер
            //     может, только если сам достаёт до интернета;
            //  2) пинг VPN-сервера по /32-маршруту через физический шлюз;
            //  3) живые TCP-соединения с физического IP.
            bool? ispPathOk = null; string ispSrc = "";
            if (routerDnsUsable) { ispPathOk = s.DnsGwOk; ispSrc = "DNS роутера"; }
            else if (s.EpIp != "" && s.IcmpTrusted && s.EpOk.HasValue) { ispPathOk = s.EpOk.Value; ispSrc = "пинг VPN-сервера"; }
            else if (s.PhysConns.HasValue) { ispPathOk = s.PhysConns.Value > 0; ispSrc = "живых соединений: " + s.PhysConns.Value; }

            if (s.HttpsOkN == 0)
            {
                if (s.VpnTunnel)
                {
                    if (s.TunGwIp != "" && s.IcmpTrusted && s.TunGwOk.HasValue && !s.TunGwOk.Value)
                    { verdict = "VPN_CLIENT_DOWN"; detail = "шлюз туннеля " + s.TunGwIp + " не отвечает — упал сам VPN-клиент"; return; }
                    if (ispPathOk.HasValue && ispPathOk.Value)
                    { verdict = "VPN_DOWN"; detail = "канал провайдера жив (" + ispSrc + "), а туннель '" + s.ExitIf + "' наружу не пускает"; return; }
                    if (ispPathOk.HasValue && !ispPathOk.Value)
                    { verdict = "ISP_LASTMILE"; detail = "наружу не выходит и мимо туннеля тоже (" + ispSrc + ")"; return; }
                    verdict = "VPN_SUSPECT"; detail = "трафик идёт через '" + s.ExitIf + "', сквозного обмена нет"; return;
                }
                if (s.TcpOkN == 0)
                {
                    if (ispPathOk.HasValue && ispPathOk.Value)
                    { verdict = "LOCAL_BLOCK"; detail = "роутер в интернете (" + ispSrc + "), а комп — нет"; return; }
                    if (s.Hop2Ip != "" && s.IcmpTrusted && s.Hop2Ok.HasValue && !s.Hop2Ok.Value)
                    { verdict = "ISP_LASTMILE"; detail = "роутер жив, первый узел провайдера " + s.Hop2Ip + " не отвечает"; return; }
                    verdict = "ISP_UPSTREAM"; detail = "роутер жив, наружу не проходит ни TCP, ни HTTPS"; return;
                }
                if (s.HttpErr == "TrustFailure") { verdict = "TLS_MITM"; detail = "HTTPS рвётся на проверке сертификата"; return; }
                if (s.Mtu > 0 && s.Mtu < 1400) { verdict = "VPN_MTU"; detail = "MTU пути = " + s.Mtu; return; }
                verdict = "HTTP_BLOCKED"; detail = "TCP проходит, а HTTPS — нет (" + s.HttpErr + ")"; return;
            }

            // Частичный отказ засчитываем только если он подтверждён: провалилась
            // HTTPS-проба или лежат минимум два адреса из трёх. Один сорвавшийся TCP
            // при живом HTTPS — это моргание, оно ниже как деградация.
            if ((s.HttpsProbed >= 2 && s.HttpsOkN < s.HttpsProbed) || s.TcpOkN <= Targets.Length - 2)
            {
                var dead = new List<string>(s.TcpDead);
                foreach (string d in s.HttpsDead) if (!dead.Contains(d)) dead.Add(d);
                detail = "не отвечают: " + string.Join(", ", dead.ToArray());
                verdict = s.VpnTunnel ? "VPN_PARTIAL" : "ISP_PARTIAL";
                return;
            }

            // Резолвинг меряем системным резолвером — именно его видят приложения.
            // Прямой запрос к серверу нужен лишь чтобы понять, КТО сломан.
            if (!s.ResolverOk)
            {
                if (s.DnsPubOk)
                {
                    if (routerDnsUsable && !s.DnsGwOk)
                    { verdict = "DNS_ROUTER"; detail = "DNS роутера " + s.GwIp + " молчит, 1.1.1.1 отвечает"; return; }
                    verdict = "DNS_SYSTEM"; detail = "системный резолвер не работает (сервер " + s.DnsSysIp + "), а 1.1.1.1 отвечает"; return;
                }
                verdict = "DNS_UPSTREAM"; detail = "ни системный резолвер, ни прямой запрос к 1.1.1.1 не проходят"; return;
            }

            // качество
            double? bGw = U.Median(baseGw), bTcp = U.Median(baseTcp);
            if (s.IcmpTrusted)
            {
                if (s.GwLoss >= 50) { verdict = "ROUTER_LOSS"; detail = "потери до роутера " + U.Num(s.GwLoss, 0) + "%"; return; }
                if (s.InetLoss >= 50)
                { verdict = s.VpnTunnel ? "VPN_LOSS" : "ISP_LOSS"; detail = "потери " + U.Num(s.InetLoss, 0) + "%"; return; }
                if (bGw.HasValue && s.GwRtt.HasValue && s.GwRtt.Value > Math.Max(3 * bGw.Value, bGw.Value + 40))
                { verdict = "ROUTER_SLOW"; detail = "пинг до роутера " + U.Num(s.GwRtt, 0) + " мс против нормы " + U.Num(bGw, 0) + " мс"; return; }
            }
            if (bTcp.HasValue && s.TcpMs.HasValue && s.TcpMs.Value > Math.Max(3 * bTcp.Value, bTcp.Value + 120))
            {
                verdict = s.VpnTunnel ? "VPN_SLOW" : "ISP_SLOW";
                detail = "TCP-отклик " + U.Num(s.TcpMs, 0) + " мс против нормы " + U.Num(bTcp, 0) + " мс";
                return;
            }
            if (s.HttpMs.HasValue && s.HttpMs.Value > 4000)
            { verdict = "HTTP_SLOW"; detail = "HTTPS " + U.Num(s.HttpMs, 0) + " мс"; return; }

            // Одиночное соединение не установилось, хотя обмен идёт.
            // Для пользователя это «сайт не открылся, обновил — заработало».
            if (s.TcpOkN < Targets.Length)
            {
                detail = "соединение с " + string.Join(", ", s.TcpDead.ToArray()) + " не установилось со второй попытки, HTTPS работает";
                verdict = s.VpnTunnel ? "VPN_FLAKY" : "ISP_FLAKY";
                return;
            }

            verdict = "OK"; detail = "";
        }

        // Снимок состояния в момент аварии — то, что показывают техподдержке.
        static void SaveDiag(Sample s)
        {
            string file = Path.Combine(Store.DiagDir(),
                DateTime.Now.ToString("yyyyMMdd_HHmmss", Cfg.Inv) + "_" + s.Verdict + ".txt");
            var sb = new StringBuilder();
            sb.AppendLine("=== WTF NetWatch: снимок аварии ===");
            sb.AppendLine("Время:    " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", Cfg.Inv));
            sb.AppendLine("Вердикт:  " + s.Verdict + " — " + Verdicts.Text(s.Verdict));
            sb.AppendLine("Детали:   " + s.Detail);
            sb.AppendLine("Что делать: " + Verdicts.Fix(s.Verdict));
            sb.AppendLine("Адаптер:  " + s.Iface + " [" + s.IfaceType + "]  IP " + s.LocalIp + "  роутер " + s.GwIp);
            sb.AppendLine("Wi-Fi:    SSID '" + s.WifiSsid + "' BSSID " + s.WifiBssid + " сигнал " + s.WifiSignal);
            sb.AppendLine("Выход:    через '" + s.ExitIf + "', туннелирование=" + s.VpnTunnel + ", шлюз туннеля=" + s.TunGwIp);
            sb.AppendLine("Туннели:  " + s.VpnName + ", эндпоинт=" + s.EpIp);
            sb.AppendLine("Внешний:  " + s.EgressIp + " colo=" + s.Colo);
            sb.AppendLine("Пробы:    роутер=" + s.GwAlive + "(" + s.GwSrc + ")  TCP=" + s.TcpOkN + "/3  HTTPS=" + s.HttpsOkN + "/" + s.HttpsProbed
                          + "  ICMP-доверие=" + s.IcmpTrusted + "  соединений с физ.IP=" + s.PhysConns);
            sb.AppendLine("          dns(сис/роутер/публ/резолвер)=" + s.DnsSysOk + "/" + s.DnsGwOk + "/" + s.DnsPubOk + "/" + s.ResolverOk);
            sb.AppendLine();

            var traces = new List<string>();
            if (s.GwIp != "") traces.Add(s.GwIp);
            if (s.TunGwIp != "") traces.Add(s.TunGwIp);
            if (s.EpIp != "") traces.Add(s.EpIp);
            traces.Add("1.1.1.1");
            foreach (string t in traces)
            {
                sb.AppendLine("--- трассировка до " + t + " ---");
                foreach (var h in Probe.Trace(t, 6, 500))
                    sb.AppendLine(string.Format(Cfg.Inv, "  {0,2}  {1,-16} {2,5} мс  {3}",
                        h.Ttl, h.Ip == null ? "*" : h.Ip, h.Rtt.HasValue ? h.Rtt.Value.ToString(Cfg.Inv) : "", h.Status));
                sb.AppendLine();
            }

            sb.AppendLine("--- ipconfig /all ---"); sb.AppendLine(U.Run("ipconfig.exe", "/all", 6000));
            sb.AppendLine("--- route print -4 ---"); sb.AppendLine(U.Run("route.exe", "print -4", 6000));
            sb.AppendLine("--- arp -a ---"); sb.AppendLine(U.Run("arp.exe", "-a", 5000));
            if (s.IfaceType.IndexOf("Wireless", StringComparison.OrdinalIgnoreCase) >= 0)
            { sb.AppendLine("--- netsh wlan show interfaces ---"); sb.AppendLine(U.Run("netsh.exe", "wlan show interfaces", 5000)); }

            File.WriteAllText(file, sb.ToString(), new UTF8Encoding(true));
        }
    }
}
