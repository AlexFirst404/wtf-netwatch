using System;
using System.Text.Json;
using System.Threading;

namespace WtfNetWatch
{
    // Rust owns scheduling and networking; this is a projection for the original UI.
    static class Collector
    {
        static volatile bool stopped;
        static int refreshConfig;
        public static void RefreshConfiguration() => Interlocked.Exchange(ref refreshConfig, 1);
        public static bool Stop
        {
            get => stopped;
            set
            {
                stopped = value;
                if (!value) return;
                try { NativeBridge.Stop(); } catch (Exception ex) { App.LogCrash(ex); }
                lock (Store.Lock) Store.CloseIncident();
            }
        }
        public static string StatusLine = "Запускается ядро Rust…";

        public static void Run()
        {
            try
            {
                Store.EnsureFiles();
                var info = NativeBridge.Call(new { action = "info" });
                if (info.TryGetProperty("verdicts", out var verdicts))
                    foreach (var verdict in verdicts.EnumerateArray())
                    {
                        string Get(string key) => verdict.TryGetProperty(key, out var value) ? value.GetString() ?? "" : "";
                        Verdicts.All[Get("Code")] = new VInfo(verdict.GetProperty("Sev").GetInt32(),
                            Get("Text"), Get("Fix"), Get("Culprit"));
                    }
                if (Stop) return;
                NativeBridge.Start();
                DateTime configAt = DateTime.MinValue;
                while (!Stop)
                {
                    NativeBridge.Poll();
                    if (Interlocked.Exchange(ref refreshConfig, 0) != 0 || (DateTime.UtcNow - configAt).TotalSeconds >= 1)
                    {
                        try { NativeBridge.UpdateConfiguration(); }
                        catch (Exception ex) { Store.Raise("settings", "Настройки ядра не применены", ex.Message, 2); }
                        configAt = DateTime.UtcNow;
                    }
                    Thread.Sleep(100);
                }
            }
            catch (Exception ex)
            {
                App.LogCrash(ex);
                StatusLine = "Ядро не отвечает: " + ex.Message;
                Store.Raise("core", "Мониторинг остановлен", StatusLine, 3);
                Accept("sample", JsonSerializer.SerializeToElement(new Sample {
                    Ts = DateTime.Now, Sev = 3, Verdict = "CORE_ERROR", Detail = StatusLine
                }, NativeBridge.Json));
            }
            finally
            {
                try { NativeBridge.Stop(); } catch (Exception ex) { App.LogCrash(ex); }
                lock (Store.Lock) Store.CloseIncident();
            }
        }

        public static void RunExtras() { } // Automatic checks are scheduled by Rust.

        internal static void Accept(string kind, JsonElement data)
        {
            if (Stop) return;
            if (data.TryGetProperty("Ipv6Only", out var mode) && mode.GetBoolean() != App.Cfg2.Ipv6Only)
                return;
            switch (kind)
            {
                case "pulse":
                    var pulse = data.Deserialize<PulseTick>(NativeBridge.Json);
                    pulse.Ts = pulse.Ts.ToLocalTime();
                    lock (Store.Lock)
                    {
                        if (pulse.Ts < Store.ModeSince) return;
                        if (Store.LatestPulse is { } previous)
                        {
                            double seconds = (pulse.Ts - previous.Ts).TotalSeconds;
                            if (seconds >= 0 && seconds <= Cfg.PulseSeconds * 3 + 5)
                            {
                                Store.ObservedSeconds += seconds;
                                if (!previous.Up) Store.PulseDownSeconds += seconds;
                            }
                            else
                            {
                                Store.DownSince = null;
                                Store.CloseIncident(previous.Ts, "gap");
                            }
                        }
                        if (!pulse.Up && !Store.DownSince.HasValue) Store.PulseOutages++;
                        Store.Pulse.Add(pulse);
                        if (Store.Pulse.Count > 86400) Store.Pulse.RemoveRange(0, Store.Pulse.Count - 86400);
                        Store.PulseTicks++;
                        if (!pulse.Up) Store.PulseDownTicks++;
                        Store.DownSince = pulse.Up ? null : Store.DownSince ?? pulse.Ts;
                    }
                    Store.EnsureFiles();
                    Store.WritePulse(pulse);
                    break;
                case "sample":
                    var sample = data.Deserialize<Sample>(NativeBridge.Json);
                    if (sample.Verdict == "CORE_ERROR") sample.Ipv6Only = App.Cfg2.Ipv6Only;
                    sample.Ts = sample.Ts.ToLocalTime();
                    Store.RecordSample(sample);
                    Store.EnsureFiles();
                    Store.WriteSample(sample);
                    StatusLine = sample.Detail;
                    break;
                case "ipv6":
                    string ipv6 = data.GetProperty("Report").GetString();
                    var completed = data.GetProperty("At").GetDateTimeOffset().ToLocalTime();
                    lock (Store.Lock) Store.LastScheduledIpv6 = $"IPv6 по расписанию · {completed:dd.MM.yyyy HH:mm:ss zzz}\n{ipv6}";
                    break;
                case "site":
                    var site = data.Deserialize<SiteResult>(NativeBridge.Json);
                    lock (Store.Lock)
                    {
                        Store.Sites.TryGetValue(site.Url, out var previousSite);
                        Store.Sites[site.Url] = site;
                        if (App.Cfg2.NotifyOnSite && !site.Ok && (previousSite == null || previousSite.Ok))
                            Store.Raise("site:" + site.Url, "Сайт не прошёл проверку", site.Url + ": " + site.Stage + ". " + site.Error, 1);
                    }
                    break;
                case "speed":
                    var speed = data.Deserialize<SpeedResult>(NativeBridge.Json);
                    if (!speed.Cancelled && speed.Bytes > 0)
                        lock (Store.Lock)
                        {
                            Store.LastSpeed = speed.Mbps;
                            Store.Speed.Add(new(DateTime.Now, speed.Mbps));
                            if (Store.Speed.Count > 500) Store.Speed.RemoveAt(0);
                        }
                    break;
                case "alert":
                    var alert = data.Deserialize<Store.Alert>(NativeBridge.Json);
                    if (App.Cfg2.NotifyOnLatency || alert.Kind == "core")
                        Store.Raise(alert.Kind, alert.Title, alert.Body, alert.Sev);
                    break;
                case "log":
                    if (data.TryGetProperty("Level", out var level) && level.GetString() == "error")
                    {
                        string message = data.TryGetProperty("Message", out var text) ? text.GetString() : "Не удалось записать журнал.";
                        Store.Raise("logging", "Ошибка записи журнала", message, 2);
                    }
                    break;
            }
            Store.RaiseChanged();
        }

        public static void CheckAllSites()
        {
            int cancellation = NativeBridge.CancellationVersion;
            foreach (string url in App.Cfg2.Sites.ToArray())
            {
                if (Stop || cancellation != NativeBridge.CancellationVersion) break;
                if (!Settings.ValidSite(url)) continue;
                var result = Tools.CheckSite(url, 8000);
                if (cancellation != NativeBridge.CancellationVersion) break;
                Accept("site", JsonSerializer.SerializeToElement(result, NativeBridge.Json));
            }
            Store.RaiseChanged();
        }
    }
}
