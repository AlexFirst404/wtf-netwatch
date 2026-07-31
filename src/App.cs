// Точка входа, иконка в трее и общее состояние приложения.

using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WtfNetWatch
{
    static class App
    {
        public const string Version = "3.0";
        public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public const string RunName = "WTF NetWatch";

        public static Settings Cfg2 = new Settings();
        public static MainForm Form;
        public static NotifyIcon Tray;
        static Mutex mutex;

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        static extern bool DestroyIcon(IntPtr handle);

        [STAThread]
        static int Main(string[] args)
        {
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            Cfg.BaseDir = Path.GetDirectoryName(exe);
            Cfg.LogDir = PickLogDir(Cfg.BaseDir);
            Settings.FilePath = Path.Combine(WritableDir(Cfg.BaseDir), "settings.ini");
            Cfg2 = Settings.Load();
            Cfg2.ApplyToCfg();
            // При первом запуске сразу кладём файл настроек: так его видно и можно
            // править руками, не открывая программу.
            if (!File.Exists(Settings.FilePath)) Cfg2.Save();

            bool startHidden = Cfg2.StartMinimized;
            foreach (string a0 in args)
            {
                string a = a0.ToLowerInvariant().TrimStart('-', '/');
                if (a == "install" || a == "autostart") { SetAutostart(exe, true); return 0; }
                if (a == "remove" || a == "uninstall") { SetAutostart(exe, false); return 0; }
                if (a == "tray" || a == "minimized" || a == "nobrowser") startHidden = true;
            }

            bool isNew;
            mutex = new Mutex(true, "WtfNetWatch_Single", out isNew);
            if (!isNew)
            {
                // Второй запуск не плодит копию — показывает уже работающую.
                NativeShowExisting();
                return 0;
            }

            try { ServicePointManager.Tls(); } catch { }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { ShowError(e.Exception); };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            { ShowError(e.ExceptionObject as Exception); };

            Store.EnsureFiles();
            if (Cfg2.WebEnabled) Web.Start(Cfg2.Port);

            var col = new Thread(Collector.Run); col.IsBackground = true; col.Start();
            var ext = new Thread(Collector.RunExtras); ext.IsBackground = true; ext.Start();

            Form = new MainForm();
            SetupTray();
            if (startHidden) { Form.WindowState = FormWindowState.Minimized; Form.ShowInTaskbar = !Cfg2.MinimizeToTray; }
            Application.Run(Form);

            Collector.Stop = true;
            Web.Stop();
            if (Tray != null) { Tray.Visible = false; Tray.Dispose(); }
            return 0;
        }

        // Окно уже открытого экземпляра поднимаем через общесистемное сообщение.
        const int HWND_BROADCAST = 0xffff;
        public static readonly int WM_SHOWWTF = RegisterWindowMessage("WTF_NETWATCH_SHOW");
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        static extern int RegisterWindowMessage(string message);
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        static void NativeShowExisting() { PostMessage((IntPtr)HWND_BROADCAST, WM_SHOWWTF, IntPtr.Zero, IntPtr.Zero); }

        static void SetupTray()
        {
            Tray = new NotifyIcon();
            Tray.Text = "WTF NetWatch";
            Tray.Icon = MakeIcon(0);
            Tray.Visible = true;

            var menu = new ContextMenuStrip();
            menu.Items.Add("Открыть", null, delegate { Form.ShowFromTray(); });
            menu.Items.Add("Веб-панель в браузере", null, delegate { OpenUrl("http://localhost:" + Web.BoundPort + "/"); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Папка с логами", null, delegate { try { Process.Start("explorer.exe", "\"" + Cfg.LogDir + "\""); } catch { } });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Выход", null, delegate { Form.ReallyClose(); });
            Tray.ContextMenuStrip = menu;
            Tray.DoubleClick += delegate { Form.ShowFromTray(); };
        }

        static Icon[] iconCache = new Icon[4];
        public static Icon MakeIcon(int sev)
        {
            if (sev < 0) sev = 0; if (sev > 3) sev = 3;
            if (iconCache[sev] != null) return iconCache[sev];
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var br = new SolidBrush(Color.FromArgb(230, 13, 17, 23)))
                    g.FillEllipse(br, 0, 0, 31, 31);
                using (var pen = new Pen(Color.FromArgb(120, 255, 255, 255), 1.5f))
                    g.DrawEllipse(pen, 1, 1, 29, 29);
                using (var br = new SolidBrush(Skin.Sev(sev)))
                    g.FillEllipse(br, 8, 8, 16, 16);
                IntPtr h = bmp.GetHicon();
                var ico = (Icon)Icon.FromHandle(h).Clone();
                DestroyIcon(h);
                iconCache[sev] = ico;
                return ico;
            }
        }

        public static void OpenUrl(string url)
        {
            try { var psi = new ProcessStartInfo(url); psi.UseShellExecute = true; Process.Start(psi); } catch { }
        }

        public static bool IsAutostartOn()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue(RunName) != null;
            }
            catch { return false; }
        }

        public static void SetAutostart(string exe, bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null) return;
                    if (on) k.SetValue(RunName, "\"" + exe + "\" --tray");
                    else if (k.GetValue(RunName) != null) k.DeleteValue(RunName);
                }
            }
            catch { }
        }

        public static string ExePath()
        {
            try { return Process.GetCurrentProcess().MainModule.FileName; }
            catch { return Application.ExecutablePath; }
        }

        static string WritableDir(string baseDir)
        {
            try
            {
                string probe = Path.Combine(baseDir, ".writetest");
                File.WriteAllText(probe, "x"); File.Delete(probe);
                return baseDir;
            }
            catch { }
            string alt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WtfNetWatch");
            try { Directory.CreateDirectory(alt); } catch { }
            return alt;
        }

        // Логи кладём рядом с exe, но если папка только для чтения
        // (например, Program Files) — уходим в профиль пользователя.
        static string PickLogDir(string baseDir)
        {
            string preferred = Path.Combine(baseDir, "logs");
            try
            {
                Directory.CreateDirectory(preferred);
                string probe = Path.Combine(preferred, ".writetest");
                File.WriteAllText(probe, "x"); File.Delete(probe);
                return preferred;
            }
            catch { }
            string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WtfNetWatch", "logs");
            try { Directory.CreateDirectory(fallback); } catch { }
            return fallback;
        }

        static void ShowError(Exception ex)
        {
            try
            {
                string msg = ex == null ? "неизвестная ошибка" : ex.ToString();
                File.AppendAllText(Path.Combine(Cfg.LogDir, "crash.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\r\n" + msg + "\r\n\r\n", new UTF8Encoding(true));
                MessageBox.Show("Что-то пошло не так:\r\n\r\n" + (ex == null ? "" : ex.Message) +
                    "\r\n\r\nПодробности записаны в logs\\crash.log", "WTF NetWatch",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch { }
        }
    }

    // Мелкая обёртка, чтобы не тащить using System.Net в App.
    static class ServicePointManager
    {
        public static void Tls()
        {
            try
            {
                System.Net.ServicePointManager.SecurityProtocol =
                    (System.Net.SecurityProtocolType)3072 | (System.Net.SecurityProtocolType)12288;
            }
            catch
            {
                try { System.Net.ServicePointManager.SecurityProtocol = (System.Net.SecurityProtocolType)3072; } catch { }
            }
            System.Net.ServicePointManager.Expect100Continue = false;
            System.Net.ServicePointManager.DefaultConnectionLimit = 32;
        }
    }
}
