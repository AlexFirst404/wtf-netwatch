// Only transport and presentation DTOs live in .NET. Network work runs in Rust.
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;

namespace WtfNetWatch
{
    static class NativeBridge
    {
        internal static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            IncludeFields = true, PropertyNameCaseInsensitive = true
        };
        static readonly ConcurrentDictionary<string, Action<JsonElement>> jobs = new();
        static readonly object startGate = new();
        static bool started;
        static string lastConfig = "";
        static int cancellationVersion;
        internal static int CancellationVersion => Volatile.Read(ref cancellationVersion);

        static NativeBridge()
        {
            NativeLibrary.SetDllImportResolver(typeof(NativeBridge).Assembly, Resolve);
        }

        static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (name != "netwatch_core") return IntPtr.Zero;
            string libraryName = OperatingSystem.IsLinux() ? "libnetwatch_core.so" : "netwatch_core.dll";
            using var resource = assembly.GetManifestResourceStream("WtfNetWatch." + libraryName)
                ?? throw new FileNotFoundException("В сборке отсутствует Rust-ядро.");
            using var buffer = new MemoryStream();
            resource.CopyTo(buffer);
            byte[] bytes = buffer.ToArray();
            string hash = Convert.ToHexString(SHA256.HashData(bytes));
            string dir = Path.Combine(App.NativeCache, hash);
            Directory.CreateDirectory(dir);
            string dll = Path.Combine(dir, libraryName);
            bool valid = File.Exists(dll) && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dll))) == hash;
            if (!valid)
            {
                string temporary = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    File.WriteAllBytes(temporary, bytes);
                    File.Move(temporary, dll, true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            return NativeLibrary.Load(dll);
        }

        [DllImport("netwatch_core", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr nw_call([MarshalAs(UnmanagedType.LPUTF8Str)] string request);
        [DllImport("netwatch_core", CallingConvention = CallingConvention.Cdecl)]
        static extern void nw_free(IntPtr response);

        internal static JsonElement Call(object request)
        {
            IntPtr response = nw_call(JsonSerializer.Serialize(request, Json));
            if (response == IntPtr.Zero) throw new InvalidOperationException("Rust-ядро не вернуло результат.");
            try
            {
                string raw = Marshal.PtrToStringUTF8(response) ?? "{}";
                using var document = JsonDocument.Parse(raw);
                var root = document.RootElement;
                if (!root.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
                    throw new InvalidOperationException(root.TryGetProperty("error", out var error)
                        ? error.GetString() : "Ошибка протокола Rust-ядра.");
                return root.TryGetProperty("result", out var result) ? result.Clone() : default;
            }
            finally { nw_free(response); }
        }

        internal static void Start()
        {
            lock (startGate)
            {
                if (started) return;
                var config = Configuration();
                Call(new { action = "start", config });
                lastConfig = JsonSerializer.Serialize(config, Json);
                started = true;
            }
        }

        static object Configuration()
        {
            var input = App.Cfg2.Sites.ToArray();
            var sites = input.Where(Settings.ValidSite).Take(64).ToArray();
            if (sites.Length != input.Length)
                Store.Raise("settings-sites", "Проверьте список сайтов",
                    "Мониторинг продолжается. Неверные HTTP(S)-адреса и адреса после первых 64 пропущены.", 1);
            return new
            {
            App.Cfg2.PulseSeconds, App.Cfg2.FullSeconds, App.Cfg2.HeavyMinutes,
            App.Cfg2.AlertLatencyMs, App.Cfg2.AlertJitterMs, App.Cfg2.AlertLossPct,
            App.Cfg2.LogKeepDays, Cfg.LogDir,
            App.Cfg2.SiteCheckEnabled, App.Cfg2.SiteCheckMinutes,
            App.Cfg2.Ipv6Only, App.Cfg2.Ipv6Enabled, App.Cfg2.Ipv6Minutes, App.Cfg2.Ipv6Source, App.Cfg2.Ipv6Target,
                Sites = sites, App.Cfg2.SpeedTestEnabled, App.Cfg2.SpeedTestMinutes
            };
        }

        internal static void UpdateConfiguration()
        {
            var config = Configuration();
            string serialized = JsonSerializer.Serialize(config, Json);
            if (serialized == lastConfig) return;
            Call(new { action = "config", config });
            lastConfig = serialized;
        }

        internal static void Stop()
        {
            CancelActive();
            lock (startGate)
            {
                if (!started) return;
                try { Call(new { action = "stop" }); }
                finally { started = false; }
            }
        }

        internal static T Tool<T>(string action, object parameters, Action<JsonElement> progress = null,
            Func<bool> cancellationRequested = null)
        {
            string id = Guid.NewGuid().ToString("N");
            jobs[id] = progress ?? (_ => { });
            try
            {
                if (cancellationRequested?.Invoke() == true) throw new OperationCanceledException();
                var fields = JsonSerializer.Deserialize<System.Collections.Generic.Dictionary<string, JsonElement>>(
                    JsonSerializer.Serialize(parameters, Json), Json);
                fields["action"] = JsonSerializer.SerializeToElement(action);
                fields["id"] = JsonSerializer.SerializeToElement(id);
                fields["ipv6_only"] = JsonSerializer.SerializeToElement(App.Cfg2.Ipv6Only);
                var result = Call(fields);
                return result.Deserialize<T>(Json) ?? throw new InvalidOperationException("Пустой результат проверки.");
            }
            finally { jobs.TryRemove(id, out _); }
        }

        internal static void CancelActive()
        {
            Interlocked.Increment(ref cancellationVersion);
            foreach (string id in jobs.Keys)
                try { Call(new { action = "cancel", id }); } catch (Exception ex) { App.LogCrash(ex); }
        }

        internal static void Poll()
        {
            var events = Call(new { action = "poll" });
            if (events.ValueKind != JsonValueKind.Array) return;
            foreach (var ev in events.EnumerateArray())
            {
                string kind = ev.GetProperty("kind").GetString();
                if (!ev.TryGetProperty("data", out var data)) continue;
                if (kind == "progress")
                {
                    if (ev.TryGetProperty("id", out var id) && jobs.TryGetValue(id.GetString(), out var callback))
                        try { callback(data); } catch (Exception ex) { App.LogCrash(ex); }
                    continue;
                }
                Collector.Accept(kind, data);
            }
        }
    }
}
