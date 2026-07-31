using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;

namespace WtfNetWatch.Ui
{
    public partial class MainWindow : Window
    {
        DispatcherTimer timer;
        int page;
        bool closingForReal;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public MainWindow()
        {
            InitializeComponent();
            Icon = App.Icon(0);
            VersionText.Text = "v" + App.Version;
            LoadSettingsIntoUi();

            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, __) => Refresh();
            timer.Start();

            // Адаптивность: класс на корневой сетке переключается по ширине окна,
            // а число колонок в сетках пересчитывается под доступное место.
            this.GetObservable(BoundsProperty).Subscribe(new AnonObserver(_ => Adapt()));
            Opened += (_, __) => { Adapt(); Refresh(); };
            Closing += OnClosing;
        }

        // InitializeComponent здесь НЕ объявляем вручную: его генерирует Avalonia,
        // и именно он присваивает поля для всех x:Name. Своя реализация с
        // AvaloniaXamlLoader.Load оставила бы все поля пустыми.

        // ── адаптив ──────────────────────────────────────────────────────────
        double kpiW = 168, tileW = 250;

        void Adapt()
        {
            double w = Bounds.Width;
            if (Root == null || w < 10) return;

            bool narrow = w < 900;
            if (narrow != Root.Classes.Contains("narrow"))
            {
                if (narrow) Root.Classes.Add("narrow"); else Root.Classes.Remove("narrow");
            }
            // Ширину панели ставим здесь: если задать её в XAML, локальное значение
            // окажется приоритетнее стиля и адаптив не сработает.
            NavPanel.Width = narrow ? 58 : 212;

            double content = w - NavPanel.Width - 46;

            // Карточки не растягиваем по колонкам, а считаем ширину так, чтобы они
            // ровно заполнили строку. Перенос дальше делает сам WrapPanel.
            kpiW = FitWidth(content, 150, 6);
            tileW = FitWidth(content, 228, 4);

            bool one = content < 760;
            if (ChartGrid.Columns != (one ? 1 : 2))
            {
                ChartGrid.Columns = one ? 1 : 2;
                ChartGrid.Rows = one ? 4 : 2;
            }
            // На низком окне четыре графика в столбик не помещаются — даём прокрутку.
            ChartScroll.VerticalScrollBarVisibility =
                (one && Bounds.Height < 900) ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            ChartHost.Height = (one && Bounds.Height < 900) ? 1000 : double.NaN;

            if (page == 0) Refresh();
        }

        // Сколько карточек влезет в строку и какой ширины их сделать,
        // чтобы не оставалось рваного хвоста справа.
        static double FitWidth(double available, double min, int maxCols)
        {
            const double gap = 9;
            int cols = Math.Max(1, Math.Min(maxCols, (int)((available + gap) / (min + gap))));
            return Math.Floor((available - gap * (cols - 1)) / cols);
        }

        // ── навигация ────────────────────────────────────────────────────────
        void OnNav(object s, RoutedEventArgs e)
        {
            if (s is Button b && b.Tag is string t && int.TryParse(t, out int i)) Go(i);
        }

        void Go(int index)
        {
            page = index;
            var pages = new Control[] { PageOverview, PageCharts, PageIncidents, PageChecks, PageSettings };
            for (int i = 0; i < pages.Length; i++) pages[i].IsVisible = i == index;
            // Подсветку ставим напрямую: через css-подобные классы она залипала.
            var navs = new[] { NavOverview, NavCharts, NavIncidents, NavChecks, NavSettings };
            var onBg = new SolidColorBrush(Color.Parse("#1A2029"));
            for (int i = 0; i < navs.Length; i++)
            {
                bool on = i == index;
                navs[i].Background = on ? onBg : Brushes.Transparent;
                navs[i].Foreground = new SolidColorBrush(on ? Palette.Text : Palette.Muted);
                navs[i].FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal;
            }
            if (index == 1) RefreshCharts();
            if (index == 2) RefreshIncidents();
            if (index == 3) RefreshSites();
        }

