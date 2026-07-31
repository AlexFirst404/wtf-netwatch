using System;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace WtfNetWatch.Ui
{
    static class Program
    {
        const string ShowEvent = "WtfNetWatch_Show_Event";
        static Mutex mutex;

        [STAThread]
        static int Main(string[] args)
        {
            App.InitPaths();
            App.Cfg2 = Settings.Load();
            App.Cfg2.ApplyToCfg();
            // При первом запуске сразу кладём файл настроек рядом с программой:
            // так его видно и можно править руками.
            if (!System.IO.File.Exists(Settings.FilePath)) App.Cfg2.Save();

            bool hidden = App.Cfg2.StartMinimized;
            string shotDir = null;
            for (int i = 0; i < args.Length; i++)
            {
                var a = args[i].ToLowerInvariant().TrimStart('-', '/');
                if (a is "install" or "autostart") { App.SetAutostart(true); return 0; }
                if (a is "remove" or "uninstall") { App.SetAutostart(false); return 0; }
                if (a is "tray" or "minimized" or "nobrowser") hidden = true;
                if (a == "shot" && i + 1 < args.Length) shotDir = args[++i];
                if (a == "shotwait" && i + 1 < args.Length && int.TryParse(args[i + 1], out int sw)) { AvApp.ShotWait = sw; i++; }
                if (a == "shotsize" && i + 2 < args.Length
                    && int.TryParse(args[i + 1], out int sw2) && int.TryParse(args[i + 2], out int sh2))
                { AvApp.ShotW = sw2; AvApp.ShotH = sh2; i += 2; }
            }
            AvApp.ShotDir = shotDir;

            mutex = new Mutex(true, shotDir == null ? "WtfNetWatch_Single" : "WtfNetWatch_Shot", out bool isNew);
            if (!isNew)
            {
                // Второй запуск не плодит копию, а поднимает окно уже работающей.
                try { EventWaitHandle.OpenExisting(ShowEvent).Set(); } catch { }
                return 0;
            }
            StartShowListener();

            AvApp.StartHidden = hidden;
            try
            {
                // Без явного TLS 1.2/1.3 пробы к современным серверам не проходят.
                try
                {
                    System.Net.ServicePointManager.SecurityProtocol =
                        (System.Net.SecurityProtocolType)3072 | (System.Net.SecurityProtocolType)12288;
                }
                catch { System.Net.ServicePointManager.SecurityProtocol = (System.Net.SecurityProtocolType)3072; }
                System.Net.ServicePointManager.Expect100Continue = false;
                System.Net.ServicePointManager.DefaultConnectionLimit = 32;

                return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            }
            catch (Exception ex)
            {
                App.LogCrash(ex);
                return 1;
            }
        }

        static void StartShowListener()
        {
            var ev = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEvent);
            new Thread(() =>
            {
                while (true)
                {
                    try
                    {
                        ev.WaitOne();
                        Dispatcher.UIThread.Post(() => AvApp.Win?.ShowFromTray());
                    }
                    catch { break; }
                }
            })
            { IsBackground = true }.Start();
        }

        public static AppBuilder BuildAvaloniaApp()
            => AppBuilder.Configure<AvApp>()
                .UsePlatformDetect()
                .WithInterFont()
                .LogToTrace();
    }

    // Всплывающее уведомление: своё окно, чтобы выглядело как остальной интерфейс.
    class Toast : Window
    {
        static Toast current;

        public static void Show(string title, string body)
        {
            try { current?.Close(); } catch { }
            current = new Toast(title, body);
            current.Show();
        }

        Toast(string title, string body)
        {
            SystemDecorations = SystemDecorations.None;
            Background = Brushes.Transparent;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            Width = 340; Height = 92;
            ShowInTaskbar = false;
            Topmost = true;
            CanResize = false;

            var screen = Screens?.Primary?.WorkingArea;
            if (screen.HasValue)
                Position = new PixelPoint(screen.Value.Right - 360, screen.Value.Bottom - 112);

            Content = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#12161D")),
                BorderBrush = new SolidColorBrush(Color.Parse("#2A3342")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16, 13),
                Child = new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeight.SemiBold,
                                        Foreground = new SolidColorBrush(Color.Parse("#F4F7FA")) },
                        new TextBlock { Text = body, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                                        Foreground = new SolidColorBrush(Color.Parse("#7D8795")) }
                    }
                }
            };

            PointerPressed += (_, __) => Close();
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            t.Tick += (_, __) => { t.Stop(); try { Close(); } catch { } };
            t.Start();
        }
    }
}
