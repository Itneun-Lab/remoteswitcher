using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net;
using RemoteSwitcher.Agent;
using RemoteSwitcher.Agent.Server;
using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Client;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Live.Tests;

public class AgentServerIntegrationTests : IAsyncLifetime
{
    private readonly string _certDir = Path.Combine(Path.GetTempPath(), "rs-agent-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeHelperLauncher _launcher = new();
    private AgentServer _server = null!;

    public Task InitializeAsync()
    {
        var certificate = CertificateStore.LoadOrCreate(_certDir, machineWide: false);
        _server = new AgentServer(new AgentServerOptions(new IPEndPoint(IPAddress.Loopback, 0), certificate,
            new FakeAuthenticator(), _launcher, AgentLog.Null)
        {
            MachineName = "TEST-PC",
        });
        _server.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        try { Directory.Delete(_certDir, true); } catch { }
    }

    private AgentConnectOptions Options(string password = FakeAuthenticator.Password, string? pin = null) =>
        new("127.0.0.1", _server.Port, "admin", password, pin, "HOME");

    [Fact]
    public async Task WrongPassword_IsRejected()
    {
        var result = await AgentClient.ConnectAsync(Options("wrong"), CancellationToken.None);
        Assert.Equal(AgentConnectStatus.AuthFailed, result.Status);
        Assert.Null(result.Client);
    }

    [Fact]
    public async Task RepeatedFailures_LockTheAddressOut()
    {
        for (int i = 0; i < 5; i++)
        {
            await AgentClient.ConnectAsync(Options("wrong"), CancellationToken.None);
        }
        var result = await AgentClient.ConnectAsync(Options(), CancellationToken.None);
        Assert.Equal(AgentConnectStatus.LockedOut, result.Status);
        Assert.True(result.RetryAfterSeconds > 0);
    }

    [Fact]
    public async Task HugeFirstMessage_BeforeSignIn_ClosesTheConnectionAtOnce()
    {
        // Claims a 64 MB message: the agent must not allocate it and wait 15 s for the body
        await using var ssl = await OpenTlsAsync(_server.Port);
        await ssl.WriteAsync(new byte[] { 0xFF, 0xFF, 0xFF, 0x03 });
        await ssl.FlushAsync();

        Assert.True(await ClosedWithinAsync(ssl, TimeSpan.FromSeconds(3)), "connection still open");
    }

    [Fact]
    public async Task OpenHandshakes_FromOneAddress_AreCapped()
    {
        var launcher = new FakeHelperLauncher();
        await using var server = new AgentServer(new AgentServerOptions(new IPEndPoint(IPAddress.Loopback, 0),
            CertificateStore.LoadOrCreate(_certDir, machineWide: false), new FakeAuthenticator(), launcher, AgentLog.Null)
        {
            MaxHandshakesPerSource = 2,
        });
        server.Start();

        // Two connections that never sign in hold this address's handshake slots
        await using var first = await OpenTlsAsync(server.Port);
        await using var second = await OpenTlsAsync(server.Port);

        await Assert.ThrowsAnyAsync<Exception>(() => OpenTlsAsync(server.Port).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ParallelWrongPasswords_FromOneAddress_GetNoMoreGuessesThanTheLimit()
    {
        var authenticator = new CountingAuthenticator(TimeSpan.FromMilliseconds(100));
        await using var server = new AgentServer(new AgentServerOptions(new IPEndPoint(IPAddress.Loopback, 0),
            CertificateStore.LoadOrCreate(_certDir, machineWide: false), authenticator, new FakeHelperLauncher(), AgentLog.Null)
        {
            Lockout = new AuthLockout(3),
        });
        server.Start();

        var attempts = Enumerable.Range(0, 20).Select(_ => AgentClient.ConnectAsync(
            new AgentConnectOptions("127.0.0.1", server.Port, "admin", "wrong", null, "HOME"), CancellationToken.None));
        await Task.WhenAll(attempts);

        Assert.True(authenticator.Calls <= 3, $"{authenticator.Calls} passwords were tried");
    }

    [Fact]
    public async Task ParallelSignIns_FromOneAddress_AllGetThrough()
    {
        // A second tab or an automatic reconnect at the same moment is not an attack: queued, not refused
        var attempts = Enumerable.Range(0, 3).Select(_ => AgentClient.ConnectAsync(Options(), CancellationToken.None)).ToList();
        var results = await Task.WhenAll(attempts);
        try
        {
            Assert.All(results, r => Assert.Equal(AgentConnectStatus.Connected, r.Status));
        }
        finally
        {
            foreach (var r in results) if (r.Client != null) await r.Client.DisposeAsync();
        }
    }

    private static async Task<System.Net.Security.SslStream> OpenTlsAsync(int port)
    {
        var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        var ssl = new System.Net.Security.SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        try
        {
            await ssl.AuthenticateAsClientAsync(ProtocolConstants.TlsTargetHost);
            return ssl;
        }
        catch
        {
            await ssl.DisposeAsync();
            throw;
        }
    }

    private static async Task<bool> ClosedWithinAsync(Stream stream, TimeSpan timeout)
    {
        var buffer = new byte[256];
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            while (await stream.ReadAsync(buffer, cts.Token) > 0) { }
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (IOException) { return true; }
    }

    [Fact]
    public async Task Success_RelaysFramesAndAcksBetweenViewerAndHelper()
    {
        var result = await AgentClient.ConnectAsync(Options(), CancellationToken.None);
        Assert.True(result.IsSuccess, result.Message);
        Assert.Equal("TEST-PC", result.MachineName);
        Assert.False(string.IsNullOrEmpty(result.Fingerprint));

        await using var client = result.Client!;
        var received = new BlockingCollection<IMessage>();
        client.MessageReceived += received.Add;
        client.Start();

        var helper = await _launcher.NextHelper.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new ClientInfo("HOME"), await helper.ReadAsync());

        helper.Send(new Frame(1, 10, 10, true, Array.Empty<FrameTile>()));
        Assert.Equal(new Frame(1, 10, 10, true, Array.Empty<FrameTile>()), Take(received));

        client.Send(new FrameAck(1));
        Assert.Equal(new FrameAck(1), await helper.ReadAsync());
    }

    [Fact]
    public async Task ClipboardText_SentBeforeTheHelperIsUp_ReachesTheHelper()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _launcher.HoldLaunch = hold;
        var result = await AgentClient.ConnectAsync(Options(), CancellationToken.None);
        Assert.True(result.IsSuccess, result.Message);
        await using var client = result.Client!;
        client.Start();

        client.Send(new ClipboardText("copied before connect")); // what the viewer sends right after connecting
        await Task.Delay(300);
        hold.SetResult();

        var helper = await _launcher.NextHelper.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new ClientInfo("HOME"), await helper.ReadAsync());
        Assert.Equal(new ClipboardText("copied before connect"), await helper.ReadAsync());
    }

