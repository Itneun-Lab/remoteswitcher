using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Protocol.Client;

public enum AgentConnectStatus
{
    Connected,
    Unreachable,
    CertificateMismatch,
    TlsFailed,
    VersionMismatch,
    AuthFailed,
    NotAdministrator,
    LockedOut,
    Timeout,
    Error,

    /// <summary>The agent is <see cref="AgentConnectOptions.SkipAgentVersion"/>: closed before signing in.</summary>
    SkippedVersion,
}

public sealed record AgentConnectOptions(
    string Host,
    int Port,
    string UserName,
    string Password,
    string? PinnedFingerprint,
    string ClientName)
{
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// An agent of this version is closed right after it says its version, before the password is sent: the app waits
    /// for it to be replaced by its update, and signing in would replace any other viewer and start its helper.
    /// </summary>
    public string? SkipAgentVersion { get; init; }

    /// <summary>Tests only: pretend to be an app of another protocol version.</summary>
    internal int ProtocolVersion { get; init; } = ProtocolConstants.Version;
}

public sealed record AgentConnectResult(
    AgentConnectStatus Status,
    string Message,
    AgentClient? Client = null,
    string? Fingerprint = null,
    string? MachineName = null,
    int RetryAfterSeconds = 0)
{
    /// <summary>The agent's own version (from HelloReply), when the handshake got that far.</summary>
    public string? AgentVersion { get; init; }

    public bool IsSuccess => Status == AgentConnectStatus.Connected && Client != null;

    /// <summary>Retrying cannot help until the user changes something (password, fingerprint, agent version).</summary>
    public bool IsPermanentFailure => Status is AgentConnectStatus.CertificateMismatch or AgentConnectStatus.VersionMismatch
        or AgentConnectStatus.AuthFailed or AgentConnectStatus.NotAdministrator or AgentConnectStatus.LockedOut;
}

