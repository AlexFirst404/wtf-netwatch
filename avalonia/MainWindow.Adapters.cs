using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading.Tasks;
using Avalonia.Controls;

namespace WtfNetWatch.Ui
{
    public partial class MainWindow
    {
        sealed record AdapterChoice(string Id, string Title)
        {
            public override string ToString() => Title;
        }

        static readonly AdapterChoice SystemAdapter = new("", "Системный маршрут");
        readonly Dictionary<string, AdapterHistory> adapterHistories = new(StringComparer.Ordinal);
        AdapterChoice[] adapterChoices = { SystemAdapter };
        string selectedAdapter = "";
        long adapterPollStarted;
        bool adapterPolling, adapterPollFailed, updatingAdapterChoices;

        void InitializeAdapters()
        {
            AdapterBox.ItemsSource = adapterChoices;
            AdapterBox.SelectedItem = SystemAdapter;
            AdapterLinkChart.FixedMax = 1;
            AdapterLinkChart.BinarySeries = true;
            AdapterTrafficChart.Unit = " Мбит/с";
        }

        async void PollAdapters()
        {
            long timestamp = Stopwatch.GetTimestamp();
            if (closingForReal || adapterPolling ||
                (adapterPollStarted != 0 && Stopwatch.GetElapsedTime(adapterPollStarted, timestamp).TotalSeconds < 3))
                return;
            adapterPolling = true;
            adapterPollStarted = timestamp;
            try
            {
                AdapterSnapshot[] snapshots = null;
                try { snapshots = await Task.Run(AdapterSnapshotSource.Read); }
                catch (Exception ex)
                {
                    if (!adapterPollFailed) App.LogCrash(ex);
                }
                if (closingForReal) return;

                adapterPollFailed = snapshots == null;
                DateTime utc = DateTime.UtcNow;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var snapshot in snapshots ?? Array.Empty<AdapterSnapshot>())
                {
                    if (!seen.Add(snapshot.Id)) continue;
                    if (!adapterHistories.TryGetValue(snapshot.Id, out var history))
                        adapterHistories.Add(snapshot.Id, history = new AdapterHistory());
                    history.Record(snapshot, utc, timestamp);
                }
                foreach (var pair in adapterHistories.ToArray())
                {
                    if (seen.Contains(pair.Key)) continue;
                    pair.Value.MarkMissing(utc);
                    if (pair.Key != selectedAdapter && utc - pair.Value.LastSeenUtc > AdapterHistory.Retention)
                        adapterHistories.Remove(pair.Key);
                }
                UpdateAdapterChoices();
                RefreshIpv6Sources();
                if (selectedAdapter.Length == 0) return;
                if (page == 0) RefreshAdapterOverview();
                if (page == 1) RefreshAdapterCharts();
            }
            finally { adapterPolling = false; }
        }

        void UpdateAdapterChoices()
        {
            var choices = adapterHistories.Values
                .OrderBy(x => x.Current == null)
                .ThenBy(x => x.LastKnown.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(x => x.LastKnown.Id, StringComparer.Ordinal)
                .Select(x => new AdapterChoice(x.LastKnown.Id, x.LastKnown.Name +
                    (x.Current != null ? "" : " · недоступен")))
                .Prepend(SystemAdapter).ToArray();
            if (choices.SequenceEqual(adapterChoices)) return;

            updatingAdapterChoices = true;
            try
            {
                adapterChoices = choices;
                AdapterBox.ItemsSource = choices;
                var selected = choices.First(x => x.Id == selectedAdapter);
                AdapterBox.SelectedItem = selected;
                ToolTip.SetTip(AdapterBox, selected.Title);
            }
            finally { updatingAdapterChoices = false; }
        }

        void OnAdapterSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (updatingAdapterChoices || AdapterBox?.SelectedItem is not AdapterChoice choice || choice.Id == selectedAdapter)
                return;
            selectedAdapter = choice.Id;
            ToolTip.SetTip(AdapterBox, choice.Title);
            UpdateAdapterPages();
            PageOverview.Offset = default;
            ChartScroll.Offset = default;
            AdapterChartScroll.Offset = default;
            if (page == 0) Refresh();
            if (page == 1) RefreshCharts();
        }

