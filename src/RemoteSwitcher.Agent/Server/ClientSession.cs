using System.Diagnostics;
using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Agent.Server;

/// <summary>
/// One authenticated viewer. Relays messages between the viewer and the helper process, restarts the
/// helper when it dies or the console session changes, and handles keep-alive and Ctrl+Alt+Del itself.
/// </summary>
internal sealed class ClientSession
{
    private static readonly TimeSpan[] Backoff =
    {
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(10),
    };

    // Longest the read loop is held for the helper before the viewer's silence counts again (a hung helper)
    private static readonly TimeSpan HelperStallLimit = TimeSpan.FromMinutes(2);

    private readonly FramedConnection _client;
    private readonly string _clientName;
    private readonly IHelperLauncher _launcher;
    private readonly IConsoleSessionInfo? _console;
    private readonly ISasSender? _sas;
    private readonly AgentLog _log;
    private readonly AgentUpdater? _updater;
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private volatile IHelperConnection? _helper;
    private volatile bool _restartRequested;
    private SelectMonitor? _lastMonitor;
    private SetQuality? _lastQuality;
    private SetCodec? _lastCodec;
    private SetAudio? _lastAudio;
    private ClipboardText? _undeliveredClipboard;
    private long _lastReceivedMs;
    private long _heldSinceMs = -1; // the read loop waits for the helper to take file data
    private long _lastUnexpectedExitMs = -1;
    private bool? _rdpActive;
    private int _closing;
    private readonly TimeSpan _earlyExitWindow;
    private readonly TimeSpan _repeatedExitWindow;

    public ClientSession(FramedConnection client, string clientName, IHelperLauncher launcher, IConsoleSessionInfo? console, ISasSender? sas, AgentLog log, AgentUpdater? updater = null,
        TimeSpan? earlyExitWindow = null, TimeSpan? repeatedExitWindow = null)
    {
        _earlyExitWindow = earlyExitWindow ?? TimeSpan.FromSeconds(30);
        _repeatedExitWindow = repeatedExitWindow ?? TimeSpan.FromMinutes(10);
        _updater = updater;
        _client = client;
        _clientName = clientName;
        _launcher = launcher;
        _console = console;
        _sas = sas;
        _log = log;
    }

    public Task Completion => _completion.Task;

