// Общее состояние приложения. Класс называется App, потому что на него ссылается
// общее ядро (Engine, Tools) — имя менять нельзя. Avalonia-приложение живёт
// в отдельном классе AvApp.

using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Microsoft.Win32;
using WtfNetWatch.Ui;

namespace WtfNetWatch
{
    static class App
    {
        public const string Version = "4.4";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "WTF NetWatch";

        public static Settings Cfg2 = new Settings();

        public static void InitPaths()
        {
            string exe = ExePath();
            Cfg.BaseDir = Path.GetDirectoryName(exe);
            Cfg.LogDir = PickDir(Path.Combine(Cfg.BaseDir, "logs"),
                                 Path.Combine(Local(), "logs"));
            Settings.FilePath = Path.Combine(
                Writable(Cfg.BaseDir) ? Cfg.BaseDir : Local(), "settings.ini");
        }

        static string Local()
        {
            string d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WtfNetWatch");
            try { Directory.CreateDirectory(d); } catch { }
            return d;
        }
        static bool Writable(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string p = Path.Combine(dir, ".wt");
                File.WriteAllText(p, "x"); File.Delete(p);
                return true;
            }
            catch { return false; }
        }
        // Логи кладём рядом с программой, но если папка защищена от записи
        // (например, Program Files) — уходим в профиль пользователя.
        static string PickDir(string first, string fallback)
        {
            if (Writable(first)) return first;
            try { Directory.CreateDirectory(fallback); } catch { }
            return fallback;
        }

        public static string ExePath()
        {
            try
            {
                var m = Process.GetCurrentProcess().MainModule;
                if (m != null && !string.IsNullOrEmpty(m.FileName)) return m.FileName;
            }
            catch { }
            return Environment.ProcessPath ?? AppContext.BaseDirectory;
        }

        public static bool IsAutostartOn()
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey);
                return k?.GetValue(RunName) != null;
            }
            catch { return false; }
        }

        public static void SetAutostart(bool on)
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
                if (k == null) return;
                if (on) k.SetValue(RunName, "\"" + ExePath() + "\" --tray");
                else if (k.GetValue(RunName) != null) k.DeleteValue(RunName);
            }
            catch { }
        }

        public static void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }
        public static void OpenFolder(string path)
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true }); } catch { }
        }

        // Значок в трее рисуем сами — цветная точка на тёмном круге.
        // Кешируем: значок меняется часто, а пересоздавать битмап каждый раз незачем.
        static readonly WindowIcon[] icons = new WindowIcon[4];
        public static WindowIcon Icon(int sev)
        {
            sev = Math.Max(0, Math.Min(3, sev));
            if (icons[sev] != null) return icons[sev];
            var px = new PixelSize(64, 64);
            var rtb = new RenderTargetBitmap(px, new Vector(96, 96));
            using (var ctx = rtb.CreateDrawingContext())
            {
                ctx.DrawEllipse(new SolidColorBrush(Color.Parse("#11151C")), null, new Point(32, 32), 31, 31);
                ctx.DrawEllipse(null, new Pen(new SolidColorBrush(Color.Parse("#2A3342")), 3), new Point(32, 32), 30, 30);
                ctx.DrawEllipse(new SolidColorBrush(Palette.Sev(sev)), null, new Point(32, 32), 17, 17);
            }
            using var ms = new MemoryStream();
            rtb.Save(ms);
            ms.Position = 0;
            icons[sev] = new WindowIcon(ms);
            return icons[sev];
        }

        public static void LogCrash(Exception ex)
        {
            try
            {
                File.AppendAllText(Path.Combine(Cfg.LogDir, "crash.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\r\n" + ex + "\r\n\r\n",
                    new UTF8Encoding(true));
            }
            catch { }
        }
    }
}