    [Fact]
    public async Task PinnedFingerprintMismatch_IsRejected()
    {
        var result = await AgentClient.ConnectAsync(Options(pin: new string('A', 64)), CancellationToken.None);
        Assert.Equal(AgentConnectStatus.CertificateMismatch, result.Status);
    }

    [Fact]
    public async Task MatchingPinnedFingerprint_IsAccepted()
    {
        var first = await AgentClient.ConnectAsync(Options(), CancellationToken.None);
        await first.Client!.DisposeAsync();

        var second = await AgentClient.ConnectAsync(Options(pin: first.Fingerprint), CancellationToken.None);
        Assert.True(second.IsSuccess, second.Message);
        await second.Client!.DisposeAsync();
    }

    [Fact]
    public async Task SecondViewer_ReplacesTheFirst()
    {
        var first = await AgentClient.ConnectAsync(Options(), CancellationToken.None);
        var disconnected = new TaskCompletionSource<DisconnectReason>();
        first.Client!.Disconnected += (reason, _) => disconnected.TrySetResult(reason);
        first.Client.Start();

        var second = await AgentClient.ConnectAsync(Options(), CancellationToken.None);
        Assert.True(second.IsSuccess);

        Assert.Equal(DisconnectReason.Replaced, await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await first.Client.DisposeAsync();
        await second.Client!.DisposeAsync();
    }

    [Fact]
    public async Task SkippedVersion_IsClosedBeforeSigningIn_SoTheViewerStays()
    {
        // While an updated agent restarts, the app keeps meeting the old one: it must not replace the viewer each time
        var first = await AgentClient.ConnectAsync(Options(), CancellationToken.None);
        Assert.True(first.IsSuccess, first.Message);
        var disconnected = new TaskCompletionSource<DisconnectReason>();
        first.Client!.Disconnected += (reason, _) => disconnected.TrySetResult(reason);
        first.Client.Start();

        for (int i = 0; i < 3; i++)
        {
            var skipped = await AgentClient.ConnectAsync(Options() with { SkipAgentVersion = first.Client.AgentVersion }, CancellationToken.None);
            Assert.Equal(AgentConnectStatus.SkippedVersion, skipped.Status);
            Assert.Null(skipped.Client);
            Assert.False(skipped.IsPermanentFailure);
            Assert.Equal(first.Client.AgentVersion, skipped.AgentVersion);
        }

        await Task.Delay(300);
        Assert.False(disconnected.Task.IsCompleted, "the viewer was replaced");
        await first.Client.DisposeAsync();
    }

    [Fact]
    public async Task SkippedVersion_NeverSignsIn_SoItCannotLockTheAddressOut()
    {
        var probe = await AgentClient.ConnectAsync(Options(), CancellationToken.None);
        string version = probe.Client!.AgentVersion;
        await probe.Client.DisposeAsync();

        for (int i = 0; i < 6; i++)
        {
            var skipped = await AgentClient.ConnectAsync(Options("wrong") with { SkipAgentVersion = version }, CancellationToken.None);
            Assert.Equal(AgentConnectStatus.SkippedVersion, skipped.Status);
        }

        var result = await AgentClient.ConnectAsync(Options(), CancellationToken.None);
        Assert.True(result.IsSuccess, result.Message);
        await result.Client!.DisposeAsync();
    }

    [Fact]
    public async Task AnotherVersionThanTheSkippedOne_SignsIn()
    {
        var result = await AgentClient.ConnectAsync(Options() with { SkipAgentVersion = "0.0.1" }, CancellationToken.None);
        Assert.True(result.IsSuccess, result.Message);
        await result.Client!.DisposeAsync();
    }

    [Fact]
    public async Task HelperCrash_IsReportedAndTheNewHelperGetsTheSelectedMonitor()
    {
        var result = await AgentClient.ConnectAsync(Options(), CancellationToken.None);
        await using var client = result.Client!;
        var received = new BlockingCollection<IMessage>();
        client.MessageReceived += received.Add;
        client.Start();

        var helper = await _launcher.NextHelper.WaitAsync(TimeSpan.FromSeconds(10));
        await helper.ReadAsync(); // ClientInfo
        client.Send(new SelectMonitor(1));
        Assert.Equal(new SelectMonitor(1), await helper.ReadAsync());

        _launcher.ResetNext();
        await helper.DisposeAsync(); // the helper "crashes"

        var status = Assert.IsType<Status>(Take(received));
        Assert.Equal(AgentStatus.HelperStarting, status.Code);

        var restarted = await _launcher.NextHelper.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new ClientInfo("HOME"), await restarted.ReadAsync());
        Assert.Equal(new SelectMonitor(1), await restarted.ReadAsync());
    }

