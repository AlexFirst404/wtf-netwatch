using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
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

        // блоки «Обзора» — порядок хранится в настройках и меняется мышью
        readonly Dictionary<string, Border> blocks = new();
        string dragId;
        Border dragging;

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
            // Перетаскивание слушаем на контейнере: он не исчезает при перестановке.
            // PointerCaptureLost — страховка: даже если указатель отберут (окно
            // потеряло фокус, курсор ушёл за пределы), перетаскивание закроется.
            OverviewStack.PointerMoved += OnDragMove;
            OverviewStack.PointerReleased += (_, __) => EndDrag();
            OverviewStack.PointerCaptureLost += (_, __) => EndDrag();
            BuildStaticIcons();
            LoadSettingsIntoUi();
            HideWatermarkOnFocus(UrlBox);
            HideWatermarkOnFocus(SitesBox);

            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, __) => { Refresh(); DrainAlerts(); };
            timer.Start();

            this.GetObservable(BoundsProperty).Subscribe(new AnonObserver(_ => Adapt()));
            Opened += (_, __) => { Adapt(); Refresh(); Go(0); };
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
                b.Click += OnNav;
                NavList.Children.Add(b);
                navs.Add(b);
            }
            NavWeb.Content = NavContent("external", "В браузере");
            BtnDiagFolder.Content = Row("folder", "Снимки аварий");
            BtnLogsFolder.Content = Row("folder", "Папка с логами");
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
        static Control Row(string icon, string text)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            sp.Children.Add(Icons.Make(icon, 15));
            sp.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            return sp;
        }

        void BuildStaticIcons()
        {
            NodesIcon.Content = Icons.Make("route", 17, new SolidColorBrush(Palette.Accent));
            SpeedIcon.Content = Icons.Make("download", 17, new SolidColorBrush(Palette.Ok));
            StabIcon.Content = Icons.Make("pulse", 17, new SolidColorBrush(Palette.Warn));
            SitesIcon.Content = Icons.Make("globe", 17, new SolidColorBrush(Palette.Purple));
        }

        void OnNav(object s, RoutedEventArgs e)
        {
            if (s is Button b && b.Tag is string t && int.TryParse(t, out int i)) Go(i);
        }

        void Go(int index)
        {
            page = index;
            var pages = new Control[] { PageOverview, PageCharts, PageIncidents, PageChecks, PageSettings };
            for (int i = 0; i < pages.Length; i++) pages[i].IsVisible = i == index;
            // Подсветку ставим напрямую: через классы она залипала.
            var onBg = new SolidColorBrush(Color.Parse("#161C26"));
            for (int i = 0; i < navs.Count; i++)
            {
                bool on = i == index;
                navs[i].Background = on ? onBg : Brushes.Transparent;
                navs[i].Foreground = new SolidColorBrush(on ? Palette.Text : Palette.Muted);
                navs[i].FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal;
                if (navs[i].Content is StackPanel sp && sp.Children.Count > 0 && sp.Children[0] is Path p)
                    p.Stroke = new SolidColorBrush(on ? Palette.Accent : Palette.Muted);
            }
            if (index == 1) RefreshCharts();
            if (index == 2) RefreshIncidents();
            if (index == 3) { RefreshSites(); RefreshNodes(); }
        }

        // ── адаптив ──────────────────────────────────────────────────────────
        double kpiW = 168, tileW = 250;

        void Adapt()
        {
            double w = Bounds.Width, h = Bounds.Height;
            if (Root == null || w < 10) return;

            bool narrow = w < 900;
            bool tiny = w < 620;
            Toggle(Root, "narrow", narrow);
            Toggle(Root, "tiny", tiny);
            // Ширину панели ставим здесь: локальное значение в XAML перебило бы стиль.
            NavPanel.Width = narrow ? 58 : 212;

            double content = w - NavPanel.Width - 46;
            kpiW = FitWidth(content, tiny ? 120 : 150, 6);
            tileW = FitWidth(content, tiny ? 180 : 228, 4);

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

            if (StabStats != null) StabStats.Columns = tiny ? 2 : (content < 620 ? 3 : 5);
            if (SpeedResultRow != null)
                SpeedResultRow.ColumnDefinitions = tiny
                    ? new ColumnDefinitions("*") : new ColumnDefinitions("Auto,*");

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

        // ── блоки «Обзора» с перетаскиванием ─────────────────────────────────
        void BuildOverview()
        {
            blocks["status"] = MakeBlock("status", BuildStatus());
            blocks["pulse"] = MakeBlock("pulse", BuildPulse());
            blocks["timeline"] = MakeBlock("timeline", BuildTimeline());
            blocks["kpis"] = MakeBlock("kpis", BuildKpis(), plain: true);
            blocks["tiles"] = MakeBlock("tiles", BuildTiles(), plain: true);
            blocks["path"] = MakeBlock("path", BuildPathBlock());
            ApplyOrder(App.Cfg2.OverviewOrder);
        }

        void ApplyOrder(string order)
        {
            OverviewStack.Children.Clear();
            var seen = new HashSet<string>();
            foreach (var id in (order ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var key = id.Trim();
                if (blocks.TryGetValue(key, out var b) && seen.Add(key)) OverviewStack.Children.Add(b);
            }
            foreach (var kv in blocks) if (seen.Add(kv.Key)) OverviewStack.Children.Add(kv.Value);
        }

        string CurrentOrder() => string.Join(",", OverviewStack.Children.OfType<Border>().Select(b => (string)b.Tag));

        // Блок с ручкой перетаскивания. Ручка появляется при наведении —
        // в спокойном состоянии она не должна отвлекать.
        Border MakeBlock(string id, Control content, bool plain = false)
        {
            var handle = Icons.Make("drag", 16, new SolidColorBrush(Palette.Faint));
            handle.Opacity = 0;
            handle.Cursor = new Cursor(StandardCursorType.SizeAll);
            handle.HorizontalAlignment = HorizontalAlignment.Right;
            handle.VerticalAlignment = VerticalAlignment.Top;
            handle.Margin = new Thickness(0, 2, 2, 0);
            ToolTip.SetTip(handle, "Потяни, чтобы переставить блок");

            var grid = new Grid();
            grid.Children.Add(content);
            grid.Children.Add(handle);

            var host = new Border
            {
                Tag = id,
                Child = grid,
                Background = plain ? Brushes.Transparent : new SolidColorBrush(Palette.Surface),
                BorderBrush = plain ? Brushes.Transparent : new SolidColorBrush(Palette.Line),
                BorderThickness = new Thickness(plain ? 0 : 1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(plain ? 0 : 16)
            };
            host.Classes.Add("draggable");

            host.PointerEntered += (_, __) => handle.Opacity = 0.85;
            host.PointerExited += (_, __) => { if (dragId != id) handle.Opacity = 0; };

            // Захват ставим НА КОНТЕЙНЕР, а не на саму ручку. Перестановка удаляет
            // блок из дерева и вставляет обратно, а удаление сбрасывает захват
            // указателя — событие отпускания до ручки уже не доходит, и блок
            // навсегда остаётся в состоянии перетаскивания. Контейнер же на месте
            // всегда, поэтому и отпускание, и потеря захвата гарантированно придут.
            handle.PointerPressed += (s, e) =>
            {
                dragging = host;
                dragId = id;
                host.Classes.Add("dragging");
                e.Pointer.Capture(OverviewStack);
                e.Handled = true;
            };
            return host;
        }

        void OnDragMove(object s, PointerEventArgs e)
        {
            if (dragging == null) return;
            MoveBlock(dragging, e.GetPosition(OverviewStack));
        }

        void EndDrag()
        {
            if (dragging == null) return;
            dragging = null;
            dragId = null;
            // Класс снимаем со всех блоков: если что-то пойдёт не так, серым
            // не залипнет ничего.
            foreach (var b in OverviewStack.Children.OfType<Border>())
                b.Classes.Remove("dragging");
            App.Cfg2.OverviewOrder = CurrentOrder();
            App.Cfg2.Save();
        }

        // Живая перестановка: блок переезжает, как только курсор перешёл середину
        // соседа. Так понятнее, чем «отпусти и посмотри, что вышло».
        void MoveBlock(Border host, Point pos)
        {
            var items = OverviewStack.Children.OfType<Control>().ToList();
            int from = items.IndexOf(host);
            if (from < 0) return;

            int to = from;
            for (int i = 0; i < items.Count; i++)
            {
                if (i == from) continue;
                var b = items[i].Bounds;
                double mid = b.Y + b.Height / 2;
                if (i < from && pos.Y < mid) { to = i; break; }   // выше — встаём перед первым подходящим
                if (i > from && pos.Y > mid) to = i;              // ниже — идём до самого дальнего
            }
            if (to == from) return;

            OverviewStack.Children.RemoveAt(from);
            OverviewStack.Children.Insert(Math.Min(to, OverviewStack.Children.Count), host);
        }

        // Самопроверка перетаскивания: гоняем полный цикл без мыши и смотрим,
        // что порядок сменился и ни один блок не остался в состоянии переноса.
        public string DragSelfTest()
        {
            var sb = new StringBuilder();
            string before = CurrentOrder();

            var target = blocks["path"];
            dragging = target; dragId = "path";
            target.Classes.Add("dragging");
            sb.AppendLine("схвачен блок «path», класс dragging: " +
                          target.Classes.Contains("dragging"));

            MoveBlock(target, new Point(10, 0));            // тянем в самый верх
            sb.AppendLine("после переноса вверх : " + CurrentOrder());

            MoveBlock(target, new Point(10, 100000));       // и в самый низ
            sb.AppendLine("после переноса вниз  : " + CurrentOrder());

            EndDrag();

            int stuck = OverviewStack.Children.OfType<Border>()
                        .Count(b => b.Classes.Contains("dragging"));
            sb.AppendLine();
            sb.AppendLine("было           : " + before);
            sb.AppendLine("стало          : " + CurrentOrder());
            sb.AppendLine("залипших блоков: " + stuck + (stuck == 0 ? "  ← ни один не остался серым" : "  ← ПРОБЛЕМА"));
            sb.AppendLine("состояние сброшено: " + (dragging == null && dragId == null));
            sb.AppendLine("порядок сохранён  : " + App.Cfg2.OverviewOrder);
            return sb.ToString();
        }

        void OnResetOrder(object s, RoutedEventArgs e)
        {
            App.Cfg2.OverviewOrder = "status,pulse,timeline,kpis,tiles,path";
            App.Cfg2.Save();
            ApplyOrder(App.Cfg2.OverviewOrder);
            Flash("Порядок блоков сброшен.");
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
                Background = new SolidColorBrush(Color.Parse("#0E131A")),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(13, 10),
                Margin = new Thickness(0, 4, 0, 0),
                IsVisible = false,
                Child = statusFix
            };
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
            head.Children.Add(Icons.Make("clock", 15));
            head.Children.Add(Cls(new TextBlock { Text = "ЛЕНТА НАБЛЮДЕНИЯ", VerticalAlignment = VerticalAlignment.Center }, "label"));
            return new StackPanel { Spacing = 9, Children = { head, timelineBar, foot } };
        }

        Control BuildKpis() { kpiPanel = new WrapPanel(); return kpiPanel; }
        Control BuildTiles() { tilePanel = new WrapPanel(); return tilePanel; }

        Control BuildPathBlock()
        {
            pathPanel = new StackPanel { Spacing = 0 };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9, Margin = new Thickness(0, 0, 0, 10) };
            head.Children.Add(Icons.Make("route", 15, new SolidColorBrush(Palette.Accent)));
            head.Children.Add(Cls(new TextBlock { Text = "К ЧЕМУ ТЫ ПОДКЛЮЧЁН", VerticalAlignment = VerticalAlignment.Center }, "label"));
            return new StackPanel { Children = { head, pathPanel } };
        }

        static T Cls<T>(T c, string cls) where T : StyledElement { c.Classes.Add(cls); return c; }

        // ── карточки ─────────────────────────────────────────────────────────
        Border Kpi(string k, string v)
        {
            var lbl = Cls(new TextBlock { Text = k.ToUpperInvariant(), TextTrimming = TextTrimming.CharacterEllipsis }, "label");
            var val = new TextBlock
            {
                Text = v, FontSize = 21, FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(Palette.Text),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var b = new Border
            {
                Child = new StackPanel { Spacing = 2, Children = { lbl, val } },
                Margin = new Thickness(0, 0, 9, 9), Width = kpiW
            };
            b.Classes.Add("tile");
            return b;
        }

        Border Tile(string icon, string k, string v, string note, Color color)
        {
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            head.Children.Add(Icons.Make(icon, 14, new SolidColorBrush(color), 1.5));
            head.Children.Add(Cls(new TextBlock { Text = k.ToUpperInvariant(), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }, "label"));
            var val = new TextBlock
            {
                Text = v, Foreground = new SolidColorBrush(color),
                FontSize = 16.5, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap
            };
            var n = Cls(new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap }, "faint");
            var b = new Border
            {
                Child = new StackPanel { Spacing = 4, Children = { head, val, n } },
                Margin = new Thickness(0, 0, 9, 9), Width = tileW, MinHeight = 100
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
            double loss;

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
                jitter = Store.PulseJitter(); mtbf = Store.Mtbf(); loss = Store.RecentLossPct();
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

            int sev = last?.Sev ?? 0;
            if (!up) sev = 3;
            statusStripe.Background = new SolidColorBrush(Palette.Sev(sev));
            if (last != null)
            {
                statusCode.Text = "СОСТОЯНИЕ НА " + at + " · " + last.Verdict;
                statusText.Text = Verdicts.Text(last.Verdict);
                statusText.Foreground = new SolidColorBrush(sev == 0 ? Palette.Text : Palette.Sev(sev));
                statusDetail.Text = last.Detail;
                statusDetail.IsVisible = !string.IsNullOrEmpty(last.Detail);
                string fix = last.Sev > 0 ? Verdicts.Fix(last.Verdict) : "";
                statusFix.Text = fix;
                fixBox.IsVisible = fix.Length > 0;
            }

            pulseBar.Update(strip);
            pulseTitle.Text = up ? "Связь есть" : "СВЯЗИ НЕТ УЖЕ " + downFor + " с";
            pulseTitle.Foreground = new SolidColorBrush(up ? Palette.Ok : Palette.Bad);
            int sd = strip.Count(x => !x);
            pulseSub.Text = string.Format(Inv, "TLS-рукопожатие за {0} · разброс {1} · за {2} с связь была {3}% времени",
                Ms(pulseMs), jitter.HasValue ? (int)jitter.Value + " мс" : "—", strip.Count,
                strip.Count > 0 ? Math.Round(100.0 * (strip.Count - sd) / strip.Count, 1).ToString("0.#", Inv) : "—");
            pulseFrom.Text = "−" + strip.Count + " с";

            kpiPanel.Children.Clear();
            foreach (var c in new[]
            {
                Kpi("норма", total > 0 ? Math.Round(100.0 * okN / total, 1).ToString("0.#", Inv) + "%" : "—"),
                Kpi("инцидентов", incCount.ToString(Inv)),
                Kpi("проблем", Dur(badSec)),
                Kpi("обрывы", mtbf),
                Kpi("потери за минуту", loss.ToString("0.#", Inv) + "%"),
                Kpi("без связи", Dur(pulseDown * Cfg.PulseSeconds)),
            }) kpiPanel.Children.Add(c);

            tilePanel.Children.Clear();
            if (last != null)
            {
                bool gw = last.GwAlive ?? false;
                bool wifi = !string.IsNullOrEmpty(last.WifiSsid);
                tilePanel.Children.Add(Tile("router", "роутер", gw ? "жив" : "НЕ ОТВЕЧАЕТ",
                    last.GwIp + " · " + last.GwSrc, gw ? Palette.Ok : Palette.Bad));
                tilePanel.Children.Add(Tile("bolt", "интернет · TCP :443", last.TcpOkN + "/3", "отклик " + Ms(last.TcpMs),
                    last.TcpOkN == 3 ? Palette.Ok : last.TcpOkN > 0 ? Palette.Warn : Palette.Bad));
                tilePanel.Children.Add(Tile("lock", "сквозной обмен · HTTPS", last.HttpsOkN + "/" + last.HttpsProbed,
                    "запрос " + Ms(last.HttpMs),
                    last.HttpsOkN == last.HttpsProbed ? Palette.Ok : last.HttpsOkN > 0 ? Palette.Warn : Palette.Bad));
                tilePanel.Children.Add(Tile("dns", "DNS", last.ResolverOk ? "имена резолвятся" : "НЕ РЕЗОЛВЯТСЯ",
                    $"система {(last.DnsSysOk ? "+" : "−")} · роутер {(last.DnsGwOk ? "+" : "−")} · 1.1.1.1 {(last.DnsPubOk ? "+" : "−")}",
                    last.ResolverOk ? Palette.Ok : Palette.Bad));
                tilePanel.Children.Add(Tile("globe", "внешний IP", string.IsNullOrEmpty(last.EgressIp) ? "—" : last.EgressIp,
                    string.IsNullOrEmpty(last.Colo) ? "" : "точка входа " + last.Colo, Palette.Text));
                tilePanel.Children.Add(Tile("shield", "туннель", last.VpnTunnel ? last.ExitIf : "не используется",
                    last.VpnTunnel
                        ? "шлюз " + (string.IsNullOrEmpty(last.TunGwIp) ? "?" : last.TunGwIp) +
                          (last.PhysConns.HasValue ? " · соединений " + last.PhysConns.Value : "")
                        : "выход напрямую",
                    last.VpnTunnel ? Palette.Warn : Palette.Muted));
                // Wi-Fi или Ethernet — плитка есть всегда, просто разная
                if (wifi)
                    tilePanel.Children.Add(Tile("wifi", "Wi-Fi", last.WifiSsid,
                        "сигнал " + (last.WifiSignal.HasValue ? last.WifiSignal.Value + "%" : "?"),
                        last.WifiSignal >= 60 ? Palette.Ok : last.WifiSignal >= 35 ? Palette.Warn : Palette.Bad));
                else
                    tilePanel.Children.Add(Tile("ethernet", "Ethernet", last.Iface,
                        last.LinkMbps.HasValue ? "канал " + last.LinkMbps.Value.ToString("0", Inv) + " Мбит/с" : "кабельное подключение",
                        Palette.Ok));
                tilePanel.Children.Add(Tile("pulse", "пинг · ICMP", last.IcmpTrusted ? "честный" : "врёт, не учитываю",
                    last.IcmpTrusted ? "метрика качества" : "на ICMP отвечает туннель",
                    last.IcmpTrusted ? Palette.Ok : Palette.Muted));
                if (last.Mtu > 0)
                    tilePanel.Children.Add(Tile("route", "MTU пути", last.Mtu.ToString(Inv),
                        last.Mtu < 1400 ? "маловат — возможны залипания" : "в норме",
                        last.Mtu < 1400 ? Palette.Warn : Palette.Text));
                if (Store.LastSpeed.HasValue)
                    tilePanel.Children.Add(Tile("download", "скорость", Store.LastSpeed.Value.ToString("0.##", Inv) + " Мбит/с",
                        "последний замер", Palette.Text));
            }

            timelineBar.Update(tl);
            tlFrom.Text = since; tlTo.Text = at;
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
            Busy("Строю путь наружу…", () =>
            {
                var nodes = Tools2.PathTo("1.1.1.1", 15);
                var sb = new StringBuilder();
                sb.AppendLine("ПУТЬ НАРУЖУ (до 1.1.1.1)");
                sb.AppendLine();
                foreach (var n in nodes)
                {
                    sb.AppendLine(string.Format(Inv, "{0,2}. {1,-16} {2,8}   {3}",
                        n.Hop, n.Ip, n.Rtt.HasValue ? (int)n.Rtt.Value + " мс" : "—", n.Role));
                    if (n.Note != "") sb.AppendLine("     " + n.Note);
                }
                sb.AppendLine();
                sb.AppendLine("Пропуски в середине — норма: многие узлы намеренно не отвечают");
                sb.AppendLine("на трассировку, но трафик через них проходит.");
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
                    Child = new TextBlock { Text = dom, FontSize = 11, FontWeight = FontWeight.Bold, Foreground = new SolidColorBrush(Palette.Bg) }
                };
                var head = new WrapPanel();
                head.Children.Add(pill);
                head.Children.Add(new TextBlock { Text = "  " + Verdicts.Text(dom), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });

                var left = new StackPanel { Spacing = 2, Width = 150 };
                left.Children.Add(new TextBlock { Text = inc.Start.ToString("dd.MM HH:mm:ss", Inv) + (inc.Open ? "  ●" : ""), FontSize = 12.5 });
                left.Children.Add(Cls(new TextBlock { Text = Dur(sec) }, "faint"));

                var right = new StackPanel { Spacing = 3 };
                right.Children.Add(head);
                if (!string.IsNullOrEmpty(inc.Detail)) right.Children.Add(Cls(new TextBlock { Text = inc.Detail }, "faint"));
                var fix = Verdicts.Fix(dom);
                if (!string.IsNullOrEmpty(fix))
                {
                    var t = Cls(new TextBlock { Text = fix }, "faint");
                    t.Opacity = 0.72;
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
                items.Add(Cls(new TextBlock
                {
                    Text = "Пока ни одного обрыва. Оставь программу работать — если инет ляжет, он появится здесь.",
                    Margin = new Thickness(20), TextWrapping = TextWrapping.Wrap
                }, "muted"));
            IncList.ItemsSource = items;
        }

        // ── проверки ─────────────────────────────────────────────────────────
        void RefreshSites()
        {
            List<SiteResult> res;
            lock (Store.Lock) res = Store.Sites.Values.OrderBy(x => x.Url).ToList();
            SiteList.Children.Clear();
            foreach (var r in res)
            {
                var name = new TextBlock { Text = r.Url, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
                var status = new TextBlock
                {
                    Text = r.Ok ? "OK " + r.Status : r.Stage + ": " + r.Error,
                    Foreground = new SolidColorBrush(r.Ok ? Palette.Ok : Palette.Bad),
                    FontSize = 12, VerticalAlignment = VerticalAlignment.Center
                };
                var timings = Cls(new TextBlock
                {
                    Text = $"DNS {Ms(r.DnsMs)} · соединение {Ms(r.ConnectMs)} · TLS {Ms(r.TlsMs)} · ответ {Ms(r.TtfbMs)}"
                }, "faint");
                var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                var l = new StackPanel { Spacing = 2, Children = { name, timings } };
                Grid.SetColumn(l, 0); Grid.SetColumn(status, 1);
                g.Children.Add(l); g.Children.Add(status);
                var row = new Border { Child = g };
                row.Classes.Add("row");
                SiteList.Children.Add(row);
            }
            if (res.Count == 0) SiteList.Children.Add(Cls(new TextBlock { Text = "Проверка ещё не выполнялась." }, "faint"));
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
            Busy("Проверяю " + u + " …", () => Out(FormatSiteDetail(Tools2.CheckSiteDetailed(u, 10000))));
        }

        void OnTrace(object s, RoutedEventArgs e)
        {
            string t = (UrlBox.Text ?? "").Trim();
            if (t.StartsWith("http")) { try { t = new Uri(t).Host; } catch { } }
            if (t.Length < 3) t = "1.1.1.1";
            string target = t;
            Busy("Трассировка до " + target + " …", () =>
            {
                var nodes = Tools2.PathTo(target, 15);
                var sb = new StringBuilder();
                sb.AppendLine("ТРАССИРОВКА ДО " + target.ToUpperInvariant());
                sb.AppendLine(new string('─', 62));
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
                sb.AppendLine("  узлов на пути     : " + (nodes.Count - 1));
                sb.AppendLine("  ответили          : " + alive.Count);
                if (alive.Count > 1)
                {
                    var jumps = new List<string>();
                    for (int i = 1; i < alive.Count; i++)
                    {
                        double d = alive[i].Rtt.Value - alive[i - 1].Rtt.Value;
                        if (d > 40) jumps.Add("между " + alive[i - 1].Ip + " и " + alive[i].Ip + " (+" + (int)d + " мс)");
                    }
                    sb.AppendLine("  задержка выросла  : " + (jumps.Count > 0 ? string.Join(", ", jumps) : "равномерно, скачков нет"));
                }
                sb.AppendLine();
                sb.AppendLine("Пропуски в середине — норма: часть узлов намеренно не отвечает");
                sb.AppendLine("на трассировку, но трафик через них проходит.");
                Out(sb.ToString());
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

        static string FormatSiteDetail(SiteDetail d)
        {
            var r = d.Basic;
            var sb = new StringBuilder();
            sb.AppendLine("ПРОВЕРКА: " + r.Url);
            sb.AppendLine("Время:    " + r.At.ToString("HH:mm:ss", Inv));
            sb.AppendLine(new string('─', 62));
            sb.AppendLine();
            sb.AppendLine(r.Ok ? "ДОСТУПЕН · код ответа " + r.Status : "НЕДОСТУПЕН · " + r.Summary());
            sb.AppendLine();

            sb.AppendLine("ЭТАПЫ ЗАГРУЗКИ");
            AppendStage(sb, "имя → IP (DNS)", r.DnsMs, r.TotalMs);
            AppendStage(sb, "соединение TCP", r.ConnectMs, r.TotalMs);
            AppendStage(sb, "рукопожатие TLS", r.TlsMs, r.TotalMs);
            AppendStage(sb, "ответ сервера", r.TtfbMs, r.TotalMs);
            sb.AppendLine("  " + new string('─', 52));
            sb.AppendLine(string.Format(Inv, "  {0,-18}{1,8}", "всего", Ms(r.TotalMs)));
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
                sb.AppendLine("  сертификат для  : " + d.CertSubject);
                sb.AppendLine("  кем выдан       : " + d.CertIssuer);
                if (d.CertUntil.HasValue)
                {
                    int days = (int)(d.CertUntil.Value - DateTime.Now).TotalDays;
                    sb.AppendLine("  действует до    : " + d.CertUntil.Value.ToString("dd.MM.yyyy", Inv) +
                                  "  (" + (days >= 0 ? "осталось " + days + " дн." : "ПРОСРОЧЕН") + ")");
                }
                sb.AppendLine("  доверие         : " + (d.CertValid ? "в порядке"
                    : "ПРОБЛЕМА — " + d.CertProblem + "\r\n                    так выглядит подмена сертификата: антивирус,\r\n                    корпоративный прокси или кривой VPN"));
                sb.AppendLine();
            }

            if (d.Redirects.Count > 0)
            {
                sb.AppendLine("ПЕРЕАДРЕСАЦИИ (" + d.Redirects.Count + ")");
                foreach (var x in d.Redirects) sb.AppendLine("  " + x);
                sb.AppendLine("  каждая переадресация — это ещё один полный круг до сервера");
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
            if (!r.Ok) sb.AppendLine("  Сломалось на этапе «" + r.Stage + "»: " + r.Error);
            else
            {
                var worst = Worst(r);
                sb.AppendLine("  Больше всего времени занял этап «" + worst + "».");
                if (worst == "имя → IP (DNS)") sb.AppendLine("  Медленный резолвер. Пропиши DNS вручную (1.1.1.1 / 8.8.8.8).");
                else if (worst == "рукопожатие TLS") sb.AppendLine("  Долгое шифрование — обычно далёкий сервер или VPN с большим плечом.");
                else if (worst == "соединение TCP") sb.AppendLine("  Долго устанавливается связь — большое расстояние или потери.");
                else sb.AppendLine("  Сервер долго думал перед ответом — это уже его сторона.");
            }
            return sb.ToString();
        }

        static void AppendStage(StringBuilder sb, string name, double? ms, double? total)
        {
            if (!ms.HasValue) { sb.AppendLine(string.Format(Inv, "  {0,-18}{1,8}", name, "—")); return; }
            int bars = total.HasValue && total.Value > 0
                ? (int)Math.Round(24 * ms.Value / total.Value) : 0;
            sb.AppendLine(string.Format(Inv, "  {0,-18}{1,8}   {2}", name, (int)ms.Value + " мс",
                new string('█', Math.Max(0, Math.Min(24, bars)))));
        }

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
        bool speedRunning;
        void OnSpeed(object s, RoutedEventArgs e)
        {
            if (speedRunning) return;
            speedRunning = true;
            BtnSpeed.IsEnabled = false;
            SpeedBig.Text = "…";
            SpeedVerdict.IsVisible = false;
            SpeedLatencyRow.IsVisible = false;
            SpeedProgress.Value = 0;
            var live = new List<double?>();

            new Thread(() =>
            {
                var res = Tools2.SpeedTest(10, (frac, inst) =>
                {
                    live.Add(inst);
                    Dispatcher.UIThread.Post(() =>
                    {
                        SpeedProgress.Value = Math.Min(1, frac);
                        SpeedBig.Text = inst.ToString("0.#", Inv);
                        var ser = new Ser("Мбит/с", Palette.Ok, true);
                        ser.Values.AddRange(live);
                        SpeedChart.Update(new List<Ser> { ser }, null);
                    });
                });
                Dispatcher.UIThread.Post(() =>
                {
                    speedRunning = false;
                    BtnSpeed.IsEnabled = true;
                    SpeedProgress.Value = 1;
                    SpeedBig.Text = res.Mbps.ToString("0.##", Inv);
                    SpeedVerdict.Text = res.Verdict;
                    SpeedVerdict.IsVisible = true;
                    SpeedIdle.Text = (int)res.IdleLatency + " мс";
                    SpeedLoaded.Text = (int)res.LoadedLatency + " мс";
                    SpeedBloat.Text = "+" + (int)res.Bufferbloat + " мс";
                    SpeedBloat.Foreground = new SolidColorBrush(
                        res.Bufferbloat > 300 ? Palette.Bad : res.Bufferbloat > 100 ? Palette.Warn : Palette.Ok);
                    SpeedLatencyRow.IsVisible = true;
                    lock (Store.Lock)
                    {
                        Store.LastSpeed = res.Mbps;
                        Store.Speed.Add(new KeyValuePair<DateTime, double>(DateTime.Now, res.Mbps));
                    }
                });
            })
            { IsBackground = true }.Start();
        }

        // ── стабильность ─────────────────────────────────────────────────────
        bool stabRunning;
        void OnStability(object s, RoutedEventArgs e)
        {
            if (stabRunning) return;
            stabRunning = true;
            BtnStab.IsEnabled = false;
            StabProgress.IsVisible = true;
            StabProgress.Value = 0;
            StabVerdict.Text = "идёт проверка…";
            StabAdvice.IsVisible = false;
            int count = StabCount.SelectedIndex switch { 0 => 30, 1 => 60, _ => 150 };
            bool icmp;
            lock (Store.Lock) icmp = Store.Rows.Count > 0 && Store.Rows[^1].IcmpTrusted;

            new Thread(() =>
            {
                var res = Tools2.Stability("1.1.1.1", count, icmp,
                    (done, all) => Dispatcher.UIThread.Post(() => StabProgress.Value = (double)done / all));
                Dispatcher.UIThread.Post(() =>
                {
                    stabRunning = false;
                    BtnStab.IsEnabled = true;
                    StabProgress.IsVisible = false;
                    StabVerdict.Text = res.Verdict;
                    StabVerdict.Foreground = new SolidColorBrush(
                        res.Verdict.StartsWith("СТАБИЛЬНО") ? Palette.Ok :
                        res.Verdict.StartsWith("ПРИЕМЛЕМО") ? Palette.Warn : Palette.Bad);
                    StabAdvice.Text = res.Advice + "   (метод: " + res.Method + ")";
                    StabAdvice.IsVisible = true;

                    var ser = new Ser("отклик, мс", Palette.Accent, true);
                    foreach (var v in res.Samples) ser.Values.Add(v);
                    StabChart.Update(new List<Ser> { ser }, null);

                    StabStats.Children.Clear();
                    foreach (var c in new[]
                    {
                        MiniStat("минимум", (int)res.Min + " мс", Palette.Ok),
                        MiniStat("среднее", (int)res.Avg + " мс", Palette.Text),
                        MiniStat("95-й перцентиль", (int)res.P95 + " мс", Palette.Warn),
                        MiniStat("максимум", (int)res.Max + " мс", Palette.Part),
                        MiniStat("потери", res.LossPct.ToString("0.#", Inv) + "%",
                                 res.LossPct > 0 ? Palette.Bad : Palette.Ok),
                    }) StabStats.Children.Add(c);
                });
            })
            { IsBackground = true }.Start();
        }

        static Control MiniStat(string k, string v, Color c)
        {
            return new StackPanel
            {
                Spacing = 1,
                Margin = new Thickness(0, 0, 10, 6),
                Children =
                {
                    Cls(new TextBlock { Text = k.ToUpperInvariant(), TextTrimming = TextTrimming.CharacterEllipsis }, "label"),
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
                try { Console.Beep(); } catch { }
        }

        void OnTestToast(object s, RoutedEventArgs e)
            => Toast.Show("Пример уведомления", "Так будет выглядеть сообщение об обрыве или скачке задержки.", 2);

        // ── прочее ───────────────────────────────────────────────────────────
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
                Toast.Show("WTF NetWatch свёрнут", "Программа продолжает следить за сетью. Значок — в трее.", 0);
            }
        }

        // Снимок каждой страницы в PNG — способ показать интерфейс без доступа к экрану.
        public void SaveShots(string dir)
        {
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                string[] names = { "1-overview", "2-charts", "3-incidents", "4-checks", "5-settings" };
                var scrollers = new ScrollViewer[] { PageOverview, null, null, PageChecks, PageSettings };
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

        // ── настройки ────────────────────────────────────────────────────────
        void LoadSettingsIntoUi()
        {
            var s = App.Cfg2;
            SwAutostart.IsChecked = App.IsAutostartOn();
            SwStartMin.IsChecked = s.StartMinimized;
            SwCloseTray.IsChecked = s.CloseToTray;
            SwNotifyOut.IsChecked = s.NotifyOnOutage;
            SwNotifyRec.IsChecked = s.NotifyOnRecover;
            SwNotifyLat.IsChecked = s.NotifyOnLatency;
            SwNotifyVerdict.IsChecked = s.NotifyOnVerdict;
            SwNotifySite.IsChecked = s.NotifyOnSite;
            SwSound.IsChecked = s.SoundOnOutage;
            SwWeb.IsChecked = s.WebEnabled;
            SwSites.IsChecked = s.SiteCheckEnabled;
            SwSpeed.IsChecked = s.SpeedTestEnabled;
            NumPulse.Value = s.PulseSeconds;
            NumFull.Value = s.FullSeconds;
            NumPort.Value = s.Port;
            NumSiteMin.Value = s.SiteCheckMinutes;
            NumSpeedMin.Value = s.SpeedTestMinutes;
            NumKeep.Value = s.LogKeepDays;
            NumNotifySec.Value = s.NotifySeconds;
            NumAlertLat.Value = s.AlertLatencyMs;
            NumAlertJit.Value = s.AlertJitterMs;
            NumAlertLoss.Value = s.AlertLossPct;
            CbCorner.SelectedIndex = s.NotifyCorner switch { "bl" => 1, "tr" => 2, "tl" => 3, _ => 0 };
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
            s.NotifyOnLatency = SwNotifyLat.IsChecked ?? true;
            s.NotifyOnVerdict = SwNotifyVerdict.IsChecked ?? true;
            s.NotifyOnSite = SwNotifySite.IsChecked ?? false;
            s.SoundOnOutage = SwSound.IsChecked ?? false;
            s.WebEnabled = SwWeb.IsChecked ?? true;
            s.SiteCheckEnabled = SwSites.IsChecked ?? true;
            s.SpeedTestEnabled = SwSpeed.IsChecked ?? false;
            s.PulseSeconds = (int)(NumPulse.Value ?? 1);
            s.FullSeconds = (int)(NumFull.Value ?? 15);
            s.Port = (int)(NumPort.Value ?? 8777);
            s.SiteCheckMinutes = (int)(NumSiteMin.Value ?? 5);
            s.SpeedTestMinutes = (int)(NumSpeedMin.Value ?? 60);
            s.LogKeepDays = (int)(NumKeep.Value ?? 14);
            s.NotifySeconds = (int)(NumNotifySec.Value ?? 5);
            s.AlertLatencyMs = (int)(NumAlertLat.Value ?? 1500);
            s.AlertJitterMs = (int)(NumAlertJit.Value ?? 300);
            s.AlertLossPct = (int)(NumAlertLoss.Value ?? 20);
            s.NotifyCorner = CbCorner.SelectedIndex switch { 1 => "bl", 2 => "tr", 3 => "tl", _ => "br" };
            s.OverviewOrder = CurrentOrder();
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
            Flash(msg);
        }

        void Flash(string msg)
        {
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
