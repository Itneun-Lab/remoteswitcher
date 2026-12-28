using System.Collections.Concurrent;
using System.Drawing;
using RemoteSwitcher.Agent;
using RemoteSwitcher.Agent.Helper;
using RemoteSwitcher.Agent.Server;
using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Messages;
using RemoteSwitcher.Protocol.Screen;

namespace RemoteSwitcher.Live.Tests;

/// <summary>Runs the real helper executable against this desktop (nothing leaves the machine).</summary>
public class HelperSmokeTests
{
    [Fact]
    public async Task Helper_SendsMonitorsAndADecodableKeyFrame_AndListsRoots()
    {
        string exe = Path.Combine(AppContext.BaseDirectory, "RemoteSwitcher.Agent.exe");
        await using var helper = await new ConsoleHelperLauncher(exe).LaunchAsync(CancellationToken.None);

        var received = new BlockingCollection<IMessage>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var reader = Task.Run(async () =>
        {
            try
            {
                while (await helper.Connection.ReadAsync(cts.Token) is { } message) received.Add(message);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        });

        var monitors = Next<MonitorList>(received);
        Assert.NotEmpty(monitors.Monitors);
        var selected = monitors.Monitors[monitors.SelectedIndex];

        var frame = Next<Frame>(received);
        Assert.True(frame.IsKeyFrame);
        Assert.Equal((selected.Width, selected.Height), (frame.Width, frame.Height));
        var tile = Assert.Single(frame.Tiles);
        using (var image = new Bitmap(new MemoryStream(tile.Data)))
        {
            Assert.Equal((frame.Width, frame.Height), (image.Width, image.Height));
        }

        helper.Connection.Send(new FrameAck(frame.FrameId));
        helper.Connection.Send(new DirListRequest(""));
        var roots = Next<DirListReply>(received);
        Assert.Null(roots.Error);
        Assert.Contains(roots.Entries, e => e.IsDirectory);

        // Sound capture (loopback of this PC, nothing is played) must start and stop without hurting the screen
        helper.Connection.Send(new SetAudio(true));
        await Task.Delay(1500);
        helper.Connection.Send(new SetAudio(false));
        helper.Connection.Send(new RequestKeyFrame());
        Frame next;
        do
        {
            next = Next<Frame>(received);
            helper.Connection.Send(new FrameAck(next.FrameId)); // ordinary frames may come first
        } while (!next.IsKeyFrame);

        // H.264 through the real streamer: a key frame with one whole-frame tile that decodes
        if (H264Encoder.IsAvailable())
        {
            helper.Connection.Send(new SetCodec(TileCodec.H264));
            Frame h264;
            do
            {
                h264 = Next<Frame>(received);
                helper.Connection.Send(new FrameAck(h264.FrameId));
            } while (!(h264.IsKeyFrame && h264.Tiles.Count == 1 && h264.Tiles[0].Codec == TileCodec.H264));

            using var decoder = new H264Decoder();
            Assert.NotNull(decoder.Decode(h264.Tiles[0].Data, h264.Width, h264.Height));
        }

        helper.Kill();
        cts.Cancel();
        await reader;
    }

    private static T Next<T>(BlockingCollection<IMessage> received) where T : IMessage
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (received.TryTake(out var message, TimeSpan.FromMilliseconds(500)) && message is T match) return match;
        }
        throw new TimeoutException($"No {typeof(T).Name} from the helper");
    }
}

