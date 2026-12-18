using System;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;

namespace WtfNetWatch.Ui
{
    public partial class AvApp : Application
    {
        public static MainWindow Win;
        static TrayIcon tray;
        static int lastSev = -1;
        static bool lastUp = true;
        static DateTime? lastOutageStart;
        public static bool StartHidden;
        public static string ShotDir;
        public static int ShotWait = 25;
        public static int ShotW, ShotH;
        public static string LayoutTestFile;

        public override void Initialize() => AvaloniaXamlLoader.Load(this);

        internal static ThemeVariant ThemeFor(string name) => name switch
        {
            "light" => ThemeVariant.Light,
            "system" => ThemeVariant.Default,
            _ => ThemeVariant.Dark
        };

        public override void OnFrameworkInitializationCompleted()
        {
            RequestedThemeVariant = ThemeFor(App.Cfg2.Theme);
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                desktop.ShutdownRequested += (_, request) =>
                {
                    // Avalonia is already closing the windows. Mark the exit before
                    // their Closed events can request another shutdown.
                    if (!request.Cancel) BeginShutdown();
                };
                var terminationSignal = OperatingSystem.IsLinux()
                    ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
                    {
                        signal.Cancel = true;
                        Dispatcher.UIThread.Post(() => Shutdown(desktop), DispatcherPriority.Send);
                    })
                    : null;
                desktop.Exit += (_, __) =>
                {
                    terminationSignal?.Dispose();
                    try { Collector.Stop = true; }
                    catch (Exception ex) { App.LogCrash(ex); }
                    try { tray?.Dispose(); }
                    catch (Exception ex) { App.LogCrash(ex); }
                };

                Store.EnsureFiles();

                new Thread(Collector.Run) { IsBackground = true }.Start();
                new Thread(Collector.RunExtras) { IsBackground = true }.Start();

                Win = new MainWindow();
                Win.Closed += (_, __) => Shutdown(desktop);
                try { BuildTray(desktop); }
                catch (Exception ex) when (OperatingSystem.IsLinux()) { tray = null; App.LogCrash(ex); }

                if (!StartHidden || !TrayAvailable()) Win.Show();

                // Режим снимка: отрисовать все страницы окна в PNG и выйти.
                // Нужен, чтобы можно было показать интерфейс, не имея доступа к экрану.
                if (LayoutTestFile != null)
                {
                    Win.Show();
                    var dt = new DispatcherTimer { Interval = TimeSpan.FromSeconds(ShotWait) };
                    dt.Tick += (_, __) =>
                    {
                        dt.Stop();
                        System.IO.File.WriteAllText(
                            System.IO.Path.Combine(Cfg.LogDir, LayoutTestFile),
                            Win.LayoutSelfTest(), new System.Text.UTF8Encoding(true));
                        Shutdown(desktop);
                    };
                    dt.Start();
                    return;
                }

                if (ShotDir != null)
                {
                    if (ShotW > 0) { Win.Width = ShotW; Win.Height = ShotH; }
                    Win.Show();
                    var delay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(ShotWait) };
                    delay.Tick += (_, __) => { delay.Stop(); Win.SaveShots(ShotDir); Shutdown(desktop); };
                    delay.Start();
                    return;
                }