        // Снимок каждой страницы в PNG — способ показать интерфейс без доступа к экрану.
        public void SaveShots(string dir)
        {
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                string[] names = { "1-overview", "2-charts", "3-incidents", "4-checks", "5-settings" };
                for (int i = 0; i < names.Length; i++)
                {
                    Go(i);
                    Refresh();
                    // даём разметке пересчитаться перед отрисовкой
                    Dispatcher.UIThread.RunJobs();
                    var size = new PixelSize(Math.Max(2, (int)Bounds.Width), Math.Max(2, (int)Bounds.Height));
                    using var rtb = new Avalonia.Media.Imaging.RenderTargetBitmap(size, new Vector(96, 96));
                    rtb.Render(this);
                    rtb.Save(System.IO.Path.Combine(dir, names[i] + ".png"));
                }
            }
            catch (Exception ex) { App.LogCrash(ex); }
        }

        void OnOpenWeb(object s, RoutedEventArgs e) => App.OpenUrl("http://localhost:" + Web.BoundPort + "/");
        void OnOpenLogs(object s, RoutedEventArgs e) => App.OpenFolder(Cfg.LogDir);
        void OnOpenDiag(object s, RoutedEventArgs e) => App.OpenFolder(System.IO.Path.Combine(Cfg.LogDir, "diag"));

        public void ShowFromTray()
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
            Topmost = true; Topmost = false;
        }

        void OnClosing(object sender, WindowClosingEventArgs e)
        {
            if (!closingForReal && App.Cfg2.CloseToTray)
            {
                e.Cancel = true;
                Hide();
                Toast.Show("WTF NetWatch свёрнут", "Программа продолжает следить за сетью. Значок — в трее.");
            }
        }

        // ── карточки ─────────────────────────────────────────────────────────
        Border Kpi(string k, string v)
        {
            var lbl = new TextBlock { Text = k.ToUpperInvariant(), TextTrimming = TextTrimming.CharacterEllipsis };
            lbl.Classes.Add("label");
            var val = new TextBlock
            {
                Text = v, FontSize = 21, FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(Palette.Text),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var b = new Border
            {
                Child = new StackPanel { Spacing = 2, Children = { lbl, val } },
                Margin = new Thickness(0, 0, 9, 9),
                Width = kpiW
            };
            b.Classes.Add("tile");
            return b;
        }

        Border Tile(string k, string v, string note, Color color)
        {
            var lbl = new TextBlock { Text = k.ToUpperInvariant(), TextTrimming = TextTrimming.CharacterEllipsis };
            lbl.Classes.Add("label");
            var val = new TextBlock
            {
                Text = v,
                Foreground = new SolidColorBrush(color),
                FontSize = 16.5,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap
            };
            var n = new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap };
            n.Classes.Add("faint");
            var b = new Border
            {
                Child = new StackPanel { Spacing = 3, Children = { lbl, val, n } },
                Margin = new Thickness(0, 0, 9, 9),
                Width = tileW,
                MinHeight = 96
            };
            b.Classes.Add("tile");
            return b;
        }

        // ── обновление ───────────────────────────────────────────────────────
        static string Dur(int sec)
        {
            if (sec < 60) return sec + " c";
            if (sec < 3600) { int m = sec / 60, x = sec % 60; return x > 0 ? m + " мин " + x + " c" : m + " мин"; }
            int h = sec / 3600, mm = (sec % 3600) / 60;
            return mm > 0 ? h + " ч " + mm + " мин" : h + " ч";
        }
        static string Ms(double? v) => v.HasValue ? (int)v.Value + " мс" : "—";

        void Refresh()
        {
            Sample last = null;
            int total, okN = 0, badSec = 0, incCount, pulseTicks, pulseDown, downFor = 0;
            bool up = true; double? pulseMs = null, jitter; string since = "", at = "", mtbf;
            var strip = new List<bool>();
            var tl = new List<int>();

            lock (Store.Lock)
            {
                total = Store.Rows.Count;
                if (total > 0)
                {
                    last = Store.Rows[^1];
                    since = Store.Rows[0].Ts.ToString("HH:mm:ss", Inv);
                    at = last.Ts.ToString("HH:mm:ss", Inv);
                }
                foreach (var r in Store.Rows)
                {
                    if (r.Sev == 0) { okN++; continue; }
                    if (r.Verdict != "GAP") badSec += Cfg.FullSeconds;
                }
                incCount = Store.Incidents.Count + (Store.Current != null ? 1 : 0);
                pulseTicks = Store.PulseTicks; pulseDown = Store.PulseDownTicks;
                jitter = Store.PulseJitter();
                mtbf = Store.Mtbf();
                int take = Math.Min(180, Store.Pulse.Count);
                for (int i = Store.Pulse.Count - take; i < Store.Pulse.Count; i++) strip.Add(Store.Pulse[i].Up);
                if (Store.Pulse.Count > 0)
                {
                    var lp = Store.Pulse[^1];
                    up = lp.Up; pulseMs = lp.Ms;
                    if (!lp.Up) for (int i = Store.Pulse.Count - 1; i >= 0 && !Store.Pulse[i].Up; i--) downFor++;
                }
                if (total > 1)
                {
                    const int B = 220;
                    var bk = new int[B];
                    for (int i = 0; i < B; i++) bk[i] = -1;
                    double span = Math.Max(1, (Store.Rows[^1].Ts - Store.Rows[0].Ts).TotalSeconds);
                    foreach (var r in Store.Rows)
                    {
                        int idx = (int)Math.Floor((r.Ts - Store.Rows[0].Ts).TotalSeconds / span * (B - 1));
                        idx = Math.Max(0, Math.Min(B - 1, idx));
                        if (r.Sev > bk[idx]) bk[idx] = r.Sev;
                    }
                    tl.AddRange(bk);
                }
            }

            if (page == 2) RefreshIncidents();
            if (page != 0) return;

            // статус
            int sev = last?.Sev ?? 0;
            if (!up) sev = 3;
            StatusStripe.Background = new SolidColorBrush(Palette.Sev(sev));
            if (last != null)
            {
                StatusCode.Text = "СОСТОЯНИЕ НА " + at + " · " + last.Verdict;
                StatusText.Text = Verdicts.Text(last.Verdict);
                StatusText.Foreground = new SolidColorBrush(sev == 0 ? Palette.Text : Palette.Sev(sev));
                StatusDetail.Text = last.Detail;
                StatusDetail.IsVisible = !string.IsNullOrEmpty(last.Detail);
                string fix = last.Sev > 0 ? Verdicts.Fix(last.Verdict) : "";
                StatusFix.Text = fix;
                FixBox.IsVisible = fix.Length > 0;
            }

            // пульс
            Pulse.Update(strip);
            PulseTitle.Text = up ? "Связь есть" : "СВЯЗИ НЕТ УЖЕ " + downFor + " с";
            PulseTitle.Foreground = new SolidColorBrush(up ? Palette.Ok : Palette.Bad);
            int sd = strip.Count(x => !x);
            PulseSub.Text = string.Format(Inv, "TLS-рукопожатие за {0} · джиттер {1} · за {2} с связь была {3}% времени",
                Ms(pulseMs), jitter.HasValue ? (int)jitter.Value + " мс" : "—", strip.Count,
                strip.Count > 0 ? Math.Round(100.0 * (strip.Count - sd) / strip.Count, 1).ToString("0.#", Inv) : "—");
            PulseFrom.Text = "−" + strip.Count + " с";

            // показатели
            Kpis.Children.Clear();
            foreach (var c in new List<Control>
            {
                Kpi("норма", total > 0 ? Math.Round(100.0 * okN / total, 1).ToString("0.#", Inv) + "%" : "—"),
                Kpi("инцидентов", incCount.ToString(Inv)),
                Kpi("проблем", Dur(badSec)),
                Kpi("обрывы", mtbf),
                Kpi("тактов пульса", pulseTicks.ToString(Inv)),
                Kpi("без связи", Dur(pulseDown * Cfg.PulseSeconds)),
            }) Kpis.Children.Add(c);

            // плитки
            var tiles = new List<Control>();
            if (last != null)
            {
                bool gw = last.GwAlive ?? false;
                tiles.Add(Tile("роутер", gw ? "жив" : "НЕ ОТВЕЧАЕТ",
                    last.GwIp + " · " + last.GwSrc, gw ? Palette.Ok : Palette.Bad));
                tiles.Add(Tile("интернет · TCP :443", last.TcpOkN + "/3", "отклик " + Ms(last.TcpMs),
                    last.TcpOkN == 3 ? Palette.Ok : last.TcpOkN > 0 ? Palette.Warn : Palette.Bad));
                tiles.Add(Tile("сквозной обмен · HTTPS", last.HttpsOkN + "/" + last.HttpsProbed,
                    "запрос " + Ms(last.HttpMs),
                    last.HttpsOkN == last.HttpsProbed ? Palette.Ok : last.HttpsOkN > 0 ? Palette.Warn : Palette.Bad));
                tiles.Add(Tile("DNS", last.ResolverOk ? "имена резолвятся" : "НЕ РЕЗОЛВЯТСЯ",
                    string.Format("система {0} · роутер {1} · 1.1.1.1 {2}",
                        last.DnsSysOk ? "+" : "−", last.DnsGwOk ? "+" : "−", last.DnsPubOk ? "+" : "−"),
                    last.ResolverOk ? Palette.Ok : Palette.Bad));
                tiles.Add(Tile("внешний IP", string.IsNullOrEmpty(last.EgressIp) ? "—" : last.EgressIp,
                    string.IsNullOrEmpty(last.Colo) ? "" : "точка входа " + last.Colo, Palette.Text));
                tiles.Add(Tile("туннель", last.VpnTunnel ? last.ExitIf : "не используется",
                    last.VpnTunnel
                        ? "шлюз " + (string.IsNullOrEmpty(last.TunGwIp) ? "?" : last.TunGwIp) +
                          (last.PhysConns.HasValue ? " · соединений " + last.PhysConns.Value : "")
                        : "выход напрямую",
                    last.VpnTunnel ? Palette.Warn : Palette.Muted));
                if (!string.IsNullOrEmpty(last.WifiSsid))
                    tiles.Add(Tile("Wi-Fi", last.WifiSsid,
                        "сигнал " + (last.WifiSignal.HasValue ? last.WifiSignal.Value + "%" : "?"),
                        last.WifiSignal >= 60 ? Palette.Ok : last.WifiSignal >= 35 ? Palette.Warn : Palette.Bad));
                tiles.Add(Tile("пинг · ICMP", last.IcmpTrusted ? "честный" : "врёт, не учитываю",
                    last.IcmpTrusted ? "метрика качества" : "на ICMP отвечает туннель",
                    last.IcmpTrusted ? Palette.Ok : Palette.Muted));
                if (last.Mtu > 0)
                    tiles.Add(Tile("MTU пути", last.Mtu.ToString(Inv),
                        last.Mtu < 1400 ? "маловат — возможны залипания" : "в норме",
                        last.Mtu < 1400 ? Palette.Warn : Palette.Text));
                if (Store.LastSpeed.HasValue)
                    tiles.Add(Tile("скорость", Store.LastSpeed.Value.ToString("0.##", Inv) + " Мбит/с",
                        "последний замер", Palette.Text));
            }
            Tiles.Children.Clear();
            foreach (var c in tiles) Tiles.Children.Add(c);

            Timeline.Update(tl);
            TlFrom.Text = since; TlTo.Text = at;
        }

        // ── графики ──────────────────────────────────────────────────────────
        int RangeMinutes() => RangeBox.SelectedIndex switch { 0 => 5, 1 => 30, 2 => 120, _ => 0 };
        void OnRange(object s, SelectionChangedEventArgs e) { if (page == 1) RefreshCharts(); }

        void RefreshCharts()
        {
            int mins = RangeMinutes();
            List<Sample> rows; List<PulseTick> pulse; List<KeyValuePair<DateTime, double>> speed;
            lock (Store.Lock)
            {
                var from = mins > 0 ? DateTime.Now.AddMinutes(-mins) : DateTime.MinValue;
                rows = Store.Rows.Where(r => r.Ts >= from).ToList();
                pulse = Store.Pulse.Where(p => p.Ts >= from).ToList();
                speed = Store.Speed.Where(x => x.Key >= from).ToList();
            }
            var labels = rows.Select(r => r.Ts.ToString("HH:mm:ss", Inv)).ToList();

            var tcp = new Ser("TCP :443", Palette.Ok, true);
            var http = new Ser("HTTPS", Palette.Purple);
            var gw = new Ser("роутер (ICMP)", Palette.Accent);
            bool anyGw = false;
            foreach (var r in rows)
            {
                tcp.Values.Add(r.TcpMs); http.Values.Add(r.HttpMs);
                if (r.IcmpTrusted && r.GwRtt.HasValue) { gw.Values.Add(r.GwRtt); anyGw = true; }
                else gw.Values.Add(null);
            }
            ChLatency.Update(anyGw ? new List<Ser> { tcp, http, gw } : new List<Ser> { tcp, http }, labels);

            var ps = new Ser("рукопожатие", Palette.Accent, true);
            int step = Math.Max(1, pulse.Count / 900);
            var plab = new List<string>();
            for (int i = 0; i < pulse.Count; i += step)
            {
                ps.Values.Add(pulse[i].Up ? pulse[i].Ms : null);
                plab.Add(pulse[i].Ts.ToString("HH:mm:ss", Inv));
            }
            ChPulse.Update(new List<Ser> { ps }, plab);

            var fail = new Ser("недоступно целей", Palette.BadDeep, true);
            var loss = new Ser("потери пакетов", Palette.Part);
            bool anyLoss = false;
            foreach (var r in rows)
            {
                fail.Values.Add(Math.Round(100.0 * (3 - r.TcpOkN) / 3.0, 1));
                if (r.IcmpTrusted) { loss.Values.Add(r.InetLoss); anyLoss = true; } else loss.Values.Add(null);
            }
            ChLoss.Unit = "%"; ChLoss.FixedMax = 100;
            ChLoss.Update(anyLoss ? new List<Ser> { fail, loss } : new List<Ser> { fail }, labels);

            var wifi = new Ser("сигнал Wi-Fi", Palette.Warn, true);
            bool anyWifi = false;
            foreach (var r in rows)
            {
                if (r.WifiSignal.HasValue) { wifi.Values.Add(r.WifiSignal.Value); anyWifi = true; }
                else wifi.Values.Add(null);
            }
            if (anyWifi)
            {
                ChExtraTitle.Text = "СИГНАЛ WI-FI, %";
                ChExtra.Unit = "%"; ChExtra.FixedMax = 100;
                ChExtra.Update(new List<Ser> { wifi }, labels);
            }
            else if (speed.Count > 0)
            {
                var sp = new Ser("Мбит/с", Palette.Ok, true);
                foreach (var kv in speed) sp.Values.Add(kv.Value);
                ChExtraTitle.Text = "СКОРОСТЬ СКАЧИВАНИЯ, МБИТ/С";
                ChExtra.Unit = ""; ChExtra.FixedMax = null;
                ChExtra.Update(new List<Ser> { sp }, speed.Select(k => k.Key.ToString("HH:mm", Inv)).ToList());
            }
            else
            {
                ChExtraTitle.Text = "СИГНАЛ WI-FI / СКОРОСТЬ";
                ChExtra.Update(new List<Ser>(), new List<string>());
            }
        }

        // ── инциденты ────────────────────────────────────────────────────────
        void RefreshIncidents()
        {
            List<Incident> incs; int pd;
            lock (Store.Lock)
            {
                incs = new List<Incident>(Store.Incidents);
                if (Store.Current != null) incs.Add(Store.Current);
                pd = Store.PulseDownTicks;
            }
            IncSummary.Text = string.Format(Inv, "инцидентов {0} · без связи всего {1} · {2}",
                incs.Count, Dur(pd * Cfg.PulseSeconds), Store.Mtbf());

            var items = new List<Control>();
            for (int i = incs.Count - 1; i >= 0; i--)
            {
                var inc = incs[i];
                string dom = inc.Verdict; int best = -1;
                foreach (var kv in inc.Mix) if (kv.Value > best) { best = kv.Value; dom = kv.Key; }
                int sec = inc.Open ? (int)(DateTime.Now - inc.Start).TotalSeconds : inc.Seconds;

                var pill = new Border
                {
                    Background = new SolidColorBrush(Palette.Sev(inc.Sev)),
                    CornerRadius = new CornerRadius(20),
                    Padding = new Thickness(9, 2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = dom, FontSize = 11, FontWeight = FontWeight.Bold,
                        Foreground = new SolidColorBrush(Palette.Bg)
                    }
                };
                var head = new WrapPanel { Children = { pill } };
                head.Children.Add(new TextBlock
                {
                    Text = "  " + Verdicts.Text(dom),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                });

                var left = new StackPanel { Spacing = 2, Width = 150 };
                left.Children.Add(new TextBlock
                {
                    Text = inc.Start.ToString("dd.MM HH:mm:ss", Inv) + (inc.Open ? "  ●" : ""),
                    FontSize = 12.5
                });
                var d = new TextBlock { Text = Dur(sec) }; d.Classes.Add("faint");
                left.Children.Add(d);

                var right = new StackPanel { Spacing = 3 };
                right.Children.Add(head);
                if (!string.IsNullOrEmpty(inc.Detail))
                {
                    var t = new TextBlock { Text = inc.Detail }; t.Classes.Add("faint");
                    right.Children.Add(t);
                }
                var fix = Verdicts.Fix(dom);
                if (!string.IsNullOrEmpty(fix))
                {
                    var t = new TextBlock { Text = fix }; t.Classes.Add("faint");
                    t.Opacity = 0.75;
                    right.Children.Add(t);
                }

                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                Grid.SetColumn(left, 0); Grid.SetColumn(right, 1);
                grid.Children.Add(left); grid.Children.Add(right);

                var row = new Border { Child = grid };
                row.Classes.Add("row");
                items.Add(row);
            }
            if (items.Count == 0)
            {
                var t = new TextBlock
                {
                    Text = "Пока ни одного обрыва. Оставь программу работать — если инет ляжет, он появится здесь.",
                    Margin = new Thickness(20), TextWrapping = TextWrapping.Wrap
                };
                t.Classes.Add("muted");
                items.Add(t);
            }
            IncList.ItemsSource = items;
        }

        // ── проверки ─────────────────────────────────────────────────────────
        void RefreshSites()
        {
            List<SiteResult> res;
            lock (Store.Lock) res = Store.Sites.Values.OrderBy(x => x.Url).ToList();

            var items = new List<Control>();
            foreach (var r in res)
            {
                var name = new TextBlock { Text = r.Url, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
                var status = new TextBlock
                {
                    Text = r.Ok ? "OK " + r.Status : r.Stage + ": " + r.Error,
                    Foreground = new SolidColorBrush(r.Ok ? Palette.Ok : Palette.Bad),
                    FontSize = 12
                };
                var timings = new TextBlock
                {
                    Text = string.Format("DNS {0} · соединение {1} · TLS {2} · ответ {3}",
                        Ms(r.DnsMs), Ms(r.ConnectMs), Ms(r.TlsMs), Ms(r.TtfbMs))
                };
                timings.Classes.Add("faint");

                var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                var l = new StackPanel { Spacing = 2, Children = { name, timings } };
                Grid.SetColumn(l, 0); Grid.SetColumn(status, 1);
                status.VerticalAlignment = VerticalAlignment.Center;
                g.Children.Add(l); g.Children.Add(status);

                var row = new Border { Child = g };
                row.Classes.Add("row");
                items.Add(row);
            }
            if (items.Count == 0)
            {
                var t = new TextBlock { Text = "Проверка ещё не выполнялась." };
                t.Classes.Add("faint");
                items.Add(t);
            }
            SiteList.ItemsSource = items;
        }

        void Busy(string status, Action work)
        {
            ToolStatus.Text = status;
            ToolStatus.IsVisible = true;
            new Thread(() =>
            {
                try { work(); }
                catch (Exception ex) { Out("Ошибка: " + ex.Message); }
                Dispatcher.UIThread.Post(() => { ToolStatus.IsVisible = false; RefreshSites(); });
            })
            { IsBackground = true }.Start();
        }
        void Out(string text) => Dispatcher.UIThread.Post(() => ToolOut.Text = text);

        void OnCheckAll(object s, RoutedEventArgs e) => Busy("Проверяю сайты…", Collector.CheckAllSites);

        void OnCheckSite(object s, RoutedEventArgs e)
        {
            string u = (UrlBox.Text ?? "").Trim();
            if (u.Length < 3) { Out("Введи адрес сайта."); return; }
            Busy("Проверяю " + u + " …", () => Out(FormatSite(Tools.CheckSite(u, 10000))));
        }

        void OnTrace(object s, RoutedEventArgs e)
        {
            string t = (UrlBox.Text ?? "").Trim();
            if (t.StartsWith("http")) { try { t = new Uri(t).Host; } catch { } }
            if (t.Length < 3) t = "1.1.1.1";
            string target = t;
            Busy("Трассировка до " + target + " …", () => Out(Tools.TraceText(target, 15)));
        }

        void OnSpeed(object s, RoutedEventArgs e)
        {
            Busy("Качаю тестовый файл…", () =>
            {
                var m = Tools.DownloadMbps(6000000, 30000);
                if (!m.HasValue) { Out("Замер не удался — скачать файл не получилось."); return; }
                lock (Store.Lock)
                {
                    Store.LastSpeed = m;
                    Store.Speed.Add(new KeyValuePair<DateTime, double>(DateTime.Now, m.Value));
                }
                Out("Скорость скачивания: " + m.Value.ToString("0.##", Inv) + " Мбит/с\r\n\r\n" +
                    "Замер через speed.cloudflare.com, файл 6 МБ.\r\n" +
                    "Если трафик идёт через VPN — это скорость туннеля, а не канала провайдера.");
            });
        }

        void OnDiag(object s, RoutedEventArgs e)
        {
            Busy("Собираю диагностику…", () =>
            {
                string f = Tools.ExportDiagnostics();
                Out("Готово. Файл со всей диагностикой:\r\n\r\n" + f +
                    "\r\n\r\nИменно его показывают техподдержке: там трассировки, маршруты,\r\n" +
                    "состояние адаптеров и список всех обрывов за сеанс.");
                App.OpenFolder(Cfg.LogDir);
            });
        }

        static string FormatSite(SiteResult r)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Проверка: " + r.Url);
            sb.AppendLine("Время:    " + r.At.ToString("HH:mm:ss", Inv));
            sb.AppendLine();
            sb.AppendLine(r.Ok ? "РЕЗУЛЬТАТ: доступен, код " + r.Status
                               : "РЕЗУЛЬТАТ: НЕДОСТУПЕН — " + r.Summary());
            sb.AppendLine();
            sb.AppendLine("Разбор по этапам:");
            sb.AppendLine("  имя → IP (DNS)  : " + Ms(r.DnsMs) + (r.Ip != "" ? "   → " + r.Ip : ""));
            sb.AppendLine("  соединение TCP  : " + Ms(r.ConnectMs));
            sb.AppendLine("  рукопожатие TLS : " + Ms(r.TlsMs));
            sb.AppendLine("  ответ сервера   : " + Ms(r.TtfbMs));
            sb.AppendLine("  ─────────────────────────");
            sb.AppendLine("  всего           : " + Ms(r.TotalMs));
            sb.AppendLine();
            sb.AppendLine(r.Ok
                ? "Если сайт открывается медленно — смотри, какой этап занял больше всего.\r\nДолгий DNS — проблема резолвера. Долгие соединение или TLS — канал либо VPN."
                : "Этап, на котором сломалось: " + r.Stage + "\r\n" + r.Error);
            return sb.ToString();
        }

        // ── настройки ────────────────────────────────────────────────────────
        void LoadSettingsIntoUi()
        {
            var s = App.Cfg2;
            SwAutostart.IsChecked = App.IsAutostartOn();
            SwStartMin.IsChecked = s.StartMinimized;
            SwCloseTray.IsChecked = s.CloseToTray;
            SwNotifyOut.IsChecked = s.NotifyOnOutage;
            SwNotifyRec.IsChecked = s.NotifyOnRecover;
            SwWeb.IsChecked = s.WebEnabled;
            SwSites.IsChecked = s.SiteCheckEnabled;
            SwSpeed.IsChecked = s.SpeedTestEnabled;
            NumPulse.Value = s.PulseSeconds;
            NumFull.Value = s.FullSeconds;
            NumPort.Value = s.Port;
            NumSiteMin.Value = s.SiteCheckMinutes;
            NumSpeedMin.Value = s.SpeedTestMinutes;
            NumKeep.Value = s.LogKeepDays;
            SitesBox.Text = string.Join("\r\n", s.Sites);
        }

        void OnSave(object sender, RoutedEventArgs e)
        {
            var s = App.Cfg2;
            bool portChanged = s.Port != (int)(NumPort.Value ?? s.Port);
            bool webChanged = s.WebEnabled != (SwWeb.IsChecked ?? true);

            s.StartMinimized = SwStartMin.IsChecked ?? false;
            s.CloseToTray = SwCloseTray.IsChecked ?? true;
            s.NotifyOnOutage = SwNotifyOut.IsChecked ?? true;
            s.NotifyOnRecover = SwNotifyRec.IsChecked ?? true;
            s.WebEnabled = SwWeb.IsChecked ?? true;
            s.SiteCheckEnabled = SwSites.IsChecked ?? true;
            s.SpeedTestEnabled = SwSpeed.IsChecked ?? false;
            s.PulseSeconds = (int)(NumPulse.Value ?? 1);
            s.FullSeconds = (int)(NumFull.Value ?? 15);
            s.Port = (int)(NumPort.Value ?? 8777);
            s.SiteCheckMinutes = (int)(NumSiteMin.Value ?? 5);
            s.SpeedTestMinutes = (int)(NumSpeedMin.Value ?? 60);
            s.LogKeepDays = (int)(NumKeep.Value ?? 14);
            s.Sites = (SitesBox.Text ?? "")
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => x.Length > 3).ToList();

            s.Save();
            s.ApplyToCfg();
            App.SetAutostart(SwAutostart.IsChecked ?? false);

            string msg = "Сохранено.";
            if (portChanged || webChanged)
            {
                Web.Stop();
                if (s.WebEnabled && Web.Start(s.Port)) msg += " Веб-панель: порт " + Web.BoundPort + ".";
                else if (s.WebEnabled) msg += " Порт занять не удалось.";
                else msg += " Веб-панель выключена.";
            }
            SaveHint.Text = msg;
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            t.Tick += (_, __) => { SaveHint.Text = ""; t.Stop(); };
            t.Start();
        }
    }

    // Минимальный наблюдатель: подписка на изменение размеров окна без Rx.
    class AnonObserver : IObserver<Rect>
    {
        readonly Action<Rect> act;
        public AnonObserver(Action<Rect> a) { act = a; }
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(Rect value) { act(value); }
    }
}
