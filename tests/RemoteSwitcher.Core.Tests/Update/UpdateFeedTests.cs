using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RemoteSwitcher.Core.Update;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Update;

public sealed class UpdateFeedTests : IDisposable
{
    private const string Prefix = "https://github.com/Itneun-Lab/remoteswitcher/releases/download/";
    private const string Msi = "RemoteSwitcher-Setup-1.4.0.msi";
    private static readonly Version Current = new(1, 3, 9);
    private static readonly byte[] Installer = Encoding.ASCII.GetBytes("not really an installer, but enough to hash");
    private static readonly string InstallerHash = Convert.ToHexString(SHA256.HashData(Installer)).ToLowerInvariant();

    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    // ---------------------------------------------------------------- versions

    [Theory]
    [InlineData("v1.4.0", "1.4.0")]
    [InlineData("1.4.0", "1.4.0")]
    [InlineData("V10.0.25", "10.0.25")]
    public void ParseVersion_ThreeNumbers_IsRead(string tag, string expected)
    {
        Assert.Equal(Version.Parse(expected), UpdateFeed.ParseVersion(tag));
    }

    [Theory]
    [InlineData("v1.4.0-rc.1")]
    [InlineData("1.4.0+build")]
    [InlineData("1.4")]
    [InlineData("1.4.0.0")]
    [InlineData("abc")]
    [InlineData("v 1.4.0")]
    [InlineData("1.4.0\n")]
    [InlineData("99999999999.0.0")]
    [InlineData("")]
    [InlineData(null)]
    public void ParseVersion_AnythingElse_IsNull(string? tag)
    {
        Assert.Null(UpdateFeed.ParseVersion(tag));
    }

    [Theory]
    [InlineData("1.4.0", "1.3.9", true)]
    [InlineData("1.3.10", "1.3.9", true)]
    [InlineData("2.0.0", "1.9.9", true)]
    [InlineData("1.4.0", "1.4.0", false)]
    [InlineData("1.3.9", "1.4.0", false)]
    [InlineData("1.4", "1.4.0", false)]
    [InlineData("1.4.0", "1.4", false)]
    [InlineData("1.4.0.7", "1.4.0.1", false)]
    public void IsNewer_ComparesTheThreeNumbers(string candidate, string current, bool newer)
    {
        Assert.Equal(newer, UpdateFeed.IsNewer(Version.Parse(candidate), Version.Parse(current)));
    }

    [Theory]
    [InlineData("1.5.0", "1.5.0", true)]
    [InlineData("1.5.1", "1.5.0", true)]
    [InlineData("1.4.9", "1.5.0", false)]
    public void IsNewer_ForAPreReleaseBuild_TheSameNumbersAreNewerToo(string candidate, string current, bool newer)
    {
        Assert.Equal(newer, UpdateFeed.IsNewer(Version.Parse(candidate), Version.Parse(current), currentIsPreRelease: true));
    }