    public async Task RunAsync(CancellationToken serverToken)
    {
        using var link = serverToken.Register(() => _cts.Cancel());
        _lastReceivedMs = _clock.ElapsedMilliseconds;
        try
        {
            var helperLoop = Task.Run(() => RunHelperLoopAsync(_cts.Token));
            var readLoop = Task.Run(() => RunClientReadLoopAsync(_cts.Token));
            var watchdog = Task.Run(() => RunWatchdogAsync(_cts.Token));

            await Task.WhenAny(readLoop, watchdog, helperLoop).ConfigureAwait(false);
            _cts.Cancel();
            try { await Task.WhenAll(helperLoop, readLoop, watchdog).ConfigureAwait(false); } catch { }
        }
        finally
        {
            _updater?.Dispose();
            var helper = _helper;
            _helper = null;
            if (helper != null) await helper.DisposeAsync().ConfigureAwait(false);
            await _client.CloseAsync(null, TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            // _cts is not disposed: the server token's registration may still fire it (it has no timer to free)
            _completion.TrySetResult();
        }
    }

    /// <summary>Ends the session after telling the viewer why.</summary>
    public async Task CloseAsync(Disconnect reason)
    {
        if (Interlocked.Exchange(ref _closing, 1) == 0)
        {
            _client.Send(reason);
            await Task.Delay(200).ConfigureAwait(false); // let the send loop flush the notice
            _cts.Cancel();
        }
        await _completion.Task.ConfigureAwait(false);
    }

    private async Task RunHelperLoopAsync(CancellationToken ct)
    {
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            IHelperConnection helper;
            try
            {
                helper = await _launcher.LaunchAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.Error("Helper launch failed", ex);
                _client.Send(new Status(AgentStatus.HelperStarting, "원격 화면을 준비하는 중입니다… (다시 시도 중)"));
                await DelayAsync(Backoff[Math.Min(attempt++, Backoff.Length - 1)], ct).ConfigureAwait(false);
                continue;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            long startedMs = _clock.ElapsedMilliseconds;
            _helper = helper;
            helper.Connection.Send(new ClientInfo(_clientName));
            if (_lastQuality != null) helper.Connection.Send(_lastQuality);
            if (_lastMonitor != null) helper.Connection.Send(_lastMonitor);
            if (_lastCodec != null) helper.Connection.Send(_lastCodec);
            if (_lastAudio != null) helper.Connection.Send(_lastAudio);
            if (Interlocked.Exchange(ref _undeliveredClipboard, null) is { } clipboard) helper.Connection.Send(clipboard);

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var message = await helper.Connection.ReadAsync(ct).ConfigureAwait(false);
                    if (message == null) break;
                    _client.Send(message);
                    // A download to the viewer goes at network speed: stop reading the helper while file data
                    // backs up, so the helper waits instead of the whole file piling up in this service's memory
                    if (MessagePriorities.For(message.Type) == SendPriority.File)
                    {
                        await _client.WaitForFileCapacityAsync(ct).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.Warn($"Helper connection ended: {ex.Message}");
            }
            catch (OperationCanceledException) { }

            _helper = null;
            await helper.DisposeAsync().ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            _client.Send(new Status(AgentStatus.HelperStarting, "원격 화면을 다시 준비하는 중입니다…"));

            if (_restartRequested)
            {
                _restartRequested = false;
                attempt = 0;
                continue;
            }

            long nowMs = _clock.ElapsedMilliseconds;
            if (nowMs - startedMs > 30_000) attempt = 0;
            // Crash-like: it died right after starting, or again soon after the last time. A helper that ran a
            // while and ended once was more likely closed with the user's session (sign-out) than crashed.
            bool crashLike = nowMs - startedMs < _earlyExitWindow.TotalMilliseconds
                || (_lastUnexpectedExitMs >= 0 && nowMs - _lastUnexpectedExitMs < _repeatedExitWindow.TotalMilliseconds);
            _lastUnexpectedExitMs = nowMs;
            _log.Warn($"Helper exited unexpectedly after {(nowMs - startedMs) / 1000.0:0.#} s; restarting");

            // A codec crash would otherwise repeat on every restart: continue with plain JPEG
            if (crashLike && _lastCodec?.Codec == TileCodec.H264)
            {
                _lastCodec = new SetCodec(TileCodec.Jpeg);
                _client.Send(new Status(AgentStatus.Notice, "원격 화면 프로그램이 다시 시작되어 JPEG 압축으로 전송합니다."));
            }
            await DelayAsync(Backoff[Math.Min(attempt++, Backoff.Length - 1)], ct).ConfigureAwait(false);
        }
    }

    private async Task RunClientReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var message = await _client.ReadAsync(ct).ConfigureAwait(false);
                if (message == null) return;
                Interlocked.Exchange(ref _lastReceivedMs, _clock.ElapsedMilliseconds);

                switch (message)
                {
                    case Ping ping:
                        _client.Send(new Pong(ping.Timestamp));
                        break;
                    case Pong:
                        break;
                    case Disconnect:
                        return;
                    case SendSas:
                        HandleSas();
                        break;
                    case SelectMonitor select:
                        _lastMonitor = select;
                        _helper?.Connection.Send(select);
                        break;
                    case SetQuality quality:
                        _lastQuality = quality;
                        _helper?.Connection.Send(quality);
                        break;
                    case SetCodec codec:
                        _lastCodec = codec;
                        _helper?.Connection.Send(codec);
                        break;
                    case SetAudio audio:
                        _lastAudio = audio;
                        _helper?.Connection.Send(audio);
                        break;
                    case ClipboardText clipboard:
                        SendClipboard(clipboard);
                        break;
                    case Hello or Auth or ClientInfo:
                        break; // never forwarded: the helper trusts what the service sends it
                    case AgentUpdateBegin or AgentUpdateChunk or AgentUpdateCommit:
                        if (_updater != null) _updater.Handle(message);
                        else _client.Send(new AgentUpdateStatus(false, "이 원격 도구는 자동 업데이트를 받을 수 없습니다."));
                        break;
                    default:
                        await ForwardToHelperAsync(message, ct).ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            _log.Info($"Viewer connection ended: {ex.Message}");
        }
    }

