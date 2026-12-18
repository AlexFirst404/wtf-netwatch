using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace WtfNetWatch.Ui
{
    public partial class MainWindow
    {
        static readonly (string Id, string Title, string Icon)[] OverviewSections =
        {
            ("status", "Состояние", "gauge"),
            ("pulse", "Пульс", "pulse"),
            ("timeline", "Лента наблюдения", "clock"),
            ("kpis", "Статистика", "chart"),
            ("tiles", "Сетевые проверки", "checks"),
            ("path", "Подключение", "route"),
        };

        sealed class OverviewLayout
        {
            public readonly string[] Slots;
            public readonly HashSet<string> Hidden;
            public int Columns;

            public OverviewLayout(string order, string hidden, int columns)
            {
                var ids = OverviewSections.Select(section => section.Id).ToArray();
                Slots = (order ?? "").Split(',', StringSplitOptions.TrimEntries)
                    .Concat(ids).Where(ids.Contains).Distinct(StringComparer.Ordinal).ToArray();
                Hidden = (hidden ?? "").Split(',', StringSplitOptions.TrimEntries)
                    .Where(ids.Contains).ToHashSet(StringComparer.Ordinal);
                if (Hidden.Count == Slots.Length)
                    Hidden.Remove("status");
                Columns = columns == 2 ? 2 : 1;
            }

            public string Order => string.Join(",", Slots);
            public string HiddenOrder => string.Join(",", Slots.Where(Hidden.Contains));
            public int VisibleCount => Slots.Length - Hidden.Count;
            public OverviewLayout Copy() => new(Order, HiddenOrder, Columns);
            public int FitColumns(double width) => width >= 740 && VisibleCount > 1 ? Columns : 1;

            public void Assign(int slot, string id)
            {
                int previous = Array.IndexOf(Slots, id);
                (Slots[slot], Slots[previous]) = (Slots[previous], Slots[slot]);
            }
        }

        readonly Dictionary<string, Control> overviewSections = new(StringComparer.Ordinal);
        readonly Dictionary<string, OverviewMetric> overviewMetrics = new(StringComparer.Ordinal);
        OverviewLayout overviewLayout;
        Grid overviewGrid;
        int overviewColumns;
        const double OverviewGap = 13;

        void BuildOverview()
        {
            var edit = new Button
            {
                Content = OverviewAction("sliders", "Макет"),
                HorizontalAlignment = HorizontalAlignment.Right
            };
            AutomationProperties.SetName(edit, "Настроить макет обзора");
            edit.Click += (_, _) => ShowOverviewEditor();
            overviewGrid = new Grid();
            OverviewStack.Children.Add(edit);
            OverviewStack.Children.Add(overviewGrid);

            overviewSections.Add("status", OverviewSection("status", BuildStatus()));
            overviewSections.Add("pulse", OverviewSection("pulse", BuildPulse()));
            overviewSections.Add("timeline", OverviewSection("timeline", BuildTimeline()));
            overviewSections.Add("kpis", BuildKpis());
            overviewSections.Add("tiles", BuildTiles());
            overviewSections.Add("path", OverviewSection("path", BuildPathBlock()));

            AddOverviewMetric(kpiPanel, "normal", "В норме");
            AddOverviewMetric(kpiPanel, "incidents", "Инциденты");
            AddOverviewMetric(kpiPanel, "problems", "Проблемы");
            AddOverviewMetric(kpiPanel, "mtbf", "Между обрывами");
            AddOverviewMetric(kpiPanel, "loss", "Сбои за минуту");
            AddOverviewMetric(kpiPanel, "down", "Без связи");
            AddOverviewMetric(tilePanel, "router", "Локальный шлюз", "router");
            AddOverviewMetric(tilePanel, "tcp", "Интернет · TCP :443", "bolt");
            AddOverviewMetric(tilePanel, "https", "Прямой HTTPS", "lock");
            AddOverviewMetric(tilePanel, "dns", "DNS", "dns");
            AddOverviewMetric(tilePanel, "ip", "Внешний IP", "globe");
            AddOverviewMetric(tilePanel, "vpn", "VPN и туннель", "shield");
            AddOverviewMetric(tilePanel, "link", "Сетевой интерфейс", "ethernet");
            AddOverviewMetric(tilePanel, "icmp", "Пинг · ICMP", "pulse");
            AddOverviewMetric(tilePanel, "proxy", "Прокси", "route");
            AddOverviewMetric(tilePanel, "mtu", "MTU пути", "route");
            AddOverviewMetric(tilePanel, "speed", "Скорость загрузки", "download");
            overviewMetrics["mtu"].Button.IsVisible = false;
            overviewMetrics["speed"].Button.IsVisible = false;

            var settings = App.Cfg2;
            overviewLayout = new OverviewLayout(settings.OverviewOrder, settings.OverviewHidden, settings.OverviewColumns);
            PlaceOverviewSections(true);
            OverviewStack.SizeChanged += (_, _) => PlaceOverviewSections();
        }

        void PlaceOverviewSections(bool force = false)
        {
            double width = OverviewStack.Bounds.Width;
            if (width <= 0)
                width = Math.Max(0, Bounds.Width - NavPanel.Width - 48);
            int columns = overviewLayout.FitColumns(width);
            if (force || overviewColumns != columns)
            {
                overviewColumns = columns;
                overviewGrid.Children.Clear();
                overviewGrid.RowDefinitions.Clear();
                overviewGrid.ColumnDefinitions = new ColumnDefinitions(columns == 2 ? "*,*" : "*");
                for (int first = 0; first < overviewLayout.Slots.Length; first += columns)
                {
                    int row = overviewGrid.RowDefinitions.Count;
                    bool hasVisibleSection = false;
                    for (int column = 0; column < columns && first + column < overviewLayout.Slots.Length; column++)
                    {
                        string id = overviewLayout.Slots[first + column];
                        if (overviewLayout.Hidden.Contains(id))
                            continue;
                        var section = overviewSections[id];
                        section.VerticalAlignment = VerticalAlignment.Top;
                        section.Margin = new Thickness(column == 1 ? OverviewGap / 2 : 0, row > 0 ? OverviewGap : 0,
                            columns == 2 && column == 0 ? OverviewGap / 2 : 0, 0);
                        Grid.SetRow(section, row);
                        Grid.SetColumn(section, column);
                        overviewGrid.Children.Add(section);
                        hasVisibleSection = true;
                    }
                    if (hasVisibleSection)
                        overviewGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                }
            }
            if (width > 0)
            {
                double available = (width - OverviewGap * (columns - 1)) / columns - 9;
                double kpiWidth = FitWidth(available, 137, 6);
                double tileWidth = FitWidth(available, 185, 4);
                foreach (Button button in kpiPanel.Children)
                    button.Width = kpiWidth;
                foreach (Button button in tilePanel.Children)
                    button.Width = tileWidth;
            }
        }

        Control OverviewSection(string id, Control content)
        {
            var section = OverviewSections.Single(item => item.Id == id);
            return OverviewCard(id, section.Title, content);
        }

        static VectorIcon OverviewIcon(string name, double size = 15)
        {
            var icon = Icons.Make(name, size);
            icon.Bind(VectorIcon.StrokeProperty, new DynamicResourceExtension("Muted"));
            return icon;
        }

        static Control OverviewAction(string icon, string label) =>
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                Children = { OverviewIcon(icon), new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center } }
            };

        Button OverviewCard(string id, string title, Control content)
        {
            var button = new Button
            {
                Content = Cls(new Border { Child = content }, "tile"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Top,
                Cursor = new Cursor(StandardCursorType.Hand),
                Template = new FuncControlTemplate<Button>((control, _) => new ContentPresenter
                {
                    Background = Brushes.Transparent,
                    Content = control.Content,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                })
            };
            AutomationProperties.SetName(button, title + ". Подробнее");
            ToolTip.SetTip(button, "Подробнее");
            button.Click += (_, _) => ShowOverviewDetails(id, title);
            return button;
        }

        sealed class OverviewMetric
        {
            public Button Button;
            public TextBlock Value, Note;

            public void Update(string value, string note = "", Color? color = null)
            {
                Value.Text = value;
                if (color.HasValue)
                    Value.Foreground = new SolidColorBrush(color.Value);
                Note.Text = note;
                Note.IsVisible = !string.IsNullOrEmpty(note);
            }
        }

        void AddOverviewMetric(WrapPanel panel, string id, string title, string icon = null)
        {
            var label = Cls(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap }, "muted");
            var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            if (icon != null)
            {
                var glyph = OverviewIcon(icon, 14);
                glyph.Margin = new Thickness(0, 0, 6, 0);
                heading.Children.Add(glyph);
            }
            Grid.SetColumn(label, 1);
            heading.Children.Add(label);
            var value = Cls(new TextBlock { Text = "—" }, "value");
            var note = Cls(new TextBlock { IsVisible = false }, "faint");
            var stack = new StackPanel { Spacing = 4, Children = { heading, value, note } };
            var button = OverviewCard(id, title, stack);
            button.Margin = new Thickness(0, 0, 9, 9);
            panel.Children.Add(button);
            overviewMetrics.Add(id, new OverviewMetric { Button = button, Value = value, Note = note });
        }

        static string Pct(double? value) => value.HasValue ? value.Value.ToString("0.#", Inv) + "%" : "—";
        static string Number(double? value) => value.HasValue ? value.Value.ToString("0.##", Inv) : "—";
        static string Known(string value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
        static string TimeOf(DateTime time) => time.ToString("dd.MM.yyyy HH:mm:ss", Inv);
        static string Check(bool? value) => value switch { true => "Успешно", false => "Нет ответа", _ => "Нет замера" };

        void RefreshOverviewCards(Sample last, int measured, int normal, int incidents, int problemSeconds,
            string mtbf, double? loss, double downSeconds)
        {
            var metric = overviewMetrics;
            metric["normal"].Update(Pct(measured > 0 ? 100.0 * normal / measured : null));
            metric["incidents"].Update(incidents.ToString(Inv));
            metric["problems"].Update(Dur(problemSeconds));
            metric["mtbf"].Update(mtbf);
            metric["loss"].Update(Pct(loss));
            metric["down"].Update(Dur((int)downSeconds));

            double? speed;
            lock (Store.Lock) speed = Store.LastSpeed;
            metric["speed"].Button.IsVisible = speed.HasValue;
            if (speed.HasValue)
                metric["speed"].Update(Number(speed) + " Мбит/с", "Последний тест");
            if (last == null)
            {
                foreach (string key in new[] { "router", "tcp", "https", "dns", "ip", "vpn", "link", "icmp", "proxy" })
                    metric[key].Update("—");
                metric["mtu"].Button.IsVisible = false;
                return;
            }

            metric["router"].Update(Check(last.GwAlive), Known(last.GwIp),
                last.GwAlive == true ? Palette.Ok : Palette.Muted);
            metric["tcp"].Update(last.TcpOkN + "/3", "Отклик " + Ms(last.TcpMs),
                last.TcpOkN == 3 ? Palette.Ok : last.TcpOkN > 0 ? Palette.Warn : Palette.Bad);
            metric["https"].Update(last.HttpsProbed > 0 ? last.HttpsOkN + "/" + last.HttpsProbed : "—",
                "Запрос " + Ms(last.HttpMs), last.HttpsProbed == 0 ? Palette.Muted :
                last.HttpsOkN == last.HttpsProbed ? Palette.Ok : last.HttpsOkN > 0 ? Palette.Warn : Palette.Bad);
            string dns = string.IsNullOrEmpty(last.DnsSysIp) ? "—" : last.DnsSysOk ? "+" : "−";
            string gateway = string.IsNullOrEmpty(last.GwIp) ? "—" : last.DnsGwOk ? "+" : "−";
            metric["dns"].Update(last.ResolverOk ? "Имена находятся" : "Нет ответа для имени",
                $"DNS {dns} · роутер {gateway} · внешний {(last.DnsPubOk ? "+" : "−")}",
                last.ResolverOk ? Palette.Ok : Palette.Warn);
            metric["ip"].Update(Known(last.EgressIp), last.Colo);
            metric["vpn"].Update(last.VpnTunnel ? "Через туннель" : last.VpnActive ? "VPN обнаружен" : "Не обнаружен",
                last.VpnTunnel ? Known(last.ExitIf) : last.VpnName, last.VpnTunnel ? Palette.Accent : Palette.Muted);
            metric["link"].Update(Known(string.IsNullOrEmpty(last.WifiSsid) ? last.Iface : last.WifiSsid),
                last.WifiSignal.HasValue ? "Сигнал " + Pct(last.WifiSignal) :
                last.LinkMbps.HasValue ? "Канал " + Number(last.LinkMbps) + " Мбит/с" : last.IfaceType);
            metric["icmp"].Update(last.IcmpTrusted ? "Учитывается" : "Не учитывается",
                last.IcmpTrusted ? "Отклик " + Ms(last.InetRtt) : "Оцениваем связь по TCP и HTTPS",
                last.IcmpTrusted ? Palette.Ok : Palette.Muted);
            metric["proxy"].Update(last.Ipv6Only ? "Прямые проверки" : last.ProxyEnabled ? "Настроен" : "Не обнаружен",
                last.Ipv6Only ? "Только IPv6" : last.ProxySource,
                !last.Ipv6Only && last.ProxyEnabled ? Palette.Accent : Palette.Muted);
            metric["mtu"].Button.IsVisible = last.Mtu > 0;
            if (last.Mtu > 0)
                metric["mtu"].Update(last.Mtu + " байт", "Измеренный MTU", last.Mtu < 1400 ? Palette.Warn : Palette.Text);
        }

        Window OverviewDialog(string title, double width, int maxHeight)
        {
            double ownerWidth = Bounds.Width > 0 ? Bounds.Width : width + 30;
            double ownerHeight = Bounds.Height > 0 ? Bounds.Height : maxHeight + 50;
            var window = new Window
            {
                Title = title,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Width = Math.Min(width, Math.Max(310, ownerWidth - 30)),
                MaxHeight = Math.Min(maxHeight, Math.Max(290, ownerHeight - 36)),
                SizeToContent = SizeToContent.Height,
                CanResize = false,
                ShowInTaskbar = false,
                Icon = Icon
            };
            window.KeyDown += (_, args) =>
            {
                if (args.Key == Key.Escape)
                {
                    args.Handled = true;
                    window.Close();
                }
            };
            return window;
        }

        static Grid DialogFrame(Control body, Control footer)
        {
            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = new Border { Padding = new Thickness(18, 18, 18, 0), Child = body }
            };
            var foot = new Border { Padding = new Thickness(18, 11, 18, 15), Child = footer };
            Grid.SetRow(foot, 1);
            return new Grid
            {
                RowDefinitions = new RowDefinitions("*,Auto"),
                Children = { scroll, foot }
            };
        }

        async void ShowOverviewEditor()
        {
            var dialog = OverviewDialog("Макет обзора", 570, 690);
            var draft = overviewLayout.Copy();
            int selected = 0;
            bool updating = false;
            var preset = new ComboBox
            {
                PlaceholderText = "Готовый макет",
                ItemsSource = new[] { "Стандартный", "В две колонки", "Компактный" },
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(preset, "Готовый макет");
            var columns = new ComboBox
            {
                ItemsSource = new[] { "Одна колонка", "Две колонки" },
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(columns, "Число колонок");
            var picker = new ComboBox
            {
                ItemsSource = OverviewSections.Select(item => item.Title).ToArray(),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(picker, "Карточка для выбранного места");
            var show = new CheckBox { Content = "Показывать на обзоре" };
            var picked = Cls(new TextBlock(), "h2");
            var warning = Cls(new TextBlock { IsVisible = false }, "muted");
            var save = Cls(new Button { Content = "Сохранить" }, "primary");
            var cancel = new Button { Content = "Отмена" };
            var slots = new Grid();
            var slotButtons = new Button[OverviewSections.Length];
            for (int i = 0; i < slotButtons.Length; i++)
            {
                int index = i;
                var button = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    MinHeight = 42
                };
                button.Click += (_, _) =>
                {
                    selected = index;
                    SyncEditor();
                };
                slotButtons[i] = button;
                slots.Children.Add(button);
            }

            void SyncEditor()
            {
                updating = true;
                columns.SelectedIndex = draft.Columns - 1;
                slots.ColumnDefinitions = new ColumnDefinitions(draft.Columns == 2 ? "*,*" : "*");
                slots.RowDefinitions.Clear();
                for (int i = 0; i < slotButtons.Length; i++)
                {
                    if (i % draft.Columns == 0)
                        slots.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                    var item = OverviewSections.Single(section => section.Id == draft.Slots[i]);
                    bool hidden = draft.Hidden.Contains(item.Id);
                    var button = slotButtons[i];
                    var slotText = new TextBlock
                    {
                        Text = (i + 1) + "  " + item.Title + (hidden ? " · скрыта" : ""),
                        TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var icon = OverviewIcon(item.Icon);
                    icon.Margin = new Thickness(0, 0, 8, 0);
                    var content = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                    Grid.SetColumn(slotText, 1);
                    content.Children.Add(icon);
                    content.Children.Add(slotText);
                    button.Content = content;
                    button.Opacity = hidden && i != selected ? 0.62 : 1;
                    Toggle(button, "primary", i == selected);
                    AutomationProperties.SetName(button, $"Место {i + 1}. {item.Title}" + (hidden ? ". Скрыта" : ""));
                    button.Margin = new Thickness(i % draft.Columns == 1 ? 4 : 0, i >= draft.Columns ? 7 : 0,
                        draft.Columns == 2 && i % draft.Columns == 0 ? 4 : 0, 0);
                    Grid.SetRow(button, i / draft.Columns);
                    Grid.SetColumn(button, i % draft.Columns);
                }

                picked.Text = "Место " + (selected + 1);
                picker.SelectedIndex = Array.FindIndex(OverviewSections, section => section.Id == draft.Slots[selected]);
                show.IsChecked = !draft.Hidden.Contains(draft.Slots[selected]);
                save.IsEnabled = draft.VisibleCount > 0;
                warning.IsVisible = !save.IsEnabled;
                warning.Text = "Оставьте хотя бы одну карточку.";
                updating = false;
            }

            preset.SelectionChanged += (_, _) =>
            {
                if (updating || preset.SelectedIndex < 0)
                    return;
                draft = preset.SelectedIndex switch
                {
                    1 => new OverviewLayout("status,pulse,timeline,kpis,path,tiles", "", 2),
                    2 => new OverviewLayout("status,pulse,timeline,tiles,kpis,path", "kpis,path", 1),
                    _ => new OverviewLayout("", "", 1)
                };
                selected = 0;
                SyncEditor();
            };

            void Changed()
            {
                updating = true;
                preset.SelectedIndex = -1;
                SyncEditor();
            }

            columns.SelectionChanged += (_, _) =>
            {
                if (updating || columns.SelectedIndex < 0)
                    return;
                draft.Columns = columns.SelectedIndex + 1;
                Changed();
            };
            picker.SelectionChanged += (_, _) =>
            {
                if (updating || picker.SelectedIndex < 0)
                    return;
                draft.Assign(selected, OverviewSections[picker.SelectedIndex].Id);
                Changed();
            };
            show.IsCheckedChanged += (_, _) =>
            {
                if (updating)
                    return;
                if (show.IsChecked == true)
                    draft.Hidden.Remove(draft.Slots[selected]);
                else
                    draft.Hidden.Add(draft.Slots[selected]);
                Changed();
            };
            cancel.Click += (_, _) => dialog.Close();
            save.Click += (_, _) =>
            {
                var settings = App.Cfg2;
                var previous = (settings.OverviewOrder, settings.OverviewHidden, settings.OverviewColumns);
                settings.OverviewOrder = draft.Order;
                settings.OverviewHidden = draft.HiddenOrder;
                settings.OverviewColumns = draft.Columns;
                if (!settings.TrySave())
                {
                    (settings.OverviewOrder, settings.OverviewHidden, settings.OverviewColumns) = previous;
                    warning.Text = "Не удалось записать настройки. Проверьте доступ к папке приложения и повторите.";
                    warning.IsVisible = true;
                    return;
                }
                overviewLayout = draft;
                PlaceOverviewSections(true);
                dialog.Close();
            };

            var choices = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
            preset.Margin = new Thickness(0, 0, 4, 0);
            columns.Margin = new Thickness(4, 0, 0, 0);
            Grid.SetColumn(columns, 1);
            choices.Children.Add(preset);
            choices.Children.Add(columns);
            var contentPanel = new StackPanel
            {
                Spacing = 9,
                Children =
                {
                    Cls(new TextBlock
                    {
                        Text = "Выберите место, затем карточку. Карточки поменяются местами."
                    }, "muted"),
                    choices, slots, picked, picker, show, warning
                }
            };
            var footer = new StackPanel
            {
                Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 8, Children = { cancel, save }
            };
            dialog.Content = DialogFrame(contentPanel, footer);
            SyncEditor();
            await dialog.ShowDialog(this);
        }

        public string LayoutSelfTest()
        {
            var original = new OverviewLayout("pulse,invalid,status,pulse,timeline", "path,unknown", 2);
            var draft = original.Copy();
            draft.Assign(0, "timeline");
            draft.Hidden.Add("tiles");
            if (original.Order != "pulse,status,timeline,kpis,tiles,path" || original.HiddenOrder != "path"
                || draft.Order != "timeline,status,pulse,kpis,tiles,path" || draft.HiddenOrder != "tiles,path"
                || draft.FitColumns(900) != 2 || draft.FitColumns(600) != 1
                || new OverviewLayout("", "status,pulse,timeline,kpis,tiles,path", 3).VisibleCount != 1)
                throw new InvalidOperationException("Ошибка проверки макета обзора.");
            return "OK — порядок, видимость, перестановка, адаптивность и отмена";
        }

        async void ShowOverviewDetails(string id, string title)
        {
            var dialog = OverviewDialog(title, 500, 530);
            var rows = new StackPanel { Spacing = 8 };
            PopulateOverviewDetails(id, rows);
            var close = new Button { Content = "Закрыть", HorizontalAlignment = HorizontalAlignment.Right };
            close.Click += (_, _) => dialog.Close();
            dialog.Content = DialogFrame(rows, close);
            await dialog.ShowDialog(this);
        }

        static void DetailRow(StackPanel rows, string label, string value)
        {
            var name = Cls(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, "muted");
            var text = new SelectableTextBlock { Text = Known(value), TextWrapping = TextWrapping.Wrap };
            rows.Children.Add(new StackPanel { Spacing = 3, Children = { name, text } });
        }

        static void DetailNote(StackPanel rows, string text)
        {
            if (!string.IsNullOrWhiteSpace(text))
                rows.Children.Add(Cls(new TextBlock { Text = text, Margin = new Thickness(0, 3, 0, 0) }, "muted"));
        }

        static void PopulateOverviewDetails(string id, StackPanel rows)
        {
            Sample sample;
            PulseTick pulse;
            DateTime started;
            DateTime? downSince;
            int measured, normal, problemSeconds, pulseCount, failed, outages, incidentCount, recentCount, recentFailed;
            double observed, downSeconds;
            double? jitter, loss;
            string mtbf;
            KeyValuePair<DateTime, double>? speed;
            (string Label, string Value)[] recentIncidents;
            lock (Store.Lock)
            {
                sample = Store.LatestSample;
                started = Store.StartedAt;
                pulse = Store.LatestPulse;
                pulseCount = Store.PulseTicks;
                failed = Store.PulseDownTicks;
                outages = Store.PulseOutages;
                observed = Store.ObservedSeconds;
                downSeconds = Store.PulseDownSeconds;
                downSince = Store.DownSince;
                measured = Store.Rows.Count(row => row.Verdict != "GAP");
                normal = Store.Rows.Count(row => row.Verdict != "GAP" && row.Sev == 0);
                problemSeconds = 0;
                if (id == "problems")
                    for (int i = 0; i < Store.Rows.Count; i++)
                        if (Store.Rows[i].Verdict != "GAP" && Store.Rows[i].Sev > 0)
                            problemSeconds += Report.SampleSeconds(Store.Rows, i);
                incidentCount = Store.Incidents.Count + (Store.Current != null ? 1 : 0);
                recentIncidents = Store.Incidents.TakeLast(3)
                    .Concat(Store.Current == null ? Array.Empty<Incident>() : new[] { Store.Current })
                    .Reverse().Take(3).Select(item => (TimeOf(item.Start),
                        Verdicts.Text(item.Verdict) + " · " + (item.Open || item == Store.Current ? "продолжается" : Dur(item.Seconds))))
                    .ToArray();
                mtbf = Store.Mtbf();
                jitter = Store.PulseJitter();
                loss = Store.RecentLossPct();
                DateTime cutoff = DateTime.Now.AddSeconds(-60);
                if (cutoff < Store.ModeSince) cutoff = Store.ModeSince;
                recentCount = Store.Pulse.Count(item => item.Ts >= cutoff);
                recentFailed = Store.Pulse.Count(item => item.Ts >= cutoff && !item.Up);
                speed = Store.Speed.Count == 0 || !Store.LastSpeed.HasValue ? null : Store.Speed[^1];
            }

            switch (id)
            {
                case "pulse":
                    if (pulse == null)
                    {
                        DetailNote(rows, "Ожидаем первую пробу.");
                        return;
                    }
                    DetailRow(rows, "Последняя проба", TimeOf(pulse.Ts));
                    DetailRow(rows, "Результат", Check(pulse.Up));
                    DetailRow(rows, "Метод", pulse.Src);
                    DetailRow(rows, "Отклик", Ms(pulse.Ms));
                    DetailRow(rows, "Разброс за минуту", Ms(jitter));
                    DetailRow(rows, "Успешные пробы с запуска", $"{pulseCount - failed} из {pulseCount}");
                    if (downSince.HasValue)
                        DetailRow(rows, "Серия неуспешных проб с", TimeOf(downSince.Value));
                    return;
                case "timeline":
                    DetailRow(rows, "Наблюдение с", TimeOf(started));
                    DetailRow(rows, "Последний полный замер", sample == null ? "Ожидаем" : TimeOf(sample.Ts));
                    DetailRow(rows, "Полных замеров", $"{measured} · нормальных {normal}");
                    DetailRow(rows, "Инциденты", incidentCount.ToString(Inv));
                    foreach (var item in recentIncidents)
                        DetailRow(rows, item.Label, item.Value);
                    DetailNote(rows, "Цвет соответствует состоянию в интервале. Серые участки означают, что в этот период замеров нет.");
                    return;
                case "path":
                    var nodes = Tools2.CurrentNodes();
                    foreach (var node in nodes)
                    {
                        var facts = new[] { node.Ip, node.Rtt.HasValue ? Ms(node.Rtt) : "", node.Note };
                        DetailRow(rows, node.Role, string.Join(" · ", facts.Where(fact => !string.IsNullOrWhiteSpace(fact))));
                    }
                    if (nodes.Count == 0)
                        DetailNote(rows, "Первый полный замер ещё идёт.");
                    return;
                case "normal":
                    DetailRow(rows, "Нормальные замеры", $"{normal} из {measured}");
                    DetailRow(rows, "Доля нормальных замеров", Pct(measured > 0 ? 100.0 * normal / measured : null));
                    DetailNote(rows, "В расчёт входят только интервалы с полными результатами.");
                    return;
                case "incidents":
                    DetailRow(rows, "Инциденты с запуска", incidentCount.ToString(Inv));
                    foreach (var item in recentIncidents)
                        DetailRow(rows, item.Label, item.Value);
                    return;
                case "problems":
                    DetailRow(rows, "Суммарная длительность", Dur(problemSeconds));
                    DetailRow(rows, "Замеры с предупреждением или сбоем", $"{measured - normal} из {measured}");
                    return;
                case "mtbf":
                    DetailRow(rows, "Средний интервал", mtbf);
                    DetailRow(rows, "Подтверждённые обрывы по пульсу", outages.ToString(Inv));
                    DetailRow(rows, "Время измерения пульса", Dur((int)observed));
                    return;
                case "loss":
                    DetailRow(rows, "Неуспешные пробы за последнюю минуту", $"{recentFailed} из {recentCount}");
                    DetailRow(rows, "Доля неуспешных проб", Pct(loss));
                    DetailNote(rows, "Доля появится после двух проб за минуту.");
                    return;
                case "down":
                    DetailRow(rows, "Суммарно без связи", Dur((int)downSeconds));
                    DetailRow(rows, "Подтверждённые обрывы по пульсу", outages.ToString(Inv));
                    if (downSince.HasValue)
                        DetailRow(rows, "Серия неуспешных проб с", TimeOf(downSince.Value));
                    return;
                case "speed":
                    if (speed.HasValue)
                    {
                        DetailRow(rows, "Скорость загрузки в последнем тесте", Number(speed.Value.Value) + " Мбит/с");
                        DetailRow(rows, "Измерено", TimeOf(speed.Value.Key));
                    }
                    else
                        DetailNote(rows, "Замеров скорости в этом сеансе пока нет.");
                    return;
            }

            if (sample == null)
            {
                DetailNote(rows, "Первый полный замер ещё идёт.");
                return;
            }

            switch (id)
            {
                case "status":
                    if (downSince.HasValue && sample.Ts < downSince.Value)
                        DetailRow(rows, "Пульс", "Внешние проверки не проходят. Ожидаем уточнения причины.");
                    DetailRow(rows, "Вердикт полного замера", string.IsNullOrWhiteSpace(sample.VerdictText)
                        ? Verdicts.Text(sample.Verdict) : sample.VerdictText);
                    DetailNote(rows, DiagnosticDetail(sample));
                    if (!string.IsNullOrWhiteSpace(sample.Advice))
                        DetailRow(rows, "Что проверить", sample.Advice);
                    break;
                case "router":
                    DetailRow(rows, "Шлюз", sample.GwIp);
                    DetailRow(rows, "Источник адреса", sample.GwSrc);
                    DetailRow(rows, "Ответ шлюза", Check(sample.GwAlive) + " · " + Ms(sample.GwRtt));
                    ProbeRows(rows, sample, "Gateway", "Проба шлюза");
                    DetailNote(rows, "Шлюз может фильтровать ICMP. Для оценки доступности сверяем ответ с внешними пробами.");
                    break;
                case "tcp":
                    DetailRow(rows, "Успешные подключения к порту 443", sample.TcpOkN + " из 3");
                    DetailRow(rows, "Отклик TCP", Ms(sample.TcpMs));
                    ProbeRows(rows, sample, "Tcp", "TCP");
                    break;
                case "https":
                    DetailRow(rows, "Успешные прямые запросы",
                        sample.HttpsProbed == 0 ? "Нет замера" : $"{sample.HttpsOkN} из {sample.HttpsProbed}");
                    DetailRow(rows, "Время запроса", Ms(sample.HttpMs));
                    ProbeRows(rows, sample, "HttpsByName", "HTTPS по имени");
                    ProbeRows(rows, sample, "HttpsByIp", "HTTPS по IP");
                    break;
                case "dns":
                    DetailRow(rows, "Системное разрешение имён", Check(sample.ResolverOk) + " · " + Ms(sample.ResolverMs));
                    DetailRow(rows, "Настроенный DNS", sample.DnsSysIp);
                    ProbeRows(rows, sample, "SystemDns", "Системный резолвер");
                    ProbeRows(rows, sample, "ConfiguredDns", "Настроенный DNS");
                    ProbeRows(rows, sample, "RouterDns", "DNS шлюза");
                    ProbeRows(rows, sample, "PublicDns", "Публичный DNS");
                    break;
                case "ip":
                    DetailRow(rows, "Внешний IP", sample.EgressIp);
                    DetailRow(rows, "Точка входа", sample.Colo);
                    if (!string.IsNullOrWhiteSpace(sample.Warp))
                        DetailRow(rows, "Cloudflare WARP", sample.Warp);
                    break;
                case "vpn":
                    DetailRow(rows, "VPN", sample.VpnActive ? "Обнаружен" : "Не обнаружен");
                    DetailRow(rows, "Контрольная цель", sample.ControlTarget);
                    DetailRow(rows, "Интерфейс контрольного маршрута", sample.ExitIf);
                    DetailRow(rows, "Контрольный маршрут через туннель", sample.VpnTunnel ? "Да" : "Нет");
                    if (!string.IsNullOrWhiteSpace(sample.VpnName))
                        DetailRow(rows, "VPN-интерфейс", sample.VpnName);
                    if (sample.VpnTunnel)
                    {
                        DetailRow(rows, "Шлюз туннеля", sample.TunGwIp);
                        DetailRow(rows, "Ответ шлюза туннеля", Check(sample.TunGwOk) + " · " + Ms(sample.TunGwRtt));
                    }
                    break;
                case "link":
                    DetailRow(rows, "Интерфейс", sample.Iface);
                    DetailRow(rows, "Тип", sample.IfaceType);
                    DetailRow(rows, "Локальный IP", sample.LocalIp);
                    DetailRow(rows, "Состояние", sample.PhysUp ? "Подключён" : "Отключён");
                    if (!string.IsNullOrWhiteSpace(sample.WifiSsid))
                        DetailRow(rows, "Wi-Fi", sample.WifiSsid + " · сигнал " + Pct(sample.WifiSignal));
                    if (sample.LinkMbps.HasValue)
                        DetailRow(rows, "Скорость канала интерфейса", Number(sample.LinkMbps) + " Мбит/с");
                    break;
                case "icmp":
                    DetailRow(rows, "Влияние на оценку связи", sample.IcmpTrusted ? "Учитывается" : "Не учитывается");
                    DetailRow(rows, "Внешний отклик ICMP", Ms(sample.InetRtt));
                    ProbeRows(rows, sample, "Icmp", "ICMP");
                    break;
                case "proxy":
                    if (sample.Ipv6Only) DetailNote(rows, "В режиме «Только IPv6» проверяется прямой маршрут. Явный прокси не используется.");
                    DetailRow(rows, "Настройка прокси", sample.ProxyEnabled ? "Обнаружена" : "Не обнаружена");
                    if (sample.ProxyEnabled)
                        DetailRow(rows, "Источник", sample.ProxySource);
                    ProbeRows(rows, sample, "Proxy", "HTTPS через прокси");
                    break;
                case "mtu":
                    DetailRow(rows, "MTU на измеренном пути", sample.Mtu > 0 ? sample.Mtu + " байт" : "Нет замера");
                    DetailRow(rows, "Контрольная цель", sample.ControlTarget);
                    DetailNote(rows, "MTU показывает максимальный размер пакета без фрагментации на этом пути.");
                    break;
            }
            DetailRow(rows, "Полный замер", TimeOf(sample.Ts));
        }

        static void ProbeRows(StackPanel rows, Sample sample, string key, string label)
        {
            if (sample.ProbeResults is not { ValueKind: JsonValueKind.Object } result
                || !result.TryGetProperty(key, out var group))
                return;
            if (group.ValueKind == JsonValueKind.Array)
                foreach (var item in group.EnumerateArray())
                    ProbeRow(rows, item, label);
            else
                ProbeRow(rows, group, label);
        }

        static void ProbeRow(StackPanel rows, JsonElement probe, string label)
        {
            if (probe.ValueKind != JsonValueKind.Object)
                return;
            string Field(string name) => probe.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : "";
            string target = Field("Target");
            string error = Field("Error");
            bool? ok = probe.TryGetProperty("Ok", out var success) ? success.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            } : null;
            var parts = new List<string> { ok == true ? "Успешно" : ok == false ? "Проба не прошла" : "Нет результата" };
            if (probe.TryGetProperty("Status", out var status) && status.ValueKind == JsonValueKind.Number)
                parts.Add("HTTP " + status.GetInt32().ToString(Inv));
            if (probe.TryGetProperty("Ms", out var delay) && delay.ValueKind == JsonValueKind.Number)
                parts.Add(Ms(delay.GetDouble()));
            if (!string.IsNullOrWhiteSpace(error))
                parts.Add(error);
            DetailRow(rows, string.IsNullOrWhiteSpace(target) ? label : label + " · " + target, string.Join(" · ", parts));
        }
    }
}
