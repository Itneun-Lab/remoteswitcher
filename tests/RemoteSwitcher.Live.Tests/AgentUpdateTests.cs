using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using RemoteSwitcher.Agent;
using RemoteSwitcher.Agent.Server;
using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Client;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Live.Tests;

public class AgentUpdateTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rs-update-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingInstaller _installer = new();
    private AgentServer _server = null!;

    public Task InitializeAsync()
    {
        _server = new AgentServer(new AgentServerOptions(new IPEndPoint(IPAddress.Loopback, 0),
            CertificateStore.LoadOrCreate(Path.Combine(_dir, "cert"), machineWide: false),
            new AllowAuthenticator(), new NoHelperLauncher(), AgentLog.Null)
        {
            AgentVersion = "1.2.1",
            UpdateDirectory = Path.Combine(_dir, "update"),
            UpdateInstaller = _installer,
        });
        _server.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public async Task SameProtocol_AgentReceivesTheInstallerAndRunsIt()
    {
        var result = await AgentClient.ConnectAsync(Options(ProtocolConstants.Version), CancellationToken.None);
        Assert.True(result.IsSuccess, result.Message);
        Assert.Equal("1.2.1", result.Client!.AgentVersion);
        Assert.True(result.Client.ProtocolMatches);

        var payload = RandomNumberGenerator.GetBytes(200_000);
        var status = await SendUpdateAsync(result.Client, payload, SHA256.HashData(payload));

        Assert.True(status.Success, status.Message);
        string installed = await _installer.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(payload, File.ReadAllBytes(installed));
    }

    [Fact]
    public async Task OtherProtocol_CanStillSignInAndUpdate()
    {
        var result = await AgentClient.ConnectAsync(Options(ProtocolConstants.Version - 1), CancellationToken.None);
        Assert.True(result.IsSuccess, result.Message);
        Assert.False(result.Client!.ProtocolMatches);

        var payload = RandomNumberGenerator.GetBytes(70_000);
        var status = await SendUpdateAsync(result.Client, payload, SHA256.HashData(payload));

        Assert.True(status.Success, status.Message);
        await _installer.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CorruptedInstaller_IsRejectedAndNotRun()
    {
        var result = await AgentClient.ConnectAsync(Options(ProtocolConstants.Version), CancellationToken.None);
        var payload = RandomNumberGenerator.GetBytes(10_000);

        var status = await SendUpdateAsync(result.Client!, payload, new byte[32]);

        Assert.False(status.Success);
        await Task.Delay(1500);
        Assert.False(_installer.Started.Task.IsCompleted);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "update")));
    }

    [Fact]
    public async Task ReceivedInstaller_CannotBeChangedUntilItHasRun_AndStillStarts()
    {
        var checks = new TaskCompletionSource<(Exception? Write, Exception? Delete, Exception? Start)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _installer.OnInstall = path => checks.TrySetResult((
            Record.Exception(() => new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose()),
            Record.Exception(() => File.Delete(path)),
            Record.Exception(() => new SilentInstaller().Install(path))));

        var result = await AgentClient.ConnectAsync(Options(ProtocolConstants.Version), CancellationToken.None);
        // A real program that ends at once: where.exe rejects the installer's /S
        var payload = File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "where.exe"));
        var status = await SendUpdateAsync(result.Client!, payload, SHA256.HashData(payload));

        Assert.True(status.Success, status.Message);
        var (write, delete, start) = await checks.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.IsType<IOException>(write);
        Assert.IsType<IOException>(delete);
        Assert.Null(start);
    }

    private AgentConnectOptions Options(int protocol) =>
        new("127.0.0.1", _server.Port, "u", "p", null, "TEST") { ProtocolVersion = protocol };

    private static async Task<AgentUpdateStatus> SendUpdateAsync(AgentClient client, byte[] payload, byte[] hash)
    {
        await using (client)
        {
            var received = new BlockingCollection<IMessage>();
            client.MessageReceived += received.Add;
            client.Start();

            client.Send(new AgentUpdateBegin("9.9.9", payload.Length));
            for (int offset = 0; offset < payload.Length; offset += ProtocolConstants.FileChunkSize)
            {
                client.Send(new AgentUpdateChunk(payload[offset..Math.Min(payload.Length, offset + ProtocolConstants.FileChunkSize)]));
            }
            client.Send(new AgentUpdateCommit(hash));

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (received.TryTake(out var message, TimeSpan.FromMilliseconds(200)) && message is AgentUpdateStatus status) return status;
            }
            throw new TimeoutException("No AgentUpdateStatus");
        }
    }

    private sealed class RecordingInstaller : IAgentUpdateInstaller
    {
        public TaskCompletionSource<string> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action<string>? OnInstall { get; set; }

        public void Install(string installerPath)
        {
            OnInstall?.Invoke(installerPath);
            Started.TrySetResult(installerPath);
        }
    }

    private sealed class AllowAuthenticator : IAuthenticator
    {
        public AuthOutcome Authenticate(string userName, string password) => AuthOutcome.Ok;
    }

    /// <summary>A helper that never answers: the update path must not depend on one.</summary>
    private sealed class NoHelperLauncher : IHelperLauncher
    {
        public Task<IHelperConnection> LaunchAsync(CancellationToken cancellationToken) =>
            Task.Delay(Timeout.Infinite, cancellationToken).ContinueWith<IHelperConnection>(_ => throw new OperationCanceledException(), TaskScheduler.Default);
    }
}
