using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;

namespace WtfNetWatch.Ui
{
    static class Program
    {
        const string ShowEvent = "WtfNetWatch_Show_Event";
        static Mutex mutex;
        static EventWaitHandle showEvent;

        [STAThread]
        static int Main(string[] args)
        {
            if (OperatingSystem.IsWindows() && args.Length == 1 && args[0] == "--apply-update")
                return WindowsUpdate.Apply();

            // The Linux package manager has finished before the new image is started.
            // Wait before opening settings or acquiring the normal desktop instance lock.
            if (OperatingSystem.IsLinux() && args is ["--restart-after-update", var parent, var started, "--show"]
                && !LinuxUpdate.WaitForRestartParent(parent, started))
                return 1;

            App.InitPaths();
            App.Cfg2 = Settings.Load();
            App.Cfg2.ApplyToCfg();
            // При первом запуске сразу кладём файл настроек рядом с программой:
            // так его видно и можно править руками.
            if (!System.IO.File.Exists(Settings.FilePath)) App.Cfg2.Save();

            bool hidden = App.Cfg2.StartMinimized;
            bool reportRecovery = false;
            string updateLaunchId = null;
            string shotDir = null;
            for (int i = 0; i < args.Length; i++)
            {
                var a = args[i].ToLowerInvariant().TrimStart('-', '/');
                if (a == "restart-after-update" && i + 2 < args.Length) { i += 2; continue; }
                if (a is "install" or "autostart") { App.SetAutostart(true); return 0; }
                if (a is "remove" or "uninstall") { App.SetAutostart(false); return 0; }
                if (a is "tray" or "minimized") hidden = true;
                if (a == "show") hidden = false;
                if (a == "update-started" && i + 1 < args.Length) updateLaunchId = args[++i];
                if (a == "update-failed") reportRecovery = true;
                if (a == "self-check" && i + 1 < args.Length) return SelfCheck(args[++i]);
                if (a is "layouttest" or "dragtest")
                {
                    AvApp.LayoutTestFile = a + ".txt";
                    AvApp.ShotWait = 6;
                }
                if (a == "diag")
                {
                    // Собрать диагностику и выйти — удобно, когда окно открывать некогда.
                    Store.EnsureFiles();
                    Console.WriteLine(Tools.ExportDiagnostics());
                    return 0;
                }
                if (a == "shot" && i + 1 < args.Length) shotDir = args[++i];
                if (a == "shotwait" && i + 1 < args.Length && int.TryParse(args[i + 1], out int sw)) { AvApp.ShotWait = sw; i++; }
                if (a == "shotsize" && i + 2 < args.Length
                    && int.TryParse(args[i + 1], out int sw2) && int.TryParse(args[i + 2], out int sh2))
                { AvApp.ShotW = sw2; AvApp.ShotH = sh2; i += 2; }
            }
            AvApp.ShotDir = shotDir;
            bool preview = shotDir != null || AvApp.LayoutTestFile != null;

            try
            {
                using var linuxInstance = OperatingSystem.IsLinux()
                    ? LinuxInstance.Start(preview, () => Dispatcher.UIThread.Post(() => AvApp.Win?.ShowFromTray()))
                    : null;
                if (OperatingSystem.IsLinux() && linuxInstance == null)
                    return 0;
                if (OperatingSystem.IsWindows())
                {
                    if (WindowsUpdate.InstallationPending(updateLaunchId))
                    {
                        RequestWindowsShow();
                        return 0;
                    }
                    if (!StartWindowsInstance(preview)) return 0;
                }

                AvApp.StartHidden = hidden;
                return BuildAvaloniaApp().AfterSetup(_ =>
                {
                    // The Windows dispatcher is created by Avalonia platform setup.
                    // A second launch may signal early, but only dispatch after setup.
                    if (OperatingSystem.IsWindows())
                    {
                        StartShowListener();
                        if (updateLaunchId != null)
                        {
                            Dispatcher.UIThread.Post(() =>
                            {
                                if (!OperatingSystem.IsWindows() || AvApp.Win?.IsVisible != true) return;
                                WindowsUpdate.SignalStarted(updateLaunchId);
                                if (reportRecovery)
                                    Toast.Show("Обновление не установлено", "NetWatch запустил предыдущую версию.", 2);
                            });
                        }
                    }
                }).StartWithClassicDesktopLifetime(args);
            }
            catch (Exception ex)
            {
                App.LogCrash(ex);
                return 1;
            }
        }

        [SupportedOSPlatform("windows")]
        static bool StartWindowsInstance(bool screenshot)
        {
            mutex = new Mutex(true, screenshot ? "WtfNetWatch_Shot" : WindowsUpdate.InstanceLock, out bool isNew);
            if (isNew && !screenshot) showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEvent);
            if (!isNew && !screenshot) RequestWindowsShow();
            return isNew;
        }

        [SupportedOSPlatform("windows")]
        static void RequestWindowsShow()
        {
            try { using var show = EventWaitHandle.OpenExisting(ShowEvent); show.Set(); } catch { }
        }