public class FileServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rs-files-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingSink _sink = new();
    private readonly FileService _service;
    private IReadOnlyList<string>? _clipboard;

    public FileServiceTests()
    {
        Directory.CreateDirectory(_root);
        _service = new FileService(_sink, new TempUserContext(_root), AgentLog.Null, paths => { _clipboard = paths; return true; });
    }

    public void Dispose()
    {
        _service.Dispose();
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void Upload_IsAssembledUnderAUniqueName()
    {
        File.WriteAllText(Path.Combine(_root, "a.txt"), "existing");
        var id = Guid.NewGuid();

        _service.Handle(new FileOffer(id, "a.txt", 6));
        var accept = Assert.IsType<FileAccept>(_sink.Messages.Last());
        Assert.True(accept.Accepted, accept.Error);
        Assert.Equal(Path.Combine(_root, "a (1).txt"), accept.SavedPath);

        _service.Handle(new FileChunk(id, "abc"u8.ToArray()));
        _service.Handle(new FileChunk(id, "def"u8.ToArray()));
        _service.Handle(new FileComplete(id));

        Assert.IsType<FileComplete>(_sink.Messages.Last());
        Assert.Equal("abcdef", File.ReadAllText(Path.Combine(_root, "a (1).txt")));
        Assert.Equal("existing", File.ReadAllText(Path.Combine(_root, "a.txt")));
        Assert.Empty(Directory.GetFiles(_root, "*.part"));
    }

    [Fact]
    public void CancelledUpload_LeavesNoPartialFile()
    {
        var id = Guid.NewGuid();
        _service.Handle(new FileOffer(id, "big.bin", 100));
        _service.Handle(new FileChunk(id, new byte[10]));
        _service.Handle(new FileCancel(id, "user"));

        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public void ShortUpload_IsRejected()
    {
        var id = Guid.NewGuid();
        _service.Handle(new FileOffer(id, "short.bin", 100));
        _service.Handle(new FileChunk(id, new byte[10]));
        _service.Handle(new FileComplete(id));

        Assert.IsType<FileCancel>(_sink.Messages.Last());
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public void TakeForOneReply_HugeFolder_IsCutByCount()
    {
        var entries = Enumerable.Range(0, FileService.MaxListedEntries + 100)
            .Select(i => new RemoteFileEntry($"f{i}", $@"C:\big\f{i}", false, i, DateTime.UtcNow));

        var (taken, truncated) = FileService.TakeForOneReply(entries);

        Assert.True(truncated);
        Assert.Equal(FileService.MaxListedEntries, taken.Count);
    }

    [Fact]
    public void TakeForOneReply_LongPaths_StayInsideTheMessageLimit()
    {
        var longName = new string('가', 4000); // 3 bytes each in UTF-8
        var entries = Enumerable.Range(0, 5000).Select(_ => new RemoteFileEntry(longName, longName, false, 1, DateTime.UtcNow));

        var (taken, truncated) = FileService.TakeForOneReply(entries);

        Assert.True(truncated);
        Assert.NotEmpty(taken);
        var reply = new DirListReply(@"C:\big", taken, "일부만 표시");
        byte[] payload = MessageSerializer.Serialize(reply);
        Assert.InRange(payload.Length, 1, FileService.MaxListedBytes + 1024);
        Assert.Equal(reply, MessageSerializer.Deserialize(payload));
    }

    [Fact]
    public void TakeForOneReply_OrdinaryFolder_IsWhole()
    {
        var (taken, truncated) = FileService.TakeForOneReply(new[] { new RemoteFileEntry("a", @"C:\a", true, 0, DateTime.UtcNow) });

        Assert.False(truncated);
        Assert.Single(taken);
    }

    [Fact]
    public void UnsafeName_IsRefused()
    {
        _service.Handle(new FileOffer(Guid.NewGuid(), @"..\evil.exe", 1));
        Assert.False(Assert.IsType<FileAccept>(_sink.Messages.Last()).Accepted);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(_root)!, "evil.exe"));
    }

    [Fact]
    public async Task Download_StreamsChunksThenComplete()
    {
        string path = Path.Combine(_root, "data.bin");
        var data = Enumerable.Range(0, ProtocolConstants.FileChunkSize + 10).Select(i => (byte)i).ToArray();
        File.WriteAllBytes(path, data);
        var id = Guid.NewGuid();

        _service.Handle(new FileDownloadRequest(id, path));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!_sink.Messages.OfType<FileComplete>().Any() && DateTime.UtcNow < deadline) await Task.Delay(20);

        var offer = _sink.Messages.OfType<FileOffer>().Single();
        Assert.Equal(("data.bin", (long)data.Length), (offer.FileName, offer.Size));
        Assert.Equal(data, _sink.Messages.OfType<FileChunk>().SelectMany(c => c.Data).ToArray());
    }

    [Fact]
    public async Task DirList_ReturnsFoldersFirst()
    {
        Directory.CreateDirectory(Path.Combine(_root, "zfolder"));
        File.WriteAllText(Path.Combine(_root, "afile.txt"), "x");

        _service.Handle(new DirListRequest(_root));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!_sink.Messages.OfType<DirListReply>().Any() && DateTime.UtcNow < deadline) await Task.Delay(20);

        var reply = _sink.Messages.OfType<DirListReply>().Single();
        Assert.Equal(new[] { "zfolder", "afile.txt" }, reply.Entries.Select(e => e.Name));
    }

    [Fact]
    public void ClipboardBatch_IsStagedWithItsFolderTree_AndPutOnTheClipboard()
    {
        var batch = Guid.NewGuid();
        var dirId = Guid.NewGuid();
        var fileId = Guid.NewGuid();

        _service.Handle(new ClipboardUploadEntry(batch, dirId, "폴더", 0, true));
        _service.Handle(new ClipboardUploadEntry(batch, fileId, "폴더/하위/a.txt", 3, false));
        _service.Handle(new FileChunk(fileId, "abc"u8.ToArray()));
        _service.Handle(new FileComplete(fileId));
        _service.Handle(new ClipboardUploadCommit(batch, new[] { "폴더" }));

        var done = Assert.IsType<ClipboardUploadDone>(_sink.Messages.Last());
        Assert.True(done.Success, done.Error);
        string staged = Path.Combine(_root, "clip", batch.ToString("N"), "폴더");
        Assert.Equal(new[] { staged }, _clipboard);
        Assert.Equal("abc", File.ReadAllText(Path.Combine(staged, "하위", "a.txt")));
    }

    [Fact]
    public void ClipboardCommit_ForUnknownBatch_AsksForAReupload()
    {
        _service.Handle(new ClipboardUploadCommit(Guid.NewGuid(), new[] { "a.txt" }));
        var done = Assert.IsType<ClipboardUploadDone>(_sink.Messages.Last());
        Assert.False(done.Success);
        Assert.Null(_clipboard);
    }

    [Fact]
    public void ClipboardEntry_WithEscapingPath_IsRefused()
    {
        _service.Handle(new ClipboardUploadEntry(Guid.NewGuid(), Guid.NewGuid(), "ok/../../evil.txt", 1, false));
        Assert.False(Assert.IsType<FileAccept>(_sink.Messages.Last()).Accepted);
    }

    private sealed class TempUserContext : IUserContext
    {
        private readonly string _root;
        public TempUserContext(string root) => _root = root;
        public T Run<T>(Func<T> action) => action();
        public string GetUploadDirectory() => _root;
        public string GetClipboardStagingDirectory() => Path.Combine(_root, "clip");
        public IReadOnlyList<RemoteFileEntry> GetRoots() => new[] { new RemoteFileEntry("root", _root, true, 0, DateTime.MinValue) };
    }

    private sealed class RecordingSink : IMessageSink
    {
        private readonly ConcurrentQueue<IMessage> _messages = new();
        public IReadOnlyList<IMessage> Messages => _messages.ToArray();
        public bool Send(IMessage message) { _messages.Enqueue(message); return true; }
        public Task WaitForFileCapacityAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

public class InputMathTests
{
    [Theory]
    [InlineData(0, 0, 1920, 0)]
    [InlineData(1919, 0, 1920, 65535)]
    [InlineData(-1920, -1920, 3840, 0)]
    [InlineData(1919, -1920, 3840, 65535)]
    [InlineData(5000, 0, 1920, 65535)]
    [InlineData(-5, 0, 1920, 0)]
    public void ToAbsolute_MapsEdgesToTheFullRange(int pixel, int origin, int size, int expected)
    {
        Assert.Equal(expected, InputMath.ToAbsolute(pixel, origin, size));
    }
}

/// <summary>Viewer → TLS → agent server → real helper process, end to end on this machine.</summary>
public class EndToEndTests
{
    [Fact]
    public async Task Viewer_ReceivesMonitorsAndFramesThroughTheRealHelper()
    {
        string certDir = Path.Combine(Path.GetTempPath(), "rs-e2e-" + Guid.NewGuid().ToString("N"));
        string exe = Path.Combine(AppContext.BaseDirectory, "RemoteSwitcher.Agent.exe");
        await using var server = new AgentServer(new AgentServerOptions(
            new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0),
            CertificateStore.LoadOrCreate(certDir, machineWide: false),
            new AllowAuthenticator(), new ConsoleHelperLauncher(exe), AgentLog.Null));
        server.Start();

        try
        {
            var result = await RemoteSwitcher.Protocol.Client.AgentClient.ConnectAsync(
                new RemoteSwitcher.Protocol.Client.AgentConnectOptions("127.0.0.1", server.Port, "u", "p", null, "E2E"), CancellationToken.None);
            Assert.True(result.IsSuccess, result.Message);
            await using var client = result.Client!;
            var received = new BlockingCollection<IMessage>();
            client.MessageReceived += received.Add;
            client.Start();
            client.Send(new SetQuality(QualityPreset.Low));

            var deadline = DateTime.UtcNow.AddSeconds(30);
            MonitorList? monitors = null;
            int frames = 0;
            while (DateTime.UtcNow < deadline && (monitors == null || frames < 2))
            {
                if (!received.TryTake(out var message, TimeSpan.FromMilliseconds(500))) continue;
                if (message is MonitorList list) monitors = list;
                if (message is Frame frame)
                {
                    frames++;
                    client.Send(new FrameAck(frame.FrameId));
                    client.Send(new RequestKeyFrame()); // forces another frame even on a still screen
                }
            }

            Assert.NotNull(monitors);
            Assert.True(frames >= 2, $"Only {frames} frame(s) arrived");
        }
        finally
        {
            try { Directory.Delete(certDir, true); } catch { }
        }
    }

    private sealed class AllowAuthenticator : IAuthenticator
    {
        public AuthOutcome Authenticate(string userName, string password) => AuthOutcome.Ok;
    }
}

