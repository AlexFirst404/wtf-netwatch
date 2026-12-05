using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace WtfNetWatch
{
    sealed record UpdateRelease(Version Version, string PageUrl, string AssetName, string PlatformDescription,
        bool CanInstall, string Tag, Uri DownloadUrl, string Digest, long Size);

    sealed class UpdateException : Exception
    {
        internal UpdateException(string message) : base(message) { }
    }

    static class UpdateService
    {
        const string Project = "AlexFirst404/wtf-netwatch";
        const string Releases = "https://github.com/" + Project + "/releases";
        const string Api = "https://api.github.com/repos/" + Project + "/releases/latest";
        const string WindowsFile = "WTF-NetWatch.exe";
        const long MaximumAssetSize = 250 * 1024 * 1024;
        const int MaximumReleaseSize = 512 * 1024;
        static readonly Version Installed = ParseVersion(App.Version);
        static readonly HttpClient Http = new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        }) { Timeout = Timeout.InfiniteTimeSpan };

        internal static async Task<UpdateRelease> CheckAsync(CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                using var request = Request(new Uri(Api));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                EnsureSuccess(response);
                using var data = new MemoryStream();
                await CopyLimitedAsync(response, data, MaximumReleaseSize, null, timeout.Token).ConfigureAwait(false);
                data.Position = 0;
                using var payload = await JsonDocument.ParseAsync(data, cancellationToken: timeout.Token).ConfigureAwait(false);
                var (platform, description) = BuildForPlatform();
                bool installAllowed = platform is "deb" or "arch" || WindowsUpdate.CanInstall();
                return ReadRelease(payload.RootElement, Installed, platform, description, installAllowed);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new UpdateException("GitHub не ответил вовремя. Повторите проверку позже.");
            }
            catch (HttpRequestException)
            {
                throw new UpdateException("Не удалось подключиться к GitHub. Проверьте сеть и повторите проверку.");
            }
            catch (IOException)
            {
                throw new UpdateException("Соединение с GitHub прервалось. Повторите проверку.");
            }
            catch (JsonException)
            {
                throw new UpdateException("GitHub вернул некорректные данные о релизе.");
            }
        }

        internal static UpdateRelease ReadRelease(JsonElement payload, Version installed, string platform,
            string description, bool installAllowed)
        {
            if (payload.ValueKind != JsonValueKind.Object
                || !payload.TryGetProperty("draft", out var draft)
                || !payload.TryGetProperty("prerelease", out var prerelease))
                throw new UpdateException("В ответе GitHub нет сведений о релизе.");
            if (draft.ValueKind != JsonValueKind.False || prerelease.ValueKind != JsonValueKind.False)
                return null;

            var tag = StringProperty(payload, "tag_name");
            if (tag == null || !tag.StartsWith("v", StringComparison.Ordinal)) return null;
            Version version = ParseVersion(tag[1..]);
            if (version == null || version <= installed) return null;

            string page = Releases + "/tag/" + tag;
            string expected = platform switch
            {
                "win" => WindowsFile,
                "deb" => $"wtf-netwatch_{version}-1_amd64.deb",
                "arch" => $"wtf-netwatch-{version}-1-x86_64.pkg.tar.zst",
                _ => null
            };
            if (expected != null && payload.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                var expectedUrl = new Uri(Releases + "/download/" + tag + "/" + expected);
                foreach (var asset in assets.EnumerateArray())
                {
                    if (StringProperty(asset, "name") != expected
                        || StringProperty(asset, "state") != "uploaded"
                        || StringProperty(asset, "browser_download_url") != expectedUrl.AbsoluteUri
                        || !asset.TryGetProperty("size", out var value) || value.ValueKind != JsonValueKind.Number
                        || !value.TryGetInt64(out long size) || size <= 0 || size > MaximumAssetSize)
                        continue;
                    string digest = StringProperty(asset, "digest");
                    if (digest == null || !Regex.IsMatch(digest, @"\Asha256:[0-9a-fA-F]{64}\z")) continue;
                    return new UpdateRelease(version, page, expected, description, installAllowed,
                        tag, expectedUrl, digest[7..], size);
                }
            }
            return new UpdateRelease(version, page, null, description, false, tag, null, null, 0);
        }

        static string StringProperty(JsonElement element, string key) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var property)
            && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

        internal static Version ParseVersion(string value)
        {
            if (value == null || !Regex.IsMatch(value, @"\A(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})(?:\.(?:0|[1-9][0-9]{0,8}))?\z")
                || !Version.TryParse(value, out var parsed))
                return null;
            return new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0));
        }

        static (string platform, string description) BuildForPlatform()
        {
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || RuntimeInformation.OSArchitecture != Architecture.X64)
                return (null, "Для этой архитектуры выберите доступный файл на странице релиза.");
            if (OperatingSystem.IsWindows()) return ("win", "Windows x64");
            if (!OperatingSystem.IsLinux()) return (null, "Выберите файл на странице релиза.");
            try
            {
                string path = File.Exists("/etc/os-release") ? "/etc/os-release" : "/usr/lib/os-release";
                foreach (var line in File.ReadLines(path))
                {
                    if (!line.StartsWith("ID=", StringComparison.Ordinal) && !line.StartsWith("ID_LIKE=", StringComparison.Ordinal))
                        continue;
                    var ids = line[(line.IndexOf('=') + 1)..].Trim().Trim('"', '\'').Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    foreach (var id in ids)
                    {
                        if (id is "arch" or "archlinux" or "cachyos" or "manjaro" or "endeavouros") return ("arch", "Arch Linux x86_64");
                        if (id is "debian" or "ubuntu") return ("deb", "Debian и Ubuntu x86_64");
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return (null, "Для этого дистрибутива выберите файл на странице релиза.");
        }

        internal static Task PrepareInstallAsync(UpdateRelease release, IProgress<double> progress, CancellationToken token) =>
            WindowsUpdate.StageAsync(release, progress, token);

        internal static bool CanInstallLinux(UpdateRelease release) =>
            OperatingSystem.IsLinux() && LinuxUpdate.CanInstall(release);

        internal static Task<string> InstallLinuxAsync(UpdateRelease release, IProgress<double> progress,
            IProgress<string> state, IProgress<bool> transactionStarted, CancellationToken token)
        {
            if (!OperatingSystem.IsLinux()) throw new UpdateException("Системные пакеты устанавливаются в Linux.");
            return LinuxUpdate.InstallAsync(release, progress, state, transactionStarted, token);
        }

        static HttpRequestMessage Request(Uri uri)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("NetWatch/" + App.Version);
            return request;
        }

        static void EnsureSuccess(HttpResponseMessage response)
        {
            if (response.IsSuccessStatusCode) return;
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                throw new UpdateException("GitHub временно ограничил запросы. Повторите позже.");
            throw new UpdateException("GitHub вернул ошибку HTTP " + (int)response.StatusCode + ".");
        }

        static async Task<long> CopyLimitedAsync(HttpResponseMessage response, Stream output, long limit,
            IProgress<double> progress, CancellationToken token)
        {
            if (response.Content.Headers.ContentLength > limit)
                throw new UpdateException("Ответ GitHub превышает ожидаемый размер.");
            using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var buffer = new byte[128 * 1024];
            long total = 0;
            int previous = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                total += read;
                if (total > limit) throw new UpdateException("Ответ GitHub превышает ожидаемый размер.");
                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                int percent = (int)(95 * total / limit);
                if (progress != null && percent > previous)
                {
                    progress.Report(percent / 100.0);
                    previous = percent;
                }
            }
            return total;
        }

        internal static async Task DownloadAsync(UpdateRelease release, string destination,
            IProgress<double> progress, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(8));
            try
            {
                Uri url = release.DownloadUrl;
                for (int hop = 0; hop <= 2; hop++)
                {
                    using var request = Request(url);
                    using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                    {
                        Uri next = response.Headers.Location;
                        if (!AllowedAssetRedirect(next))
                            throw new UpdateException("GitHub перенаправил загрузку на неподдерживаемый адрес.");
                        url = next;
                        continue;
                    }
                    EnsureSuccess(response);
                    await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        bufferSize: 128 * 1024, FileOptions.Asynchronous))
                    {
                        long length = await CopyLimitedAsync(response, output, release.Size, progress, timeout.Token).ConfigureAwait(false);
                        if (length != release.Size) throw new UpdateException("Загружен неполный файл обновления.");
                    }
                    await CheckHashAsync(destination, release, timeout.Token).ConfigureAwait(false);
                    progress?.Report(1);
                    return;
                }
                throw new UpdateException("GitHub несколько раз перенаправил загрузку.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new UpdateException("Загрузка не завершилась вовремя. Попробуйте ещё раз.");
            }
            catch (HttpRequestException)
            {
                throw new UpdateException("Соединение с GitHub прервалось. Повторите загрузку.");
            }
        }

        internal static bool AllowedAssetRedirect(Uri url) => url != null && url.IsAbsoluteUri
            && url.Scheme == "https" && url.IsDefaultPort && url.UserInfo.Length == 0 && url.Fragment.Length == 0
            && (url.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com")
            && (url.AbsolutePath.StartsWith("/github-production-release-asset/1318775970/", StringComparison.Ordinal)
                || url.AbsolutePath.StartsWith("/github-production-release-asset-2e65be/1318775970/", StringComparison.Ordinal));

        internal static async Task CheckHashAsync(string file, UpdateRelease release, CancellationToken token)
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != release.Size
                || !CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false),
                    Convert.FromHexString(release.Digest)))
                throw new UpdateException("SHA-256 файла не совпал с опубликованной суммой GitHub.");
        }
    }
}
