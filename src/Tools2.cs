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
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;

namespace WtfNetWatch
{
#pragma warning disable CS0649 // DTO fields are populated by System.Text.Json from Rust results.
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
        public long Sent, Received, ElapsedMs, SampleStart = 1;
        public double Min, Avg, Max, Jitter, P95;
        public double LossPct;
        public string Verdict = "", Details = ""; public bool Cancelled;
        public bool JitterKnown;
        public string Advice = "";
        public List<double?> Samples = new List<double?>();
        public string Target = "";
        public string Method = "";
    }

    class StabilityProgress
    {
        public long Sent, Received, Total;
        public double? Ms, Fraction;
        [JsonPropertyName("elapsed_ms")] public long ElapsedMs;
    }

    // ── Результат замера скорости
    class SpeedResult
    {
        // The background monitor still reads these fields from its lightweight download test.
        public double Mbps;
        public double? IdleLatency, LoadedLatency;
        public long Bytes;
        public double Seconds;
        public List<double> Samples = new List<double>();
        public string Verdict = "", Details = ""; public bool Cancelled;

        public double? DownloadMbps, UploadMbps, DownloadLatency, UploadLatency;
        public double? IdleJitter, DownloadJitter, UploadJitter;
        public long DownloadBytes, UploadBytes, UploadAttemptedBytes, TrafficLimitBytes;
        public double DownloadSeconds, UploadSeconds, DurationSeconds;
        public List<double> DownloadSamples = new List<double>(), UploadSamples = new List<double>();
        public bool Complete, Partial, DownloadComplete, UploadComplete;
        public string Status = "", DownloadStatus = "", UploadStatus = "", Server = "", Method = "";
        public string Error = "", DownloadError = "", UploadError = "";
    }

    class SpeedProgress
    {
        public string Phase = "";
        public double? Fraction, Mbps;
        [JsonPropertyName("phase_fraction")] public double? PhaseFraction;
        [JsonPropertyName("download_mbps")] public double? DownloadMbps;
        [JsonPropertyName("upload_mbps")] public double? UploadMbps;
        [JsonPropertyName("download_bytes")] public long DownloadBytes;
        [JsonPropertyName("upload_bytes")] public long UploadBytes;
        [JsonPropertyName("upload_attempted_bytes")] public long UploadAttemptedBytes;
    }

#pragma warning restore CS0649
    static class Tools2
    {
        public static void CancelActive() => NativeBridge.CancelActive();
        public static SiteDetail CheckSiteDetailed(string url, int timeoutMs)
            => NativeBridge.Tool<SiteDetail>("site", new { url, timeout_ms = timeoutMs });
        public static List<PathNode> PathTo(string target, int maxHops)
            => NativeBridge.Tool<List<PathNode>>("trace", new { target, max_hops = maxHops });
        public static StabilityResult Stability(string target, int count, bool useIcmp, Action<int, int> progress)
            => NativeBridge.Tool<StabilityResult>("stability", new { target, count, icmp = useIcmp }, data =>
            {
                if (data.TryGetProperty("sent", out var sent) && data.TryGetProperty("total", out var total))
                    progress?.Invoke(sent.GetInt32(), total.GetInt32());
            });
        public static StabilityResult Stability(string target, int count, long? seconds, bool continuous, bool useIcmp,
            Action<StabilityProgress> progress, Func<bool> cancellationRequested)
            => NativeBridge.Tool<StabilityResult>("stability", new { target, count, seconds, continuous, icmp = useIcmp }, data =>
            {
                var update = data.Deserialize<StabilityProgress>(NativeBridge.Json);
                if (update != null) progress?.Invoke(update);
            }, cancellationRequested);
        public static SpeedResult SpeedTest(bool extended, Action<SpeedProgress> progress)
            => NativeBridge.Tool<SpeedResult>("speed", new { extended, mode = "full" }, data =>
            {
                var update = data.Deserialize<SpeedProgress>(NativeBridge.Json);
                if (update != null) progress?.Invoke(update);
            });
        public static List<PathNode> CurrentNodes()
        {
            var nodes = new List<PathNode>();
            Sample sample;
            lock (Store.Lock) sample = Store.LatestSample;
            if (sample == null) return nodes;
            nodes.Add(new PathNode { Hop = 0, Ip = sample.Ipv6Only && sample.LocalIp == "" ? "Нет адреса маршрута IPv6" : sample.LocalIp, Role = "этот компьютер",
                Note = sample.Iface + " · " + sample.IfaceType, Responds = sample.PhysUp });
            if (sample.GwIp != "") nodes.Add(new PathNode { Hop = 1, Ip = sample.GwIp,
                Role = "локальный шлюз", Rtt = sample.GwRtt, Responds = sample.GwAlive ?? false,
                Note = sample.GwAlive == true ? "Ответил на ICMP" : "Нет ответа ICMP; возможна фильтрация. Это не доказывает обрыв." });
            if (sample.VpnTunnel) nodes.Add(new PathNode { Hop = 2, Ip = sample.TunGwIp,
                Role = "туннель", Note = sample.ExitIf + "; наличие VPN само по себе не означает неисправность" });
            if (sample.DnsSysIp != "") nodes.Add(new PathNode { Hop = 3, Ip = sample.DnsSysIp,
                Role = "DNS", Responds = sample.ResolverOk,
                Note = sample.ResolverOk ? "Контрольное имя разрешено" : "Контрольное имя не разрешено; подробности в журнале" });
            if (sample.ProxyEnabled && !sample.Ipv6Only) nodes.Add(new PathNode { Hop = 4, Ip = sample.Proxy,
                Role = "настройка прокси", Note = sample.ProxySource + "; пробы прямого пути оцениваются отдельно" });
            if (sample.EgressIp != "") nodes.Add(new PathNode { Hop = 5, Ip = sample.EgressIp,
                Role = "внешний адрес", Note = "Адрес, наблюдаемый контрольным сервером" });
            return nodes;
        }
    }
}