    [Theory]
    [InlineData("1.5.0-rc.1", true)]
    [InlineData("1.5.0-rc.1+0a1b2c", true)]
    [InlineData("1.5.0", false)]
    [InlineData("1.5.0+0a1b2c", false)]
    [InlineData("1.5.0+build-7", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsPreRelease_LooksForASuffixBeforeTheBuildMetadata(string? version, bool expected)
    {
        Assert.Equal(expected, UpdateFeed.IsPreRelease(version));
    }

    // ---------------------------------------------------------------- checksum file

    [Fact]
    public void ReadChecksum_Sha256SumFormats_GiveLowercaseHex()
    {
        var hex = InstallerHash;

        Assert.Equal(hex, UpdateFeed.ReadChecksum($"{hex}  {Msi}\r\n"));
        Assert.Equal(hex, UpdateFeed.ReadChecksum($"\uFEFF{hex}  {Msi}\n"));
        Assert.Equal(hex, UpdateFeed.ReadChecksum(hex.ToUpperInvariant()));
        Assert.Equal(hex, UpdateFeed.ReadChecksum($"  {hex}\t*{Msi}"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\r\n")]
    [InlineData("0123456789abcdef")]
    [InlineData("zz23456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    public void ReadChecksum_Malformed_IsNull(string text)
    {
        Assert.Null(UpdateFeed.ReadChecksum(text));
    }

    // ---------------------------------------------------------------- choosing the release

    private sealed record Asset(string name, long size, string browser_download_url);

    private static Asset AssetNamed(string name, long size = 1234, string prefix = Prefix) => new(name, size, $"{prefix}v1.4.0/{name}");

    private static string Release(string tag = "v1.4.0", bool draft = false, bool prerelease = false, params Asset[] assets) =>
        JsonSerializer.Serialize(new
        {
            tag_name = tag,
            draft,
            prerelease,
            assets = assets.Length > 0 ? assets : [AssetNamed(Msi), AssetNamed(Msi + ".sha256", 96)]
        });

    private static UpdateRelease? Choose(string json, Version? current = null)
    {
        using var document = JsonDocument.Parse(json);
        return UpdateFeed.Choose(document.RootElement, current ?? Current, Prefix);
    }

    [Fact]
    public void Choose_NewerReleaseWithBothAssets_IsReturned()
    {
        var release = Choose(Release());

        Assert.NotNull(release);
        Assert.Equal(new Version(1, 4, 0), release.Version);
        Assert.Equal("v1.4.0", release.Tag);
        Assert.Equal(Msi, release.MsiName);
        Assert.Equal($"{Prefix}v1.4.0/{Msi}", release.MsiUrl.AbsoluteUri);
        Assert.Equal(1234, release.MsiSize);
        Assert.Equal($"{Prefix}v1.4.0/{Msi}.sha256", release.ChecksumUrl.AbsoluteUri);
    }

    public static TheoryData<string, string> Unusable => new()
    {
        { "draft", Release(draft: true) },
        { "prerelease", Release(prerelease: true) },
        { "prerelease tag", Release(tag: "v1.4.0-rc.1") },
        { "no checksum", Release(assets: [AssetNamed(Msi)]) },
        { "no installer", Release(assets: [AssetNamed(Msi + ".sha256")]) },
        { "another version's installer", Release(tag: "v1.5.0") },
        { "other host", Release(assets: [AssetNamed(Msi, prefix: "https://evil.example/"), AssetNamed(Msi + ".sha256")]) },
        { "other host for the checksum", Release(assets: [AssetNamed(Msi), AssetNamed(Msi + ".sha256", prefix: "https://evil.example/")]) },
        { "plain http", Release(assets: [AssetNamed(Msi, prefix: Prefix.Replace("https:", "http:")), AssetNamed(Msi + ".sha256")]) },
        { "leaves the prefix", Release(assets: [AssetNamed(Msi, prefix: Prefix + "../../../../evil/repo/"), AssetNamed(Msi + ".sha256")]) },
        { "leaves the prefix, escaped", Release(assets: [AssetNamed(Msi, prefix: Prefix + "%2e%2e/%2e%2e/%2e%2e/%2e%2e/evil/"), AssetNamed(Msi + ".sha256")]) },
        { "same version", Release(tag: "v1.3.9") },
        { "lower version", Release(tag: "v1.3.0") },
        { "too large", Release(assets: [AssetNamed(Msi, UpdateFeed.MaxMsiBytes + 1), AssetNamed(Msi + ".sha256")]) },
        { "empty", Release(assets: [AssetNamed(Msi, 0), AssetNamed(Msi + ".sha256")]) },
        { "no assets", """{ "tag_name": "v1.4.0" }""" },
        { "not a release", "[]" }
    };

    [Theory]
    [MemberData(nameof(Unusable))]
    public void Choose_UnusableRelease_IsNull(string why, string json)
    {
        Assert.True(Choose(json) is null, why);
    }

    [Fact]
    public async Task FindAsync_APreReleaseBuild_IsOfferedTheFinalOfItsNumber()
    {
        using var http = UpdateFeed.CreateClient(Current, new FakeHandler(_ => Json(Release())));
        var running = new Version(1, 4, 0, 0);

        var asPreRelease = await UpdateFeed.FindAsync(http, running, CancellationToken.None, currentIsPreRelease: true);
        var asFinal = await UpdateFeed.FindAsync(http, running, CancellationToken.None);

        Assert.Equal(new Version(1, 4, 0), asPreRelease?.Version);
        Assert.Null(asFinal);
    }

    [Fact]
    public void Defaults_PointAtTheReleaseRepository()
    {
#if !UPDATE_TEST_FEED
        Assert.Equal("https://api.github.com/repos/Itneun-Lab/remoteswitcher/releases/latest", UpdateFeed.LatestApi.AbsoluteUri);
        Assert.Equal(Prefix, UpdateFeed.AssetPrefix);
#endif
        Assert.Equal("https://github.com/Itneun-Lab/remoteswitcher/releases", UpdateFeed.ReleasesPage.AbsoluteUri);
    }

#if UPDATE_TEST_FEED
    [Theory]
    [InlineData("http://127.0.0.1:8123/", true)]
    [InlineData("http://localhost:8123/", true)]
    [InlineData("https://127.0.0.1:8123/", false)]
    [InlineData("http://192.168.0.10:8123/", false)]
    [InlineData("http://127.0.0.1:8123/path/", false)]
    [InlineData("http://user@127.0.0.1:8123/", false)]
    [InlineData("http://127.0.0.1:8123/?a=b", false)]
    [InlineData(null, false)]
    public void ParseTestFeed_AcceptsOnlyALoopbackRoot(string? value, bool accepted)
    {
        Assert.Equal(accepted, UpdateFeed.ParseTestFeed(value) is not null);
    }
#endif

    // ---------------------------------------------------------------- looking

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public string UserAgent { get; private set; } = "";
        public string Accept { get; private set; } = "";

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : this((request, _) => Task.FromResult(respond(request))) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsoluteUri);
            UserAgent = request.Headers.UserAgent.ToString();
            Accept = request.Headers.Accept.ToString();
            return respond(request, cancellationToken);
        }
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    [Fact]
    public async Task FindAsync_Release_IsReturned_AndTheAppNamesItself()
    {
        var handler = new FakeHandler(_ => Json(Release()));
        using var http = UpdateFeed.CreateClient(new Version(1, 3, 9, 0), handler);

        var release = await UpdateFeed.FindAsync(http, Current, CancellationToken.None);

        Assert.Equal(new Version(1, 4, 0), release?.Version);
        Assert.Equal(UpdateFeed.LatestApi.AbsoluteUri, Assert.Single(handler.Requests));
        Assert.Equal("RemoteSwitcher/1.3.9", handler.UserAgent);
        Assert.Equal("application/vnd.github+json", handler.Accept);
        Assert.Equal(TimeSpan.FromSeconds(15), http.Timeout);
    }

    [Fact]
    public async Task FindAsync_NoReleaseYet_IsNull()
    {
        using var http = UpdateFeed.CreateClient(Current, new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));

        Assert.Null(await UpdateFeed.FindAsync(http, Current, CancellationToken.None));
    }

    [Fact]
    public async Task FindAsync_ServerError_Throws()
    {
        using var http = UpdateFeed.CreateClient(Current, new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)));

        await Assert.ThrowsAsync<HttpRequestException>(() => UpdateFeed.FindAsync(http, Current, CancellationToken.None));
    }

    private static async Task<HttpResponseMessage> Never(HttpRequestMessage request, CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }

    [Fact]
    public async Task FindAsync_NoAnswerInTime_ThrowsTimeout()
    {
        using var http = UpdateFeed.CreateClient(Current, new FakeHandler(Never));
        http.Timeout = TimeSpan.FromMilliseconds(100);

        await Assert.ThrowsAsync<TimeoutException>(() => UpdateFeed.FindAsync(http, Current, CancellationToken.None));
    }

    [Fact]
    public async Task FindAsync_CancelledByTheCaller_ThrowsCancellation()
    {
        using var http = UpdateFeed.CreateClient(Current, new FakeHandler(Never));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UpdateFeed.FindAsync(http, Current, cancel.Token));
    }

    // ---------------------------------------------------------------- downloading

    private sealed class Recorded : IProgress<double>
    {
        public List<double> Values { get; } = [];
        public void Report(double value) => Values.Add(value);
    }

    /// <summary>Gives its bytes without saying how many there are; optionally goes silent after the first one.</summary>
    private sealed class Body(byte[] bytes, bool stallAfterFirstByte = false) : Stream
    {
        private int _position;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (stallAfterFirstByte && _position > 0) await Task.Delay(Timeout.Infinite, cancellationToken);
            int count = Math.Min(stallAfterFirstByte ? 1 : buffer.Length, bytes.Length - _position);
            bytes.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static UpdateRelease ReleaseOf(long size, string name = Msi) => new(
        new Version(1, 4, 0), "v1.4.0", name, new Uri($"{Prefix}v1.4.0/{Msi}"), size, new Uri($"{Prefix}v1.4.0/{Msi}.sha256"));

    /// <summary>Serves the checksum file and, as the installer, whatever <paramref name="installer"/> makes.</summary>
    private static FakeHandler Server(Func<HttpContent>? installer = null, string? checksum = null) => new(request =>
        new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = request.RequestUri!.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal)
                ? new StringContent(checksum ?? $"{InstallerHash}  {Msi}\n")
                : installer?.Invoke() ?? new ByteArrayContent(Installer)
        });