                // Значок в трее и подсказка обновляются здесь, а не в окне:
                // окно может быть скрыто, а трей должен жить всегда.
                var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                t.Tick += (_, __) => UpdateTray();
                t.Start();

            }
            base.OnFrameworkInitializationCompleted();
        }

        static bool shuttingDown;
        internal static bool TrayAvailable() => tray != null && LinuxDesktop.HasTrayHost();
        static bool BeginShutdown()
        {
            if (shuttingDown) return false;
            shuttingDown = true;
            Win?.PrepareShutdown();
            return true;
        }

        static void Shutdown(IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (BeginShutdown()) desktop.Shutdown();
        }

        void BuildTray(IClassicDesktopStyleApplicationLifetime desktop)
        {
            var menu = new NativeMenu();
            var open = new NativeMenuItem("Открыть");
            open.Click += (_, __) => Win.ShowFromTray();
            var logs = new NativeMenuItem("Папка с логами");
            logs.Click += (_, __) => App.OpenFolder(Cfg.LogDir);
            var quit = new NativeMenuItem("Выход");
            quit.Click += (_, __) => Shutdown(desktop);

            menu.Add(open);
            menu.Add(new NativeMenuItemSeparator());
            menu.Add(logs);
            menu.Add(new NativeMenuItemSeparator());
            menu.Add(quit);

            tray = new TrayIcon
            {
                Icon = App.Icon(0),
                ToolTipText = App.DisplayName,
                Menu = menu,
                IsVisible = true
            };
            tray.Clicked += (_, __) => Win.ShowFromTray();
            var icons = new TrayIcons { tray };
            TrayIcon.SetIcons(Current, icons);
        }

        static void UpdateTray()
        {
            try
            {
                int sev = 0; bool up = true, hasPulse = false; int downFor = 0;
                string text = "ожидаем первый замер"; string verdict = "";
                DateTime pulseAt = DateTime.Now;
                lock (Store.Lock)
                {
                    if (lastMode != App.Cfg2.Ipv6Only)
                    {
                        lastMode = App.Cfg2.Ipv6Only;
                        lastUp = true;
                        lastOutageStart = null;
                        lastVerdict = null;
                    }
                    if (Store.LatestSample is { } last)
                    {
                        sev = last.Sev;
                        verdict = last.Verdict;
                        text = string.IsNullOrWhiteSpace(last.VerdictText) ? Verdicts.Text(last.Verdict) : last.VerdictText;
                    }
                    if (Store.LatestPulse is { } latest)
                    {
                        hasPulse = true;
                        up = latest.Up;
                        pulseAt = latest.Ts;
                        if (!up)
                        {
                            var start = Store.DownSince ?? latest.Ts;
                            lastOutageStart ??= start;
                            downFor = Math.Max(0, (int)(pulseAt - start).TotalSeconds);
                        }
                    }
                }
                if (!up) sev = 3;

                if (sev != lastSev)
                {
                    lastSev = sev;
                    if (tray != null) tray.Icon = App.Icon(sev);
                    if (Win != null) Win.Icon = App.Icon(sev);
                }
                string prefix = lastMode ? "IPv6 · " : "";
                if (tray != null) tray.ToolTipText = prefix + (up ? App.DisplayName + " — " + text : "Проверки не проходят " + downFor + " с");

                if (hasPulse && up != lastUp)
                {
                    // Уведомления идут через общую очередь, а не напрямую: так все
                    // они проходят одни и те же правила и паузу между повторами.
                    if (!up && App.Cfg2.NotifyOnOutage)
                        Store.Raise(prefix + "outage", prefix + "Проверки связи не проходят", "Контрольные запросы не завершены. Причина уточняется полным замером.", 3, 20);
                    else if (up && App.Cfg2.NotifyOnRecover)
                        Store.Raise(prefix + "recover", prefix + "Связь вернулась",
                            lastOutageStart.HasValue
                                ? "Проверки снова проходят. Перерыв: " + Math.Max(0, (int)(pulseAt - lastOutageStart.Value).TotalSeconds) + " с."
                                : "Внешние проверки снова проходят.", 0, 20);
                    lastUp = up;
                }
                if (up) lastOutageStart = null;

                if (App.Cfg2.NotifyOnVerdict && lastVerdict != null && verdict != "" && lastVerdict != verdict && up)
                    Store.Raise("verdict:" + verdict, prefix + "Диагноз сменился", text, sev, 90);
                if (verdict != "") lastVerdict = verdict;
            }
            catch { }
        }
        static string lastVerdict;
        static bool lastMode;
    }
}
