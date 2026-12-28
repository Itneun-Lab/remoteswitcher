using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RemoteSwitcher.Core.Update;

/// <summary>
/// Finds newer releases on GitHub and downloads their installer. The release repository is public, so nothing here
/// signs in and the app carries no token.
/// </summary>
public static class UpdateFeed
{
    public const long MaxMsiBytes = 400L * 1024 * 1024;

    private const string PublicLatestApi = "https://api.github.com/repos/Itneun-Lab/remoteswitcher/releases/latest";
    private const string PublicAssetPrefix = "https://github.com/Itneun-Lab/remoteswitcher/releases/download/";
    private const string InstallerStem = "RemoteSwitcher-Setup-";
    private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(15);
    /// <summary>A download that receives nothing for this long is given up, so a stalled connection cannot hang it.</summary>
    private static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromSeconds(60);
    private static readonly Regex VersionPattern = new(@"^[vV]?([0-9]{1,9})\.([0-9]{1,9})\.([0-9]{1,9})\z", RegexOptions.CultureInvariant);

#if UPDATE_TEST_FEED
    // Only in builds made to test updating: a server on this machine stands in for GitHub
    private static readonly Uri? TestFeed = ParseTestFeed(Environment.GetEnvironmentVariable("REMOTESWITCHER_UPDATE_FEED"));

    public static Uri LatestApi { get; } = TestFeed is null ? new Uri(PublicLatestApi) : new Uri(TestFeed, "releases/latest");
    public static string AssetPrefix { get; } = TestFeed is null ? PublicAssetPrefix : new Uri(TestFeed, "download/").AbsoluteUri;