    private async Task<UpdatePackage> Download(FakeHandler handler, UpdateRelease? release = null, IProgress<double>? progress = null,
        TimeSpan? stallTimeout = null)
    {
        using var http = UpdateFeed.CreateClient(Current, handler);
        return await UpdateFeed.DownloadAsync(http, release ?? ReleaseOf(Installer.Length), _folder.Path, progress,
            CancellationToken.None, stallTimeout);
    }

    private string Target => _folder.File(Msi);

    private void AssertNothingLeft()
    {
        Assert.False(File.Exists(Target));
        Assert.False(File.Exists(Target + ".part"));
    }

    [Fact]
    public async Task DownloadAsync_MatchingChecksum_SavesTheInstaller()
    {
        var progress = new Recorded();

        var package = await Download(Server(), progress: progress);

        Assert.Equal(new UpdatePackage(new Version(1, 4, 0), Target, InstallerHash), package);
        Assert.Equal(Installer, File.ReadAllBytes(Target));
        Assert.False(File.Exists(Target + ".part"));
        Assert.All(progress.Values, value => Assert.InRange(value, 0d, 1d));
        Assert.Equal(1d, progress.Values[^1]);
    }

    [Fact]
    public async Task DownloadAsync_FolderMissing_IsCreated()
    {
        var folder = _folder.File(Path.Combine("a", "b"));
        using var http = UpdateFeed.CreateClient(Current, Server());

        var package = await UpdateFeed.DownloadAsync(http, ReleaseOf(Installer.Length), folder, null, CancellationToken.None);

        Assert.True(File.Exists(package.MsiPath));
    }