    /// <summary>
    /// Uploaded file data goes at the speed of the remote PC's disk: stop reading the viewer while it backs up here,
    /// so TCP slows the viewer down instead of the file piling up in this service's memory. What the viewer sent
    /// after that data (input too) waits with it: at most this queue's backlog and what is already on the wire.
    /// </summary>
    private async Task ForwardToHelperAsync(IMessage message, CancellationToken ct)
    {
        if (_helper is not { } helper || !helper.Connection.Send(message)) return;
        if (MessagePriorities.For(message.Type) != SendPriority.File) return;

        // Ends when there is room, or when the helper's connection goes away
        var room = helper.Connection.WaitForFileCapacityAsync(ct);
        if (room.IsCompleted) return;
        Interlocked.Exchange(ref _heldSinceMs, _clock.ElapsedMilliseconds);
        try
        {
            await room.ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _lastReceivedMs, _clock.ElapsedMilliseconds);
            Interlocked.Exchange(ref _heldSinceMs, -1);
        }
    }

    /// <summary>
    /// Clipboard text that arrives before the helper is up (the viewer sends it right after connecting) is
    /// kept and handed to the next helper instead of being dropped.
    /// </summary>
    private void SendClipboard(ClipboardText clipboard)
    {
        if (_helper is { } helper && helper.Connection.Send(clipboard)) return;
        Volatile.Write(ref _undeliveredClipboard, clipboard);
        // the helper may have started (and looked for undelivered text) just now
        if (_helper is { } started && Interlocked.Exchange(ref _undeliveredClipboard, null) is { } pending)
        {
            started.Connection.Send(pending);
        }
    }

    private void HandleSas()
    {
        if (_sas == null)
        {
            _client.Send(new Status(AgentStatus.Notice, "Ctrl+Alt+Del은 서비스로 설치된 원격 도구에서만 보낼 수 있습니다."));
            return;
        }

        try
        {
            _sas.SendSas();
            _log.Info("Sent Ctrl+Alt+Del");
        }
        catch (Exception ex)
        {
            _log.Error("SendSAS failed", ex);
            _client.Send(new Status(AgentStatus.Notice, "Ctrl+Alt+Del을 보내지 못했습니다."));
        }
    }

    private async Task RunWatchdogAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);

                long now = _clock.ElapsedMilliseconds;
                long heldSince = Interlocked.Read(ref _heldSinceMs);
                if (heldSince >= 0 && now - heldSince < HelperStallLimit.TotalMilliseconds)
                {
                    // The viewer's pings wait unread behind the file data: show it this side is still here
                    _client.Send(new Ping(now));
                }
                else if (now - Interlocked.Read(ref _lastReceivedMs) > ProtocolConstants.PingTimeout.TotalMilliseconds)
                {
                    _log.Warn("Viewer stopped responding");
                    return;
                }

                if (_console == null) continue;

                uint consoleSession = _console.ActiveConsoleSessionId;
                var helper = _helper;
                if (helper != null && consoleSession != 0xFFFFFFFF && helper.SessionId != consoleSession)
                {
                    _log.Info($"Console session changed {helper.SessionId} → {consoleSession}; restarting helper");
                    _restartRequested = true;
                    helper.Kill();
                }

                bool rdpActive = _console.IsRdpSessionActive();
                if (rdpActive != _rdpActive)
                {
                    if (rdpActive)
                    {
                        _client.Send(new Status(AgentStatus.ConsoleLocked, "이 PC에 RDP 세션이 연결되어 있어 실제 화면이 잠겨 있을 수 있습니다."));
                    }
                    else if (_rdpActive == true)
                    {
                        _client.Send(new Status(AgentStatus.Ready, ""));
                    }
                    _rdpActive = rdpActive;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private static async Task DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }
}