        void UpdateAdapterPages()
        {
            bool adapter = selectedAdapter.Length > 0;
            AdapterToolbar.IsVisible = page is 0 or 1;
            OverviewIpv6Route.IsVisible = !adapter && page == 0 && App.Cfg2.Ipv6Only;
            OverviewStack.IsVisible = ChartScroll.IsVisible = !adapter;
            AdapterOverview.IsVisible = AdapterChartScroll.IsVisible = adapter;
        }

        void RefreshAdapterOverview()
        {
            if (!adapterHistories.TryGetValue(selectedAdapter, out var history)) return;
            var current = history.Current;
            var known = history.LastKnown;
            AdapterHeading.Text = known.Name;
            AdapterStatus.Text = adapterPollFailed ? "Не удалось получить состояние адаптера" : current?.Status switch
            {
                OperationalStatus.Up => "Линк поднят",
                OperationalStatus.Down or OperationalStatus.LowerLayerDown => "Линк неактивен",
                OperationalStatus.Dormant => "Ожидает подключения",
                OperationalStatus.Testing => "Адаптер выполняет самопроверку",
                OperationalStatus.Unknown => "Состояние линка неизвестно",
                _ => "Адаптер недоступен"
            };
            AdapterStatus.Foreground = Palette.B(current?.Status == OperationalStatus.Up ? Palette.Ok : Palette.Muted);

            string type = known.Type switch
            {
                NetworkInterfaceType.Ethernet or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT
                    or NetworkInterfaceType.GigabitEthernet => "Ethernet",
                NetworkInterfaceType.Wireless80211 => "Wi-Fi",
                NetworkInterfaceType.Tunnel => "Туннель",
                NetworkInterfaceType.Ppp => "PPP",
                NetworkInterfaceType.Loopback => "Петлевой интерфейс",
                _ => ""
            };
            string description = known.Description != known.Name ? known.Description : "";
            string link = current?.LinkBitsPerSecond is long bps
                ? "Скорость линка " + (bps / 1_000_000d).ToString("0.##") + " Мбит/с"
                : "";
            AdapterDetails.Text = string.Join(" · ", new[] { type, description, link }
                .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());
            AdapterDetails.IsVisible = AdapterDetails.Text.Length > 0;
            AdapterAddresses.IsVisible = AdapterGateways.IsVisible = AdapterTraffic.IsVisible = current != null;
            if (current == null) return;
            bool v6 = App.Cfg2.Ipv6Only;
            var addresses = v6 ? current.Addresses.Where(NativeIpv6).ToArray() : current.Addresses;
            var gateways = v6 ? current.Gateways.Where(NativeIpv6).ToArray() : current.Gateways;
            AdapterAddresses.Text = (v6 ? "IPv6-адреса · " : "IP-адреса · ") + (addresses.Length == 0 ? "не назначены" : string.Join(", ", addresses));
            AdapterGateways.Text = (v6 ? "Шлюзы IPv6 · " : "Шлюзы · ") + (gateways.Length == 0 ? "не указаны" : string.Join(", ", gateways));
            AdapterTraffic.Text = current.ReceivedBytes == null && current.SentBytes == null
                ? "Счётчики трафика адаптера недоступны"
                : (v6 ? "Весь трафик адаптера · ↓ " : "Трафик сейчас · ↓ ") + AdapterRate(history.Latest.DownloadMbps) +
                  "   ↑ " + AdapterRate(history.Latest.UploadMbps);
        }

        static string AdapterRate(double? mbps) => mbps.HasValue ? mbps.Value.ToString("0.###") + " Мбит/с" : "—";

        void RefreshAdapterCharts()
        {
            if (!adapterHistories.TryGetValue(selectedAdapter, out var history)) return;
            int range = RangeMinutes();
            DateTime from = range > 0 ? DateTime.UtcNow.AddMinutes(-range) : DateTime.MinValue;
            var receive = new Ser("Входящий", Palette.Ok, true);
            var send = new Ser("Исходящий", Palette.Accent);
            var link = new Ser("Линк", Palette.Accent);
            var labels = new List<string>();
            foreach (var reading in history.Readings)
            {
                if (reading.Utc < from) continue;
                receive.Values.Add(reading.DownloadMbps);
                send.Values.Add(reading.UploadMbps);
                link.Values.Add(reading.Link);
                labels.Add(reading.Utc.ToLocalTime().ToString("HH:mm:ss", Inv));
            }
            AdapterTrafficChart.Update(new List<Ser> { receive, send }, labels);
            AdapterLinkChart.Update(new List<Ser> { link }, labels);
        }
    }
}
