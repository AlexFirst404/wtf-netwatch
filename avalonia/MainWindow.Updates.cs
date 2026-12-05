using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace WtfNetWatch.Ui
{
    public partial class MainWindow
    {
        DispatcherTimer updateTimer;
        CancellationTokenSource updateRequest;
        UpdateRelease availableUpdate;
        string downloadedPackage;

        void InitializeUpdates()
        {
            InstalledVersion.Text = "Установлена версия " + App.Version;
            UpdateStatus.Text = "Источник обновлений — GitHub Releases.";
            ToolTip.SetTip(NavUpdate, "Обновление NetWatch");
            AutomationProperties.SetName(NavUpdate, "Открыть обновления");
            ConfigureUpdateTimer();
        }

        void ConfigureUpdateTimer()
        {
            updateTimer?.Stop();
            if (!App.Cfg2.AutoCheckUpdates || AvApp.ShotDir != null || AvApp.LayoutTestFile != null) return;
            if (updateTimer == null)
            {
                updateTimer = new DispatcherTimer();
                updateTimer.Tick += async (_, __) =>
                {
                    updateTimer.Interval = TimeSpan.FromHours(6);
                    await CheckUpdatesAsync(background: true);
                };
            }
            updateTimer.Interval = TimeSpan.FromSeconds(15);
            updateTimer.Start();
        }

        void StopUpdates()
        {
            updateTimer?.Stop();
            updateRequest?.Cancel();
        }

        void OnOpenUpdates(object sender, RoutedEventArgs e)
        {
            Go(4, NavUpdate.IsPointerOver && App.Cfg2.MotionEnabled);
            SetSettingsSection(4);
        }

        async void OnCheckUpdate(object sender, RoutedEventArgs e) => await CheckUpdatesAsync();
        void OnCancelUpdate(object sender, RoutedEventArgs e)
        {
            BtnCancelUpdate.IsEnabled = false;
            updateRequest?.Cancel();
        }
        void OnReleasePage(object sender, RoutedEventArgs e)
        {
            if (availableUpdate != null) App.OpenUrl(availableUpdate.PageUrl);
        }
        void OnShowPackage(object sender, RoutedEventArgs e)
        {
            if (File.Exists(downloadedPackage)) App.OpenFolder(Path.GetDirectoryName(downloadedPackage));
            else
            {
                downloadedPackage = null;
                BtnShowPackage.IsVisible = false;
                UpdateStatus.Text = "Пакет перемещён или удалён. Его можно скачать ещё раз.";
            }
        }

        async Task CheckUpdatesAsync(bool background = false)
        {
            if (updateRequest != null || closingForReal) return;
            using var request = new CancellationTokenSource();
            updateRequest = request;
            UpdateStatus.Text = "Проверка релизов GitHub…";
            UpdateControls(busy: true);
            try
            {
                var previousVersion = availableUpdate?.Version;
                availableUpdate = await UpdateService.CheckAsync(request.Token);
                var release = availableUpdate;
                if (release?.Version != previousVersion) downloadedPackage = null;
                if (release == null)
                    UpdateStatus.Text = "Новых стабильных версий нет.";
                else if (release.CanInstall)
                    UpdateStatus.Text = OperatingSystem.IsLinux()
                        ? UpdateService.CanInstallLinux(release)
                            ? $"Доступна версия {release.Version}. Установку нужно подтвердить в системном диалоге."
                            : $"Доступна версия {release.Version}. Пакет можно скачать и установить через пакетный менеджер."
                        : $"Доступна версия {release.Version}. NetWatch сохранит настройки и перезапустится после установки.";
                else
                {
                    string package = release.AssetName == null
                        ? release.PlatformDescription
                        : OperatingSystem.IsLinux()
                            ? $"Пакет {release.AssetName}. Установите его через пакетный менеджер."
                            : $"Файл {release.AssetName}. Скачайте его со страницы релиза.";
                    UpdateStatus.Text = $"Доступна версия {release.Version}. {package}";
                }
                if (background && App.Cfg2.AutoCheckUpdates && !closingForReal
                    && release != null && release.Version != previousVersion)
                    Toast.Show("Доступна NetWatch " + release.Version, "Подробности в разделе «Настройки → Обновления».", 0);
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested)
            {
                UpdateStatus.Text = "Проверка отменена.";
            }
            catch (UpdateException ex) { UpdateStatus.Text = ex.Message; }
            catch (Exception ex)
            {
                App.LogCrash(ex);
                UpdateStatus.Text = "Не удалось проверить обновления.";
            }
            finally
            {
                updateRequest = null;
                if (!closingForReal) UpdateControls();
            }
        }

        async void OnInstallUpdate(object sender, RoutedEventArgs e)
        {
            if (updateRequest != null || closingForReal || availableUpdate?.CanInstall != true) return;
            using var request = new CancellationTokenSource();
            updateRequest = request;
            UpdateStatus.Text = "Загрузка и проверка обновления…";
            UpdateControls(busy: true, downloading: true);
            var progress = new Progress<double>(value =>
            {
                if (updateRequest == request) UpdateProgress.Value = Math.Clamp(value, 0, 1);
            });
            try
            {
                if (OperatingSystem.IsLinux())
                {
                    var state = new Progress<string>(message =>
                    {
                        if (updateRequest == request) UpdateStatus.Text = message;
                    });
                    var transaction = new Progress<bool>(started =>
                    {
                        if (updateRequest != request || !started) return;
                        BtnCancelUpdate.IsVisible = false;
                        UpdateProgress.IsIndeterminate = true;
                    });
                    downloadedPackage = await UpdateService.InstallLinuxAsync(availableUpdate, progress, state, transaction, request.Token);
                    if (downloadedPackage != null)
                    {
                        UpdateStatus.Text = $"Пакет {Path.GetFileName(downloadedPackage)} скачан и проверен. Откройте папку для установки.";
                        return;
                    }
                }
                else
                    await UpdateService.PrepareInstallAsync(availableUpdate, progress, request.Token);
                UpdateStatus.Text = "Перезапуск NetWatch…";
                PrepareShutdown();
                Close();
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested)
            {
                UpdateStatus.Text = "Загрузка отменена.";
            }
            catch (UpdateException ex) { UpdateStatus.Text = ex.Message; }
            catch (Exception ex)
            {
                App.LogCrash(ex);
                UpdateStatus.Text = "Не удалось подготовить обновление.";
            }
            finally
            {
                updateRequest = null;
                if (!closingForReal) UpdateControls();
            }
        }

        void UpdateControls(bool busy = false, bool downloading = false)
        {
            BtnCheckUpdate.IsEnabled = !busy;
            BtnInstallUpdate.IsEnabled = !busy;
            BtnInstallUpdate.IsVisible = availableUpdate?.CanInstall == true;
            BtnInstallUpdate.Content = OperatingSystem.IsLinux() && !UpdateService.CanInstallLinux(availableUpdate)
                ? "Скачать пакет"
                : "Установить и перезапустить";
            BtnOpenRelease.IsVisible = availableUpdate != null;
            BtnShowPackage.IsVisible = !busy && downloadedPackage != null;
            BtnCancelUpdate.IsVisible = downloading;
            BtnCancelUpdate.IsEnabled = downloading;
            NavUpdate.IsVisible = availableUpdate != null;
            UpdateProgress.Value = 0;
            UpdateProgress.IsIndeterminate = busy && !downloading;
            UpdateProgress.IsVisible = busy;
        }
    }
}
