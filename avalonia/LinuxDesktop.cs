using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace WtfNetWatch
{
    static class LinuxDesktop
    {
        static string UserDirectory => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        static string Xdg(string variable, string fallback)
        {
            string value = Environment.GetEnvironmentVariable(variable);
            return !string.IsNullOrEmpty(value) && Path.IsPathFullyQualified(value) ? value : fallback;
        }

        static string XdgAppDirectory(string variable, string fallback) =>
            Path.Combine(Xdg(variable, Path.Combine(UserDirectory, fallback)), "wtf-netwatch");

        internal static string ConfigDirectory => XdgAppDirectory("XDG_CONFIG_HOME", ".config");
        internal static string StateDirectory => XdgAppDirectory("XDG_STATE_HOME", ".local/state");
        internal static string CacheDirectory => XdgAppDirectory("XDG_CACHE_HOME", ".cache");
        static string AutostartFile => Path.Combine(Xdg("XDG_CONFIG_HOME", Path.Combine(UserDirectory, ".config")),
            "autostart", "wtf-netwatch.desktop");

        internal static bool IsAutostartOn() => File.Exists(AutostartFile);

        internal static void SetAutostart(bool on, string executable)
        {
            if (!on)
            {
                File.Delete(AutostartFile);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(AutostartFile));
            // Exec uses Desktop Entry quoting, not shell quoting. Percent introduces field codes.
            if (executable.Contains('\n') || executable.Contains('\r'))
                throw new IOException("Недопустимый путь к приложению для автозапуска.");
            string quoted = executable.Replace("\\", "\\\\\\\\").Replace("\"", "\\\\\"")
                .Replace("`", "\\\\`").Replace("$", "\\\\$").Replace("%", "%%");
            File.WriteAllText(AutostartFile, "[Desktop Entry]\nType=Application\nName=" + App.DisplayName + "\n" +
                "Exec=\"" + quoted + "\" --tray\nTerminal=false\nX-GNOME-Autostart-enabled=true\n");
        }

        internal static bool HasTrayHost()
        {
            if (!OperatingSystem.IsLinux()) return OperatingSystem.IsWindows();
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"))) return false;
            try
            {
                var start = new ProcessStartInfo("gdbus")
                {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
                };
                foreach (string arg in new[] { "call", "--session", "--dest", "org.kde.StatusNotifierWatcher",
                    "--object-path", "/StatusNotifierWatcher", "--method", "org.freedesktop.DBus.Properties.Get",
                    "org.kde.StatusNotifierWatcher", "IsStatusNotifierHostRegistered" })
                    start.ArgumentList.Add(arg);
                using var process = Process.Start(start);
                if (!process.WaitForExit(350))
                {
                    process.Kill();
                    return false;
                }
                return process.ExitCode == 0 && process.StandardOutput.ReadToEnd().Contains("true", StringComparison.Ordinal);
            }
            catch { return false; }
        }

        internal static void RingBell()
        {
            IntPtr display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero) return;
            try { XBell(display, 0); }
            finally { XCloseDisplay(display); }
        }

        [DllImport("libX11.so.6")]
        static extern IntPtr XOpenDisplay(IntPtr name);
        [DllImport("libX11.so.6")]
        static extern int XBell(IntPtr display, int percent);
        [DllImport("libX11.so.6")]
        static extern int XCloseDisplay(IntPtr display);
    }

    // The file lock is released by Linux when the owner exits. A second launch
    // requests window activation through a private runtime file, without binding a port.
    [SupportedOSPlatform("linux")]
    sealed class LinuxInstance : IDisposable
    {
        readonly FileStream fileLock;
        readonly ManualResetEvent stopping = new(false);
        readonly Thread listener;

        LinuxInstance(FileStream fileLock, string request, DateTime seen, Action activate)
        {
            this.fileLock = fileLock;
            listener = new Thread(() =>
            {
                while (!stopping.WaitOne(250))
                {
                    DateTime written = File.GetLastWriteTimeUtc(request);
                    if (written == seen) continue;
                    seen = written;
                    activate();
                }
            }) { IsBackground = true, Name = "netwatch-show-window" };
            listener.Start();
        }

        internal static LinuxInstance Start(bool screenshot, Action activate)
        {
            string display = Environment.GetEnvironmentVariable("DISPLAY") ?? "";
            string session = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(display))).Substring(0, 16);
            string runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            string directory = !string.IsNullOrEmpty(runtime) && Path.IsPathFullyQualified(runtime)
                ? Path.Combine(runtime, "wtf-netwatch") : Path.Combine(LinuxDesktop.StateDirectory, "run");
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string prefix = Path.Combine(directory, session + (screenshot ? "-shot" : ""));
            string request = prefix + ".show";
            DateTime seen = File.GetLastWriteTimeUtc(request);
            var file = new FileStream(prefix + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            try { file.Lock(0, 1); }
            catch (IOException)
            {
                file.Dispose();
                using var signal = new FileStream(request, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
                signal.WriteByte(1);
                return null;
            }
            return new LinuxInstance(file, request, seen, activate);
        }

        public void Dispose()
        {
            stopping.Set();
            listener.Join();
            stopping.Dispose();
            fileLock.Dispose();
        }
    }
}
