using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WtfNetWatch
{
    static class WindowsUpdate
    {
        const string Prefix = ".netwatch-update-";
        const string UpdateLock = "WtfNetWatch_Update";
        const string HelperFile = "helper.exe";
        const string CandidateFile = "candidate.exe";
        const string BackupFile = "previous.exe";
        const string JobFile = "job.json";
        const string FailureFile = "update-error.txt";
        internal const string InstanceLock = "WtfNetWatch_Single";
        static readonly SemaphoreSlim Gate = new(1, 1);
        sealed record Job(int Pid, long StartedAt, string Target, string TaggedVersion, string Digest);

        [UnconditionalSuppressMessage("SingleFile", "IL3000",
            Justification = "An empty assembly location identifies a bundle that can be replaced without updating sibling DLLs.")]
        internal static bool CanInstall()
        {
            // The releases ship a single-file bundle. A framework-dependent build has sibling DLLs.
            if (!OperatingSystem.IsWindows()
                || RuntimeInformation.ProcessArchitecture != Architecture.X64
                || RuntimeInformation.OSArchitecture != Architecture.X64
                || !string.IsNullOrEmpty(typeof(WindowsUpdate).Assembly.Location)
                || Environment.ProcessPath is not string executable
                || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(Cfg.BaseDir)
                || !string.Equals(Path.GetDirectoryName(executable), Cfg.BaseDir, StringComparison.OrdinalIgnoreCase))
                return false;

            try
            {
                return (File.GetAttributes(executable) & FileAttributes.ReadOnly) == 0
                    && !WithinSystemDirectory(Environment.SpecialFolder.ProgramFiles)
                    && !WithinSystemDirectory(Environment.SpecialFolder.ProgramFilesX86)
                    && !WithinSystemDirectory(Environment.SpecialFolder.Windows);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        static bool WithinSystemDirectory(Environment.SpecialFolder folder)
        {
            string path = Environment.GetFolderPath(folder);
            if (string.IsNullOrEmpty(path)) return false;
            string relative = Path.GetRelativePath(path, Cfg.BaseDir);
            return !Path.IsPathRooted(relative) && relative != ".."
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }

        internal static async Task StageAsync(UpdateRelease release, IProgress<double> progress, CancellationToken token)
        {
            if (!OperatingSystem.IsWindows() || !CanInstall() || release?.CanInstall != true)
                throw new UpdateException("Эта сборка обновляется вручную со страницы релиза.");
            await StageWindowsAsync(release, progress, token).ConfigureAwait(false);
        }

        [SupportedOSPlatform("windows")]
        static async Task StageWindowsAsync(UpdateRelease release, IProgress<double> progress, CancellationToken token)
        {
            if (!await Gate.WaitAsync(0, token).ConfigureAwait(false))
                throw new UpdateException("Другое обновление уже готовится.");
            string directory = null;
            bool armed = false;
            try
            {
                if (InstallationPending(null))
                    throw new UpdateException("Другое обновление уже подготовлено. Завершите перезапуск.");
                var latest = await UpdateService.CheckAsync(token).ConfigureAwait(false);
                if (latest?.CanInstall != true || latest != release)
                    throw new UpdateException("Релиз изменился. Проверьте обновления ещё раз.");

                string executable = Environment.ProcessPath;
                string id = Guid.NewGuid().ToString("N");
                directory = Path.Combine(Cfg.BaseDir, Prefix + id);
                Directory.CreateDirectory(directory);

                string candidate = Path.Combine(directory, CandidateFile);
                await UpdateService.DownloadAsync(release, candidate, progress, token).ConfigureAwait(false);
                VerifyExecutable(candidate, release.Version);
                token.ThrowIfCancellationRequested();

                string helper = Path.Combine(directory, HelperFile);
                File.Copy(executable, helper);
                using var current = Process.GetCurrentProcess();
                var job = new Job(current.Id, current.StartTime.ToUniversalTime().Ticks,
                    Path.GetFileName(executable), release.Tag, release.Digest);
                await File.WriteAllTextAsync(Path.Combine(directory, JobFile), JsonSerializer.Serialize(job), token).ConfigureAwait(false);

                using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(id, "ready"));
                using var cancel = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(id, "cancel"));
                using var process = Launch(helper, directory, "--apply-update");
                try
                {
                    var wait = Stopwatch.StartNew();
                    while (!ready.WaitOne(0))
                    {
                        token.ThrowIfCancellationRequested();
                        if (process.HasExited)
                            throw new UpdateException(ReadFailure(directory) ?? "Помощник обновления не запустился.");
                        if (wait.Elapsed >= TimeSpan.FromSeconds(28))
                            throw new UpdateException("Помощник обновления не успел подготовиться.");
                        await Task.Delay(100, token).ConfigureAwait(false);
                    }
                    token.ThrowIfCancellationRequested();
                    armed = true;
                }
                catch
                {
                    // The helper cannot change the image while this process is running.
                    cancel.Set();
                    process.WaitForExit(3000);
                    throw;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new UpdateException("Не удалось подготовить файлы рядом с приложением. Проверьте права записи и свободное место.");
            }
            catch (System.ComponentModel.Win32Exception)
            {
                throw new UpdateException("Windows не смогла запустить помощник обновления.");
            }
            finally
            {
                if (!armed && directory != null) CleanStaging(directory);
                Gate.Release();
            }
        }

        static string EventName(string token, string purpose) => $"NetWatch.Update.{token}.{purpose}";
        static bool ValidId(string token) => Guid.TryParseExact(token, "N", out _);

        [SupportedOSPlatform("windows")]
        internal static bool InstallationPending(string launchId)
        {
            if (!Mutex.TryOpenExisting(UpdateLock, out var guard)) return false;
            using (guard)
            {
                // Only a restart for which the helper is already waiting can bypass the guard.
                if (!ValidId(launchId) || !EventWaitHandle.TryOpenExisting(EventName(launchId, "started"), out var start)) return true;
                using (start) return false;
            }
        }

        [SupportedOSPlatform("windows")]
        internal static void SignalStarted(string id)
        {
            if (ValidId(id) && EventWaitHandle.TryOpenExisting(EventName(id, "started"), out var started))
            {
                using (started) started.Set();
                string directory = Path.Combine(Cfg.BaseDir, Prefix + id);
                // The old image remains in the stage directory for manual recovery.
                _ = Task.Run(async () =>
                {
                    for (int attempt = 0; attempt < 30; attempt++)
                    {
                        if (TryDelete(Path.Combine(directory, HelperFile))) break;
                        await Task.Delay(500).ConfigureAwait(false);
                    }
                });
            }
        }

        [SupportedOSPlatform("windows")]
        internal static int Apply()
        {
            string helper = Environment.ProcessPath;
            string directory = Path.GetDirectoryName(helper);
            string name = Path.GetFileName(directory);
            if (!name.StartsWith(Prefix, StringComparison.Ordinal)
                || !ValidId(name[Prefix.Length..]) || Path.GetFileName(helper) != HelperFile)
                return 1;
            string id = name[Prefix.Length..];
            try
            {
                using var ready = EventWaitHandle.OpenExisting(EventName(id, "ready"));
                using var cancelled = EventWaitHandle.OpenExisting(EventName(id, "cancel"));
                using var update = new Mutex(true, UpdateLock, out bool acquired);
                if (!acquired) throw new UpdateException("Другое обновление уже выполняется.");

                Job job = ReadJob(directory);
                string installation = Path.GetDirectoryName(directory);
                string target = Path.Combine(installation, job.Target);
                string candidate = Path.Combine(directory, CandidateFile);
                string backup = Path.Combine(directory, BackupFile);
                using var parent = Process.GetProcessById(job.Pid);
                if (parent.StartTime.ToUniversalTime().Ticks != job.StartedAt
                    || !string.Equals(parent.MainModule?.FileName, target, StringComparison.OrdinalIgnoreCase))
                    throw new UpdateException("Не удалось подтвердить исходный процесс NetWatch.");

                // Treat the local job file as untrusted. Recheck the version and checksum against GitHub.
                var release = UpdateService.CheckAsync(CancellationToken.None).GetAwaiter().GetResult();
                if (release == null || release.Tag != job.TaggedVersion || release.AssetName != "WTF-NetWatch.exe"
                    || !string.Equals(release.Digest, job.Digest, StringComparison.OrdinalIgnoreCase))
                    throw new UpdateException("GitHub больше не подтверждает выбранный релиз.");
                UpdateService.CheckHashAsync(candidate, release, CancellationToken.None).GetAwaiter().GetResult();
                VerifyExecutable(candidate, release.Version);
                if (cancelled.WaitOne(0)) return 1;

                ready.Set();
                var wait = Stopwatch.StartNew();
                while (!parent.WaitForExit(200))
                {
                    if (cancelled.WaitOne(0)) return 1;
                    if (wait.Elapsed >= TimeSpan.FromSeconds(50))
                        throw new UpdateException("NetWatch не завершился вовремя. Замена отложена.");
                }
                if (cancelled.WaitOne(0)) return 1;

                using var started = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(id, "started"));
                try
                {
                    // The running instance may take time to close. Recheck the staged image at replacement.
                    UpdateService.CheckHashAsync(candidate, release, CancellationToken.None).GetAwaiter().GetResult();
                    ReplaceWithoutOtherInstance(candidate, target, backup);
                    UpdateService.CheckHashAsync(target, release, CancellationToken.None).GetAwaiter().GetResult();
                    using var next = Launch(target, installation, "--update-started", id, "--show");
                    wait.Restart();
                    while (!started.WaitOne(100))
                    {
                        if (next.HasExited || wait.Elapsed >= TimeSpan.FromSeconds(35))
                        {
                            if (!next.HasExited)
                            {
                                next.Kill();
                                if (!next.WaitForExit(5000))
                                    throw new UpdateException("Новая версия не освободила исполняемый файл.");
                            }
                            throw new UpdateException("После замены не открылось окно NetWatch.");
                        }
                    }
                    TryDelete(Path.Combine(directory, JobFile));
                    return 0;
                }
                catch (Exception ex)
                {
                    WriteFailure(directory, ex);
                    bool rolledBack = File.Exists(backup);
                    if (rolledBack)
                        ReplaceWithoutOtherInstance(backup, target, Path.Combine(directory, "failed.exe"), restoring: true);
                    using var recovered = Launch(target, installation, "--update-started", id, "--show", "--update-failed");
                    return 1;
                }
            }
            catch (Exception ex)
            {
                WriteFailure(directory, ex);
                return 1;
            }
        }

        static void ReplaceWithoutOtherInstance(string from, string to, string backup, bool restoring = false)
        {
            using var instance = new Mutex(false, InstanceLock);
            try
            {
                if (!instance.WaitOne(TimeSpan.FromSeconds(8)))
                    throw new UpdateException("Другой экземпляр NetWatch занимает исполняемый файл.");
            }
            catch (AbandonedMutexException) { }
            try
            {
                // Some ReplaceFile errors can leave the destination missing with a usable backup.
                if (restoring && !File.Exists(to)) File.Move(from, to);
                else File.Replace(from, to, backup, ignoreMetadataErrors: true);
            }
            finally { instance.ReleaseMutex(); }
        }

        static Job ReadJob(string directory)
        {
            string path = Path.Combine(directory, JobFile);
            if (new FileInfo(path).Length > 4096) throw new UpdateException("Некорректное задание обновления.");
            var job = JsonSerializer.Deserialize<Job>(File.ReadAllText(path));
            if (job?.Target == null || job.Target != Path.GetFileName(job.Target)
                || job.Target.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || !job.Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("Некорректный путь для замены.");
            return job;
        }

        static void VerifyExecutable(string file, Version expected)
        {
            try
            {
                using var stream = File.OpenRead(file);
                using var pe = new PEReader(stream);
                if (pe.PEHeaders.PEHeader == null || pe.PEHeaders.CoffHeader.Machine != Machine.Amd64
                    || (pe.PEHeaders.CoffHeader.Characteristics & Characteristics.Dll) != 0)
                    throw new UpdateException("Файл обновления не является приложением Windows x64.");
            }
            catch (BadImageFormatException)
            {
                throw new UpdateException("Файл обновления не является приложением Windows x64.");
            }
            var info = FileVersionInfo.GetVersionInfo(file);
            if (info.FileMajorPart != expected.Major || info.FileMinorPart != expected.Minor
                || info.FileBuildPart != expected.Build || info.FilePrivatePart != 0)
                throw new UpdateException("Версия исполняемого файла не совпадает с версией релиза.");
        }

        static Process Launch(string exe, string directory, params string[] args)
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = directory };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            return Process.Start(start) ?? throw new UpdateException("Не удалось запустить NetWatch.");
        }

        static void WriteFailure(string directory, Exception error)
        {
            try { File.WriteAllText(Path.Combine(directory, FailureFile),
                    error is UpdateException ? error.Message : "Windows не смогла заменить или запустить NetWatch."); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        static string ReadFailure(string directory)
        {
            try
            {
                var file = new FileInfo(Path.Combine(directory, FailureFile));
                return file.Exists && file.Length < 4096 ? File.ReadAllText(file.FullName) : null;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        static void CleanStaging(string directory)
        {
            foreach (string file in new[] { CandidateFile, HelperFile, JobFile, FailureFile })
                TryDelete(Path.Combine(directory, file));
            try { Directory.Delete(directory); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        static bool TryDelete(string file)
        {
            try { File.Delete(file); return true; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