    internal static Uri? ParseTestFeed(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttp
        && uri.Host is "127.0.0.1" or "localhost"
        && uri is { AbsolutePath: "/", Query: "", Fragment: "", UserInfo: "" }
            ? uri
            : null;

    private static bool IsAllowedScheme(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback);
#else
    public static Uri LatestApi { get; } = new(PublicLatestApi);
    public static string AssetPrefix { get; } = PublicAssetPrefix;

    // Without code signing, HTTPS is what keeps the installer and its checksum intact on the way
    private static bool IsAllowedScheme(Uri url) => url.Scheme == Uri.UriSchemeHttps;
#endif

    /// <summary>Opened for the user when this copy of the app cannot update itself.</summary>
    public static Uri ReleasesPage { get; } = new("https://github.com/Itneun-Lab/remoteswitcher/releases");

    public static HttpClient CreateClient(Version current, HttpMessageHandler? handler = null)
    {
        var http = handler is null ? new HttpClient() : new HttpClient(handler);
        http.Timeout = ApiTimeout;
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RemoteSwitcher", Format(current)));
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    /// <summary>
    /// The latest release when it is newer than <paramref name="current"/> and complete, otherwise null (also when
    /// there is no release yet). Network and format problems throw; <see cref="OperationCanceledException"/> only for
    /// <paramref name="ct"/>, a server that does not answer is a <see cref="TimeoutException"/>.
    /// </summary>
    public static async Task<UpdateRelease?> FindAsync(HttpClient http, Version current, CancellationToken ct,
        bool currentIsPreRelease = false)
    {
        try
        {
            using var response = await http.GetAsync(LatestApi, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
            return Choose(document.RootElement, current, AssetPrefix, currentIsPreRelease);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("업데이트 서버가 응답하지 않습니다.", ex);
        }
    }

    /// <summary>
    /// Reads one GitHub release object. Null for drafts, pre-releases, versions that are not newer, and releases whose
    /// installer or checksum is missing or does not come from <paramref name="assetPrefix"/>.
    /// </summary>
    public static UpdateRelease? Choose(JsonElement release, Version current, string assetPrefix,
        bool currentIsPreRelease = false)
    {
        if (release.ValueKind != JsonValueKind.Object || IsTrue(release, "draft") || IsTrue(release, "prerelease"))
            return null;
        if (Text(release, "tag_name") is not { } tag || ParseVersion(tag) is not { } version
            || !IsNewer(version, current, currentIsPreRelease))
            return null;
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return null;

        var msiName = $"{InstallerStem}{Format(version)}.msi";
        if (FindAsset(assets, msiName) is not { } msi || FindAsset(assets, msiName + ".sha256") is not { } checksum)
            return null;
        if (AssetUrl(msi, assetPrefix) is not { } msiUrl || AssetUrl(checksum, assetPrefix) is not { } checksumUrl)
            return null;
        if (!msi.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number
            || !size.TryGetInt64(out var bytes) || bytes <= 0 || bytes > MaxMsiBytes)
            return null;

        return new UpdateRelease(version, tag, msiName, msiUrl, bytes, checksumUrl);
    }

    /// <summary>
    /// Downloads the installer into <paramref name="folder"/> and returns it once its size and SHA-256 are what the
    /// release says. A copy already there with that hash is used again. <paramref name="progress"/> runs from 0 to 1,
    /// on a thread-pool thread (<see cref="Progress{T}"/> brings it back to the caller's).
    /// </summary>
    /// <exception cref="InvalidDataException">The checksum file or the download is not what it should be.</exception>
    /// <exception cref="TimeoutException">Nothing arrived for <paramref name="stallTimeout"/> (60 seconds).</exception>
    public static async Task<UpdatePackage> DownloadAsync(HttpClient http, UpdateRelease release, string folder,
        IProgress<double>? progress, CancellationToken ct, TimeSpan? stallTimeout = null)
    {
        if (release.MsiSize <= 0 || release.MsiSize > MaxMsiBytes)
            throw new InvalidDataException("설치 파일 크기가 올바르지 않습니다.");
        if (release.MsiName.Length == 0 || Path.GetFileName(release.MsiName) != release.MsiName)
            throw new InvalidDataException("설치 파일 이름이 올바르지 않습니다.");

        var idle = stallTimeout ?? DefaultStallTimeout;
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            Directory.CreateDirectory(folder);
            var target = Path.Combine(folder, release.MsiName);

            watchdog.CancelAfter(idle);
            var expected = ReadChecksum(await GetTextAsync(http, release.ChecksumUrl, watchdog.Token).ConfigureAwait(false))
                ?? throw new InvalidDataException("SHA-256 파일 형식이 올바르지 않습니다.");
            // Hashing a file that is already here is not waiting for the server
            watchdog.CancelAfter(Timeout.InfiniteTimeSpan);

            if (!File.Exists(target) || await HashAsync(target, ct).ConfigureAwait(false) != expected)
                await DownloadInstallerAsync(http, release, target, expected, progress, idle, watchdog).ConfigureAwait(false);

            progress?.Report(1);
            return new UpdatePackage(release.Version, target, expected);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("설치 파일을 받는 중 응답이 끊겼습니다.", ex);
        }
    }

    /// <summary>Writes to <c>.part</c> and renames only after the size and the hash are right.</summary>
    private static async Task DownloadInstallerAsync(HttpClient http, UpdateRelease release, string target, string expected,
        IProgress<double>? progress, TimeSpan idle, CancellationTokenSource watchdog)
    {
        var partial = target + ".part";
        try
        {
            watchdog.CancelAfter(idle);
            using var request = Download(release.MsiUrl);
            // Headers only: the client's 15 second limit ends here and the body is read piece by piece, never buffered
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, watchdog.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != release.MsiSize)
                throw new InvalidDataException("설치 파일 크기가 게시된 크기와 다릅니다.");

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(watchdog.Token).ConfigureAwait(false))
            await using (var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int reported = -1;
                while (true)
                {
                    watchdog.CancelAfter(idle);
                    int read = await source.ReadAsync(buffer, watchdog.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    total += read;
                    if (total > release.MsiSize)
                        throw new InvalidDataException("설치 파일 크기가 게시된 크기와 다릅니다.");
                    sha.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), watchdog.Token).ConfigureAwait(false);
                    // Once per percent, not once per block
                    int percent = (int)(total * 100 / release.MsiSize);
                    if (percent != reported)
                    {
                        reported = percent;
                        progress?.Report((double)total / release.MsiSize);
                    }
                }
            }

            if (total != release.MsiSize)
                throw new InvalidDataException("설치 파일 크기가 게시된 크기와 다릅니다.");
            if (Hex(sha.GetHashAndReset()) != expected)
                throw new InvalidDataException("받은 설치 파일이 게시된 SHA-256과 다릅니다.");
            File.Move(partial, target, overwrite: true);
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
    }

