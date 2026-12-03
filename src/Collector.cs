using System;
using System.Text.Json;
using System.Threading;

namespace WtfNetWatch
{
    // Rust owns scheduling and networking; this is a projection for the original UI.
    static class Collector
    {
        static volatile bool stopped;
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
                    if ((DateTime.UtcNow - configAt).TotalSeconds >= 1)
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
            switch (kind)
            {
                case "pulse":
                    var pulse = data.Deserialize<PulseTick>(NativeBridge.Json);
                    pulse.Ts = pulse.Ts.ToLocalTime();
                    lock (Store.Lock)
                    {
                        if (Store.Pulse.Count > 0)
                        {
                            var previous = Store.Pulse[^1];
                            double seconds = (pulse.Ts - previous.Ts).TotalSeconds;
                            if (seconds >= 0 && seconds <= Cfg.PulseSeconds * 3 + 5)
                            {
                                Store.ObservedSeconds += seconds;
                                if (!previous.Up) Store.PulseDownSeconds += seconds;
                            }
                            else
                            {
                                Store.DownSince = null;
                                Store.CloseIncident(previous.Ts);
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
                    sample.Ts = sample.Ts.ToLocalTime();
                    lock (Store.Lock)
                    {
                        Store.Rows.Add(sample);
                        if (Store.Rows.Count > 40000) Store.Rows.RemoveRange(0, Store.Rows.Count - 40000);
                        if (sample.Sev > 0 && sample.Verdict != "GAP")
                        {
                            Store.Current ??= new Incident { Start = sample.Ts, Verdict = sample.Verdict,
                                Detail = sample.Detail, Sev = sample.Sev, Open = true };
                            if (sample.Sev >= Store.Current.Sev)
                            { Store.Current.Sev = sample.Sev; Store.Current.Detail = sample.Detail; }
                            Store.Current.Mix.TryGetValue(sample.Verdict, out int count);
                            Store.Current.Mix[sample.Verdict] = count + 1;
                            Store.Current.End = sample.Ts;
                            Store.Current.Seconds = Math.Max(0, (int)(sample.Ts - Store.Current.Start).TotalSeconds);
                        }
                        else Store.CloseIncident(sample.Ts);
                        if (sample.EgressIp != "") Store.LastEgress = sample.EgressIp;
                    }
                    Store.EnsureFiles();
                    Store.WriteSample(sample);
                    StatusLine = sample.Detail;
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
