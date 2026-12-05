using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace WtfNetWatch
{
    [SupportedOSPlatform("linux")]
    static class LinuxUpdate
    {
        const string Launcher = "/usr/lib/wtf-netwatch/WTF-NetWatch";
        const string Pkexec = "/usr/bin/pkexec";
        const string AptGet = "/usr/bin/apt-get";
        const string DpkgQuery = "/usr/bin/dpkg-query";
        const string Pacman = "/usr/bin/pacman";
        static readonly SemaphoreSlim Gate = new(1, 1);

        static string FindManager(UpdateRelease release)
        {
            // A standalone build can download packages without creating a second installation.
            if (release?.CanInstall != true || release.AssetName == null
                || Environment.ProcessPath != Launcher || !File.Exists(Pkexec))
                return null;
            if (release.AssetName.EndsWith(".deb", StringComparison.Ordinal) && File.Exists(AptGet) && File.Exists(DpkgQuery))
                return AptGet;
            if (release.AssetName.EndsWith(".pkg.tar.zst", StringComparison.Ordinal) && File.Exists(Pacman))
                return Pacman;
            return null;
        }

        internal static bool CanInstall(UpdateRelease release) => FindManager(release) != null;

        internal static async Task<string> InstallAsync(UpdateRelease release, IProgress<double> progress,
            IProgress<string> state, IProgress<bool> transactionStarted, CancellationToken token)
        {
            if (!await Gate.WaitAsync(0, token).ConfigureAwait(false))
                throw new UpdateException("Другое обновление уже готовится.");

            string directory = null;
            string package = null;
            bool keepPackage = false;
            try
            {
                var latest = await UpdateService.CheckAsync(token).ConfigureAwait(false);
                if (latest?.CanInstall != true || latest != release)
                    throw new UpdateException("Релиз изменился. Проверьте обновления ещё раз.");

                string manager = FindManager(latest);
                if (manager != null)
                    await CheckInstalledAsync(manager, latest.Version, token).ConfigureAwait(false);

                // mkdtemp creates the directory with mode 0700, independently of umask.
                directory = Directory.CreateTempSubdirectory("netwatch-update-").FullName;
                package = Path.Combine(directory, latest.AssetName);
                await UpdateService.DownloadAsync(latest, package, progress, token).ConfigureAwait(false);
                File.SetUnixFileMode(package, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                token.ThrowIfCancellationRequested();
                if (manager == null)
                {
                    keepPackage = true;
                    return package;
                }

                await CheckInstalledAsync(manager, latest.Version, token).ConfigureAwait(false);
                await UpdateService.CheckHashAsync(package, latest, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                int? result = await RunManagerAsync(manager, package, state, transactionStarted).ConfigureAwait(false);
                if (result == null || result == 127)
                {
                    keepPackage = true;
                    return package;
                }
                if (result == 126) throw new UpdateException("Подтверждение установки отменено.");
                if (result != 0)
                    throw new UpdateException($"Системный пакетный менеджер завершил установку с кодом {result}. Повторите после проверки пакетного менеджера.");

                state?.Report("Пакет установлен. NetWatch перезапускается…");
                StartRestart();
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new UpdateException("Не удалось подготовить пакет. Проверьте доступ к временному каталогу и свободное место.");
            }
            finally
            {
                if (!keepPackage && directory != null)
                {
                    try
                    {
                        if (package != null) File.Delete(package);
                        Directory.Delete(directory);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                Gate.Release();
            }
        }

        static async Task CheckInstalledAsync(string manager, Version candidate, CancellationToken token)
        {
            string installed;
            if (manager == Pacman)
            {
                const string prefix = "wtf-netwatch ";
                var query = await QueryAsync(Pacman, token, "--query", "--", "wtf-netwatch").ConfigureAwait(false);
                if (query == null || !query.StartsWith(prefix, StringComparison.Ordinal))
                {
                    var aur = await QueryAsync(Pacman, token, "--query", "--", "wtf-netwatch-bin").ConfigureAwait(false);
                    if (aur != null) throw new UpdateException("NetWatch установлен из AUR. Обновите его через ваш AUR-помощник, например yay -Syu wtf-netwatch-bin.");
                    throw new UpdateException("Pacman не подтвердил установленный пакет NetWatch.");
                }
                installed = query[prefix.Length..];
            }
            else
            {
                const string prefix = "install ok installed ";
                var query = await QueryAsync(DpkgQuery, token, "--show", "--showformat=${Status} ${Version}", "--", "wtf-netwatch").ConfigureAwait(false);
                if (query == null || !query.StartsWith(prefix, StringComparison.Ordinal))
                    throw new UpdateException("Dpkg не подтвердил установленный пакет NetWatch.");
                installed = query[prefix.Length..];
            }

            int release = installed.IndexOf('-');
            var version = UpdateService.ParseVersion(release >= 0 ? installed[..release] : installed);
            if (version == null)
                throw new UpdateException("Системный пакет имеет нестандартную версию. Обновите его через пакетный менеджер.");
            if (candidate <= version)
                throw new UpdateException("Пакетный менеджер уже установил такую же или более новую версию. Перезапустите NetWatch.");
        }

        static async Task<string> QueryAsync(string executable, CancellationToken token, params string[] arguments)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var start = CreateProcess(executable, arguments);
                using var process = Process.Start(start);
                if (process == null) return null;
                try
                {
                    var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                    var error = process.StandardError.ReadToEndAsync(timeout.Token);
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                    await error.ConfigureAwait(false);
                    string result = await output.ConfigureAwait(false);
                    return process.ExitCode == 0 ? result.Trim() : null;
                }
                catch (OperationCanceledException)
                {
                    // This is only an unprivileged version query. The installation process
                    // has its own lifecycle and is never terminated by token cancellation.
                    try { if (!process.HasExited) process.Kill(); }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
                    throw;
                }
            }
            catch (Win32Exception) { return null; }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new UpdateException("Пакетный менеджер не ответил вовремя. Повторите установку позже.");
            }
        }

        static async Task<int?> RunManagerAsync(string manager, string package, IProgress<string> state,
            IProgress<bool> transactionStarted)
        {
            var start = manager == Pacman
                ? CreateProcess(Pkexec, "--disable-internal-agent", manager, "--noconfirm", "--upgrade", "--", package)
                : CreateProcess(Pkexec, "--disable-internal-agent", manager, "--yes", "--no-remove", "install", "--", package);
            start.RedirectStandardInput = true;
            Process launched;
            try { launched = Process.Start(start); }
            catch (Win32Exception) { return null; }
            using var process = launched;
            if (process == null) return null;

            // Authorization and the package transaction are owned by the system. UI cancellation
            // may stop preparation, but it must never interrupt a running package manager.
            transactionStarted?.Report(true);
            state?.Report("Подтвердите установку в системном диалоге.");
            process.StandardInput.Close();
            long lastReport = 0;
            void Report(object _, DataReceivedEventArgs entry)
            {
                if (state == null || string.IsNullOrWhiteSpace(entry.Data)) return;
                var now = Stopwatch.GetTimestamp();
                var last = Interlocked.Read(ref lastReport);
                if (last == 0 || Stopwatch.GetElapsedTime(last, now) >= TimeSpan.FromMilliseconds(350))
                {
                    Interlocked.Exchange(ref lastReport, now);
                    string message = FormatProgress(entry.Data);
                    if (message.Length > 0) state.Report(message);
                }
            }
            process.OutputDataReceived += Report;
            process.ErrorDataReceived += Report;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }

        static string FormatProgress(string line)
        {
            line = Regex.Replace(line, @"\x1b\[[0-?]*[ -/]*[@-~]", "");
            var text = new StringBuilder(Math.Min(line.Length, 180));
            foreach (char character in line)
            {
                if (!char.IsControl(character)) text.Append(character);
                if (text.Length >= 180) break;
            }
            return text.ToString().Trim();
        }

        static ProcessStartInfo CreateProcess(string executable, params string[] arguments)
        {
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = "/",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            return start;
        }

        static void StartRestart()
        {
            try
            {
                using var current = Process.GetCurrentProcess();
                var start = new ProcessStartInfo(Launcher) { WorkingDirectory = "/", UseShellExecute = false };
                start.ArgumentList.Add("--restart-after-update");
                start.ArgumentList.Add(current.Id.ToString(CultureInfo.InvariantCulture));
                start.ArgumentList.Add(current.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
                start.ArgumentList.Add("--show");
                using var restarted = Process.Start(start);
                if (restarted != null) return;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
            throw new UpdateException("Пакет установлен, но NetWatch не смог перезапуститься. Откройте его заново из меню приложений.");
        }

        internal static bool WaitForRestartParent(string parent, string started)
        {
            if (!int.TryParse(parent, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 1
                || !long.TryParse(started, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) || ticks <= 0)
                return false;
            try
            {
                using var previous = Process.GetProcessById(pid);
                return previous.StartTime.ToUniversalTime().Ticks != ticks || previous.WaitForExit(35000);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return true; }
            catch (Win32Exception) { return false; }
        }
    }
}