    [Fact]
    public async Task DownloadAsync_WrongChecksum_ThrowsAndKeepsNothing()
    {
        var handler = Server(checksum: new string('0', 64));

        await Assert.ThrowsAsync<InvalidDataException>(() => Download(handler));

        AssertNothingLeft();
    }

    [Fact]
    public async Task DownloadAsync_BrokenChecksumFile_Throws()
    {
        var handler = Server(checksum: "<html>rate limited</html>");

        await Assert.ThrowsAsync<InvalidDataException>(() => Download(handler));

        AssertNothingLeft();
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task DownloadAsync_AnnouncedLengthDiffers_Throws(int difference)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Download(Server(), ReleaseOf(Installer.Length + difference)));

        AssertNothingLeft();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task DownloadAsync_ReceivedLengthDiffers_Throws(int difference)
    {
        var handler = Server(() => new StreamContent(new Body(Installer)));

        await Assert.ThrowsAsync<InvalidDataException>(() => Download(handler, ReleaseOf(Installer.Length + difference)));

        AssertNothingLeft();
    }

    [Fact]
    public async Task DownloadAsync_LargerThanTheLimit_ThrowsWithoutDownloading()
    {
        var handler = Server();

        await Assert.ThrowsAsync<InvalidDataException>(() => Download(handler, ReleaseOf(UpdateFeed.MaxMsiBytes + 1)));

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(@"..\evil.msi")]
    [InlineData(@"C:\evil.msi")]
    public async Task DownloadAsync_NameWithAPath_Throws(string name)
    {
        var handler = Server();

        await Assert.ThrowsAsync<InvalidDataException>(() => Download(handler, ReleaseOf(Installer.Length, name)));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task DownloadAsync_AlreadyDownloaded_IsUsedAgain()
    {
        File.WriteAllBytes(Target, Installer);
        var handler = Server();
        var progress = new Recorded();

        var package = await Download(handler, progress: progress);

        Assert.Equal(Target, package.MsiPath);
        Assert.EndsWith(".sha256", Assert.Single(handler.Requests));
        Assert.Equal(1d, progress.Values[^1]);
    }

    [Fact]
    public async Task DownloadAsync_DifferentFileThere_IsReplaced()
    {
        File.WriteAllText(Target, "left over");

        await Download(Server());

        Assert.Equal(Installer, File.ReadAllBytes(Target));
    }

    [Fact]
    public async Task DownloadAsync_NothingMoreArrives_ThrowsTimeout()
    {
        var handler = Server(() => new StreamContent(new Body(Installer, stallAfterFirstByte: true)));

        await Assert.ThrowsAsync<TimeoutException>(() => Download(handler, stallTimeout: TimeSpan.FromMilliseconds(200))
            .WaitAsync(TimeSpan.FromSeconds(30)));

        AssertNothingLeft();
    }

    [Fact]
    public async Task DownloadAsync_CancelledByTheCaller_ThrowsCancellation()
    {
        var handler = Server(() => new StreamContent(new Body(Installer, stallAfterFirstByte: true)));
        using var http = UpdateFeed.CreateClient(Current, handler);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UpdateFeed.DownloadAsync(
            http, ReleaseOf(Installer.Length), _folder.Path, null, cancel.Token).WaitAsync(TimeSpan.FromSeconds(30)));

        AssertNothingLeft();
    }