    [Fact]
    public async Task HelperCrash_ReplaysAudio_AndDropsH264ToJpeg()
    {
        var result = await AgentClient.ConnectAsync(Options(), CancellationToken.None);
        await using var client = result.Client!;
        var received = new BlockingCollection<IMessage>();
        client.MessageReceived += received.Add;
        client.Start();

        var helper = await _launcher.NextHelper.WaitAsync(TimeSpan.FromSeconds(10));
        await helper.ReadAsync(); // ClientInfo
        client.Send(new SetCodec(TileCodec.H264));
        client.Send(new SetAudio(true));
        Assert.Equal(new SetCodec(TileCodec.H264), await helper.ReadAsync());
        Assert.Equal(new SetAudio(true), await helper.ReadAsync());

        _launcher.ResetNext();
        await helper.DisposeAsync(); // crash

        var restarted = await _launcher.NextHelper.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new ClientInfo("HOME"), await restarted.ReadAsync());
        Assert.Equal(new SetCodec(TileCodec.Jpeg), await restarted.ReadAsync());
        Assert.Equal(new SetAudio(true), await restarted.ReadAsync());
    }

    [Fact]
    public async Task HelperEnding_AfterRunningAWhile_KeepsH264_UntilItEndsAgainSoonAfter()
    {
        // Signing out on the remote PC ends a helper that has been running: not a codec crash
        var launcher = new FakeHelperLauncher();
        await using var server = new AgentServer(new AgentServerOptions(new IPEndPoint(IPAddress.Loopback, 0),
            CertificateStore.LoadOrCreate(_certDir, machineWide: false), new FakeAuthenticator(), launcher, AgentLog.Null)
        {
            HelperEarlyExitWindow = TimeSpan.FromMilliseconds(300),
        });
        server.Start();
        var result = await AgentClient.ConnectAsync(new AgentConnectOptions("127.0.0.1", server.Port, "admin", FakeAuthenticator.Password, null, "HOME"), CancellationToken.None);
        await using var client = result.Client!;
        client.Start();

        var helper = await launcher.NextHelper.WaitAsync(TimeSpan.FromSeconds(10));
        await helper.ReadAsync(); // ClientInfo
        client.Send(new SetCodec(TileCodec.H264));
        Assert.Equal(new SetCodec(TileCodec.H264), await helper.ReadAsync());

        await Task.Delay(600); // ran longer than the early-exit window
        launcher.ResetNext();
        await helper.DisposeAsync();

        var second = await launcher.NextHelper.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new ClientInfo("HOME"), await second.ReadAsync());
        Assert.Equal(new SetCodec(TileCodec.H264), await second.ReadAsync());

        // Ends again right after the last end: something is wrong with it, plain JPEG from now on
        await Task.Delay(600);
        launcher.ResetNext();
        await second.DisposeAsync();

        var third = await launcher.NextHelper.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new ClientInfo("HOME"), await third.ReadAsync());
        Assert.Equal(new SetCodec(TileCodec.Jpeg), await third.ReadAsync());
    }

    [Fact]
    public async Task Upload_ToAHelperThatIsNotReading_HoldsTheViewerBack_AndArrivesWhole()
    {
        var result = await AgentClient.ConnectAsync(Options(), CancellationToken.None);
        await using var client = result.Client!;
        client.Start();
        var helper = await _launcher.NextHelper.WaitAsync(TimeSpan.FromSeconds(10));
        await helper.ReadAsync(); // ClientInfo

        // Far more than the queues and socket buffers on the way can hold
        const int chunks = 2048; // 128 MB
        var id = Guid.NewGuid();
        var data = new byte[ProtocolConstants.FileChunkSize];
        int sent = 0;
        var upload = Task.Run(async () =>
        {
            for (; sent < chunks; Interlocked.Increment(ref sent))
            {
                await client.WaitForFileCapacityAsync(CancellationToken.None);
                client.Send(new FileChunk(id, data));
            }
            client.Send(new FileComplete(id));
        });

        // The helper reads nothing: the viewer must come to a stop well short of the end
        int before;
        do
        {
            before = Volatile.Read(ref sent);
            await Task.Delay(500);
        }
        while (!upload.IsCompleted && Volatile.Read(ref sent) != before);
        Assert.False(upload.IsCompleted, "the service took the whole upload while the helper read nothing");

        for (int i = 0; i < chunks; i++) Assert.IsType<FileChunk>(await helper.ReadAsync());
        Assert.Equal(new FileComplete(id), await helper.ReadAsync());
        await upload.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task SendSas_WithoutService_ReturnsANotice()
    {
        var result = await AgentClient.ConnectAsync(Options(), CancellationToken.None);
        await using var client = result.Client!;
        var received = new BlockingCollection<IMessage>();
        client.MessageReceived += received.Add;
        client.Start();
        await _launcher.NextHelper.WaitAsync(TimeSpan.FromSeconds(10));

        client.Send(new SendSas());

        Assert.Equal(AgentStatus.Notice, Assert.IsType<Status>(Take(received)).Code);
    }

    private static IMessage Take(BlockingCollection<IMessage> received)
    {
        Assert.True(received.TryTake(out var message, TimeSpan.FromSeconds(10)), "Timed out waiting for a message");
        return message!;
    }

    private sealed class FakeAuthenticator : IAuthenticator
    {
        public const string Password = "correct";

        public AuthOutcome Authenticate(string userName, string password) =>
            password == Password ? AuthOutcome.Ok : new AuthOutcome(false, AuthFailure.InvalidCredentials, "bad");
    }

    /// <summary>Always refuses, slowly (like LogonUser), and counts the passwords it was asked to check.</summary>
    private sealed class CountingAuthenticator(TimeSpan delay) : IAuthenticator
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public AuthOutcome Authenticate(string userName, string password)
        {
            Interlocked.Increment(ref _calls);
            Thread.Sleep(delay);
            return new AuthOutcome(false, AuthFailure.InvalidCredentials, "bad");
        }
    }

    /// <summary>The fake helper side of the pipe, driven by the test.</summary>
    internal sealed class FakeHelper : IAsyncDisposable
    {
        private readonly FramedConnection _connection;

        public FakeHelper(Stream stream)
        {
            _connection = new FramedConnection(stream);
            _connection.Start();
        }

        public void Send(IMessage message) => _connection.Send(message);

        public async Task<IMessage?> ReadAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return await _connection.ReadAsync(timeout.Token);
        }

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }

    private sealed class FakeHelperLauncher : IHelperLauncher
    {
        private TaskCompletionSource<FakeHelper> _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<FakeHelper> NextHelper => _next.Task;

        public void ResetNext() => _next = new TaskCompletionSource<FakeHelper>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>While set, a launch waits for it (a helper that takes a while to start).</summary>
        public TaskCompletionSource? HoldLaunch { get; set; }

        public async Task<IHelperConnection> LaunchAsync(CancellationToken cancellationToken)
        {
            if (HoldLaunch is { } hold) await hold.Task.WaitAsync(cancellationToken);
            var (server, client) = await FramedConnectionTests.CreatePipePairAsync();
            _next.TrySetResult(new FakeHelper(client));
            return new FakeHelperConnection(server);
        }
    }

    private sealed class FakeHelperConnection : IHelperConnection
    {
        private readonly Stream _stream;

        public FakeHelperConnection(Stream stream)
        {
            _stream = stream;
            Connection = new FramedConnection(stream);
            Connection.Start();
        }

        public FramedConnection Connection { get; }
        public uint SessionId => 1;
        public void Kill() => _stream.Dispose();
        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }
}
