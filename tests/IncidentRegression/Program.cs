using System.Text.Json;
using WtfNetWatch;

string fixture = Path.Combine(Path.GetTempPath(), "netwatch-incidents-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fixture);
Cfg.LogDir = fixture;
int assertions = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    assertions++;
    Console.WriteLine("PASS " + message);
}
JsonElement Parse(string json) { using var document = JsonDocument.Parse(json); return document.RootElement.Clone(); }
DateTime start = DateTime.Now.AddHours(-2);
Sample Sample(int seconds, string code, int severity, string probes = null) => new()
{
    Ts = start.AddSeconds(seconds), Verdict = code, Sev = severity, VerdictText = code,
    Detail = "Measured " + code, Confidence = "medium", CycleMs = 1850,
    Iface = "fixture0", LocalIp = "192.0.2.2", GwIp = "192.0.2.1", ExitIf = "fixture0", DnsSysIp = "192.0.2.53",
    ProbeResults = probes == null ? null : Parse(probes)
};
const string healthy = "{\"HttpsByIp\":[{\"Target\":\"https://192.0.2.1/\",\"Method\":\"HTTPS\",\"Ok\":true,\"Ms\":21,\"ElapsedMs\":22,\"Status\":200}]}";
const string brokenDns = "{\"SystemDns\":[{\"Target\":\"example.test\",\"Method\":\"SYSTEM_DNS\",\"Ok\":false,\"ElapsedMs\":1800,\"Error\":\"timeout\"}],\"HttpsByIp\":[{\"Target\":\"https://user:password@example.test/check?token=private\",\"Method\":\"HTTPS\",\"Ok\":true,\"Ms\":22,\"ElapsedMs\":25,\"Status\":200,\"Body\":\"must-not-persist\"}]}";
try
{
    Store.RecordSample(Sample(0, "OK", 0, healthy));
    Store.Pulse.Add(new PulseTick { Ts = start.AddSeconds(5), Up = true });
    Store.Pulse.Add(new PulseTick { Ts = start.AddSeconds(10), Up = false });
    Store.DownSince = start.AddSeconds(10);
    Store.RecordSample(Sample(15, "DNS_SYSTEM", 2, brokenDns));
    var incident = Store.Current;
    Check(incident != null && incident.Open && incident.Before.At == start, "captures measured context before a new incident");
    Check(incident.Start == start.AddSeconds(10) && incident.SampleCount == 1, "onset uses an observed pulse transition when available");
    Check(incident.Latest.PulseSamples == 2 && incident.Latest.PulseFailed == 1, "snapshot preserves actual pulse sample counts");
    Check(incident.Latest.CycleMs == 1850 && incident.Latest.Probes[0].ElapsedMs == 1800
          && incident.Latest.Probes[0].Ms == null, "timeout duration stays distinct from a successful latency");
    string during = IncidentDetails.Text(incident);
    Check(!during.Contains("password") && !during.Contains("token=private") && !during.Contains("must-not-persist"), "incident projections redact URL credentials and query and exclude response bodies");
    var stronger = Sample(30, "OUTAGE", 3, brokenDns);
    stronger.ExitIf = "friend-custom";
    Store.RecordSample(stronger);
    Check(incident.Changes.Count == 2 && incident.Changes[^1].Text.Contains("DNS_SYSTEM → OUTAGE"), "records cause changes in chronological order");
    Check(incident.Peak.Code == "OUTAGE" && incident.Sev == 3, "preserves the first peak severity measurement");
    var steady = Sample(45, "OUTAGE", 3, brokenDns);
    steady.ExitIf = "friend-custom";
    Store.RecordSample(steady);
    Check(incident.SampleCount == 3 && incident.Changes.Count == 2 && incident.Latest.At == steady.Ts, "steady samples update the latest evidence without inventing cause changes");
    Store.RecordSample(Sample(60, "OK", 0, healthy));
    Check(Store.Current == null && incident.Outcome == "recovered" && incident.After.At == start.AddSeconds(60), "only a successful measured check confirms recovery");
    Check(incident.After.Probes[0].Ok == true && incident.Before.At < incident.Peak.At && incident.Peak.At < incident.After.At, "before peak and recovery are separate real snapshots");
    const string displayedTime = "dd.MM.yyyy HH:mm:ss zzz";
    Check(IncidentDetails.Text(incident).Contains("Последний проблемный замер: " + steady.Ts.ToString(displayedTime, Cfg.Inv))
          && IncidentDetails.Text(incident).Contains("Завершён: " + start.AddSeconds(60).ToString(displayedTime, Cfg.Inv)), "export distinguishes the last failure measurement from incident completion");

    string journal = Directory.GetFiles(fixture, "netwatch-core-*-incidents.jsonl").Single();
    var records = File.ReadAllLines(journal).Select(line => JsonDocument.Parse(line)).ToArray();
    Check(records.Any(row => row.RootElement.GetProperty("kind").GetString() == "incident_closed"), "detailed incident survives in a separate schema-versioned JSONL");
    foreach (var record in records) record.Dispose();
    Check(File.ReadAllText(Store.IncPath()).StartsWith("["), "legacy incident log remains compatible");

    Store.DownSince = null;
    Store.RecordSample(Sample(75, "DNS_SYSTEM", 2));
    var unconfirmed = Store.Current;
    int rowsBeforeDelayed = Store.Rows.Count;
    Store.RecordSample(Sample(65, "OUTAGE", 3, brokenDns));
    Check(Store.Rows.Count == rowsBeforeDelayed && unconfirmed.Latest.At == start.AddSeconds(75), "a delayed event does not reorder chart rows or move incident evidence backwards");
    Store.RecordSample(Sample(90, "OK", 0));
    Check(unconfirmed.Outcome == "gap" && unconfirmed.After == null, "an unmeasured zero-severity sample cannot claim recovery");
    Check(IncidentDetails.SnapshotText(unconfirmed.Latest).Contains("Подробные результаты отдельных проб в этой записи отсутствуют"), "older DTOs report absent evidence instead of false DNS or HTTPS results");
    Store.RecordSample(Sample(105, "OUTAGE", 3));
    var stopped = Store.Current;
    Store.CloseIncident(start.AddSeconds(110));
    Check(stopped.Outcome == "stopped" && stopped.After == null, "stopping monitoring is not labelled as a successful recovery");
    Store.RecordSample(Sample(120, "OUTAGE", 3));
    var gap = Store.Current;
    Store.RecordSample(Sample(135, "GAP", 0));
    Check(gap.Outcome == "gap" && gap.After == null, "sleep or observation gaps interrupt incident evidence");

    Store.RecordSample(Sample(150, "DNS_SYSTEM", 2, brokenDns));
    var longIncident = Store.Current;
    for (int i = 1; i < 80; i++) Store.RecordSample(Sample(150 + i * 15, i % 2 == 0 ? "DNS_SYSTEM" : "OUTAGE", i % 2 == 0 ? 2 : 3, brokenDns));
    Check(longIncident.Timeline.Count <= IncidentDetails.MaximumTimeline && longIncident.Changes.Count <= IncidentDetails.MaximumChanges
          && longIncident.OmittedSnapshots > 0 && longIncident.OmittedChanges > 0, "long incidents keep bounded snapshots and changes");
    Check(longIncident.Timeline[0].At == start.AddSeconds(150), "bounded timelines retain the initial measurement");
    Store.CloseIncident(start.AddSeconds(1400));
    for (int i = 0; i < 68; i++)
    {
        Store.RecordSample(Sample(1500 + i * 30, "OUTAGE", 3, brokenDns));
        Store.RecordSample(Sample(1515 + i * 30, "OK", 0, healthy));
    }
    Check(incident.DetailsExpired && incident.Before == null && incident.Timeline.Count == 0, "old summaries release their detailed evidence from memory");
    Check(Store.Incidents.Count(i => !i.DetailsExpired) <= IncidentDetails.MaximumDetailedIncidents, "the number of detailed retained incidents is bounded globally");
    File.WriteAllText(journal, new string(' ', 4 * 1024 * 1024));
    Store.RecordSample(Sample(4000, "OUTAGE", 3, brokenDns));
    Store.CloseIncident(start.AddSeconds(4015));
    Check(File.Exists(Path.ChangeExtension(journal, "1.jsonl")) && new FileInfo(journal).Length < 4 * 1024 * 1024, "detailed journals rotate at the configured size");
    var escaped = Store.Incidents[^1];
    escaped.Detail = "<script>alert(\"fixture\")</script>";
    string html = Report.Build();
    Check(html.Contains("&lt;script&gt;alert(&quot;fixture&quot;)&lt;/script&gt;")
          && !html.Contains(escaped.Detail) && html.Contains("Контекст, проверки и хронология"), "HTML report includes incident evidence with escaped user data");
    string raw = string.Join("", Directory.GetFiles(fixture, "*incidents*.jsonl").Select(File.ReadAllText));
    Check(!raw.Contains("must-not-persist") && !raw.Contains("token=private") && !raw.Contains("password"), "persisted details contain only redacted compact measurements");
    Store.RecordSample(Sample(4050, "OUTAGE", 3, brokenDns));
    var beforeSwitch = Store.Current;
    Store.Pulse.Add(new PulseTick { Ts = start.AddSeconds(4051), Up = false });
    Store.DownSince = start.AddSeconds(4051);
    Store.LastSpeed = 90;
    int timelineSize = Store.Rows.Count;
    Store.BeginNetworkMode(start.AddSeconds(4060));
    Check(beforeSwitch.Outcome == "gap" && Store.DownSince == null, "switching families never announces an outage recovery");
    Check(Store.LatestSample == null && Store.LatestPulse == null && Store.LastSpeed == null, "old network results are hidden during the first probe");
    Store.RecordSample(Sample(4058, "OUTAGE", 3, brokenDns));
    Check(Store.Rows.Count == timelineSize && Store.Current == null, "late old measurements cannot reopen incidents or overwrite the session timeline");
    var v6 = Sample(4061, "IPV6_NO_ROUTE", 3);
    v6.Ipv6Only = true;
    Store.RecordSample(v6);
    Check(Store.LatestSample == v6 && Store.Current.Before == null && Store.Current.Latest.PulseSamples == 0,
          "IPv6 incident evidence excludes previous auto-mode measurements");
    Store.CloseIncident(start.AddSeconds(4062));
    Console.WriteLine($"{assertions} incident regressions passed.");
}
finally { Directory.Delete(fixture, true); }

namespace WtfNetWatch
{
    static class App { public const string Version = "regression"; }
    class SiteResult
    {
        public string Url = "", Stage = "", Error = "", Ip = "";
        public bool Ok;
        public int Status;
        public double? DnsMs, ConnectMs, TlsMs, TtfbMs;
    }
}
