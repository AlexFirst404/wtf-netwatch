using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace WtfNetWatch.Ui
{
    public partial class MainWindow : Window
    {
        DispatcherTimer timer;
        int page;
        bool closingForReal;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        readonly List<Button> navs = new();
        double sidebarWidth = 212;
        bool adaptPending;

        // элементы, которые обновляются каждую секунду
        Border statusStripe; TextBlock statusCode, statusText, statusDetail, statusFix; Border fixBox;
        TextBlock pulseTitle, pulseSub, pulseFrom; PulseBar pulseBar;
        WrapPanel kpiPanel, tilePanel;
        TimelineBar timelineBar; TextBlock tlFrom, tlTo;
        StackPanel pathPanel;

        public MainWindow()
        {
            InitializeComponent();
            Icon = App.Icon(0);
            VersionText.Text = "v" + App.Version;

            BuildNav();
            BuildOverview();
            BuildStaticIcons();
            LoadSettingsIntoUi();
            SetSettingsSection(0);
            InitializeUpdates();
            HideWatermarkOnFocus(UrlBox);
            HideWatermarkOnFocus(SitesBox);

            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, __) => { Refresh(); DrainAlerts(); };
            timer.Start();

            SizeChanged += (_, __) => QueueAdapt();
            Opened += (_, __) => { Adapt(); Refresh(); Go(0); };
            ActualThemeVariantChanged += (_, __) => Dispatcher.UIThread.Post(RefreshTheme);
            Closing += OnClosing;
        }

        // Подсказка в поле не должна оставаться под курсором ввода: мигающая
        // каретка рисуется в нулевой позиции и ложится прямо на первую букву —
        // выглядит как «палочка съехала на текст».
        //
        // Делаем это кодом, а не стилем на :focus, намеренно: псевдокласс
        // срабатывает не во всех сценариях (например, когда окно ещё не
        // активировано), а убрать саму подсказку — надёжно при любом раскладе.
        static void HideWatermarkOnFocus(TextBox box)
        {
            if (box == null) return;
            string saved = box.Watermark;
            box.GotFocus += (_, __) => { saved = box.Watermark ?? saved; box.Watermark = null; };
            box.LostFocus += (_, __) => { if (string.IsNullOrEmpty(box.Text)) box.Watermark = saved; };
        }

        // ── навигация ────────────────────────────────────────────────────────
        static readonly (string id, string icon, string text)[] NavItems =
        {
            ("0", "gauge",   "Обзор"),
            ("1", "chart",   "Графики"),
            ("2", "alert",   "Инциденты"),
            ("3", "checks",  "Проверки"),
            ("4", "sliders", "Настройки"),
        };

        void BuildNav()
        {
            foreach (var (id, icon, text) in NavItems)
            {
                var b = new Button { Tag = id };
                b.Classes.Add("nav");
                b.Content = NavContent(icon, text);
                ToolTip.SetTip(b, text);
                AutomationProperties.SetName(b, text);
                b.Click += OnNav;
                NavList.Children.Add(b);
                navs.Add(b);
            }
            BtnDiagFolder.Content = Row("report", "Снимки аварий");
            BtnLogsFolder.Content = Row("folder", "Папка с логами");
            NavUpdate.Content = NavContent("download", "Есть обновление");
            ApplySidebarToggle();
        }

        static Control NavContent(string icon, string text)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 11 };
            sp.Children.Add(Icons.Make(icon, 18));
            var t = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
            t.Classes.Add("navtext");
            sp.Children.Add(t);
            return sp;
        }
        static Control Row(string icon, string text, IBrush iconBrush = null)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            sp.Children.Add(Icons.Make(icon, 15, iconBrush));
            sp.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            return sp;
        }

        void BuildStaticIcons()
        {
            NodesIcon.Content = Icons.Make("route", 17, new SolidColorBrush(Palette.Accent));
            SpeedIcon.Content = Icons.Make("download", 17, new SolidColorBrush(Palette.Ok));
            StabIcon.Content = Icons.Make("pulse", 17, new SolidColorBrush(Palette.Warn));
            SitesIcon.Content = Icons.Make("globe", 17, new SolidColorBrush(Palette.Purple));

            AddToolIcon(BtnPathTrace, "route");
            AddToolIcon(BtnSpeed, "download");
            AddToolIcon(BtnStab, "pulse");
            AddToolIcon(BtnCheckAll, "refresh");
            AddToolIcon(BtnCheckSite, "scan");
            AddToolIcon(BtnPing, "ping");
            AddToolIcon(BtnTrace, "route");
            AddToolIcon(BtnDiag, "report");
            AddToolIcon(BtnCancelCheck, "cross");
            AddToolIcon(BtnCopyCheck, "report");
        }

        static void AddToolIcon(Button button, string icon)
        {
            if (button.Content is string title)
                SetToolCaption(button, icon, title);
        }

        static void SetToolCaption(Button button, string icon, string title)
        {
            button.Content = Row(icon, title, button.Classes.Contains("primary") ? new SolidColorBrush(Palette.Text) : null);
            AutomationProperties.SetName(button, title);
        }

        void OnNav(object s, RoutedEventArgs e)
        {
            if (s is Button b && b.Tag is string t && int.TryParse(t, out int i))
                Go(i, b.IsPointerOver && App.Cfg2.MotionEnabled);
        }

        void Go(int index, bool animate = false)
        {
            bool fade = animate && page != index;
            page = index;
            var pages = new Control[] { PageOverview, PageCharts, PageIncidents, PageChecks, PageSettings };
            for (int i = 0; i < pages.Length; i++)
            {
                var pane = pages[i];
                pane.Transitions = null;
                pane.Opacity = i == index && fade ? 0.79 : 1;
                pane.IsVisible = i == index;
                Toggle(navs[i], "selected", i == index);
                AutomationProperties.SetItemStatus(navs[i], i == index ? "Текущая вкладка" : "");
            }
            if (fade)
            {
                pages[index].Transitions = new Transitions
                {
                    new DoubleTransition
                    {
                        Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(145),
                        Easing = new SplineEasing(0.23, 1, 0.32, 1)
                    }
                };
                pages[index].Opacity = 1;
            }
            if (index == 0) Refresh();
            if (index == 1) RefreshCharts();
            if (index == 2) RefreshIncidents();
            if (index == 3) { RefreshSites(); RefreshNodes(); RefreshCheckTarget(); }
        }

        // ── адаптив ──────────────────────────────────────────────────────────
        void OnSidebarToggle(object s, RoutedEventArgs e)
        {
            var settings = App.Cfg2;
            settings.SidebarCollapsed = !settings.SidebarCollapsed;
            if (!settings.TrySave())
            {
                settings.SidebarCollapsed = !settings.SidebarCollapsed;
                Toast.Show("Настройки", "Не удалось записать файл настроек.", 1);
                return;
            }
            ApplySidebarToggle();
            Adapt(NavToggle.IsPointerOver && settings.MotionEnabled);
        }

        void ApplySidebarToggle()
        {
            bool collapsed = App.Cfg2.SidebarCollapsed;
            string label = collapsed ? "Развернуть боковую панель" : "Свернуть боковую панель";
            NavToggle.Content = Icons.Make(collapsed ? "sidebar-open" : "sidebar-close", 19);
            ToolTip.SetTip(NavToggle, label);
            AutomationProperties.SetName(NavToggle, label);
        }

        void QueueAdapt()
        {
            if (adaptPending) return;
            adaptPending = true;
            Dispatcher.UIThread.Post(() =>
            {
                adaptPending = false;
                if (!closingForReal) Adapt();
            }, DispatcherPriority.Loaded);
        }

        void Adapt(bool animateSidebar = false)
        {
            double w = Bounds.Width, h = Bounds.Height;
            if (Root == null || w < 10) return;

            bool forceCompact = w < 740;
            bool compact = forceCompact || App.Cfg2.SidebarCollapsed;
            bool tiny = w < 620;
            Toggle(Root, "compactnav", compact);
            Toggle(Root, "tiny", tiny);
            NavToggle.IsVisible = !forceCompact;
            double targetWidth = compact ? 58 : 212;
            if (sidebarWidth != targetWidth)
            {
                sidebarWidth = targetWidth;
                NavPanel.Transitions = animateSidebar ? new Transitions
                {
                    new DoubleTransition
                    {
                        Property = WidthProperty, Duration = TimeSpan.FromMilliseconds(180),
                        Easing = new SplineEasing(0.23, 1, 0.32, 1)
                    }
                } : null;
                NavPanel.Width = targetWidth;
            }

            double content = w - sidebarWidth - 46;

            bool one = content < 760;
            if (ChartGrid.Columns != (one ? 1 : 2))
            {
                ChartGrid.Columns = one ? 1 : 2;
                ChartGrid.Rows = one ? 4 : 2;
            }
            // В одну колонку четыре графика в экран не помещаются — даём прокрутку
            // и фиксируем высоту, иначе они схлопнутся в полоски.
            bool needScroll = one && h < 1000;
            ChartScroll.VerticalScrollBarVisibility = needScroll ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            ChartHost.Height = needScroll ? 4 * 210 : double.NaN;

            if (page == 0) Refresh();
        }

        static void Toggle(StyledElement el, string cls, bool on)
        {
            if (on) { if (!el.Classes.Contains(cls)) el.Classes.Add(cls); }
            else el.Classes.Remove(cls);
        }

        // Сколько карточек влезет в строку и какой ширины их сделать,
        // чтобы не оставалось рваного хвоста справа.
        static double FitWidth(double available, double min, int maxCols)
        {
            const double gap = 9;
            int cols = Math.Max(1, Math.Min(maxCols, (int)((available + gap) / (min + gap))));
            return Math.Max(90, Math.Floor((available - gap * (cols - 1)) / cols));
        }

        Control BuildStatus()
        {
            statusStripe = new Border { Background = new SolidColorBrush(Palette.Ok), Width = 5, CornerRadius = new CornerRadius(3) };
            statusCode = Cls(new TextBlock { Text = "ЗАПУСК" }, "label");
            statusText = Cls(new TextBlock { Text = "первый замер идёт…" }, "h1");
            statusDetail = Cls(new TextBlock { IsVisible = false }, "muted");
            statusFix = Cls(new TextBlock(), "faint");
            fixBox = new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(13, 10),
                Margin = new Thickness(0, 4, 0, 0),
                IsVisible = false,
                Child = statusFix
            };
            fixBox.Bind(Border.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("PanelInset"));
            var col = new StackPanel { Spacing = 6, Children = { statusCode, statusText, statusDetail, fixBox } };
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("5,*") };
            Grid.SetColumn(statusStripe, 0);
            var wrap = new Border { Child = col, Margin = new Thickness(18, 0, 0, 0) };
            Grid.SetColumn(wrap, 1);
            g.Children.Add(statusStripe); g.Children.Add(wrap);
            return g;
        }

        Control BuildPulse()
        {
            pulseTitle = Cls(new TextBlock { Text = "Пульс", Margin = new Thickness(0, 0, 12, 0) }, "h2");
            pulseSub = Cls(new TextBlock { VerticalAlignment = VerticalAlignment.Center }, "muted");
            pulseBar = new PulseBar { Height = 56 };
            pulseFrom = Cls(new TextBlock(), "faint");
            var foot = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
            var right = Cls(new TextBlock { Text = "сейчас", HorizontalAlignment = HorizontalAlignment.Right }, "faint");
            Grid.SetColumn(pulseFrom, 0); Grid.SetColumn(right, 1);
            foot.Children.Add(pulseFrom); foot.Children.Add(right);
            var head = new WrapPanel();
            head.Children.Add(pulseTitle); head.Children.Add(pulseSub);
            return new StackPanel { Spacing = 11, Children = { head, pulseBar, foot } };
        }

        Control BuildTimeline()
        {
            timelineBar = new TimelineBar { Height = 30 };
            tlFrom = Cls(new TextBlock(), "faint");
            tlTo = Cls(new TextBlock { HorizontalAlignment = HorizontalAlignment.Right }, "faint");
            var foot = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
            Grid.SetColumn(tlFrom, 0); Grid.SetColumn(tlTo, 1);
            foot.Children.Add(tlFrom); foot.Children.Add(tlTo);
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9 };
            head.Children.Add(OverviewIcon("clock"));
            head.Children.Add(Cls(new TextBlock { Text = "ЛЕНТА НАБЛЮДЕНИЯ", VerticalAlignment = VerticalAlignment.Center }, "label"));
            return new StackPanel { Spacing = 9, Children = { head, timelineBar, foot } };
        }

        Control BuildKpis() { kpiPanel = new WrapPanel(); return kpiPanel; }
        Control BuildTiles() { tilePanel = new WrapPanel(); return tilePanel; }

        Control BuildPathBlock()
        {
            pathPanel = new StackPanel { Spacing = 0 };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9, Margin = new Thickness(0, 0, 0, 10) };
            head.Children.Add(OverviewIcon("route"));
            head.Children.Add(Cls(new TextBlock { Text = "ПОДКЛЮЧЕНИЕ", VerticalAlignment = VerticalAlignment.Center }, "label"));
            return new StackPanel { Children = { head, pathPanel } };
        }

        static T Cls<T>(T c, string cls) where T : StyledElement { c.Classes.Add(cls); return c; }

        // ── обновление ───────────────────────────────────────────────────────
        static string Dur(int sec)
        {
            if (sec < 60) return sec + " c";
            if (sec < 3600) { int m = sec / 60, x = sec % 60; return x > 0 ? m + " мин " + x + " c" : m + " мин"; }
            int h = sec / 3600, mm = (sec % 3600) / 60;
            return mm > 0 ? h + " ч " + mm + " мин" : h + " ч";
        }
        static string Ms(double? v) => v.HasValue ? v.Value.ToString("0.#", Inv) + " мс" : "—";

        static string DiagnosticDetail(Sample sample)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(sample.Detail)) parts.Add(sample.Detail);
            string confidence = sample.Confidence switch { "high" => "высокая", "medium" => "средняя", "low" => "низкая", _ => sample.Confidence };
            if (!string.IsNullOrWhiteSpace(confidence) && !sample.Detail.Contains("Уверенность", StringComparison.OrdinalIgnoreCase))
                parts.Add("Уверенность в выводе: " + confidence + ".");
            if (sample.Evidence.HasValue && sample.Evidence.Value.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var fact in sample.Evidence.Value.EnumerateArray())
                    if (fact.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(fact.GetString()))
                        parts.Add(fact.GetString());
            return string.Join("\n", parts.Distinct(StringComparer.Ordinal));
        }

        void Refresh()
        {
            Sample last = null;
            int total, okN = 0, measuredN = 0, badSec = 0, incCount, downFor = 0, stripSeconds = 0;
            bool up = true; double? pulseMs = null, jitter; string at = "", mtbf, pulseMethod = "связь";
            DateTime started, now = DateTime.Now;
            DateTime? outageStart = null;
            double downSeconds;
            var strip = new List<bool>();
            var tl = new List<int>();
            double? loss;

            lock (Store.Lock)
            {
                started = Store.StartedAt;
                total = Store.Rows.Count;
                if (total > 0)
                {
                    last = Store.Rows[^1];
                    at = last.Ts.ToString("HH:mm:ss", Inv);
                }
                for (int i = 0; i < Store.Rows.Count; i++)
                {
                    var r = Store.Rows[i];
                    if (r.Verdict == "GAP") continue;
                    measuredN++;
                    if (r.Sev == 0) { okN++; continue; }
                    badSec += Report.SampleSeconds(Store.Rows, i);
                }
                incCount = Store.Incidents.Count + (Store.Current != null ? 1 : 0);
                downSeconds = Store.PulseDownSeconds;
                outageStart = Store.DownSince;
                jitter = Store.PulseJitter(); mtbf = Store.Mtbf(); loss = Store.RecentLossPct();
                int take = Math.Min(180, Store.Pulse.Count);
                for (int i = Store.Pulse.Count - take; i < Store.Pulse.Count; i++) strip.Add(Store.Pulse[i].Up);
                if (Store.Pulse.Count > 0)
                {
                    var lp = Store.Pulse[^1];
                    up = lp.Up; pulseMs = lp.Ms;
                    pulseMethod = string.IsNullOrWhiteSpace(lp.Src) ? "связь" : lp.Src;
                    stripSeconds = Math.Max(0, (int)(lp.Ts - Store.Pulse[Store.Pulse.Count - take].Ts).TotalSeconds);
                    if (!lp.Up && outageStart.HasValue) downFor = Math.Max(0, (int)(lp.Ts - outageStart.Value).TotalSeconds);
                }
                if (page == 0)
                {
                    const int B = 220;
                    var bk = new int[B];
                    Array.Fill(bk, -1);
                    double span = Math.Max(1, (now - started).TotalSeconds);
                    for (int row = 0; row < Store.Rows.Count; row++)
                    {
                        var r = Store.Rows[row];
                        if (r.Verdict == "GAP") continue;
                        int idx = (int)Math.Floor((r.Ts - started).TotalSeconds / span * (B - 1));
                        idx = Math.Max(0, Math.Min(B - 1, idx));
                        int duration = Report.SampleSeconds(Store.Rows, row);
                        int end = (int)Math.Floor((r.Ts.AddSeconds(duration) - started).TotalSeconds / span * (B - 1));
                        end = Math.Max(idx, Math.Min(B - 1, end));
                        for (int bucket = idx; bucket <= end; bucket++) bk[bucket] = Math.Max(bk[bucket], r.Sev);
                    }
                    tl.AddRange(bk);
                }
            }

            if (page == 2) RefreshIncidents();
            if (page != 0) return;

            int sev = last?.Sev ?? 0;
            if (!up) sev = 3;
            statusStripe.Background = new SolidColorBrush(last != null || strip.Count > 0 ? Palette.Sev(sev) : Palette.Muted);
            if (last != null)
            {
                bool awaitingDiagnosis = !up && outageStart.HasValue && last.Ts < outageStart.Value;
                statusCode.Text = "СОСТОЯНИЕ НА " + at + " · " + last.Verdict;
                statusText.Text = awaitingDiagnosis ? "Внешние проверки не проходят" :
                    !string.IsNullOrWhiteSpace(last.VerdictText) ? last.VerdictText : Verdicts.Text(last.Verdict);
                statusText.Foreground = new SolidColorBrush(sev == 0 ? Palette.Text : Palette.Sev(sev));
                statusDetail.Text = awaitingDiagnosis ? "Обрыв обнаружен пульсом. Причина уточняется; полный замер выше относится к предыдущему состоянию." :
                    last.Sev == 0 ? $"Успешных прямых HTTPS-проб: {last.HttpsOkN}/{last.HttpsProbed}." : DiagnosticDetail(last);
                ToolTip.SetTip(statusDetail, DiagnosticDetail(last));
                statusDetail.IsVisible = !string.IsNullOrEmpty(statusDetail.Text);
                string fix = (last.Sev > 0 || last.Verdict == "PROXY_REQUIRED") && !awaitingDiagnosis
                    ? !string.IsNullOrWhiteSpace(last.Advice) ? last.Advice : Verdicts.Fix(last.Verdict) : "";
                statusFix.Text = fix;
                fixBox.IsVisible = fix.Length > 0;
            }

            pulseBar.Update(strip);
            pulseTitle.Text = strip.Count == 0 ? "Ожидаем первый замер" : up ? "Проверки связи проходят" : "ПРОВЕРКИ НЕ ПРОХОДЯТ " + downFor + " с";
            pulseTitle.Foreground = new SolidColorBrush(strip.Count == 0 ? Palette.Muted : up ? Palette.Ok : Palette.Bad);
            int sd = strip.Count(x => !x);
            pulseSub.Text = strip.Count == 0 ? "" : $"{pulseMethod}: {Ms(pulseMs)} · разброс {Ms(jitter)} · " +
                $"успешных проб {Pct(100.0 * (strip.Count - sd) / strip.Count)} из {strip.Count}";
            pulseFrom.Text = strip.Count == 0 ? "" : "−" + stripSeconds + " с";

            RefreshOverviewCards(last, measuredN, okN, incCount, badSec, mtbf, loss, downSeconds);

            timelineBar.Update(tl);
            tlFrom.Text = started.ToString("HH:mm:ss", Inv);
            tlTo.Text = now.ToString("HH:mm:ss", Inv);
            RefreshNodes();
        }

        // ── узлы ─────────────────────────────────────────────────────────────
        void RefreshNodes()
        {
            var nodes = Tools2.CurrentNodes();
            FillNodes(pathPanel, nodes);
            if (page == 3) FillNodes(NodeList, nodes);
        }

        static void FillNodes(StackPanel panel, List<PathNode> nodes)
        {
            if (panel == null) return;
            panel.Children.Clear();
            foreach (var n in nodes)
            {
                var dot = new Border
                {
                    Width = 8, Height = 8, CornerRadius = new CornerRadius(4),
                    Background = new SolidColorBrush(n.Responds ? Palette.Ok : Palette.Bad),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 12, 0)
                };
                var role = new TextBlock { Text = n.Role, FontSize = 12.5, Foreground = new SolidColorBrush(Palette.Text) };
                var ip = new TextBlock { Text = n.Ip, FontSize = 12.5, Foreground = new SolidColorBrush(Palette.Text), FontWeight = FontWeight.SemiBold };
                var note = Cls(new TextBlock { Text = n.Note, TextWrapping = TextWrapping.Wrap }, "faint");
                var rtt = Cls(new TextBlock
                {
                    Text = n.Rtt.HasValue ? (int)n.Rtt.Value + " мс" : "",
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                }, "faint");

                var mid = new StackPanel { Spacing = 1, Children = { ip, role, note } };
                var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
                Grid.SetColumn(dot, 0); Grid.SetColumn(mid, 1); Grid.SetColumn(rtt, 2);
                g.Children.Add(dot); g.Children.Add(mid); g.Children.Add(rtt);
                var row = new Border { Child = g };
                row.Classes.Add("row");
                panel.Children.Add(row);
            }
            if (nodes.Count == 0)
                panel.Children.Add(Cls(new TextBlock { Text = "Первый замер ещё идёт." }, "faint"));
        }

        void OnPathTrace(object s, RoutedEventArgs e)
        {
            string target = ControlTarget();
            Busy(BtnPathTrace, "Строю путь наружу…", () =>
            {
                var nodes = Tools2.PathTo(target, 15);
                var sb = new StringBuilder();
                sb.AppendLine($"ПУТЬ НАРУЖУ (до {target})");
                sb.AppendLine();
                foreach (var n in nodes)
                {
                    sb.AppendLine(string.Format(Inv, "{0,2}. {1,-16} {2,8}   {3}",
                        n.Hop, n.Ip, n.Rtt.HasValue ? (int)n.Rtt.Value + " мс" : "—", n.Role));
                    if (n.Note != "") sb.AppendLine("     " + n.Note);
                }
                sb.AppendLine();
                sb.AppendLine("Промежуточный узел может не отвечать на ICMP. Это не доказывает обрыв.");
                sb.AppendLine("Достижение цели: " + (nodes.Any(n => n.Role == "цель") ? "подтверждено ответом" : "не подтверждено в этой проверке"));
                Out(sb.ToString());
            });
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

            RefreshExtraChart(rows, pulse, speed, labels);
        }

        // Четвёртый график раньше пустовал на кабеле. Теперь он показывает то,
        // что есть: сигнал Wi-Fi, а на Ethernet — стабильность отклика,
        // и подписан типом подключения со скоростью канала.
        void RefreshExtraChart(List<Sample> rows, List<PulseTick> pulse,
                               List<KeyValuePair<DateTime, double>> speed, List<string> labels)
        {
            var last = rows.Count > 0 ? rows[^1] : null;
            bool wifi = last != null && !string.IsNullOrEmpty(last.WifiSsid);

            if (wifi)
            {
                var sig = new Ser("сигнал, %", Palette.Warn, true);
                foreach (var r in rows) sig.Values.Add(r.WifiSignal.HasValue ? (double?)r.WifiSignal.Value : null);
                ChExtraIcon.Content = Icons.Make("wifi", 15, new SolidColorBrush(Palette.Warn));
                ChExtraTitle.Text = ("WI-FI · " + last.WifiSsid).ToUpperInvariant();
                ChExtra.Unit = "%"; ChExtra.FixedMax = 100;
                ChExtra.Update(new List<Ser> { sig }, labels);
                return;
            }

            if (speed.Count > 1)
            {
                var sp = new Ser("Мбит/с", Palette.Ok, true);
                foreach (var kv in speed) sp.Values.Add(kv.Value);
                ChExtraIcon.Content = Icons.Make("download", 15, new SolidColorBrush(Palette.Ok));
                ChExtraTitle.Text = "СКОРОСТЬ СКАЧИВАНИЯ, МБИТ/С";
                ChExtra.Unit = ""; ChExtra.FixedMax = null;
                ChExtra.Update(new List<Ser> { sp }, speed.Select(k => k.Key.ToString("HH:mm", Inv)).ToList());
                return;
            }

            // Кабель: показываем разброс отклика — это и есть «качество» соединения,
            // которого на Ethernet не видно по уровню сигнала.
            var jit = new Ser("разброс отклика, мс", Palette.Accent, true);
            var plab = new List<string>();
            var win = new List<double>();
            foreach (var p in pulse)
            {
                if (p.Up && p.Ms.HasValue) win.Add(p.Ms.Value);
                if (win.Count > 15) win.RemoveAt(0);
                if (win.Count >= 4)
                {
                    double sum = 0;
                    for (int i = 1; i < win.Count; i++) sum += Math.Abs(win[i] - win[i - 1]);
                    jit.Values.Add(Math.Round(sum / (win.Count - 1), 1));
                }
                else jit.Values.Add(null);
                plab.Add(p.Ts.ToString("HH:mm:ss", Inv));
            }
            string link = last != null && last.LinkMbps.HasValue
                ? " · " + last.LinkMbps.Value.ToString("0", Inv) + " МБИТ/С" : "";
            ChExtraIcon.Content = Icons.Make("ethernet", 15, new SolidColorBrush(Palette.Accent));
            ChExtraTitle.Text = ("ETHERNET" + link + " · СТАБИЛЬНОСТЬ").ToUpperInvariant();
            ChExtra.Unit = ""; ChExtra.FixedMax = null;
            ChExtra.Update(new List<Ser> { jit }, plab);
        }

        // ── проверки ─────────────────────────────────────────────────────────
        void RefreshSites()
        {
            List<SiteResult> res;
            lock (Store.Lock) res = Store.Sites.Values.OrderBy(x => x.Url).ToList();
            SiteList.Children.Clear();
            foreach (var r in res)
            {
                var name = new TextBlock { Text = r.Url, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold };
                var status = new TextBlock
                {
                    Text = r.Ok ? "Доступен · HTTP " + r.Status : r.Status > 0 ? "Ответ сервера · HTTP " + r.Status : r.Stage,
                    Foreground = new SolidColorBrush(r.Ok ? Palette.Ok : r.Status > 0 ? Palette.Warn : Palette.Bad),
                    FontSize = 12, TextWrapping = TextWrapping.Wrap,
                };
                var timings = Cls(new TextBlock
                {
                    Text = $"DNS {Ms(r.DnsMs)} · соединение {Ms(r.ConnectMs)} · TLS {Ms(r.TlsMs)} · ответ {Ms(r.TtfbMs)}",
                    TextWrapping = TextWrapping.Wrap,
                }, "faint");
                var content = new StackPanel { Spacing = 3, Children = { name, status } };
                if (!r.Ok && !string.IsNullOrWhiteSpace(r.Error))
                    content.Children.Add(Cls(new TextBlock { Text = r.Error, TextWrapping = TextWrapping.Wrap }, "muted"));
                content.Children.Add(timings);
                var row = new Button
                {
                    Content = content,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Margin = new Thickness(0, 0, 0, 4),
                    IsEnabled = !toolRunning
                };
                row.Classes.Add("ghost");
                AutomationProperties.SetName(row, "Подставить адрес " + r.Url);
                row.Click += (_, __) =>
                {
                    UrlBox.Text = r.Url;
                    PageChecks.Offset = default;
                    UrlBox.Focus();
                };
                SiteList.Children.Add(row);
            }
            if (res.Count == 0)
                SiteList.Children.Add(Cls(new TextBlock { Text = "История проверок пока пуста.", TextWrapping = TextWrapping.Wrap }, "faint"));
        }

        bool toolRunning;
        volatile bool toolCancelRequested;
        bool cancelDispatchPending;
        Action pendingToolFinish;
        int toolOperation;
        Button activeToolButton;
        object activeToolCaption;
        string activeToolName;

        Button[] ToolButtons() => new[] { BtnPathTrace, BtnSpeed, BtnStab, BtnCheckAll, BtnCheckSite, BtnPing, BtnTrace, BtnDiag };

        void OnCancelCheck(object sender, RoutedEventArgs e) => CancelCheck();

        void CancelCheck()
        {
            if (!toolRunning || activeToolButton == BtnDiag || toolCancelRequested) return;
            toolCancelRequested = true;
            activeToolButton.IsEnabled = false;
            BtnCancelCheck.IsEnabled = false;
            SetToolStatus("Останавливаю проверку…");
            if (activeToolButton == BtnSpeed) SpeedPhase.Text = "Останавливаю замер…";
            cancelDispatchPending = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { Tools2.CancelActive(); } catch { }
                finally
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        cancelDispatchPending = false;
                        var finish = pendingToolFinish;
                        pendingToolFinish = null;
                        finish?.Invoke();
                    });
                }
            });
        }

        bool TryBeginTool(Button owner, string status)
        {
            if (toolRunning)
            {
                if (owner == activeToolButton) CancelCheck();
                return false;
            }
            toolRunning = true;
            toolCancelRequested = false;
            cancelDispatchPending = false;
            pendingToolFinish = null;
            toolOperation++;
            activeToolButton = owner;
            activeToolCaption = owner.Content;
            activeToolName = AutomationProperties.GetName(owner);
            bool canCancel = owner != BtnDiag;
            bool localCancel = owner == BtnSpeed || owner == BtnStab || owner == BtnCheckAll;
            foreach (var button in ToolButtons()) button.IsEnabled = button == owner && localCancel;
            if (localCancel) SetToolCaption(owner, "cross", "Отменить");
            UrlBox.IsEnabled = StabCount.IsEnabled = StabMode.IsEnabled = false;
            foreach (var control in SiteList.Children)
                if (control is Button button) button.IsEnabled = false;
            CheckAddressError.IsVisible = false;
            SetToolResult(null);
            SetToolStatus(status);
            ToolActivity.IsVisible = owner != BtnSpeed;
            ToolProgress.IsVisible = ToolProgress.IsIndeterminate = owner != BtnSpeed;
            BtnCancelCheck.IsVisible = canCancel && owner != BtnSpeed;
            BtnCancelCheck.IsEnabled = true;
            if (owner == BtnPathTrace || owner == BtnDiag) PageChecks.Offset = default;
            return true;
        }

        void SetToolStatus(string status)
        {
            ToolStatus.Text = status;
            if (activeToolButton == BtnCheckAll) SiteActivity.Text = status;
        }

        void SetProbeProgress(int done, int total, string status)
        {
            ToolProgress.IsIndeterminate = false;
            ToolProgress.Value = total > 0 ? Math.Clamp((double)done / total, 0, 1) : 0;
            SetToolStatus(status + " · " + done + "/" + total);
        }

        void RunTool(Action work, Action<string> finished = null)
        {
            int operation = toolOperation;
            new Thread(() =>
            {
                string error = null;
                try { if (!toolCancelRequested) work(); }
                catch (OperationCanceledException) { toolCancelRequested = true; }
                catch (Exception ex) { error = ex.Message; }
                finally
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (operation != toolOperation) return;
                        void Finish()
                        {
                            try
                            {
                                finished?.Invoke(error);
                                if (toolCancelRequested) SetToolResult(null);
                                else if (error != null && activeToolButton != BtnSpeed) SetToolResult(error);
                            }
                            finally
                            {
                                SetToolStatus(activeToolButton == BtnSpeed && checkedSpeed != null ? SpeedOutcome(checkedSpeed) :
                                    toolCancelRequested ? "Проверка отменена." : error == null ? "Проверка завершена." : "Проверка не завершена.");
                                activeToolButton.Content = activeToolCaption;
                                AutomationProperties.SetName(activeToolButton, activeToolName);
                                foreach (var button in ToolButtons()) button.IsEnabled = true;
                                UrlBox.IsEnabled = StabCount.IsEnabled = StabMode.IsEnabled = true;
                                ToolProgress.IsVisible = BtnCancelCheck.IsVisible = false;
                                activeToolButton = null;
                                toolRunning = false;
                                RefreshSites();
                            }
                        }
                        // Новая проверка не стартует, пока команда отмены старой не отправлена.
                        if (cancelDispatchPending) pendingToolFinish = Finish;
                        else Finish();
                    });
                }
            }) { IsBackground = true }.Start();
        }

        void PostTool(Action update)
        {
            int operation = toolOperation;
            Dispatcher.UIThread.Post(() =>
            {
                if (operation == toolOperation && toolRunning && !toolCancelRequested) update();
            });
        }

        void Busy(Button owner, string status, Action work)
        {
            if (TryBeginTool(owner, status)) RunTool(work);
        }
        void Out(string text)
        {
            PostTool(() => SetToolResult(text));
        }

        void SetToolResult(string text)
        {
            ToolOut.Text = text;
            ToolResultPanel.IsVisible = !string.IsNullOrWhiteSpace(text);
            ToolCopyNotice.IsVisible = false;
        }

        async void OnCopyCheck(object sender, RoutedEventArgs e)
        {
            var clipboard = Clipboard;
            string text = ToolOut.Text;
            int operation = toolOperation;
            if (clipboard == null || string.IsNullOrWhiteSpace(text)) return;
            string message;
            try
            {
                await clipboard.SetTextAsync(text);
                message = "Результат скопирован.";
            }
            catch { message = "Буфер обмена недоступен. Выделите текст, чтобы скопировать вручную."; }
            if (operation != toolOperation) return;
            ToolCopyNotice.Text = message;
            ToolCopyNotice.IsVisible = true;
        }

        void OnCheckAll(object s, RoutedEventArgs e)
        {
            if (toolRunning) { if (activeToolButton == BtnCheckAll) CancelCheck(); return; }
            SiteActivity.IsVisible = true;
            int count = App.Cfg2.Sites.Count(Settings.ValidSite);
            if (count == 0)
            {
                SiteActivity.Text = "Добавьте хотя бы один адрес в настройках.";
                return;
            }
            Busy(BtnCheckAll, "Проверяю сайты из настроек · " + count, Collector.CheckAllSites);
        }

        void OnCheckSite(object s, RoutedEventArgs e)
        {
            if (toolRunning) return;
            if (!TryCheckAddress(UrlBox.Text, out _, out var url) || url == null || url.AbsoluteUri.Length > 4096)
            {
                ShowCheckAddressError("Укажите домен, IP-адрес или ссылку HTTP(S) без логина и пароля.");
                return;
            }
            Busy(BtnCheckSite, "Проверяю сайт · " + url.Authority,
                () => Out(FormatSiteDetail(Tools2.CheckSiteDetailed(url.AbsoluteUri, 10000))));
        }

        void OnTrace(object s, RoutedEventArgs e)
        {
            if (toolRunning) return;
            string target = ToolTarget();
            if (target == null) return;
            Busy(BtnTrace, "Трассировка до " + target + " …", () =>
            {
                var nodes = Tools2.PathTo(target, 15);
                var sb = new StringBuilder();
                sb.AppendLine("ТРАССИРОВКА ДО " + target.ToUpperInvariant());
                sb.AppendLine();
                foreach (var n in nodes)
                {
                    sb.AppendLine(string.Format(Inv, "{0,2}. {1,-17} {2,8}   {3}",
                        n.Hop, n.Ip, n.Rtt.HasValue ? (int)n.Rtt.Value + " мс" : "—", n.Role));
                    if (n.Note != "") sb.AppendLine("      " + n.Note);
                }
                var alive = nodes.Where(n => n.Responds && n.Rtt.HasValue).ToList();
                sb.AppendLine();
                sb.AppendLine("ИТОГО");
                sb.AppendLine("  проверено переходов: " + nodes.Count(n => n.Hop > 0));
                sb.AppendLine("  ответили          : " + alive.Count);
                sb.AppendLine("  цель достигнута   : " + (nodes.Any(n => n.Role == "цель") ? "да" : "не подтверждено"));
                if (alive.Count > 1)
                {
                    var jumps = new List<string>();
                    for (int i = 1; i < alive.Count; i++)
                    {
                        double d = alive[i].Rtt.Value - alive[i - 1].Rtt.Value;
                        if (d > 40) jumps.Add("между " + alive[i - 1].Ip + " и " + alive[i].Ip + " (+" + (int)d + " мс)");
                    }
                    sb.AppendLine("  разница единичных RTT: " + (jumps.Count > 0 ? string.Join(", ", jumps) : "более 40 мс не обнаружена"));
                    sb.AppendLine("  Ответы разных узлов не измеряют задержку между ними; по одной пробе нельзя найти перегруженный участок.");
                }
                sb.AppendLine();
                sb.AppendLine("Промежуточный узел может не отвечать на ICMP. Это не доказывает обрыв;");
                sb.AppendLine("важно, отвечает ли цель, а также результаты TCP/HTTPS-проверок.");
                Out(sb.ToString());
            });
        }

        static string ControlTarget()
        {
            lock (Store.Lock)
            {
                string target = Store.Rows.LastOrDefault()?.ControlTarget;
                return string.IsNullOrWhiteSpace(target) ? "1.1.1.1" : target;
            }
        }

        static bool TryCheckAddress(string value, out string host, out Uri url)
        {
            host = null;
            url = null;
            value = (value ?? "").Trim();
            if (value.Length == 0 || value.Length > 4096 || value.Any(char.IsControl)) return false;
            string literal = value.StartsWith("[") && value.EndsWith("]") ? value[1..^1] : value;
            if (IPAddress.TryParse(literal, out var address))
            {
                host = address.ToString();
                if (address.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    if (address.ScopeId == 0) Uri.TryCreate("https://[" + host + "]/", UriKind.Absolute, out url);
                }
                else Uri.TryCreate("https://" + host + "/", UriKind.Absolute, out url);
                return true;
            }
            if (!Uri.TryCreate(value.Contains("://") ? value : "https://" + value, UriKind.Absolute, out var parsed)
                || (parsed.Scheme != "http" && parsed.Scheme != "https")
                || !string.IsNullOrEmpty(parsed.UserInfo)
                || parsed.HostNameType == UriHostNameType.Unknown) return false;
            try { host = parsed.IdnHost.Trim('[', ']'); } catch (UriFormatException) { return false; }
            if (parsed.HostNameType == UriHostNameType.IPv6 && IPAddress.TryParse(parsed.DnsSafeHost, out var scoped))
            {
                host = scoped.ToString();
                if (scoped.ScopeId > 0) return true;
            }
            if (!IPAddress.TryParse(host, out _))
            {
                string dns = host.TrimEnd('.');
                if (dns.Length == 0 || dns.Length > 253 ||
                    dns.Split('.').Any(label => label.Length == 0 || label.Length > 63 ||
                        label[0] == '-' || label[^1] == '-' || label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
                    return false;
            }
            url = parsed;
            return true;
        }

        void OnCheckAddressChanged(object sender, TextChangedEventArgs e)
        {
            if (CheckAddressError == null || CheckTargetHint == null || StabTargetHint == null) return;
            CheckAddressError.IsVisible = false;
            RefreshCheckTarget();
        }

        void OnCheckAddressKeys(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            OnCheckSite(sender, e);
        }

        void RefreshCheckTarget()
        {
            string target = ControlTarget();
            if (string.IsNullOrWhiteSpace(UrlBox.Text))
            {
                CheckTargetHint.Text = "Для Ping, трассировки и стабильности по умолчанию: " + target;
                StabTargetHint.Text = "Цель: " + target + ". Её можно изменить в поле адреса выше.";
            }
            else if (TryCheckAddress(UrlBox.Text, out var host, out _))
            {
                CheckTargetHint.Text = "Цель Ping и трассировки: " + host;
                StabTargetHint.Text = "Цель: " + host + " (из поля адреса выше).";
            }
            else
            {
                CheckTargetHint.Text = "Укажите адрес для проверки.";
                StabTargetHint.Text = "Исправьте адрес выше или оставьте поле пустым для проверки " + target + ".";
            }
        }

        void ShowCheckAddressError(string text)
        {
            CheckAddressError.Text = text;
            CheckAddressError.IsVisible = true;
            PageChecks.Offset = default;
            UrlBox.Focus();
        }

        string ToolTarget()
        {
            if (string.IsNullOrWhiteSpace(UrlBox.Text)) return ControlTarget();
            if (TryCheckAddress(UrlBox.Text, out var host, out _)) return host;
            ShowCheckAddressError("Укажите имя узла, IP-адрес или ссылку HTTP(S) без логина и пароля.");
            return null;
        }

        void OnPing(object s, RoutedEventArgs e)
        {
            if (toolRunning) return;
            string target = ToolTarget();
            if (target == null) return;
            Busy(BtnPing, "ICMP Ping: " + target + " · 10 проб", () =>
            {
                var res = Tools2.Stability(target, 10, true,
                    (done, all) => PostTool(() => SetProbeProgress(done, all, "ICMP Ping · " + target)));
                if (res.Cancelled) { toolCancelRequested = true; return; }
                var sb = new StringBuilder();
                sb.AppendLine("PING: " + target);
                sb.AppendLine("Метод: " + res.Method);
                sb.AppendLine();
                for (int i = 0; i < res.Samples.Count; i++)
                    sb.AppendLine((i + 1).ToString(Inv).PadLeft(3) + ". " + (res.Samples[i].HasValue ? Ms(res.Samples[i]) : "ответа нет / таймаут"));
                sb.AppendLine();
                sb.AppendLine("Ответили: " + res.Received + " из " + res.Sent + "; без ответа: " + res.LossPct.ToString("0.#", Inv) + "%");
                sb.AppendLine("Минимум / среднее / 95% / максимум: " +
                    (res.Received > 0 ? Ms(res.Min) + " / " + Ms(res.Avg) + " / " + Ms(res.P95) + " / " + Ms(res.Max) : "не измерено"));
                sb.AppendLine(res.Verdict);
                sb.AppendLine(res.Advice);
                if (!string.IsNullOrWhiteSpace(res.Details)) sb.AppendLine(res.Details);
                sb.AppendLine("ICMP может фильтроваться или обрабатываться VPN. Отсутствие ответа одной цели не доказывает общий обрыв.");
                Out(sb.ToString());
            });
        }

        void OnDiag(object s, RoutedEventArgs e)
        {
            Busy(BtnDiag, "Собираю диагностику…", () =>
            {
                string f = Tools.ExportDiagnostics();
                Out("Диагностика сохранена:\r\n\r\n" + f +
                    "\r\n\r\nВ файле — последние измерения, факты о подключении и инциденты.\r\n" +
                    "Результаты ручных проверок находятся в перечисленных JSONL-журналах.");
                if (!toolCancelRequested) App.OpenFolder(Cfg.LogDir);
            });
        }

        static string FormatSiteDetail(SiteDetail d)
        {
            var r = d.Basic;
            var sb = new StringBuilder();
            sb.AppendLine("ПРОВЕРКА: " + r.Url);
            sb.AppendLine("Время:    " + r.At.ToString("HH:mm:ss", Inv));
            sb.AppendLine();
            sb.AppendLine(r.Ok ? "ДОСТУПЕН · HTTP " + r.Status :
                r.Status > 0 ? "ОТВЕТ СЕРВЕРА · HTTP " + r.Status : r.Summary());
            sb.AppendLine();

            sb.AppendLine("ЭТАПЫ ЗАГРУЗКИ");
            AppendStage(sb, "имя → IP (DNS)", r.DnsMs);
            AppendStage(sb, "соединение TCP", r.ConnectMs);
            AppendStage(sb, "рукопожатие TLS", r.TlsMs);
            AppendStage(sb, "ответ сервера", r.TtfbMs);
            AppendStage(sb, "всего", r.TotalMs);
            sb.AppendLine();

            if (d.AllIps.Count > 0)
            {
                sb.AppendLine("АДРЕСА ИМЕНИ (" + d.AllIps.Count + ")");
                foreach (var ip in d.AllIps)
                    sb.AppendLine("  " + ip + (ip == r.Ip ? "   ← соединялись с этим" : ""));
                sb.AppendLine();
            }

            if (d.TlsProtocol != "")
            {
                sb.AppendLine("ШИФРОВАНИЕ");
                sb.AppendLine("  протокол        : " + d.TlsProtocol);
                if (d.TlsCipher != "") sb.AppendLine("  набор шифров    : " + d.TlsCipher);
                if (!string.IsNullOrWhiteSpace(d.CertSubject)) sb.AppendLine("  сертификат для  : " + d.CertSubject);
                if (!string.IsNullOrWhiteSpace(d.CertIssuer)) sb.AppendLine("  кем выдан       : " + d.CertIssuer);
                if (d.CertUntil.HasValue)
                {
                    int days = (int)(d.CertUntil.Value - DateTime.Now).TotalDays;
                    sb.AppendLine("  действует до    : " + d.CertUntil.Value.ToString("dd.MM.yyyy", Inv) +
                                  "  (" + (days >= 0 ? "осталось " + days + " дн." : "ПРОСРОЧЕН") + ")");
                }
                sb.AppendLine("  доверие         : " + (d.CertValid ? "сертификат проверен"
                    : "проверка не пройдена — " + d.CertProblem));
                if (!d.CertValid) sb.AppendLine("  Проверь срок, имя и цепочку доверия. Ошибка сама по себе не доказывает подмену или вмешательство VPN.");
                sb.AppendLine();
            }
            else if (!string.IsNullOrWhiteSpace(d.CertProblem))
                sb.AppendLine("TLS: " + d.CertProblem + "\n");

            if (d.Redirects.Count > 0)
            {
                sb.AppendLine("ПЕРЕАДРЕСАЦИИ (" + d.Redirects.Count + ")");
                foreach (var x in d.Redirects) sb.AppendLine("  " + x);
                sb.AppendLine("  Каждая переадресация добавляет отдельный запрос и может увеличить общее время.");
                sb.AppendLine();
            }

            if (d.Server != "" || d.ContentType != "" || d.ContentLength > 0)
            {
                sb.AppendLine("ОТВЕТ СЕРВЕРА");
                if (d.Server != "") sb.AppendLine("  сервер          : " + d.Server);
                if (d.ContentType != "") sb.AppendLine("  тип содержимого : " + d.ContentType);
                if (d.ContentLength > 0) sb.AppendLine("  размер          : " + (d.ContentLength / 1024) + " КБ");
                if (d.FinalUrl != r.Url) sb.AppendLine("  конечный адрес  : " + d.FinalUrl);
                sb.AppendLine();
            }

            sb.AppendLine("ЧТО ЭТО ЗНАЧИТ");
            if (!r.Ok)
            {
                sb.AppendLine("  Проверка остановилась на этапе «" + r.Stage + "»: " + r.Error);
                sb.AppendLine("  Это результат для указанного адреса, а не доказательство недоступности всего интернета.");
                if (r.Status > 0) sb.AppendLine("  Сервер вернул HTTP " + r.Status + ": сетевое соединение установлено, но ответ требует проверки.");
            }
            else
            {
                var worst = Worst(r);
                sb.AppendLine("  Больше всего времени занял этап «" + worst + "».");
                if (worst == "имя → IP (DNS)") sb.AppendLine("  Сравни повторный запрос и контрольный резолвер: первый запрос мог выполняться без кеша.");
                else if (worst == "рукопожатие TLS") sb.AppendLine("  На этот этап влияют маршрут, сервер, повторные соединения и VPN. Одного замера недостаточно для причины.");
                else if (worst == "соединение TCP") sb.AppendLine("  Задержка установки соединения может зависеть от маршрута, фильтрации и повторных попыток.");
                else sb.AppendLine("  Ожидание первого ответа включает работу сервера и прохождение данных по сети.");
                sb.AppendLine("  Самый длинный этап не обязательно медленный: сравни абсолютное время и несколько повторных замеров.");
            }
            return sb.ToString();
        }

        static void AppendStage(StringBuilder sb, string name, double? ms)
            => sb.AppendLine(string.Format(Inv, "  {0,-18}{1,10}", name, Ms(ms)));

        static string Worst(SiteResult r)
        {
            var d = new Dictionary<string, double>
            {
                ["имя → IP (DNS)"] = r.DnsMs ?? 0,
                ["соединение TCP"] = r.ConnectMs ?? 0,
                ["рукопожатие TLS"] = r.TlsMs ?? 0,
                ["ответ сервера"] = r.TtfbMs ?? 0,
            };
            return d.OrderByDescending(x => x.Value).First().Key;
        }

        // ── скорость ─────────────────────────────────────────────────────────
        SpeedResult checkedSpeed;
        StabilityResult checkedStability;
        bool stabilityIcmp;

        void RefreshChecksTheme()
        {
            RefreshSites();
            if (checkedSpeed != null) DrawSpeedDetails(checkedSpeed);
            if (checkedStability != null) DrawStabilityDetails(checkedStability, stabilityIcmp);
        }

        static double? SpeedNumber(double? value) => value is double number && double.IsFinite(number) && number >= 0 ? number : null;

        static string SpeedRate(double? value) => SpeedNumber(value)?.ToString("0.##", Inv) ?? "—";

        static string SpeedBytes(long bytes) => bytes >= 1024 * 1024
            ? (bytes / (1024d * 1024)).ToString("0.#", Inv) + " МиБ"
            : bytes >= 1024 ? (bytes / 1024d).ToString("0.#", Inv) + " КиБ" : bytes.ToString(Inv) + " Б";

        static string SpeedLatency(string label, double? delay, double? jitter) =>
            $"{label} {Ms(SpeedNumber(delay))} · джиттер {Ms(SpeedNumber(jitter))}";

        static string SpeedLatencyDelta(double? idle, double? loaded)
        {
            if (SpeedNumber(idle) is not double baseline || SpeedNumber(loaded) is not double underLoad) return null;
            return "Изменение задержки относительно замера без нагрузки: " +
                (underLoad - baseline).ToString("+0.#;-0.#;0", Inv) + " мс.";
        }

        static string SpeedOutcome(SpeedResult result) => result.Status switch
        {
            "completed" => "Замер завершён.",
            "partial" => "Частичный результат замера.",
            "cancelled" => "Замер отменён.",
            _ => "Замер не завершён."
        };

        static string SpeedDirectionStatus(string status) => status switch
        {
            "traffic_limit" => "Достигнут лимит трафика",
            "cancelled" => "Отменено",
            "timeout" => "Достигнут предел времени",
            "http_error" => "Ошибка сервера",
            "transfer_error" => "Передача прервана",
            "not_started" => "Не запускалось",
            "insufficient_data" => "Недостаточно данных",
            "rate_limited" => "Сервис ограничил запросы",
            "authorization_required" => "Сервис требует авторизацию",
            _ => ""
        };

        void DrawSpeedChart(IReadOnlyCollection<double> download, IReadOnlyCollection<double> upload)
        {
            var series = new List<Ser>();
            if (download.Count >= 2)
            {
                var down = new Ser("Скачивание", Palette.Ok, true);
                down.Values.AddRange(download.Select(value => SpeedNumber(value)));
                if (upload.Count >= 2) down.Values.AddRange(Enumerable.Repeat<double?>(null, upload.Count + 1));
                series.Add(down);
            }
            if (upload.Count >= 2)
            {
                var up = new Ser("Отдача", Palette.Accent, true);
                if (download.Count >= 2) up.Values.AddRange(Enumerable.Repeat<double?>(null, download.Count + 1));
                up.Values.AddRange(upload.Select(value => SpeedNumber(value)));
                series.Add(up);
            }
            SpeedChart.Update(series, null);
            SpeedChart.IsVisible = series.Count > 0;
        }

        void ShowSpeedTraffic(long download, long upload, long attempted = 0, double? duration = null)
        {
            string sent = attempted > upload ? $" ↑ {SpeedBytes(upload)} подтверждено из {SpeedBytes(attempted)}" : $" ↑ {SpeedBytes(upload)}";
            SpeedTraffic.Text = $"Трафик ↓ {SpeedBytes(download)}  · " + sent +
                (duration is > 0 ? $"  ·  {duration.Value.ToString("0.#", Inv)} с" : "");
            string tip = $"Получено {download.ToString(Inv)} Б. Сервер подтвердил приём {upload.ToString(Inv)} Б.";
            if (attempted > upload) tip += $" Клиент передал в отправку {attempted.ToString(Inv)} Б, часть могла остаться в буфере.";
            ToolTip.SetTip(SpeedTraffic, tip);
        }

        void DrawSpeedDetails(SpeedResult result)
        {
            SpeedDown.Text = SpeedRate(result.DownloadMbps);
            SpeedUp.Text = SpeedRate(result.UploadMbps);
            SpeedIdle.Text = SpeedLatency("Без нагрузки", result.IdleLatency, result.IdleJitter);
            SpeedDownLatency.Text = SpeedLatency("Под нагрузкой", result.DownloadLatency, result.DownloadJitter);
            SpeedUpLatency.Text = SpeedLatency("Под нагрузкой", result.UploadLatency, result.UploadJitter);
            ToolTip.SetTip(SpeedDownLatency, SpeedLatencyDelta(result.IdleLatency, result.DownloadLatency));
            ToolTip.SetTip(SpeedUpLatency, SpeedLatencyDelta(result.IdleLatency, result.UploadLatency));
            SpeedDownStatus.Text = SpeedDirectionStatus(result.DownloadStatus);
            SpeedUpStatus.Text = SpeedDirectionStatus(result.UploadStatus);
            SpeedDownStatus.IsVisible = !string.IsNullOrWhiteSpace(SpeedDownStatus.Text);
            SpeedUpStatus.IsVisible = !string.IsNullOrWhiteSpace(SpeedUpStatus.Text);
            ToolTip.SetTip(SpeedDownStatus, string.IsNullOrWhiteSpace(result.DownloadError) ? null : result.DownloadError);
            ToolTip.SetTip(SpeedUpStatus, string.IsNullOrWhiteSpace(result.UploadError) ? null : result.UploadError);
            DrawSpeedChart(result.DownloadSamples ?? new List<double>(), result.UploadSamples ?? new List<double>());
            ShowSpeedTraffic(result.DownloadBytes, result.UploadBytes, result.UploadAttemptedBytes, SpeedNumber(result.DurationSeconds));
            SpeedServer.Text = string.Join(" · ", new[] { result.Server, result.Method }.Where(value => !string.IsNullOrWhiteSpace(value)));
            SpeedServer.IsVisible = SpeedServer.Text.Length > 0;
            SpeedVerdict.Text = string.IsNullOrWhiteSpace(result.Verdict) ? SpeedOutcome(result) : result.Verdict;
            SpeedVerdict.IsVisible = true;
        }

        void UpdateSpeedProgress(SpeedProgress update, List<double> download, List<double> upload)
        {
            string phase = update.Phase switch
            {
                "latency" => "1 из 3 · Задержка без нагрузки",
                "download" => "2 из 3 · Скачивание и задержка под нагрузкой",
                "upload" => "3 из 3 · Отдача и задержка под нагрузкой",
                _ => "Подготовка замера…"
            };
            if (SpeedPhase.Text != phase)
            {
                SpeedPhase.Text = phase;
                SetToolStatus(phase);
            }

            double? overall = SpeedNumber(update.Fraction);
            double? current = SpeedNumber(update.PhaseFraction) ?? overall;
            SpeedProgress.IsIndeterminate = !current.HasValue;
            ToolProgress.IsIndeterminate = !overall.HasValue;
            SpeedProgress.Value = Math.Clamp(current ?? 0, 0, 1);
            ToolProgress.Value = Math.Clamp(overall ?? 0, 0, 1);

            if (update.Phase == "download" && update.DownloadBytes > 0 && SpeedNumber(update.DownloadMbps ?? update.Mbps) is double down)
            {
                SpeedDown.Text = SpeedRate(down);
                download.Add(down);
            }
            if (update.Phase == "upload" && update.UploadBytes > 0 && SpeedNumber(update.UploadMbps ?? update.Mbps) is double up)
            {
                SpeedUp.Text = SpeedRate(up);
                upload.Add(up);
            }
            DrawSpeedChart(download, upload);
            ShowSpeedTraffic(update.DownloadBytes, update.UploadBytes, update.UploadAttemptedBytes);
        }

        void OnSpeed(object s, RoutedEventArgs e)
        {
            if (!TryBeginTool(BtnSpeed, "Подготовка замера скорости…")) return;
            checkedSpeed = null;
            SpeedResult.IsVisible = SpeedActivity.IsVisible = true;
            SpeedProgress.IsIndeterminate = true;
            SpeedProgress.Value = 0;
            SpeedPhase.Text = "Подготовка замера…";
            SpeedDown.Text = SpeedUp.Text = "—";
            SpeedDownLatency.Text = SpeedUpLatency.Text = SpeedLatency("Под нагрузкой", null, null);
            ToolTip.SetTip(SpeedDownLatency, null);
            ToolTip.SetTip(SpeedUpLatency, null);
            SpeedIdle.Text = SpeedLatency("Без нагрузки", null, null);
            SpeedServer.Text = "Cloudflare · speed.cloudflare.com";
            SpeedServer.IsVisible = true;
            SpeedChart.IsVisible = SpeedVerdict.IsVisible = SpeedActions.IsVisible = false;
            SpeedDownStatus.IsVisible = SpeedUpStatus.IsVisible = false;
            SpeedCopyNotice.Text = "";
            ShowSpeedTraffic(0, 0);

            var download = new List<double>();
            var upload = new List<double>();
            SpeedResult result = null;
            RunTool(() => result = Tools2.SpeedTest(12, update => PostTool(() => UpdateSpeedProgress(update, download, upload))),
                error =>
                {
                    SpeedActivity.IsVisible = false;
                    if (result == null)
                    {
                        SpeedResult.IsVisible = false;
                        SpeedVerdict.Text = toolCancelRequested ? "Замер отменён." : "Замер не завершён. " + error;
                        SpeedVerdict.IsVisible = true;
                        return;
                    }

                    checkedSpeed = result;
                    toolCancelRequested = result.Cancelled;
                    DrawSpeedDetails(result);
                    SpeedActions.IsVisible = true;
                    if (result.DownloadComplete && result.DownloadBytes > 0 && SpeedNumber(result.DownloadMbps) is double measured)
                        lock (Store.Lock)
                        {
                            Store.LastSpeed = measured;
                            Store.Speed.Add(new KeyValuePair<DateTime, double>(DateTime.Now, measured));
                            while (Store.Speed.Count > 500) Store.Speed.RemoveAt(0);
                        }
                });
        }

        async void OnCopySpeed(object s, RoutedEventArgs e)
        {
            var result = checkedSpeed;
            var clipboard = Clipboard;
            if (result == null || clipboard == null) return;

            string download = $"Скачивание {SpeedRate(result.DownloadMbps)} Мбит/с · {result.DownloadBytes} Б получено";
            string upload = $"Отдача {SpeedRate(result.UploadMbps)} Мбит/с · {result.UploadBytes} Б подтверждено";
            if (result.UploadAttemptedBytes > result.UploadBytes) upload += $", {result.UploadAttemptedBytes} Б передано в отправку";
            string text = string.Join("\n", new[] { SpeedVerdict.Text, SpeedIdle.Text, download, SpeedDownLatency.Text,
                SpeedLatencyDelta(result.IdleLatency, result.DownloadLatency), SpeedDownStatus.Text, result.DownloadError,
                upload, SpeedUpLatency.Text, SpeedLatencyDelta(result.IdleLatency, result.UploadLatency), SpeedUpStatus.Text, result.UploadError,
                SpeedTraffic.Text, SpeedServer.Text, result.Error, result.Details }.Where(value => !string.IsNullOrWhiteSpace(value)));
            string notice;
            try { await clipboard.SetTextAsync(text); notice = "Результат скопирован."; }
            catch { notice = "Буфер обмена недоступен."; }
            if (checkedSpeed == result) SpeedCopyNotice.Text = notice;
        }

        // ── стабильность ─────────────────────────────────────────────────────
        void OnStability(object s, RoutedEventArgs e)
        {
            if (toolRunning) { TryBeginTool(BtnStab, ""); return; }
            string target = ToolTarget();
            if (target == null || !TryBeginTool(BtnStab, "Проверка стабильности: " + target)) return;
            checkedStability = null;
            StabProgress.IsVisible = StabProgress.IsIndeterminate = true;
            StabProgress.Value = 0;
            StabVerdict.IsVisible = true;
            StabVerdict.Text = "Проверка: " + target;
            StabVerdict.ClearValue(TextBlock.ForegroundProperty);
            StabAdvice.IsVisible = false;
            StabStats.Children.Clear();
            StabChart.IsVisible = false;
            int count = StabCount.SelectedIndex switch { 0 => 30, 1 => 60, _ => 150 };
            bool autoIcmp;
            lock (Store.Lock) autoIcmp = Store.Rows.Count > 0 && Store.Rows[^1].IcmpTrusted;
            bool icmp = StabMode.SelectedIndex switch { 1 => false, 2 => true, _ => autoIcmp };
            string method = icmp ? "ICMP" : "HTTPS";
            SetToolStatus("Стабильность · " + target + " · " + method + " · " + count + " проб");

            RunTool(() =>
            {
                var res = Tools2.Stability(target, count, icmp,
                    (done, all) => PostTool(() =>
                    {
                        SetProbeProgress(done, all, "Стабильность · " + target + " · " + method);
                        StabProgress.IsIndeterminate = false;
                        StabProgress.Value = ToolProgress.Value;
                        StabVerdict.Text = method + " · " + done + "/" + all;
                    }));
                if (res.Cancelled) { toolCancelRequested = true; return; }
                PostTool(() =>
                {
                    checkedStability = res;
                    stabilityIcmp = icmp;
                    StabVerdict.Text = res.Verdict;
                    StabAdvice.Text = target + " · " + res.Method + " · " + res.Received + "/" + res.Sent + " успешных проб. " + res.Advice +
                        (string.IsNullOrWhiteSpace(res.Details) ? "" : " " + res.Details);
                    StabAdvice.IsVisible = true;
                    DrawStabilityDetails(res, icmp);
                    SetToolResult(res.Verdict + "\n" + StabAdvice.Text + "\n\n"
                        + "Без ответа · " + res.LossPct.ToString("0.#", Inv) + "%\n"
                        + "Минимум / среднее / 95% / максимум · " +
                        (res.Received > 0 ? Ms(res.Min) + " / " + Ms(res.Avg) + " / " + Ms(res.P95) + " / " + Ms(res.Max) : "не измерено"));
                });
            }, error =>
            {
                StabProgress.IsVisible = false;
                if (toolCancelRequested || error != null)
                {
                    StabVerdict.Text = toolCancelRequested ? "Проверка отменена" : "Проверка не завершена";
                    checkedStability = null;
                    StabChart.IsVisible = false;
                    StabStats.Children.Clear();
                    StabVerdict.ClearValue(TextBlock.ForegroundProperty);
                    StabAdvice.Text = toolCancelRequested ? "Неполный тест не даёт итоговой оценки стабильности." : error;
                    StabAdvice.IsVisible = true;
                }
            });
        }

        void DrawStabilityDetails(StabilityResult res, bool icmp)
        {
            StabVerdict.Foreground = new SolidColorBrush(res.Verdict.StartsWith("СТАБИЛЬНО") ? Palette.Ok :
                res.Verdict.StartsWith("ПРИЕМЛЕМО") ? Palette.Warn : Palette.Bad);
            var series = new Ser("отклик, мс", Palette.Accent, true);
            series.Values.AddRange(res.Samples);
            StabChart.Update(new List<Ser> { series }, null);
            StabChart.IsVisible = series.Values.Count > 0;
            StabStats.Children.Clear();
            foreach (var stat in new[]
            {
                MiniStat("минимум", res.Received > 0 ? Ms(res.Min) : "—", Palette.Ok),
                MiniStat("среднее", res.Received > 0 ? Ms(res.Avg) : "—", Palette.Text),
                MiniStat("95-й перцентиль", res.Received > 0 ? Ms(res.P95) : "—", Palette.Warn),
                MiniStat("максимум", res.Received > 0 ? Ms(res.Max) : "—", Palette.Part),
                MiniStat(icmp ? "без ответа ICMP" : "неуспешные пробы", res.LossPct.ToString("0.#", Inv) + "%",
                    res.LossPct > 0 ? Palette.Bad : Palette.Ok),
            }) StabStats.Children.Add(stat);
        }

        static Control MiniStat(string k, string v, Color c)
        {
            return new StackPanel
            {
                Width = 136,
                Spacing = 1,
                Margin = new Thickness(0, 0, 10, 6),
                Children =
                {
                    Cls(new TextBlock { Text = k.ToUpperInvariant(), TextWrapping = TextWrapping.Wrap }, "label"),
                    new TextBlock { Text = v, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = new SolidColorBrush(c) }
                }
            };
        }

        // ── уведомления ──────────────────────────────────────────────────────
        void DrainAlerts()
        {
            var a = Store.TakeAlert();
            if (a == null) return;
            Toast.Show(a.Title, a.Body, a.Sev);
            if (a.Sev >= 2 && App.Cfg2.SoundOnOutage)
                App.PlayAlertSound();
        }

        void OnTestToast(object s, RoutedEventArgs e)
            => Toast.Show("Пример уведомления", "Так будет выглядеть сообщение об обрыве или скачке задержки.", 2);

        // ── прочее ───────────────────────────────────────────────────────────
        void OnOpenLogs(object s, RoutedEventArgs e) => App.OpenFolder(Cfg.LogDir);
        void OnOpenDiag(object s, RoutedEventArgs e) => App.OpenFolder(System.IO.Path.Combine(Cfg.LogDir, "diag"));

        public void ShowFromTray()
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
            Topmost = true; Topmost = false;
        }

        public void PrepareShutdown()
        {
            if (closingForReal) return;
            closingForReal = true;
            timer?.Stop();
            StopUpdates();
            saveHintTimer?.Dispose();
        }

        void OnClosing(object sender, WindowClosingEventArgs e)
        {
            if (!closingForReal && e.CloseReason == WindowCloseReason.WindowClosing
                && !e.IsProgrammatic && App.Cfg2.CloseToTray && AvApp.TrayAvailable())
            {
                e.Cancel = true;
                Hide();
                Toast.Show(App.DisplayName + " свёрнут", "Мониторинг продолжается. Окно можно открыть из трея.", 0);
            }
        }

        // Снимок каждой страницы в PNG — способ показать интерфейс без доступа к экрану.
        public void SaveShots(string dir)
        {
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                string[] names = { "1-overview", "2-charts", "3-incidents", "4-checks", "5-settings" };
                var scrollers = new ScrollViewer[] { PageOverview, null, null, PageChecks, SettingsScroll };
                for (int i = 0; i < names.Length; i++)
                {
                    Go(i);
                    Refresh();
                    if (i == 1) RefreshCharts();
                    Dispatcher.UIThread.RunJobs();
                    Shot(dir, names[i]);

                    // Второй снимок — страница, прокрученная до конца. Именно так
                    // проверяется, что последний блок реально доступен.
                    if (scrollers[i] != null)
                    {
                        scrollers[i].ScrollToEnd();
                        Dispatcher.UIThread.RunJobs();
                        Shot(dir, names[i] + "-bottom");
                        scrollers[i].Offset = new Vector(0, 0);
                    }
                }
                string[] sectionNames = { "appearance", "monitoring", "notifications", "files", "updates" };
                for (int i = 1; i < sectionNames.Length; i++)
                {
                    SetSettingsSection(i);
                    Dispatcher.UIThread.RunJobs();
                    Shot(dir, "5-settings-" + sectionNames[i]);
                }
                SetSettingsSection(0);
            }
            catch (Exception ex) { App.LogCrash(ex); }
        }

        void Shot(string dir, string name)
        {
            var size = new PixelSize(Math.Max(2, (int)Bounds.Width), Math.Max(2, (int)Bounds.Height));
            using var rtb = new Avalonia.Media.Imaging.RenderTargetBitmap(size, new Vector(96, 96));
            rtb.Render(this);
            rtb.Save(System.IO.Path.Combine(dir, name + ".png"));
        }

    }

}