        // Packaging smoke check: exercises embedded DLL extraction, ABI, DTOs and clean shutdown.
        static int SelfCheck(string outputPath)
        {
            outputPath = System.IO.Path.GetFullPath(outputPath);
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outputPath));
            Cfg.LogDir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(outputPath), "self-check-logs");
            App.Cfg2.SiteCheckEnabled = false;
            App.Cfg2.SpeedTestEnabled = false;
            App.Cfg2.Ipv6Enabled = false;
            var worker = new Thread(Collector.Run) { IsBackground = true };
            worker.Start();
            try
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                while (elapsed.Elapsed.TotalSeconds < 35)
                {
                    lock (Store.Lock)
                        if (Store.Rows.Count > 0 && (Store.PulseTicks >= 3 || Store.Rows[^1].Verdict == "CORE_ERROR")) break;
                    Thread.Sleep(100);
                }
            }
            finally { Collector.Stop = true; worker.Join(3000); }
            lock (Store.Lock)
            {
                bool ok = Store.Rows.Count > 0 && Store.PulseTicks > 0 && Store.Rows[^1].Verdict != "CORE_ERROR";
                string json = System.Text.Json.JsonSerializer.Serialize(new {
                    ok, samples = Store.Rows.Count, pulses = Store.PulseTicks,
                    observedSeconds = Store.ObservedSeconds,
                    last = Store.Rows.Count > 0 ? Store.Rows[^1] : null,
                    status = Collector.StatusLine
                }, NativeBridge.Json);
                System.IO.File.WriteAllText(outputPath, json);
                return ok ? 0 : 1;
            }
        }

        [SupportedOSPlatform("windows")]
        static void StartShowListener()
        {
            var ev = showEvent;
            if (ev == null) return;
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

    // Своё всплывающее уведомление вместо системного: оно не теряется в центре
    // уведомлений Windows, выглядит как остальной интерфейс и настраивается.
    class Toast : Window
    {
        static readonly List<Toast> live = new();

        public static void Show(string title, string body, int sev = 1)
        {
            try
            {
                // Больше трёх плашек на экране — это уже шум.
                while (live.Count >= 3) { var old = live[0]; live.RemoveAt(0); try { old.Close(); } catch { } }
                var t = new Toast(title, body, sev);
                live.Add(t);
                t.Show();
                t.Slide(live.Count - 1);
            }
            catch { }
        }

        readonly Border card;
        int slot;

        // Builder у Avalonia не цепочечный: AppendTranslate возвращает void.
        static ITransform Tf(double dy, double scale)
        {
            var b = new TransformOperations.Builder(2);
            b.AppendTranslate(0, dy);
            b.AppendScale(scale, scale);
            return b.Build();
        }

        Toast(string title, string body, int sev)
        {
            SystemDecorations = SystemDecorations.None;
            Background = Brushes.Transparent;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            Width = 360; Height = 104;
            ShowInTaskbar = false;
            Topmost = true;
            CanResize = false;

            var color = Palette.Sev(sev);

            var stripe = new Border { Width = 4, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(color) };
            var text = new StackPanel
            {
                Spacing = 4,
                Margin = new Thickness(14, 0, 0, 0),
                Children =
                {
                    new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeight.SemiBold,
                                    Foreground = new SolidColorBrush(Palette.Text) },
                    new TextBlock { Text = body, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                                    Foreground = new SolidColorBrush(Palette.Muted) }
                }
            };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            Grid.SetColumn(stripe, 0); Grid.SetColumn(text, 1);
            grid.Children.Add(stripe); grid.Children.Add(text);

            card = new Border
            {
                Background = new SolidColorBrush(Palette.Surface),
                BorderBrush = new SolidColorBrush(Palette.Line),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(13),
                Padding = new Thickness(14, 13),
                Margin = new Thickness(6),
                Child = grid,
                // Появление: сдвиг и прозрачность, ease-out — резкий старт читается
                // как отзывчивость. Ничего не растёт из нуля: стартуем с 0.98.
                Opacity = 0,
                RenderTransformOrigin = RelativePoint.Center,
                RenderTransform = Tf(14, 0.98),
                Transitions = new Transitions
                {
                    new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(220), Easing = new SplineEasing(0.23, 1, 0.32, 1) },
                    new TransformOperationsTransition { Property = RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(260), Easing = new SplineEasing(0.23, 1, 0.32, 1) }
                }
            };
            Content = card;

            Opened += (_, __) =>
            {
                card.Opacity = 1;
                card.RenderTransform = Tf(0, 1);
            };

            PointerPressed += (_, __) => Dismiss();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Max(2, App.Cfg2.NotifySeconds)) };
            timer.Tick += (_, __) => { timer.Stop(); Dismiss(); };
            timer.Start();
        }

        void Slide(int index)
        {
            slot = index;
            var area = Screens?.Primary?.WorkingArea;
            if (!area.HasValue) return;
            var a = area.Value;
            int w = (int)Width, h = (int)Height, pad = 12;
            int offset = index * (h - 4);
            switch (App.Cfg2.NotifyCorner)
            {
                case "bl": Position = new PixelPoint(a.X + pad, a.Bottom - h - pad - offset); break;
                case "tr": Position = new PixelPoint(a.Right - w - pad, a.Y + pad + offset); break;
                case "tl": Position = new PixelPoint(a.X + pad, a.Y + pad + offset); break;
                default: Position = new PixelPoint(a.Right - w - pad, a.Bottom - h - pad - offset); break;
            }
        }

        // Уход быстрее прихода: система отвечает мгновенно, ждать нечего.
        void Dismiss()
        {
            try
            {
                card.Opacity = 0;
                card.RenderTransform = Tf(8, 0.98);
                var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
                t.Tick += (_, __) =>
                {
                    t.Stop();
                    live.Remove(this);
                    try { Close(); } catch { }
                    for (int i = 0; i < live.Count; i++) live[i].Slide(i);
                };
                t.Start();
            }
            catch { try { Close(); } catch { } }
        }
    }
}
