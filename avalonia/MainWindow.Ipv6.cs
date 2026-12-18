using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace WtfNetWatch.Ui
{
    public partial class MainWindow
    {
        sealed record Ipv6Choice(string Address, string Title, bool InBatch = false)
        {
            public override string ToString() => Title;
        }

        sealed record Ipv6Result(bool Ok, string Report);

        Ipv6Choice[] ipv6Choices = Array.Empty<Ipv6Choice>();

        void ShowIpMode(bool ipv6Only)
        {
            OverviewIpv6Only.IsChecked = SwIpv6Only.IsChecked = ipv6Only;
            ChecksHeading.Text = ipv6Only ? "Проверка по адресу · только IPv6" : "Проверка по адресу";
        }

        void OnOverviewIpv6Only(object sender, RoutedEventArgs e)
        {
            var next = App.Cfg2.Copy();
            next.Ipv6Only = OverviewIpv6Only.IsChecked == true;
            if (!next.TrySave())
            {
                OverviewIpv6Only.IsChecked = App.Cfg2.Ipv6Only;
                Toast.Show("Режим не изменён", "Не удалось записать файл настроек.", 2);
                return;
            }
            ApplyNetworkSettings(next);
            Refresh();
            if (page == 1) RefreshCharts();
        }

        void ApplyNetworkSettings(Settings next)
        {
            bool changed = App.Cfg2.Ipv6Only != next.Ipv6Only;
            lock (Store.Lock)
            {
                App.Cfg2 = next;
                if (changed) Store.BeginNetworkMode(DateTime.Now);
            }
            if (!changed) return;
            ShowIpMode(next.Ipv6Only);
            CancelCheck();
            SetToolResult(null);
            ClearModeResults();
            RefreshCheckTarget();
            RefreshNodes();
            RefreshSites();
            Collector.RefreshConfiguration();
        }

        void ClearModeResults()
        {
            ToolActivity.IsVisible = SiteActivity.IsVisible = CheckAddressError.IsVisible = false;
            SpeedResult.IsVisible = SpeedVerdict.IsVisible = SpeedActions.IsVisible = false;
            StabVerdict.IsVisible = StabAdvice.IsVisible = StabChart.IsVisible = false;
            StabStats.Children.Clear();
            checkedStability = null;
            checkedSpeed = null;
        }

        static bool NativeIpv6(string value) => TryNativeIpv6(value, out _);

        static bool TryNativeIpv6(string value, out IPAddress address) =>
            IPAddress.TryParse(value, out address) && address.AddressFamily == AddressFamily.InterNetworkV6
            && !address.IsIPv4MappedToIPv6 && !address.IsIPv6Multicast && !address.Equals(IPAddress.IPv6Any);

        static bool TryIpv6Target(string value, out string target)
        {
            target = null;
            if (!TryCheckAddress(value, out var host, out var url)) return false;
            if (IPAddress.TryParse(host, out var ip))
            {
                if (ip.AddressFamily != AddressFamily.InterNetworkV6 || ip.IsIPv4MappedToIPv6 ||
                    ip.IsIPv6Multicast || ip.Equals(IPAddress.IPv6Any)) return false;
                // System.Uri.AbsoluteUri drops the interface index of a scoped IPv6 literal.
                if (ip.ScopeId != 0)
                {
                    target = value.Trim();
                    return true;
                }
            }
            target = url?.AbsoluteUri;
            return target != null;
        }

        void RefreshIpv6Sources(bool resetManual = false)
        {
            var available = new List<Ipv6Choice>();
            foreach (var history in adapterHistories.Values)
            {
                var adapter = history.Current;
                if (adapter == null) continue;
                foreach (string address in adapter.Addresses)
                {
                    if (!TryNativeIpv6(address, out var ip)) continue;
                    bool batch = adapter.Status == OperationalStatus.Up && adapter.Type != NetworkInterfaceType.Loopback
                        && !ip.IsIPv6LinkLocal && !IPAddress.IsLoopback(ip);
                    available.Add(new Ipv6Choice(address, address + " · " + adapter.Name, batch));
                }
            }
            var sources = available.OrderByDescending(c => c.InBatch).ThenBy(c => c.Address, StringComparer.Ordinal)
                .DistinctBy(c => c.Address).ToList();
            int count = sources.Count(c => c.InBatch);
            sources.Insert(0, new Ipv6Choice("all", $"Все активные · {count}"));
            sources.Insert(1, new Ipv6Choice("", "Автоматически · выбор ОС"));
            string manual = resetManual ? App.Cfg2.Ipv6Source :
                (Ipv6SourceBox.SelectedItem as Ipv6Choice)?.Address ?? App.Cfg2.Ipv6Source;
            string scheduled = (ScheduledIpv6Source.SelectedItem as Ipv6Choice)?.Address ?? App.Cfg2.Ipv6Source;
            foreach (string address in new[] { manual, scheduled })
                if (!sources.Any(c => c.Address == address))
                    sources.Add(new Ipv6Choice(address, address + " · недоступен"));

            if (resetManual || !sources.SequenceEqual(ipv6Choices))
            {
                ipv6Choices = sources.ToArray();
                Ipv6SourceBox.ItemsSource = ScheduledIpv6Source.ItemsSource = ipv6Choices;
                Ipv6SourceBox.SelectedItem = ipv6Choices.First(c => c.Address == manual);
                ScheduledIpv6Source.SelectedItem = ipv6Choices.First(c => c.Address == scheduled);
                if (page == 3) RefreshIpv6Hint();
            }
            lock (Store.Lock) BtnIpv6History.IsVisible = Store.LastScheduledIpv6 != null;
        }

        void OnIpv6ChoiceChanged(object sender, SelectionChangedEventArgs e)
        {
            if (sender is ComboBox { SelectedItem: Ipv6Choice selected } box)
                ToolTip.SetTip(box, selected.Title);
        }

        void RefreshIpv6Hint()
        {
            if (Ipv6Hint == null) return;
            string destination = string.IsNullOrWhiteSpace(UrlBox.Text)
                ? TryCheckAddress(App.Cfg2.Ipv6Target, out var host, out _) ? "Цель по умолчанию — " + host + "." : "Укажите цель выше."
                : "Цель из поля выше.";
            Ipv6Hint.Text = destination + (ipv6Choices.Any(c => c.InBatch)
                ? " Выберите исходный адрес или сравните все активные адреса по очереди."
                : " Нет адресов для групповой проверки. Локальный адрес можно выбрать отдельно.");
        }

        void OnIpv6Settings(object sender, RoutedEventArgs e)
        {
            Go(4, App.Cfg2.MotionEnabled);
            SetSettingsSection(1);
            SettingsScroll.Offset = default;
        }

        void OnShowScheduledIpv6(object sender, RoutedEventArgs e)
        {
            if (toolRunning) return;
            ToolActivity.IsVisible = false;
            string report;
            lock (Store.Lock) report = Store.LastScheduledIpv6;
            SetToolResult(report);
        }

        void OnCheckIpv6(object sender, RoutedEventArgs e)
        {
            if (toolRunning) { TryBeginTool(BtnIpv6, ""); return; }
            string input = string.IsNullOrWhiteSpace(UrlBox.Text) ? App.Cfg2.Ipv6Target : UrlBox.Text;
            if (!TryIpv6Target(input, out string target) || target.Length > 4096)
            {
                ShowCheckAddressError("Для IPv6 укажите домен, IPv6-адрес или HTTP(S)-ссылку без логина и пароля.");
                return;
            }
            if (Ipv6SourceBox.SelectedItem is not Ipv6Choice selected) return;
            var sources = selected.Address == "all" ? ipv6Choices.Where(c => c.InBatch).ToArray() : new[] { selected };
            if (sources.Length == 0)
            {
                ToolActivity.IsVisible = false;
                SetToolResult(adapterPollFailed ? "Не удалось получить список IPv6-адресов." :
                    "Нет активных IPv6-адресов для групповой проверки. Адреса fe80:: и ::1 можно выбрать по отдельности.");
                return;
            }
            if (!TryBeginTool(BtnIpv6, "Проверяю подключение по IPv6…")) return;
            RunTool(() =>
            {
                var reports = new List<string>();
                int ok = 0;
                foreach (var source in sources)
                {
                    if (toolCancelRequested) break;
                    int index = reports.Count;
                    PostTool(() => SetProbeProgress(index, sources.Length, "IPv6 · " + source.Title));
                    var result = NativeBridge.Tool<Ipv6Result>("ipv6", new { target, source = source.Address },
                        cancellationRequested: () => toolCancelRequested);
                    if (result.Ok) ok++;
                    reports.Add(result.Report);
                    string report = $"IPv6 · {DateTimeOffset.Now:dd.MM.yyyy HH:mm:ss zzz} · проверено {reports.Count} из {sources.Length} · успешно {ok}\n\n"
                        + string.Join("\n\n", reports);
                    lock (Store.Lock) Store.LastManualIpv6 = report;
                    Out(report);
                }
            });
        }
    }
}