    /// <summary>A tag like "v1.2.3" or "1.2.3". Windows Installer compares only these three numbers.</summary>
    public static Version? ParseVersion(string? tag)
    {
        if (tag is null || VersionPattern.Match(tag) is not { Success: true } match) return null;
        return new Version(Number(1), Number(2), Number(3));

        int Number(int group) => int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Whether the released <paramref name="candidate"/> is ahead of the running build. A pre-release build such as
    /// 1.5.0-rc.1 carries the numbers of 1.5.0 but comes before it.
    /// </summary>
    public static bool IsNewer(Version candidate, Version current, bool currentIsPreRelease = false) =>
        currentIsPreRelease
            ? ThreeFields(candidate) >= ThreeFields(current)
            : ThreeFields(candidate) > ThreeFields(current);

    /// <summary>
    /// Whether an assembly's informational version ("1.5.0-rc.1+commit") has a pre-release suffix. The assembly
    /// version does not: it holds the numbers only.
    /// </summary>
    public static bool IsPreRelease(string? informationalVersion) =>
        informationalVersion?.Split('+')[0].Contains('-') == true;

    /// <summary>The hash from a <c>sha256sum</c> style file: the first word, when it is 64 hex digits.</summary>
    public static string? ReadChecksum(string text)
    {
        var words = text.TrimStart('\uFEFF').Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || words[0].Length != 64) return null;
        foreach (var c in words[0])
        {
            if (!Uri.IsHexDigit(c)) return null;
        }
        return words[0].ToLowerInvariant();
    }

    public static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Hex(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
    }

    /// <summary>Removes installers that are not newer than the running version, and unfinished downloads.</summary>
    public static void CleanUp(string folder, Version current, bool currentIsPreRelease = false)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            foreach (var file in Directory.GetFiles(folder))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                    || (InstallerVersion(name) is { } version && !IsNewer(version, current, currentIsPreRelease)))
                    TryDelete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleaning up is only housekeeping; the next successful update tries again
        }
    }

    /// <summary>
    /// Removes every installer but <paramref name="keepPath"/>. Versions published while the user leaves the offer
    /// unanswered would otherwise pile up, about 100 MB each.
    /// </summary>
    public static void RemoveOtherInstallers(string folder, string keepPath)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            var keep = Path.GetFileName(keepPath);
            foreach (var file in Directory.GetFiles(folder))
            {
                var name = Path.GetFileName(file);
                if (InstallerVersion(name) is not null && !string.Equals(name, keep, StringComparison.OrdinalIgnoreCase))
                    TryDelete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Housekeeping again: the next download tries once more
        }
    }

    /// <summary>Major.Minor.Build only, so 1.4, 1.4.0 and an assembly's 1.4.0.0 are the same version.</summary>
    internal static Version ThreeFields(Version version) => new(version.Major, version.Minor, Math.Max(0, version.Build));

    internal static string Format(Version version) => ThreeFields(version).ToString(3);

    private static string Hex(byte[] hash) => Convert.ToHexString(hash).ToLowerInvariant();

    private static Version? InstallerVersion(string name) =>
        name.StartsWith(InstallerStem, StringComparison.OrdinalIgnoreCase) && name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)
            ? ParseVersion(name[InstallerStem.Length..^4])
            : null;

    private static HttpRequestMessage Download(Uri url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        // Replaces the client's API media type: these are files, not API calls
        request.Headers.Accept.ParseAdd("application/octet-stream");
        return request;
    }

    private static async Task<string> GetTextAsync(HttpClient http, Uri url, CancellationToken ct)
    {
        using var request = Download(url);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private static bool IsTrue(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static JsonElement? FindAsset(JsonElement assets, string name)
    {
        foreach (var asset in assets.EnumerateArray())
        {
            if (Text(asset, "name") == name) return asset;
        }
        return null;
    }

    // Compared after Uri has normalized the address, so "../" cannot walk out of the prefix
    private static Uri? AssetUrl(JsonElement asset, string prefix) =>
        Uri.TryCreate(Text(asset, "browser_download_url"), UriKind.Absolute, out var url)
        && IsAllowedScheme(url)
        && url.AbsoluteUri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? url
            : null;

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the next clean-up
        }
    }
}