    [Fact]
    public async Task HashAsync_GivesLowercaseSha256()
    {
        File.WriteAllBytes(Target, Installer);

        Assert.Equal(InstallerHash, await UpdateFeed.HashAsync(Target, CancellationToken.None));
    }

    // ---------------------------------------------------------------- cleaning up

    [Fact]
    public void CleanUp_RemovesInstallersUpToTheRunningVersionAndPartialDownloads()
    {
        foreach (var name in new[]
        {
            "RemoteSwitcher-Setup-1.3.9.msi", "RemoteSwitcher-Setup-1.4.0.msi", "RemoteSwitcher-Setup-1.5.0.msi", "x.part",
            "RemoteSwitcher-Setup-1.6.0.msi.part", "result.txt", "install.log"
        })
            File.WriteAllText(_folder.File(name), "x");

        UpdateFeed.CleanUp(_folder.Path, new Version(1, 4, 0, 0));

        var left = Array.ConvertAll(Directory.GetFiles(_folder.Path), file => Path.GetFileName(file)!);
        Array.Sort(left, StringComparer.Ordinal);
        Assert.Equal(new[] { "RemoteSwitcher-Setup-1.5.0.msi", "install.log", "result.txt" }, left);
    }

    [Fact]
    public void CleanUp_APreReleaseBuild_KeepsTheFinalOfItsNumber()
    {
        var older = _folder.File("RemoteSwitcher-Setup-1.3.9.msi");
        File.WriteAllText(Target, "x");
        File.WriteAllText(older, "x");

        UpdateFeed.CleanUp(_folder.Path, new Version(1, 4, 0, 0), currentIsPreRelease: true);

        Assert.True(File.Exists(Target));
        Assert.False(File.Exists(older));
    }

    [Fact]
    public void CleanUp_NoFolder_DoesNothing()
    {
        UpdateFeed.CleanUp(_folder.File("missing"), Current);
    }

    [Fact]
    public void RemoveOtherInstallers_KeepsTheOneGivenAndWhatIsNoInstaller()
    {
        foreach (var name in new[]
        {
            "RemoteSwitcher-Setup-1.4.0.msi", "RemoteSwitcher-Setup-1.4.1.msi", "RemoteSwitcher-Setup-1.4.2.msi",
            "result.txt", "install.log", "install-update.ps1"
        })
            File.WriteAllText(_folder.File(name), "x");

        UpdateFeed.RemoveOtherInstallers(_folder.Path, _folder.File("RemoteSwitcher-Setup-1.4.2.msi"));

        var left = Array.ConvertAll(Directory.GetFiles(_folder.Path), file => Path.GetFileName(file)!);
        Array.Sort(left, StringComparer.Ordinal);
        Assert.Equal(new[] { "RemoteSwitcher-Setup-1.4.2.msi", "install-update.ps1", "install.log", "result.txt" }, left);
    }

    [Fact]
    public void RemoveOtherInstallers_NoFolder_DoesNothing()
    {
        UpdateFeed.RemoveOtherInstallers(_folder.File("missing"), Target);
    }
}
