using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Agent.Server;

public sealed record AgentServerOptions(
    IPEndPoint Endpoint,
    X509Certificate2 Certificate,
    IAuthenticator Authenticator,
    IHelperLauncher Launcher,
    AgentLog Log)
{
    public IConsoleSessionInfo? Console { get; init; }
    public ISasSender? Sas { get; init; }
    public AuthLockout Lockout { get; init; } = new();
    public string MachineName { get; init; } = Environment.MachineName;
    public string AgentVersion { get; init; } = typeof(AgentServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>Where received agent installers are written; null disables updates (console mode).</summary>
    public string? UpdateDirectory { get; init; }
    public IAgentUpdateInstaller? UpdateInstaller { get; init; }

    /// <summary>
    /// A helper that ends this soon after starting counts as crashed (H.264 is dropped for JPEG); one that ran
    /// longer ended for another reason (sign-out), unless it ends again within <see cref="RepeatedExitWindow"/>.
    /// </summary>
    public TimeSpan HelperEarlyExitWindow { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan RepeatedExitWindow { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Connections not signed in yet, per source address and in all (see <see cref="HandshakeLimiter"/>).</summary>
    public int MaxHandshakesPerSource { get; init; } = 4;
    public int MaxHandshakes { get; init; } = 32;

    /// <summary>Windows password checks at once; each blocks a thread for as long as LogonUser takes.</summary>
    public int MaxConcurrentLogons { get; init; } = 4;
}

/// <summary>
/// Accepts viewers: TLS, Hello, Auth, then one <see cref="ClientSession"/> at a time (a new viewer replaces
/// the previous one).
/// </summary>
public sealed class AgentServer : IAsyncDisposable
{
    private readonly AgentServerOptions _options;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _handlers = new();
    private readonly object _lock = new();
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private ClientSession? _current;
    private Task _acceptLoop = Task.CompletedTask;

    /// <summary>Hello and Auth are a few hundred bytes; nothing larger is read before sign-in.</summary>
    private const int MaxPreAuthMessage = 16 * 1024;
    private readonly HandshakeLimiter _handshakes;
    private readonly KeyedGate _signIns = new();
    private readonly SemaphoreSlim _logons;

    public AgentServer(AgentServerOptions options)
    {
        _options = options;
        _handshakes = new HandshakeLimiter(options.MaxHandshakesPerSource, options.MaxHandshakes);
        _logons = new SemaphoreSlim(options.MaxConcurrentLogons, options.MaxConcurrentLogons);
        _listener = new TcpListener(options.Endpoint);
        if (options.Endpoint.Address.Equals(IPAddress.IPv6Any))
        {
            // Tailscale names can resolve to IPv6 (fd7a:115c:a1e0::/48) as well as 100.x IPv4
            _listener.Server.DualMode = true;
        }
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public void Start()
    {
        _listener.Start();
        _options.Log.Info($"Listening on {_listener.LocalEndpoint}");
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public async Task StopAsync()
    {
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel();
        try { _listener.Stop(); } catch { }

        ClientSession? current;
        lock (_lock) current = _current;
        if (current != null)
        {
            await current.CloseAsync(new Disconnect(DisconnectReason.ServerShutdown, "원격 도구가 종료되었습니다.")).ConfigureAwait(false);
        }

        Task[] handlers;
        lock (_lock) handlers = _handlers.ToArray();
        try { await Task.WhenAll(handlers.Append(_acceptLoop)).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException ex)
            {
                _options.Log.Warn($"Accept failed: {ex.Message}");
                continue;
            }

            var handler = Task.Run(() => HandleClientAsync(tcp));
            lock (_lock)
            {
                _handlers.RemoveAll(t => t.IsCompleted);
                _handlers.Add(handler);
            }
        }
    }

    /// <summary>A viewer of another protocol version: only the frozen update messages (and keep-alive) are served.</summary>
    private async Task RunUpdateOnlyAsync(FramedConnection connection)
    {
        using var updater = new AgentUpdater(connection, _options.UpdateDirectory, _options.UpdateInstaller, _options.Log);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        try
        {
            while (await connection.ReadAsync(timeout.Token).ConfigureAwait(false) is { } message)
            {
                switch (message)
                {
                    case Ping ping: connection.Send(new Pong(ping.Timestamp)); break;
                    case Disconnect: return;
                    default: updater.Handle(message); break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            await connection.CloseAsync(null, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
    }

    private async Task HandleClientAsync(TcpClient tcp)
    {
        var remoteAddress = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address;
        string remote = remoteAddress == null ? "?" : (remoteAddress.IsIPv4MappedToIPv6 ? remoteAddress.MapToIPv4() : remoteAddress).ToString();
        FramedConnection? connection = null;
        if (!_handshakes.TryEnter(remote))
        {
            _options.Log.Warn($"{remote}: too many connections waiting to sign in; refused");
            tcp.Dispose();
            return;
        }
        bool inHandshake = true;
        try
        {
            tcp.NoDelay = true;
            var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);

            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            handshake.CancelAfter(ProtocolConstants.HandshakeTimeout);

            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _options.Certificate,
                ClientCertificateRequired = false,
            }, handshake.Token).ConfigureAwait(false);

            connection = new FramedConnection(ssl);
            connection.Start();

            // Before sign-in only a small Hello, then a small Auth, are read: nothing else is parsed or allocated
            if (await connection.ReadAsync(handshake.Token, MaxPreAuthMessage, MessageType.Hello).ConfigureAwait(false) is not Hello hello) return;
            connection.Send(new HelloReply(ProtocolConstants.Version, _options.AgentVersion, _options.MachineName));
            // Another protocol may still sign in, but only to update this agent (see RunUpdateOnlyAsync)
            bool updateOnly = hello.ProtocolVersion != ProtocolConstants.Version;
            if (updateOnly) _options.Log.Info($"{remote}: protocol {hello.ProtocolVersion} (ours {ProtocolConstants.Version}); update-only");

            if (await connection.ReadAsync(handshake.Token, MaxPreAuthMessage, MessageType.Auth).ConfigureAwait(false) is not Auth auth) return;

            // One password check at a time per address, after the lockout check: parallel connections cannot
            // get more guesses than the lockout allows
            using (await _signIns.EnterAsync(remote, handshake.Token).ConfigureAwait(false))
            {
                if (_options.Lockout.IsLocked(remote, out var remaining))
                {
                    int seconds = (int)Math.Ceiling(remaining.TotalSeconds);
                    await connection.CloseAsync(new AuthResult(false, AuthFailure.LockedOut,
                        $"로그인 실패가 반복되어 {seconds}초 동안 접속이 제한됩니다.", seconds)).ConfigureAwait(false);
                    return;
                }

                AuthOutcome outcome;
                await _logons.WaitAsync(handshake.Token).ConfigureAwait(false);
                try
                {
                    outcome = await Task.Run(() => _options.Authenticator.Authenticate(auth.UserName, auth.Password)).ConfigureAwait(false);
                }
                finally
                {
                    _logons.Release();
                }

                if (!outcome.Success)
                {
                    if (outcome.Failure == AuthFailure.InvalidCredentials) _options.Lockout.RecordFailure(remote);
                    _options.Log.Warn($"{remote}: authentication failed for '{auth.UserName}' ({outcome.Failure})");
                    await connection.CloseAsync(new AuthResult(false, outcome.Failure, outcome.Message, 0)).ConfigureAwait(false);
                    return;
                }
                _options.Lockout.RecordSuccess(remote);
            }

            _handshakes.Exit(remote);
            inHandshake = false;
            connection.Send(new AuthResult(true, AuthFailure.None, "", 0));
            _options.Log.Info($"{remote}: '{auth.UserName}' connected from {hello.ClientName}");

            if (updateOnly)
            {
                await RunUpdateOnlyAsync(connection).ConfigureAwait(false);
                return;
            }

            var updater = new AgentUpdater(connection, _options.UpdateDirectory, _options.UpdateInstaller, _options.Log);
            var session = new ClientSession(connection, hello.ClientName, _options.Launcher, _options.Console, _options.Sas, _options.Log, updater,
                _options.HelperEarlyExitWindow, _options.RepeatedExitWindow);
            connection = null; // owned by the session now

            // Only one viewer drives the screen: close the previous one before starting a new helper
            await _sessionGate.WaitAsync(_cts.Token).ConfigureAwait(false);
            try
            {
                ClientSession? previous;
                lock (_lock)
                {
                    previous = _current;
                    _current = session;
                }
                if (previous != null)
                {
                    _options.Log.Info("Replacing the previous viewer");
                    await previous.CloseAsync(new Disconnect(DisconnectReason.Replaced, "다른 곳에서 이 PC에 원격 접속해 연결이 종료되었습니다.")).ConfigureAwait(false);
                }
            }
            finally
            {
                _sessionGate.Release();
            }

            await session.RunAsync(_cts.Token).ConfigureAwait(false);
            lock (_lock)
            {
                if (_current == session) _current = null;
            }
            _options.Log.Info($"{remote}: session ended");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _options.Log.Warn($"{remote}: connection failed: {ex.Message}");
        }
        finally
        {
            if (inHandshake) _handshakes.Exit(remote);
            if (connection != null) await connection.DisposeAsync().ConfigureAwait(false);
            tcp.Dispose();
        }
    }
}