/// <summary>
/// The app side of a live connection: TCP + TLS (pinned self-signed certificate), Hello, Auth, then a
/// message stream with keep-alive pings. Events fire on a background thread.
/// </summary>
public sealed class AgentClient : IMessageSink, IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly FramedConnection _connection;
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _lastReceivedMs;
    private int _disconnected;
    private Task _readLoop = Task.CompletedTask;
    private Task _pingLoop = Task.CompletedTask;

    private AgentClient(TcpClient tcp, FramedConnection connection, string machineName, string fingerprint)
    {
        _tcp = tcp;
        _connection = connection;
        MachineName = machineName;
        Fingerprint = fingerprint;
    }

    public string MachineName { get; }
    public string Fingerprint { get; }

    /// <summary>Version of the agent program, e.g. "1.2.1".</summary>
    public string AgentVersion { get; private init; } = "";

    /// <summary>
    /// False when the agent speaks another protocol version: it then only accepts an update
    /// (<see cref="AgentUpdateBegin"/>) and the session cannot be used.
    /// </summary>
    public bool ProtocolMatches { get; private init; } = true;

    /// <summary>Last measured round trip in milliseconds, or -1 before the first pong.</summary>
    public int LatencyMs { get; private set; } = -1;

    public event Action<IMessage>? MessageReceived;

    /// <summary>Raised once with a user-facing reason; the agent's own reason when it sent one.</summary>
    public event Action<DisconnectReason, string>? Disconnected;

    public static async Task<AgentConnectResult> ConnectAsync(AgentConnectOptions options, CancellationToken cancellationToken)
    {
        var tcp = new TcpClient { NoDelay = true };
        FramedConnection? connection = null;
        string? fingerprint = null;
        bool pinMismatch = false;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.ConnectTimeout + ProtocolConstants.HandshakeTimeout);

        try
        {
            try
            {
                using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectTimeout.CancelAfter(options.ConnectTimeout);
                await tcp.ConnectAsync(options.Host, options.Port, connectTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                tcp.Dispose();
                return new AgentConnectResult(AgentConnectStatus.Unreachable,
                    $"원격 도구({options.Host}:{options.Port})에 연결할 수 없습니다. 원격 PC에 원격 도구가 설치되어 있는지, Tailscale이 연결되어 있는지 확인하세요.");
            }

            var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, certificate, _, _) =>
            {
                if (certificate == null) return false;
                fingerprint = CertificatePinning.Fingerprint(certificate);
                if (options.PinnedFingerprint != null && !CertificatePinning.Matches(options.PinnedFingerprint, fingerprint))
                {
                    pinMismatch = true;
                    return false;
                }
                // Self-signed by design: trust comes from the pinned fingerprint (trust on first use)
                return true;
            });

            try
            {
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = ProtocolConstants.TlsTargetHost,
                }, timeout.Token).ConfigureAwait(false);
            }
            catch (AuthenticationException) when (pinMismatch)
            {
                ssl.Dispose(); tcp.Dispose();
                return new AgentConnectResult(AgentConnectStatus.CertificateMismatch,
                    "원격 도구의 인증서가 처음 접속했을 때와 다릅니다. 원격 도구를 다시 설치했다면 호스트 편집에서 '지문 초기화'를 누르세요. 그렇지 않다면 다른 PC에 연결된 것일 수 있습니다.",
                    Fingerprint: fingerprint);
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException)
            {
                ssl.Dispose(); tcp.Dispose();
                return new AgentConnectResult(AgentConnectStatus.TlsFailed, $"보안 연결에 실패했습니다: {ex.Message}");
            }

            connection = new FramedConnection(ssl);
            connection.Start();

            connection.Send(new Hello(options.ProtocolVersion, options.ClientName));
            if (await connection.ReadAsync(timeout.Token).ConfigureAwait(false) is not HelloReply reply)
            {
                await connection.DisposeAsync().ConfigureAwait(false); tcp.Dispose();
                return new AgentConnectResult(AgentConnectStatus.Error, "원격 도구가 예상하지 못한 응답을 보냈습니다.");
            }

            if (options.SkipAgentVersion != null && reply.AgentVersion == options.SkipAgentVersion)
            {
                await connection.DisposeAsync().ConfigureAwait(false); tcp.Dispose();
                return new AgentConnectResult(AgentConnectStatus.SkippedVersion, $"원격 도구 v{reply.AgentVersion}이(가) 아직 실행 중입니다.")
                    { AgentVersion = reply.AgentVersion };
            }

            // A different protocol still goes on to Auth: once signed in, the app can update the agent.
            // (Agents before automatic updates disconnect here instead.)
            connection.Send(new Auth(options.UserName, options.Password));
            var authReply = await connection.ReadAsync(timeout.Token).ConfigureAwait(false);
            if (authReply is not AuthResult auth)
            {
                await connection.DisposeAsync().ConfigureAwait(false); tcp.Dispose();
                if (authReply is Disconnect { Reason: DisconnectReason.VersionMismatch } || reply.ProtocolVersion != options.ProtocolVersion)
                {
                    return new AgentConnectResult(AgentConnectStatus.VersionMismatch,
                        $"원격 도구(v{reply.AgentVersion})가 이 앱과 맞지 않고 자동 업데이트를 지원하지 않는 버전입니다. 이번 한 번만 원격 PC에 원격 도구를 직접 설치해 주세요. 다음부터는 자동으로 업데이트됩니다.")
                    { AgentVersion = reply.AgentVersion };
                }
                return new AgentConnectResult(AgentConnectStatus.Error,
                    authReply is Disconnect d ? d.Message : "원격 도구가 인증 응답 없이 연결을 끊었습니다.");
            }

            if (!auth.Success)
            {
                await connection.DisposeAsync().ConfigureAwait(false); tcp.Dispose();
                var status = auth.Failure switch
                {
                    AuthFailure.NotAdministrator => AgentConnectStatus.NotAdministrator,
                    AuthFailure.LockedOut => AgentConnectStatus.LockedOut,
                    _ => AgentConnectStatus.AuthFailed,
                };
                return new AgentConnectResult(status, auth.Message, Fingerprint: fingerprint, RetryAfterSeconds: auth.RetryAfterSeconds);
            }

            var client = new AgentClient(tcp, connection, reply.MachineName, fingerprint!)
            {
                AgentVersion = reply.AgentVersion,
                ProtocolMatches = reply.ProtocolVersion == options.ProtocolVersion,
            };
            return new AgentConnectResult(AgentConnectStatus.Connected, "연결됨", client, fingerprint, reply.MachineName)
            {
                AgentVersion = reply.AgentVersion,
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (connection != null) await connection.DisposeAsync().ConfigureAwait(false);
            tcp.Dispose();
            return new AgentConnectResult(AgentConnectStatus.Timeout, "원격 도구가 제때 응답하지 않았습니다.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (connection != null) await connection.DisposeAsync().ConfigureAwait(false);
            tcp.Dispose();
            return new AgentConnectResult(AgentConnectStatus.Error, $"연결 중 오류가 발생했습니다: {ex.Message}");
        }
        catch
        {
            if (connection != null) await connection.DisposeAsync().ConfigureAwait(false);
            tcp.Dispose();
            throw;
        }
    }

    public bool Send(IMessage message) => _connection.Send(message);

    public Task WaitForFileCapacityAsync(CancellationToken cancellationToken) =>
        _connection.WaitForFileCapacityAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disconnected, 1) == 0)
        {
            await _connection.CloseAsync(new Disconnect(DisconnectReason.Normal, "연결 해제"), TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        _cts.Cancel();
        await _connection.DisposeAsync().ConfigureAwait(false);
        _tcp.Dispose();
        try { await Task.WhenAll(_readLoop, _pingLoop).ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }

    /// <summary>Starts receiving. Subscribe to the events first so no early message is missed.</summary>
    public void Start()
    {
        if (_readLoop != Task.CompletedTask) return;
        _lastReceivedMs = _clock.ElapsedMilliseconds;
        _readLoop = Task.Run(ReadLoopAsync);
        _pingLoop = Task.Run(PingLoopAsync);
    }

    private async Task ReadLoopAsync()
    {
        DisconnectReason reason = DisconnectReason.Error;
        string message = "원격 도구와의 연결이 끊어졌습니다.";
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var received = await _connection.ReadAsync(_cts.Token).ConfigureAwait(false);
                if (received == null) break;
                Interlocked.Exchange(ref _lastReceivedMs, _clock.ElapsedMilliseconds);

                switch (received)
                {
                    case Ping ping:
                        _connection.Send(new Pong(ping.Timestamp));
                        break;
                    case Pong pong:
                        LatencyMs = (int)Math.Max(0, _clock.ElapsedMilliseconds - pong.Timestamp);
                        break;
                    case Disconnect disconnect:
                        reason = disconnect.Reason;
                        message = disconnect.Message;
                        return;
                    default:
                        MessageReceived?.Invoke(received);
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException) { }
        finally
        {
            RaiseDisconnected(reason, message);
        }
    }

    private async Task PingLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(ProtocolConstants.PingInterval, _cts.Token).ConfigureAwait(false);
                if (_clock.ElapsedMilliseconds - Interlocked.Read(ref _lastReceivedMs) > ProtocolConstants.PingTimeout.TotalMilliseconds)
                {
                    RaiseDisconnected(DisconnectReason.Timeout, "원격 도구가 응답하지 않습니다.");
                    await _connection.DisposeAsync().ConfigureAwait(false);
                    return;
                }
                _connection.Send(new Ping(_clock.ElapsedMilliseconds));
            }
        }
        catch (OperationCanceledException) { }
    }

    private void RaiseDisconnected(DisconnectReason reason, string message)
    {
        if (Interlocked.Exchange(ref _disconnected, 1) != 0) return;
        _cts.Cancel();
        Disconnected?.Invoke(reason, message);
    }
}