public class ClipboardFileListerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rs-lister-" + Guid.NewGuid().ToString("N"));

    public ClipboardFileListerTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "folder", "sub"));
        File.WriteAllText(Path.Combine(_root, "folder", "sub", "b.txt"), "12345");
        File.WriteAllText(Path.Combine(_root, "a.txt"), "1");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void ExpandsFoldersWithPathsRelativeToTheCopiedItem()
    {
        var (entries, truncated, skipped) = RemoteSwitcher.Protocol.Files.ClipboardFileLister.List(new[] { Path.Combine(_root, "a.txt"), Path.Combine(_root, "folder") + "\\" });

        Assert.False(truncated);
        Assert.Empty(skipped);
        Assert.Equal(new[] { "a.txt", "folder", "folder/sub", "folder/sub/b.txt" }, entries.Select(e => e.RelativePath));
        Assert.Equal(5, entries.Single(e => e.RelativePath == "folder/sub/b.txt").Size);
        Assert.True(entries.Single(e => e.RelativePath == "folder").IsDirectory);
    }

    [FactWhenFolderDenyWorks]
    public void UnreadableSubfolder_IsSkipped_AndTheRestIsStillListed()
    {
        // "a-locked" comes before "sub": everything after the unreadable folder must still be listed
        string locked = Path.Combine(_root, "folder", "a-locked");
        Directory.CreateDirectory(locked);
        File.WriteAllText(Path.Combine(locked, "secret.txt"), "x");
        using (FolderDeny.Listing(locked))
        {
            var (entries, truncated, skipped) = RemoteSwitcher.Protocol.Files.ClipboardFileLister.List(new[] { Path.Combine(_root, "folder"), Path.Combine(_root, "a.txt") });

            Assert.False(truncated); // not "too many files"
            Assert.Equal(new[] { "folder/a-locked" }, skipped);
            Assert.Equal(new[] { "folder", "folder/sub", "folder/sub/b.txt", "a.txt" }, entries.Select(e => e.RelativePath));
        }
    }
}
