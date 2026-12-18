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
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace WtfNetWatch
{
#pragma warning disable CS0649 // DTO fields are populated by System.Text.Json from Rust events.
    class Sample
    {
        public DateTime Ts;
        public bool Ipv6Only;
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
        public double? CycleMs;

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
        public string Id = Guid.NewGuid().ToString("N");
        // Empty Outcome identifies summaries created by an older application.
        public string Outcome = "";
        public int SampleCount, Revision, OmittedSnapshots, OmittedChanges;
        public IncidentSnapshot Before, Latest, Peak, After;
        public List<IncidentSnapshot> Timeline = new();
        public List<IncidentChange> Changes = new();
        public bool DetailsExpired;

        public Incident Copy()
        {
            var copy = (Incident)MemberwiseClone();
            copy.Mix = new Dictionary<string, int>(Mix);
            copy.Timeline = new List<IncidentSnapshot>(Timeline);
            copy.Changes = new List<IncidentChange>(Changes);
            return copy;
        }
    }

    // Compact immutable projections: retain measured facts without holding every
    // full Rust event/document alive for the lifetime of an incident.
    class IncidentSnapshot
    {
        public DateTime At;
        public int Severity, PulseSamples, PulseFailed;
        public string Code = "", Title = "", Detail = "", Confidence = "", Advice = "";
        public string Interface = "", LocalIp = "", Gateway = "", ExitInterface = "", Target = "", DnsServer = "", EgressIp = "";
        public bool VpnDetected, TunnelRoute, IcmpTrusted;
        public double? CycleMs;
        public List<string> Evidence = new();
        public List<IncidentProbe> Probes = new();
    }

    class IncidentProbe
    {
        public string Group = "", Target = "", Method = "", Error = "", Category = "";
        public bool? Ok;
        public double? Ms, ElapsedMs;
        public int? HttpStatus;
        public List<string> Addresses = new();
    }

    class IncidentChange
    {
        public DateTime At;
        public string Code = "", Text = "";
    }

    static class IncidentDetails
    {
        internal const int MaximumTimeline = 16, MaximumChanges = 24, MaximumDetailedIncidents = 64;
        internal static readonly JsonSerializerOptions Json = new() { IncludeFields = true };
        const string TimeFormat = "dd.MM.yyyy HH:mm:ss zzz";

        static string Limit(string text, int length = 640)
        {
            text ??= "";
            // Probe URLs are redacted by Rust, and old/manually supplied DTOs
            // receive the same treatment before being copied or persisted.
            text = Regex.Replace(text, @"(?i)(?:https?|socks5h?)://[^\s""'<>]+", match =>
            {
                if (!Uri.TryCreate(match.Value, UriKind.Absolute, out var uri)) return "[адрес скрыт]";
                var safe = new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" };
                return safe.Uri.GetLeftPart(UriPartial.Path);
            });
            return text.Length <= length ? text : text[..length] + "…";
        }

        static double? Number(JsonElement item, string name) => item.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
            && double.IsFinite(number) && number >= 0 ? number : null;

        internal static IncidentSnapshot Capture(Sample sample, IReadOnlyList<PulseTick> pulse)
        {
            var snapshot = new IncidentSnapshot
            {
                At = sample.Ts, Severity = sample.Sev, Code = Limit(sample.Verdict, 80),
                Title = Limit(string.IsNullOrWhiteSpace(sample.VerdictText) ? Verdicts.Text(sample.Verdict) : sample.VerdictText),
                Detail = Limit(sample.Detail, 1600), Confidence = Limit(sample.Confidence, 32), Advice = Limit(sample.Advice, 1600),
                Interface = Limit(sample.Iface, 128), LocalIp = Limit(sample.LocalIp, 128), Gateway = Limit(sample.GwIp, 128),
                ExitInterface = Limit(sample.ExitIf, 128), Target = Limit(sample.ControlTarget, 128), DnsServer = Limit(sample.DnsSysIp, 128),
                EgressIp = Limit(sample.EgressIp, 128), VpnDetected = sample.VpnActive, TunnelRoute = sample.VpnTunnel,
                IcmpTrusted = sample.IcmpTrusted,
                CycleMs = sample.CycleMs is >= 0 && double.IsFinite(sample.CycleMs.Value) ? sample.CycleMs : null
            };
            foreach (var tick in pulse)
                if (tick.Ipv6Only == sample.Ipv6Only && tick.Ts <= sample.Ts && tick.Ts >= sample.Ts.AddSeconds(-60))
                { snapshot.PulseSamples++; if (!tick.Up) snapshot.PulseFailed++; }
            if (sample.Evidence is { ValueKind: JsonValueKind.Array } evidence)
                foreach (var fact in evidence.EnumerateArray().Take(8))
                    if (fact.ValueKind == JsonValueKind.String) snapshot.Evidence.Add(Limit(fact.GetString()));
            if (sample.ProbeResults is { ValueKind: JsonValueKind.Object } probes)
                foreach (var group in probes.EnumerateObject().Take(12))
                {
                    var entries = group.Value.ValueKind == JsonValueKind.Array
                        ? group.Value.EnumerateArray().Take(6).ToArray() : new[] { group.Value };
                    foreach (var entry in entries)
                    {
                        if (entry.ValueKind != JsonValueKind.Object || snapshot.Probes.Count >= 24) continue;
                        string Field(string name, int maximum = 320) => entry.TryGetProperty(name, out var value)
                            && value.ValueKind == JsonValueKind.String ? Limit(value.GetString(), maximum) : "";
                        var result = new IncidentProbe
                        {
                            Group = Limit(group.Name, 80), Target = Field("Target"), Method = Field("Method", 80), Error = Field("Error"), Category = Field("Category", 80),
                            Ms = Number(entry, "Ms"), ElapsedMs = Number(entry, "ElapsedMs"),
                            Ok = entry.TryGetProperty("Ok", out var ok) ? ok.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null,
                            HttpStatus = Number(entry, "Status") is double status && status is >= 100 and <= 599 ? (int)status : null
                        };
                        if (entry.TryGetProperty("Addresses", out var addresses) && addresses.ValueKind == JsonValueKind.Array)
                            foreach (var address in addresses.EnumerateArray().Take(8))
                                if (address.ValueKind == JsonValueKind.String) result.Addresses.Add(Limit(address.GetString(), 128));
                        snapshot.Probes.Add(result);
                    }
                }
            return snapshot;
        }

        internal static string Outcome(Incident incident) => incident.Open ? "Продолжается"
            : incident.Outcome switch
            {
                "recovered" => "Восстановление подтверждено", "gap" => "Наблюдение прервано",
                "stopped" => "Сбор остановлен", _ => "Завершён · прежняя запись"
            };

        internal static string Confidence(string value) => value switch
        { "high" => "высокая", "medium" => "средняя", "low" => "ограниченная", _ => "не указана" };

        internal static string GroupName(string value) => value switch
        {
            "HttpsByIp" => "HTTPS по IP", "HttpsByName" => "HTTPS по имени", "SystemDns" => "Системный DNS",
            "ConfiguredDns" => "DNS интерфейса", "RouterDns" => "DNS роутера", "PublicDns" => "Публичный DNS",
            "Tcp" => "TCP", "Icmp" => "ICMP", "Gateway" => "Роутер / ICMP", "Proxy" => "HTTPS через прокси", _ => value
        };

        internal static string SnapshotText(IncidentSnapshot sample)
        {
            if (sample == null) return "Замер не сохранён.";
            var text = new StringBuilder();
            text.AppendLine(sample.At.ToString(TimeFormat, Cfg.Inv) + " · " + sample.Code + " · " + sample.Title);
            if (sample.CycleMs.HasValue)
                text.AppendLine("Полная проверка: " + sample.CycleMs.Value.ToString("0.#", Cfg.Inv) + " мс. Время выше — получение результата.");
            text.AppendLine("Уверенность: " + Confidence(sample.Confidence) + ". " + sample.Detail);
            if (!string.IsNullOrWhiteSpace(sample.Interface)) text.AppendLine("Интерфейс: " + sample.Interface + " · IP " + sample.LocalIp);
            text.AppendLine("Контрольный маршрут: " + (string.IsNullOrWhiteSpace(sample.ExitInterface) ? "не получен" : sample.ExitInterface + " → " + sample.Target));
            if (!string.IsNullOrWhiteSpace(sample.Gateway)) text.AppendLine("Шлюз: " + sample.Gateway);
            if (!string.IsNullOrWhiteSpace(sample.ExitInterface))
                text.AppendLine("Туннель: " + (sample.VpnDetected ? "обнаружен" : "не обнаружен") + "; контрольный маршрут " + (sample.TunnelRoute ? "через туннель" : "идёт напрямую") + ".");
            if (!string.IsNullOrWhiteSpace(sample.EgressIp)) text.AppendLine("Внешний IP: " + sample.EgressIp);
            if (!string.IsNullOrWhiteSpace(sample.DnsServer)) text.AppendLine("DNS интерфейса: " + sample.DnsServer);
            if (sample.PulseSamples > 0)
                text.AppendLine("Пульс за предшествующую минуту: " + sample.PulseFailed + " неуспешных из " + sample.PulseSamples + " проб (" +
                    (100d * sample.PulseFailed / sample.PulseSamples).ToString("0.#", Cfg.Inv) + "% неуспешных контрольных проб).");
            else text.AppendLine("Пульс до этого замера не сохранён.");
            foreach (var fact in sample.Evidence) text.AppendLine("• " + fact);
            if (sample.Probes.Count == 0) text.AppendLine("Подробные результаты отдельных проб в этой записи отсутствуют.");
            foreach (var probe in sample.Probes)
            {
                text.Append(GroupName(probe.Group)).Append(" · ").Append(probe.Target).Append(": ")
                    .Append(probe.Category is "input" or "configuration" ? "ошибка подготовки" : probe.Ok == true ? "успешно" : probe.Ok == false ? "неуспешно" : "результат не указан");
                if (!string.IsNullOrWhiteSpace(probe.Method)) text.Append(" · ").Append(probe.Method);
                if (probe.HttpStatus.HasValue) text.Append(" · HTTP ").Append(probe.HttpStatus);
                if (probe.Ms.HasValue) text.Append(" · отклик ").Append(probe.Ms.Value.ToString("0.#", Cfg.Inv)).Append(" мс");
                if (probe.ElapsedMs.HasValue) text.Append(" · заняло ").Append(probe.ElapsedMs.Value.ToString("0.#", Cfg.Inv)).Append(" мс");
                if (!string.IsNullOrWhiteSpace(probe.Error)) text.Append(" · ").Append(probe.Error);
                if (!string.IsNullOrWhiteSpace(probe.Category)) text.Append(" [").Append(probe.Category).Append(']');
                if (probe.Addresses.Count > 0) text.Append(" · адреса: ").Append(string.Join(", ", probe.Addresses));
                text.AppendLine();
            }
            if (sample.Probes.Any(p => p.Group is "Icmp" or "Gateway"))
                text.AppendLine("Отсутствие ответа ICMP само по себе не доказывает обрыв" + (sample.IcmpTrusted ? "." : "; через туннель ICMP не определяет доступность.") );
            if (!string.IsNullOrWhiteSpace(sample.Advice)) text.AppendLine("Рекомендация: " + sample.Advice);
            return text.ToString().TrimEnd();
        }

        internal static string Text(Incident incident)
        {
            var text = new StringBuilder("NetWatch — подробности инцидента\n");
            text.AppendLine("Обнаружен: " + incident.Start.ToString(TimeFormat, Cfg.Inv));
            text.AppendLine("Состояние: " + Outcome(incident));
            if (incident.Latest != null) text.AppendLine("Последний проблемный замер: " + incident.Latest.At.ToString(TimeFormat, Cfg.Inv));
            if (!incident.Open) text.AppendLine("Завершён: " + incident.End.ToString(TimeFormat, Cfg.Inv));
            text.AppendLine("Наблюдаемая длительность: " + Math.Max(0, incident.Seconds) + " с; проблемных проверок: " + incident.SampleCount);
            text.AppendLine("Основной вывод: " + incident.Verdict + ". " + incident.Detail);
            void Phase(string name, IncidentSnapshot sample) { text.AppendLine("\n" + name); text.AppendLine(SnapshotText(sample)); }
            Phase("ДО · последний замер перед обнаружением", incident.Before);
            Phase("ВО ВРЕМЯ · максимальная тяжесть", incident.Peak ?? incident.Latest);
            if (incident.Latest != null && incident.Latest != incident.Peak) Phase("ВО ВРЕМЯ · последняя проверка", incident.Latest);
            Phase("ПОСЛЕ · первая успешная полная проверка", incident.After);
            text.AppendLine("\nХРОНОЛОГИЯ ИЗМЕНЕНИЙ");
            foreach (var change in incident.Changes) text.AppendLine(change.At.ToString("HH:mm:ss", Cfg.Inv) + " · " + change.Code + " · " + change.Text);
            if (incident.OmittedChanges > 0) text.AppendLine("Ранних изменений опущено из краткой истории: " + incident.OmittedChanges + ".");
            if (incident.DetailsExpired) text.AppendLine("Подробности этой записи освобождены из памяти; ищите сохранённый JSONL в папке журналов.");
            if (incident.OmittedSnapshots > 0) text.AppendLine("Промежуточных снимков опущено из памяти: " + incident.OmittedSnapshots + ".");
            text.AppendLine("\nЭто результаты контрольных проверок, а не доказательство недоступности всех сайтов или причины у провайдера.");
            return text.ToString();
        }
    }

    class PulseTick
    {
        public DateTime Ts; public bool Up, Ipv6Only; public double? Ms; public string Src = "";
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
        public static long IncidentRevision;
        public static DateTime StartedAt = DateTime.Now;
        public static DateTime ModeSince { get; private set; }
        public static Sample LatestSample => Rows.Count > 0 && Rows[^1].Ts >= ModeSince ? Rows[^1] : null;
        public static PulseTick LatestPulse => Pulse.Count > 0 && Pulse[^1].Ts >= ModeSince ? Pulse[^1] : null;

        // Keep the session timeline, but never let an old address or outage
        // stand in for the first observation of a different network family.
        public static void BeginNetworkMode(DateTime at)
        {
            lock (Lock)
            {
                CloseIncident(at, "gap");
                ModeSince = at;
                LastEgress = "";
                DownSince = null;
                LastSpeed = null;
                Sites.Clear();
            }
        }
        public static string LastEgress = "";
        public static int PulseTicks, PulseDownTicks, PulseOutages;
        public static double ObservedSeconds, PulseDownSeconds;
        public static DateTime? DownSince;

        // Результаты проверки сайтов: по одному последнему на каждый адрес.
        public static readonly Dictionary<string, SiteResult> Sites = new Dictionary<string, SiteResult>(StringComparer.OrdinalIgnoreCase);
        public static string LastManualIpv6 { get; set; }
        public static string LastScheduledIpv6 { get; set; }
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
            var recent = Pulse.Where(p => p.Ts >= cutoff && p.Ts >= ModeSince).ToArray();
            if (recent.Length < 2) return null;
            return Math.Round(100.0 * recent.Count(p => !p.Up) / recent.Length, 1);
        }

        // Разброс задержки пульса (джиттер) — по последним тактам.
        public static double? PulseJitter()
        {
            var v = new List<double>();
            DateTime cutoff = DateTime.Now.AddSeconds(-60);
            for (int i = Math.Max(0, Pulse.Count - 60); i < Pulse.Count; i++)
                if (Pulse[i].Ts >= cutoff && Pulse[i].Ts >= ModeSince)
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

        public static void RecordSample(Sample sample)
        {
            lock (Lock)
            {
                if (sample.Ts < ModeSince) return;
                var previous = LatestSample;
                // A delayed event still reaches CSV, but must not move an active
                // incident backwards or invent a recovery before its onset.
                if (previous != null && sample.Ts < previous.Ts) return;
                Rows.Add(sample);
                if (Rows.Count > 40000) Rows.RemoveRange(0, Rows.Count - 40000);
                if (sample.Verdict == "GAP" || sample.Verdict == "WAITING")
                {
                    CloseIncident(sample.Ts, "gap");
                    return;
                }
                if (sample.Sev == 0 && Current == null)
                {
                    if (sample.EgressIp != "") LastEgress = sample.EgressIp;
                    return;
                }
                var snapshot = IncidentDetails.Capture(sample, Pulse);
                if (sample.Sev > 0)
                {
                    bool began = Current == null;
                    if (began)
                    {
                        DateTime start = DownSince is DateTime outage && outage <= sample.Ts
                            && (previous == null || outage >= previous.Ts) ? outage : sample.Ts;
                        Current = new Incident { Start = start, End = sample.Ts, Verdict = sample.Verdict,
                            Detail = snapshot.Detail, Sev = sample.Sev, Open = true, Outcome = "ongoing" };
                        if (previous != null && previous.Verdict is not ("GAP" or "WAITING")
                            && (sample.Ts - previous.Ts).TotalSeconds <= Cfg.FullSeconds * 3 + 5)
                            Current.Before = IncidentDetails.Capture(previous, Pulse);
                    }
                    var old = Current.Latest;
                    bool changed = old == null || old.Code != snapshot.Code || old.Confidence != snapshot.Confidence
                        || old.ExitInterface != snapshot.ExitInterface || old.Gateway != snapshot.Gateway
                        || old.DnsServer != snapshot.DnsServer || old.EgressIp != snapshot.EgressIp;
                    if (changed)
                    {
                        string change = old == null ? "Первое обнаружение · " + snapshot.Title
                            : old.Code != snapshot.Code ? "Вывод изменился: " + old.Code + " → " + snapshot.Code + " · " + snapshot.Title
                            : "Изменились маршрут, DNS, адрес или уверенность в выводе.";
                        Current.Changes.Add(new IncidentChange { At = snapshot.At, Code = snapshot.Code, Text = change });
                        if (Current.Changes.Count > IncidentDetails.MaximumChanges)
                        { Current.Changes.RemoveAt(1); Current.OmittedChanges++; }
                    }
                    if (changed || Current.Timeline.Count == 0 || (snapshot.At - Current.Timeline[^1].At).TotalSeconds >= 60)
                    {
                        Current.Timeline.Add(snapshot);
                        if (Current.Timeline.Count > IncidentDetails.MaximumTimeline)
                        { Current.Timeline.RemoveAt(1); Current.OmittedSnapshots++; }
                    }
                    if (Current.Peak == null || snapshot.Severity > Current.Peak.Severity)
                    { Current.Peak = snapshot; Current.Sev = snapshot.Severity; Current.Detail = snapshot.Detail; }
                    Current.Latest = snapshot;
                    Current.SampleCount++;
                    Current.Mix.TryGetValue(sample.Verdict, out int count);
                    Current.Mix[sample.Verdict] = count + 1;
                    if (Current.Mix.Count > 32)
                    {
                        var oldest = Current.Mix.Keys.First(key => key != sample.Verdict);
                        Current.Mix.Remove(oldest);
                    }
                    Current.End = sample.Ts;
                    Current.Seconds = Math.Max(0, (int)(sample.Ts - Current.Start).TotalSeconds);
                    Current.Revision++;
                    IncidentRevision++;
                    if (began || changed) PersistIncident(Current, began ? "incident_started" : "incident_changed");
                }
                else if (Current != null)
                {
                    bool confirmed = (sample.Verdict is "OK" or "PROXY_REQUIRED" or "EGRESS_CHANGED")
                        && (snapshot.Probes.Any(p => p.Ok == true && p.Group is "HttpsByIp" or "HttpsByName" or "Proxy")
                            || sample.HttpsProbed > 0 && sample.HttpsOkN > 0 || sample.HttpOk && sample.HttpMs.HasValue);
                    CloseIncident(sample.Ts, confirmed ? "recovered" : "gap", confirmed ? snapshot : null);
                }
                if (sample.EgressIp != "") LastEgress = sample.EgressIp;
            }
        }

        static void PersistIncident(Incident incident, string kind)
        {
            try
            {
                Directory.CreateDirectory(Cfg.LogDir);
                // The existing Rust retention parser recognises this prefix and
                // date, including its rotated .1/.2.jsonl siblings.
                string path = Path.Combine(Cfg.LogDir, "netwatch-core-" + Day() + "-incidents.jsonl");
                string line = JsonSerializer.Serialize(new { schema = 2, at = DateTime.Now, kind, data = incident }, IncidentDetails.Json) + "\n";
                if (File.Exists(path) && new FileInfo(path).Length + Encoding.UTF8.GetByteCount(line) > 4 * 1024 * 1024)
                {
                    string first = Path.ChangeExtension(path, "1.jsonl"), second = Path.ChangeExtension(path, "2.jsonl");
                    if (File.Exists(second)) File.Delete(second);
                    if (File.Exists(first)) File.Move(first, second);
                    File.Move(path, first);
                }
                File.AppendAllText(path, line, new UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { Raise("incident-log", "Подробности не записаны", "Запись инцидента осталась в памяти: " + ex.Message, 2, 60); }
        }

        public static void CloseIncident(DateTime? at = null, string outcome = "stopped", IncidentSnapshot after = null)
        {
            if (Current == null) return;
            Current.End = at ?? DateTime.Now;
            if (Current.End < Current.Start) Current.End = Current.Start;
            Current.Seconds = Math.Max(0, (int)(Current.End - Current.Start).TotalSeconds);
            string dom = Current.Verdict;
            int best = -1;
            foreach (var kv in Current.Mix) if (kv.Value > best) { best = kv.Value; dom = kv.Key; }
            Current.Verdict = dom;
            Current.Open = false;
            Current.Outcome = outcome;
            Current.After = after;
            Current.Revision++;
            Current.Changes.Add(new IncidentChange { At = Current.End, Code = after?.Code ?? "",
                Text = IncidentDetails.Outcome(Current) });
            if (Current.Changes.Count > IncidentDetails.MaximumChanges)
            { Current.Changes.RemoveAt(1); Current.OmittedChanges++; }
            U.Append(IncPath(), string.Format(Cfg.Inv, "[{0:yyyy-MM-dd HH:mm:ss}] {1,5} c  {2,-18} {3}  |  {4}\r\n",
                Current.Start, Current.Seconds, dom, Verdicts.Text(dom), Current.Detail));
            PersistIncident(Current, "incident_closed");
            Incidents.Add(Current);
            if (Incidents.Count > IncidentDetails.MaximumDetailedIncidents)
            {
                var expired = Incidents[Incidents.Count - IncidentDetails.MaximumDetailedIncidents - 1];
                expired.Before = expired.Peak = expired.Latest = expired.After = null;
                expired.Timeline.Clear();
                expired.OmittedChanges += expired.Changes.Count;
                expired.Changes.Clear();
                expired.DetailsExpired = true;
                expired.Revision++;
            }
            if (Incidents.Count > 2000) Incidents.RemoveRange(0, Incidents.Count - 2000);
            Current = null;
            IncidentRevision++;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Сборщик
    // ─────────────────────────────────────────────────────────────────────────
}
