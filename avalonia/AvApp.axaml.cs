using System;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace WtfNetWatch.Ui
{
    public partial class AvApp : Application
    {
        public static MainWindow Win;
        static TrayIcon tray;
        static int lastSev = -1;
        static bool lastUp = true;
        public static bool StartHidden;
        public static string ShotDir;
        public static int ShotWait = 25;
        public static int ShotW, ShotH;

        public override void Initialize() => AvaloniaXamlLoader.Load(this);

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

                Store.EnsureFiles();
                if (App.Cfg2.WebEnabled) Web.Start(App.Cfg2.Port);

                new Thread(Collector.Run) { IsBackground = true }.Start();
                new Thread(Collector.RunExtras) { IsBackground = true }.Start();

                Win = new MainWindow();
                BuildTray(desktop);

                if (!StartHidden) Win.Show();

                // Режим снимка: отрисовать все страницы окна в PNG и выйти.
                // Нужен, чтобы можно было показать интерфейс, не имея доступа к экрану.
                if (ShotDir != null)
                {
                    if (ShotW > 0) { Win.Width = ShotW; Win.Height = ShotH; }
                    Win.Show();
                    var delay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(ShotWait) };
                    delay.Tick += (_, __) => { delay.Stop(); Win.SaveShots(ShotDir); desktop.Shutdown(); };
                    delay.Start();
                    return;
                }

                // Значок в трее и подсказка обновляются здесь, а не в окне:
                // окно может быть скрыто, а трей должен жить всегда.
                var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                t.Tick += (_, __) => UpdateTray();
                t.Start();

                desktop.Exit += (_, __) => { Collector.Stop = true; Web.Stop(); };
            }
            base.OnFrameworkInitializationCompleted();
        }

        void BuildTray(IClassicDesktopStyleApplicationLifetime desktop)
        {
            var menu = new NativeMenu();
            var open = new NativeMenuItem("Открыть");
            open.Click += (_, __) => Win.ShowFromTray();
            var web = new NativeMenuItem("Веб-панель в браузере");
            web.Click += (_, __) => App.OpenUrl("http://localhost:" + Web.BoundPort + "/");
            var logs = new NativeMenuItem("Папка с логами");
            logs.Click += (_, __) => App.OpenFolder(Cfg.LogDir);
            var quit = new NativeMenuItem("Выход");
            quit.Click += (_, __) => { Collector.Stop = true; Web.Stop(); desktop.Shutdown(); };

            menu.Add(open); menu.Add(web);
            menu.Add(new NativeMenuItemSeparator());
            menu.Add(logs);
            menu.Add(new NativeMenuItemSeparator());
            menu.Add(quit);

            tray = new TrayIcon
            {
                Icon = App.Icon(0),
                ToolTipText = "WTF NetWatch",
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
                int sev = 0; bool up = true; int downFor = 0; string text = "работает";
                lock (Store.Lock)
                {
                    if (Store.Rows.Count > 0)
                    {
                        var last = Store.Rows[^1];
                        sev = last.Sev;
                        text = Verdicts.Text(last.Verdict);
                    }
                    if (Store.Pulse.Count > 0)
                    {
                        up = Store.Pulse[^1].Up;
                        if (!up)
                            for (int i = Store.Pulse.Count - 1; i >= 0 && !Store.Pulse[i].Up; i--) downFor++;
                    }
                }
                if (!up) sev = 3;

                if (sev != lastSev)
                {
                    lastSev = sev;
                    tray.Icon = App.Icon(sev);
                    if (Win != null) Win.Icon = App.Icon(sev);
                }
                tray.ToolTipText = up ? "WTF NetWatch — " + text : "Связи нет уже " + downFor + " с";

                if (up != lastUp)
                {
                    if (!up && App.Cfg2.NotifyOnOutage) Notify("Интернет пропал", text);
                    else if (up && App.Cfg2.NotifyOnRecover) Notify("Связь вернулась", "Интернет снова работает.");
                    lastUp = up;
                }
            }
            catch { }
        }

        // У TrayIcon в Avalonia нет всплывающих уведомлений, поэтому показываем
        // их окном самого приложения — оно и так тёмное, вписывается.
        static void Notify(string title, string body)
        {
            try { Dispatcher.UIThread.Post(() => Toast.Show(title, body)); } catch { }
        }
    }
}
