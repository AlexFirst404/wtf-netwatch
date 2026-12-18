using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace WtfNetWatch.Ui
{
    public partial class MainWindow
    {
        int settingsSection = -1;
        IDisposable saveHintTimer;

        void SetSettingsSection(int index)
        {
            if (settingsSection == index) return;
            settingsSection = index;
            var sections = new[] { SettingsAppearance, SettingsMonitoring, SettingsNotifications, SettingsFiles, SettingsUpdates };
            for (int i = 0; i < sections.Length; i++)
            {
                sections[i].IsVisible = i == index;
                var button = (Button)SettingsTabs.Children[i];
                Toggle(button, "selected", i == index);
                AutomationProperties.SetItemStatus(button, i == index ? "Текущий раздел" : "");
            }
            SettingsScroll.Offset = default;
        }

        void OnSettingsSection(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: string tag } && int.TryParse(tag, out int index))
                SetSettingsSection(index);
        }

        string SelectedTheme() => CbTheme.SelectedIndex switch
        {
            1 => "light",
            2 => "system",
            _ => "dark"
        };

        void OnThemeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (sender == CbTheme && Application.Current is AvApp app)
                app.RequestedThemeVariant = AvApp.ThemeFor(SelectedTheme());
        }

        void RefreshTheme()
        {
            if (closingForReal) return;
            Refresh();
            if (page == 1) RefreshCharts();
            if (page == 2) RefreshIncidents();
            RefreshChecksTheme();
        }

        void LoadSettingsIntoUi()
        {
            var s = App.Cfg2;
            CbTheme.SelectedIndex = s.Theme switch { "light" => 1, "system" => 2, _ => 0 };
            SwMotion.IsChecked = s.MotionEnabled;
            SwUpdates.IsChecked = s.AutoCheckUpdates;
            SwAutostart.IsChecked = App.IsAutostartOn();
            SwStartMin.IsChecked = s.StartMinimized;
            SwCloseTray.IsChecked = s.CloseToTray;
            SwNotifyOut.IsChecked = s.NotifyOnOutage;
            SwNotifyRec.IsChecked = s.NotifyOnRecover;
            SwNotifyLat.IsChecked = s.NotifyOnLatency;
            SwNotifyVerdict.IsChecked = s.NotifyOnVerdict;
            SwNotifySite.IsChecked = s.NotifyOnSite;
            SwSound.IsChecked = s.SoundOnOutage;
            SwSites.IsChecked = s.SiteCheckEnabled;
            ShowIpMode(s.Ipv6Only);
            SwIpv6.IsChecked = s.Ipv6Enabled;
            NumIpv6.Value = s.Ipv6Minutes;
            Ipv6TargetBox.Text = s.Ipv6Target;
            RefreshIpv6Sources();
            SwSpeed.IsChecked = s.SpeedTestEnabled;
            NumPulse.Value = s.PulseSeconds;
            NumFull.Value = s.FullSeconds;
            NumSiteMin.Value = s.SiteCheckMinutes;
            NumSpeedMin.Value = s.SpeedTestMinutes;
            NumKeep.Value = s.LogKeepDays;
            NumNotifySec.Value = s.NotifySeconds;
            NumAlertLat.Value = s.AlertLatencyMs;
            NumAlertJit.Value = s.AlertJitterMs;
            NumAlertLoss.Value = s.AlertLossPct;
            CbCorner.SelectedIndex = s.NotifyCorner switch { "bl" => 1, "tr" => 2, "tl" => 3, _ => 0 };
            SitesBox.Text = string.Join(Environment.NewLine, s.Sites);
        }

        void OnSave(object sender, RoutedEventArgs e)
        {
            var sites = (SitesBox.Text ?? "")
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            if (sites.Count > 64 || sites.Any(x => !Settings.ValidSite(x)))
            {
                SetSettingsSection(1);
                SitesBox.Focus();
                Flash("Укажите до 64 HTTP(S)-адресов без логина и пароля.");
                return;
            }
            if (!TryIpv6Target(Ipv6TargetBox.Text, out var ipv6Target) || ipv6Target.Length > 2048)
            {
                SetSettingsSection(1);
                Ipv6TargetBox.Focus();
                Flash("Укажите домен, IPv6-адрес или HTTP(S)-ссылку без логина и пароля.");
                return;
            }
            var s = App.Cfg2.Copy();
            s.Ipv6Only = SwIpv6Only.IsChecked == true;
            s.Ipv6Enabled = SwIpv6.IsChecked == true;
            s.Ipv6Minutes = (int)(NumIpv6.Value ?? 5);
            s.Ipv6Source = (ScheduledIpv6Source.SelectedItem as Ipv6Choice)?.Address ?? s.Ipv6Source;
            s.Ipv6Target = ipv6Target;
            s.Theme = SelectedTheme();
            s.MotionEnabled = SwMotion.IsChecked == true;
            s.AutoCheckUpdates = SwUpdates.IsChecked == true;
            s.StartMinimized = SwStartMin.IsChecked == true;
            s.CloseToTray = SwCloseTray.IsChecked == true;
            s.NotifyOnOutage = SwNotifyOut.IsChecked == true;
            s.NotifyOnRecover = SwNotifyRec.IsChecked == true;
            s.NotifyOnLatency = SwNotifyLat.IsChecked == true;
            s.NotifyOnVerdict = SwNotifyVerdict.IsChecked == true;
            s.NotifyOnSite = SwNotifySite.IsChecked == true;
            s.SoundOnOutage = SwSound.IsChecked == true;
            s.SiteCheckEnabled = SwSites.IsChecked == true;
            s.SpeedTestEnabled = SwSpeed.IsChecked == true;
            s.PulseSeconds = (int)(NumPulse.Value ?? 1);
            s.FullSeconds = (int)(NumFull.Value ?? 15);
            s.SiteCheckMinutes = (int)(NumSiteMin.Value ?? 5);
            s.SpeedTestMinutes = (int)(NumSpeedMin.Value ?? 60);
            s.LogKeepDays = (int)(NumKeep.Value ?? 14);
            s.NotifySeconds = (int)(NumNotifySec.Value ?? 5);
            s.AlertLatencyMs = (int)(NumAlertLat.Value ?? 1500);
            s.AlertJitterMs = (int)(NumAlertJit.Value ?? 300);
            s.AlertLossPct = (int)(NumAlertLoss.Value ?? 20);
            s.NotifyCorner = CbCorner.SelectedIndex switch { 1 => "bl", 2 => "tr", 3 => "tl", _ => "br" };
            s.Sites = sites;

            if (!s.TrySave())
            {
                Flash("Не удалось записать файл настроек.");
                return;
            }
            bool autoCheckChanged = App.Cfg2.AutoCheckUpdates != s.AutoCheckUpdates;
            bool sourceChanged = App.Cfg2.Ipv6Source != s.Ipv6Source;
            ApplyNetworkSettings(s);
            if (sourceChanged) RefreshIpv6Sources(resetManual: true);
            s.ApplyToCfg();
            if (autoCheckChanged) ConfigureUpdateTimer();

            bool autostart = SwAutostart.IsChecked == true;
            if (autostart != App.IsAutostartOn()) App.SetAutostart(autostart);
            Flash(autostart == App.IsAutostartOn()
                ? "Сохранено."
                : "Сохранено. Изменить автозапуск не удалось.");
        }

        void Flash(string message)
        {
            SaveHint.Text = message;
            saveHintTimer?.Dispose();
            saveHintTimer = DispatcherTimer.RunOnce(() => SaveHint.Text = "", TimeSpan.FromSeconds(5));
        }
    }
}
