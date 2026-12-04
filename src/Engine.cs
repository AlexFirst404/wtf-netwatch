// Models and bounded presentation history. The monitoring engine lives in Rust.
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
#pragma warning disable CS0649 // DTO fields are populated by System.Text.Json from Rust events.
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
        public string ControlTarget = "1.1.1.1";
        public int Mtu;
        public string Note = "";
        public string Confidence = "", Advice = "", VerdictText = "";
        public bool ProxyEnabled;
        public string Proxy = "", ProxySource = "";
        public System.Text.Json.JsonElement? Evidence, ProbeResults;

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
#pragma warning restore CS0649
    static class Store
    {
        public static readonly object Lock = new object();
        public static readonly List<Sample> Rows = new List<Sample>();
        public static readonly List<PulseTick> Pulse = new List<PulseTick>();
        public static readonly List<Incident> Incidents = new List<Incident>();
        public static Incident Current;
        public static DateTime StartedAt = DateTime.Now;
        public static string LastEgress = "";
        public static int PulseTicks, PulseDownTicks, PulseOutages;
        public static double ObservedSeconds, PulseDownSeconds;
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
        public static double? RecentLossPct(int seconds = 60)
        {
            DateTime cutoff = DateTime.Now.AddSeconds(-seconds);
            var recent = Pulse.Where(p => p.Ts >= cutoff).ToArray();
            if (recent.Length < 2) return null;
            return Math.Round(100.0 * recent.Count(p => !p.Up) / recent.Length, 1);
        }

        // Разброс задержки пульса (джиттер) — по последним тактам.
        public static double? PulseJitter()
        {
            var v = new List<double>();
            DateTime cutoff = DateTime.Now.AddSeconds(-60);
            for (int i = Math.Max(0, Pulse.Count - 60); i < Pulse.Count; i++)
                if (Pulse[i].Ts >= cutoff)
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
            if (ObservedSeconds <= 0) return "—";
            double mins = ObservedSeconds / 60;
            int hard = PulseOutages;
            if (hard < 1) return "не было";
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
        static string preparedDay = "";

        public static void EnsureFiles()
        {
            try { EnsureFilesCore(); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            { Raise("csv-log", "Журнал недоступен", "Мониторинг продолжается. Не удалось подготовить CSV: " + ex.Message, 2, 60); }
        }

        static void EnsureFilesCore()
        {
            string key = Cfg.LogDir + "|" + Day();
            if (preparedDay == key && File.Exists(CsvPath()) && File.Exists(PulsePath())) return;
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
            preparedDay = key;
        }

        public static void WritePulse(PulseTick p)
        {
            U.Append(PulsePath(), string.Format(Cfg.Inv, "{0},{1},{2},{3}\r\n",
                p.Ts.ToString("HH:mm:ss", Cfg.Inv), p.Up ? 1 : 0, U.Num(p.Ms, 0), U.CsvEsc(p.Src)));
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

        public static void CloseIncident(DateTime? at = null)
        {
            if (Current == null) return;
            Current.End = at ?? DateTime.Now;
            Current.Seconds = (int)(Current.End - Current.Start).TotalSeconds;
            string dom = Current.Verdict;
            int best = -1;
            foreach (var kv in Current.Mix) if (kv.Value > best) { best = kv.Value; dom = kv.Key; }
            Current.Verdict = dom;
            Current.Open = false;
            U.Append(IncPath(), string.Format(Cfg.Inv, "[{0:yyyy-MM-dd HH:mm:ss}] {1,5} c  {2,-18} {3}  |  {4}\r\n",
                Current.Start, Current.Seconds, dom, Verdicts.Text(dom), Current.Detail));
            Incidents.Add(Current);
            if (Incidents.Count > 2000) Incidents.RemoveRange(0, Incidents.Count - 2000);
            Current = null;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Сборщик
    // ─────────────────────────────────────────────────────────────────────────
}
