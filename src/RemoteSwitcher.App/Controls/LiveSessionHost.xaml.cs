using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RemoteSwitcher.App.Services;
using RemoteSwitcher.App.Views;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Repositories;
using RemoteSwitcher.Core.Security;
using RemoteSwitcher.Core.Sessions;
using RemoteSwitcher.Native.Keyboard;
using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Client;
using RemoteSwitcher.Protocol.Files;
using RemoteSwitcher.Protocol.Messages;
using RemoteSwitcher.Protocol.Screen;
using Clipboard = System.Windows.Clipboard;
using DataFormats = System.Windows.DataFormats;
using DragEventArgs = System.Windows.DragEventArgs;
using MouseButton = System.Windows.Input.MouseButton;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Cursor = System.Windows.Input.Cursor;
using Cursors = System.Windows.Input.Cursors;
using UserControl = System.Windows.Controls.UserControl;
using ProtocolMouseButton = RemoteSwitcher.Protocol.Messages.MouseButton;
using Frame = RemoteSwitcher.Protocol.Messages.Frame;
using MouseAction = RemoteSwitcher.Protocol.Messages.MouseAction;

namespace RemoteSwitcher.App.Controls;

/// <summary>
/// A live tab: the remote PC's own screen through the RemoteSwitcher agent. Renders JPEG tiles into a
/// WriteableBitmap, sends mouse/keyboard input, syncs text clipboard and transfers files.
/// </summary>
public partial class LiveSessionHost : UserControl, ISessionHost
{
    private HostProfile _profile;
    private ISecurityService _securityService;
    private readonly IHostProfileRepository? _repository;
    private readonly SessionCredentials _credentials;

    private AgentClient? _client;
    private CancellationTokenSource? _connectCts;

    /// <summary>Auto-reconnect, agent update and what to do with the agent that answered; this tab connects and shows.</summary>
    private readonly LiveConnectionFlow _flow = new();
    private bool _isDisposed;

    private IReadOnlyList<MonitorDescriptor> _monitors = Array.Empty<MonitorDescriptor>();
    private int _selectedMonitor = -1;
    private QualityPreset _quality = QualityPreset.Normal;
    private TileCodec _codec = TileCodec.H264;

    // Sound plays only for the tab in front: background live tabs stay connected but silent
    private readonly LiveAudioPlayer _audio = new();
    private bool _audioEnabled = true;
    private volatile bool _audioActive;
    private bool _connectedToThisPc;

    // Read mode: watch only. Nothing that changes the remote PC is sent (mouse, keys, clipboard text,
    // dropped files, Ctrl+Alt+Del); per tab, kept across reconnects
    private bool _viewOnly;
    private Cursor? _remoteCursor;
    private long _viewOnlyNoticeTicks;

    // This host's toolbar choices, saved on every change and restored on the next connection (also after a restart)
    private readonly LiveSettings _settings;
    private LiveSettings? _pendingSettingsSave;
    private readonly SemaphoreSlim _settingsSaveLock = new(1, 1);
    private bool _monitorRestored;

    // H.264 frames depend on earlier ones: one decoder per connection, used on the decode thread
    private readonly object _decoderLock = new();
    private H264Decoder? _h264Decoder;
    private long _lastKeyFrameRequestTicks;

    // Frames are decoded in order on their own thread, so audio and pings on the network thread never
    // wait behind a picture; full-frame pictures are reused instead of a new 8–33 MB array per frame
    private readonly BlockingCollection<(AgentClient Client, Frame Frame)> _decodeQueue = new();
    private readonly PicturePool _pictures = new();

    // Hidden tab: frames are neither decoded nor acknowledged, so the agent stops after the frames in
    // flight; showing the tab acknowledges the last one with a key-frame request to resume
    private volatile bool _paused;
    private long _skippedFrameId;
    private bool _actualSize;
    private bool _updatingCombos;
    private WriteableBitmap? _bitmap;
    private bool _hasFrame;
    private int _framesThisSecond;
    private int _fps;
    private int _lastMouseX = -1, _lastMouseY = -1;
    private readonly HashSet<ProtocolMouseButton> _remoteButtonsDown = new();

    private readonly LiveKeyboard _keyboard;
    private readonly LiveClipboard _clipboard;

    private string? _persistentNotice;
    private AgentStatus? _persistentNoticeCode;
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _toolbarTimer = new() { Interval = TimeSpan.FromMilliseconds(900) };
    private readonly DispatcherTimer _statsTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    private readonly LiveTransfers _transfers;
    private CancellationTokenSource? _transfersCts;

    public LiveSessionHost(HostProfile profile, ISecurityService securityService, IHostProfileRepository? repository = null)
    {
        InitializeComponent();
        _profile = profile;
        _securityService = securityService;
        _repository = repository;
        _credentials = new SessionCredentials(repository);
        _transfers = new LiveTransfers(() => _client);
        _transfers.ProgressChanged += OnTransferProgress;
        _keyboard = new LiveKeyboard(() => _client);
        _clipboard = new LiveClipboard(() => _client, _transfers, () => IsVisible, () => TransferToken,
            ShowTransientNotice, _keyboard.SendPasteAsync, () => Window.GetWindow(this));
        _keyboard.TryStartLocalPaste = _clipboard.TryStartLocalPaste;
        _keyboard.IsLocalPasteInProgress = () => _clipboard.IsPasteInProgress;
        _keyboard.RemoteCopyKey = _clipboard.OnRemoteCopyKey;
        UpdateHeader();

        _settings = profile.Live?.Clone() ?? new LiveSettings();
        _quality = _settings.Quality is >= (int)QualityPreset.High and <= (int)QualityPreset.Low
            ? (QualityPreset)_settings.Quality
            : QualityPreset.Normal;
        _codec = _settings.UseJpeg ? TileCodec.Jpeg : TileCodec.H264;
        AudioEnabled = _settings.AudioEnabled;
        _actualSize = _settings.ActualSize;
        BtnScaleMode.Content = _actualSize ? "창에 맞춤" : "원본 크기";
        ViewOnly = _settings.ViewOnly;

        _updatingCombos = true;
        CboQuality.SelectedIndex = (int)_quality;
        CboCodec.SelectedIndex = _codec == TileCodec.H264 ? 0 : 1;
        _updatingCombos = false;

        _noticeTimer.Tick += (_, _) => { _noticeTimer.Stop(); ShowPersistentNotice(); };
        _toolbarTimer.Tick += (_, _) => HideToolbarIfIdle();
        _statsTimer.Tick += (_, _) => UpdateStats();

        ScreenImage.MouseMove += ScreenImage_MouseMove;
        new Thread(DecodeLoop) { IsBackground = true, Name = "LiveDecode" }.Start();
        ScreenImage.LostMouseCapture += ScreenImage_LostMouseCapture;
        ScreenScroller.PreviewMouseDown += ScreenScroller_PreviewMouseDown;
        ScreenScroller.PreviewMouseUp += ScreenScroller_PreviewMouseUp;
        ScreenScroller.PreviewMouseWheel += ScreenScroller_PreviewMouseWheel;
        ScreenScroller.LostKeyboardFocus += (_, _) => ReleaseKeys();
        Drop += OnFileDrop;
        DragOver += OnFileDragOver;
    }

    public HostProfile Profile => _profile;
    public ConnectionMode Mode => ConnectionMode.Live;
    public FrameworkElement View => this;
    public SessionState State { get; private set; } = SessionState.Disconnected;
    public SessionActivity Activity => _flow.Activity;
    public bool SendWindowsKeysToRemote
    {
        get => _keyboard.SendWindowsKeysToRemote;
        set => _keyboard.SendWindowsKeysToRemote = value;
    }

    public event Action<ISessionHost, SessionState>? StateChanged;

    /// <summary>The user asked to open this host the other way (RDP) from the "agent unreachable" screen.</summary>
    public event Action<HostProfile>? OpenAsRdpRequested;

    private MonitorDescriptor? CurrentMonitor =>
        _selectedMonitor >= 0 && _selectedMonitor < _monitors.Count ? _monitors[_selectedMonitor] : null;

    private bool IsToolbarDropDownOpen => CboMonitor.IsDropDownOpen || CboQuality.IsDropDownOpen || CboCodec.IsDropDownOpen;

    public void UpdateSecurityService(ISecurityService securityService) => _securityService = securityService;

    public void UpdateProfile(HostProfile updatedProfile)
    {
        bool retargeted = !string.Equals(updatedProfile.Host, _profile.Host, StringComparison.OrdinalIgnoreCase)
            || updatedProfile.AgentPort != _profile.AgentPort;
        // A connection (or an attempt) under way belongs to the old address. End it before the profile changes: a
        // cancelled attempt touches nothing any more, so the old PC's certificate is never stored for the new address
        bool reconnect = retargeted && State is SessionState.Connecting or SessionState.Connected;
        bool wasAutoReconnecting = _flow.IsAutoReconnecting;
        // An import refreshes every open tab: a password typed for this session stays unless the sign-in changed
        bool signInChanged = RemoteSwitcher.Core.Services.HostSignIn.Changed(_profile, updatedProfile);
        if (reconnect) DropConnection("호스트 주소가 바뀌어 다시 연결합니다.");
        // Another PC now: whether its agent was sent the update is not known yet
        if (retargeted) _flow.OnTargetChanged();

        _profile = updatedProfile;
        _profile.Live = _settings.Clone(); // the tab's own choices stay; the edit dialog does not carry them
        if (signInChanged) _credentials.Forget();
        UpdateHeader();

        // Idle, or between two attempts of a wait: nothing to restart, the next attempt goes to the new address
        if (!reconnect) return;
        // Once the caller is done: connecting may open the password prompt
        Dispatcher.BeginInvoke(() =>
        {
            if (_isDisposed) return;
            if (wasAutoReconnecting) _ = RunAutoReconnectAsync(TimeSpan.Zero, "원격 PC와 원격 도구가 준비되기를 기다리는 중");
            else Connect();
        });
    }

    /// <summary>
    /// Stores the toolbar choices for this host. Saves run one at a time and each writes the newest
    /// choices, so quick toggles cannot land out of order.
    /// </summary>
    private void SaveSettings()
    {
        _profile.Live = _settings.Clone();
        if (_repository == null) return;
        var repository = _repository;
        var id = _profile.Id;
        Volatile.Write(ref _pendingSettingsSave, _settings.Clone());
        _ = Task.Run(async () =>
        {
            await _settingsSaveLock.WaitAsync();
            try
            {
                var latest = Interlocked.Exchange(ref _pendingSettingsSave, null);
                if (latest != null) await repository.UpdateLiveSettingsAsync(id, latest);
            }
            catch
            {
                // not saved: the next change tries again
            }
            finally
            {
                _settingsSaveLock.Release();
            }
        });
    }

    private void UpdateHeader()
    {
        TxtHostName.Text = _profile.Name;
        TxtHostAddress.Text = $"{_profile.Host}:{_profile.AgentPort} · 라이브";
    }

    // ------------------------------------------------------------------ connection

    public void Connect() => _ = ConnectAsync(fromAutoReconnect: false);

    /// <summary>
    /// One connection attempt. Every way it ends says whether a retry loop should keep going: an error retrying
    /// cannot fix ends the wait here (<see cref="FailForGood"/>) and returns <see cref="AttemptOutcome.Stop"/>.
    /// </summary>
    private async Task<AttemptOutcome> ConnectAsync(bool fromAutoReconnect)
    {
        if (_isDisposed || State is SessionState.Connected or SessionState.Connecting) return AttemptOutcome.Stop;
        // Connecting by hand replaces any wait, including the one for an updated agent to restart
        if (!fromAutoReconnect) _flow.End();

        string? password = _credentials.GetOrPrompt(_profile, _securityService, _profile.AgentPort);
        // The prompt is modal: the tab may have been closed, connected or disconnected (ending this wait) meanwhile
        if (_isDisposed || State is SessionState.Connected or SessionState.Connecting || (fromAutoReconnect && !_flow.IsAutoReconnecting))
        {
            return AttemptOutcome.Stop;
        }
        if (string.IsNullOrEmpty(password))
        {
            // Otherwise every retry would ask again: cancelling ends the auto-reconnect and any update wait
            _flow.End();
            UpdateState(SessionState.Disconnected, "연결이 취소되었습니다.");
            return AttemptOutcome.Stop;
        }

        UpdateState(SessionState.Connecting, "원격 도구에 연결하는 중...");
        _connectCts?.Dispose();
        _connectCts = new CancellationTokenSource();
        // This attempt's own token: Disconnect() cancels it, and a later attempt gets a new one, so after every wait
        // below a cancelled token means this attempt must not touch the tab any more
        var token = _connectCts.Token;

        AgentConnectResult result;
        try
        {
            // During the restart wait the old version is closed before signing in (see LiveConnectionFlow.OldVersionToSkip)
            result = await AgentClient.ConnectAsync(new AgentConnectOptions(_profile.Host, _profile.AgentPort, _profile.Username, password,
                _profile.AgentCertFingerprint, Environment.MachineName) { SkipAgentVersion = _flow.OldVersionToSkip }, token);
        }
        catch (OperationCanceledException)
        {
            return AttemptOutcome.Stop; // Disconnect() was called meanwhile
        }

        if (_isDisposed || token.IsCancellationRequested || State != SessionState.Connecting)
        {
            if (result.Client != null) await result.Client.DisposeAsync();
            return AttemptOutcome.Stop;
        }

        if (result.Status == AgentConnectStatus.SkippedVersion)
        {
            // The agent being replaced still answers: its service has not stopped yet
            UpdateState(SessionState.Disconnected, "");
            return AttemptOutcome.Retry;
        }

        if (!result.IsSuccess)
        {
            if (result.Status is AgentConnectStatus.AuthFailed) _credentials.Forget();
            if (result.IsPermanentFailure)
            {
                FailForGood(result.Message);
                return AttemptOutcome.Stop;
            }
            UpdateState(SessionState.Error, result.Message, showAgentHelp: result.Status == AgentConnectStatus.Unreachable);
            return AttemptOutcome.Retry;
        }

        if (_profile.AgentCertFingerprint == null && result.Fingerprint != null)
        {
            _profile.AgentCertFingerprint = result.Fingerprint;
            SaveFingerprint(result.Fingerprint);
        }

        var client = result.Client!;
        bool older = AgentUpdatePackage.IsNewerThan(client.AgentVersion, out var bundled);
        var check = _flow.OnAgentAnswered(client.AgentVersion, older, client.ProtocolMatches);
        switch (check)
        {
            case AgentCheck.Update:
                // Agent older than the one bundled with this app: update it, then reconnect automatically
                return await UpdateAgentAsync(client, bundled, token);

            case AgentCheck.WaitForRestart:
                // The service being replaced has not stopped yet: keep waiting for the new one (normally it was closed
                // before signing in already, as SkippedVersion)
                if (!await DropAsync(client, token)) return AttemptOutcome.Stop;
                UpdateState(SessionState.Disconnected, "");
                return AttemptOutcome.Retry;

            case AgentCheck.UpdateNotApplied:
                if (!await DropAsync(client, token)) return AttemptOutcome.Stop;
                FailForGood($"원격 도구 자동 업데이트(v{client.AgentVersion} → v{AgentUpdatePackage.Format(bundled)})가 적용되지 않았습니다. 원격 PC에 원격 도구를 직접 설치해 주세요.", showAgentHelp: true);
                return AttemptOutcome.Stop;

            case AgentCheck.VersionMismatch:
                if (!await DropAsync(client, token)) return AttemptOutcome.Stop;
                string appVersion = AgentUpdatePackage.AppVersion;
                FailForGood(AgentUpdatePackage.BundledVersion == null
                    ? $"원격 도구(v{client.AgentVersion})와 이 앱(v{appVersion})의 버전이 맞지 않습니다. 원격 도구를 앱과 같은 버전으로 설치해 주세요."
                    : $"원격 도구(v{client.AgentVersion})가 이 앱(v{appVersion})보다 새 버전입니다. 이 PC의 RemoteSwitcher를 업데이트해 주세요.");
                return AttemptOutcome.Stop;
        }

        _client = client;
        client.MessageReceived += message => OnMessage(client, message);
        client.Disconnected += (reason, message) => Dispatcher.BeginInvoke(() => OnClientDisconnected(client, reason, message));

        ResetScreen();
        UpdateState(SessionState.Connected, "연결됨");
        client.Start();
        client.Send(new SetQuality(_quality));
        client.Send(new SetCodec(_codec));
        // Its own sound played back into itself would echo endlessly
        _connectedToThisPc = string.Equals(client.MachineName, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
        if (_connectedToThisPc && _audioEnabled) ShowTransientNotice("이 PC 자신에 연결되어 있어 소리는 재생하지 않습니다.");
        UpdateAudio();
        _clipboard.OnConnected();
        SyncLocalClipboard();
        ShowToolbarBriefly();
        if (check == AgentCheck.UseWithoutUpdate)
        {
            // Not silently: the tab said it updated the agent, and this is still the old one
            ShowTransientNotice($"원격 도구 자동 업데이트(v{client.AgentVersion} → v{AgentUpdatePackage.Format(bundled)})가 적용되지 않아 기존 버전으로 연결했습니다.");
        }
        return AttemptOutcome.Connected;
    }

    /// <summary>
    /// Sends the bundled agent installer; the agent runs it silently and restarts as the new version, which the restart
    /// wait (a new retry loop) then connects to. The flow started the update when it chose <see cref="AgentCheck.Update"/>.
    /// </summary>
    private async Task<AttemptOutcome> UpdateAgentAsync(AgentClient client, Version bundled, CancellationToken token)
    {
        string from = client.AgentVersion;
        string to = AgentUpdatePackage.Format(bundled);
        // The state stays Connecting, so announce the update for the sidebar
        StateChanged?.Invoke(this, State);
        var status = new TaskCompletionSource<AgentUpdateStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.MessageReceived += message => { if (message is AgentUpdateStatus s) status.TrySetResult(s); };
        client.Disconnected += (_, message) => status.TrySetResult(new AgentUpdateStatus(false, message));
        client.Start();

        AgentUpdateStatus outcome;
        try
        {
            await using var file = new FileStream(AgentUpdatePackage.InstallerPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
            using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            long size = file.Length;
            client.Send(new AgentUpdateBegin(to, size));

            var buffer = new byte[ProtocolConstants.FileChunkSize];
            long sent = 0;
            int read;
            int lastPercent = -1;
            // A wait that ended just as the tab disconnected does not throw by itself: check after each one, or the
            // install could still be started after Disconnect
            while (!status.Task.IsCompleted && (read = await file.ReadAsync(buffer, token)) > 0)
            {
                token.ThrowIfCancellationRequested();
                await client.WaitForFileCapacityAsync(token);
                token.ThrowIfCancellationRequested();
                sha.AppendData(buffer, 0, read);
                client.Send(new AgentUpdateChunk(buffer[..read]));
                sent += read;
                int percent = (int)(sent * 100 / Math.Max(1, size));
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    StatusText.Text = $"원격 도구를 업데이트하는 중입니다 (v{from} → v{to})... {percent}%";
                }
            }
            token.ThrowIfCancellationRequested();
            if (!status.Task.IsCompleted) client.Send(new AgentUpdateCommit(sha.GetHashAndReset()));
            outcome = await status.Task.WaitAsync(TimeSpan.FromMinutes(2), token);
        }
        catch (OperationCanceledException)
        {
            // Disconnect() or Dispose(): both ended the flow already, and a connection started since must keep its own
            await client.DisposeAsync();
            return AttemptOutcome.Stop;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            outcome = new AgentUpdateStatus(false, ex is TimeoutException ? "원격 도구가 응답하지 않습니다." : ex.Message);
        }

        if (!await DropAsync(client, token)) return AttemptOutcome.Stop;

        if (!outcome.Success)
        {
            // Ends any retry loop around it, so the message shows; retrying would send the whole installer again.
            // A compatible version is not sent it again in this tab (LiveConnectionFlow), an incompatible one is
            string next = client.ProtocolMatches ? $"다시 연결하면 지금 버전(v{from})으로 연결합니다." : "다시 연결하면 업데이트를 다시 시도합니다.";
            FailForGood($"원격 도구 자동 업데이트(v{from} → v{to})에 실패했습니다: {outcome.Message}\n{next}", showAgentHelp: true);
            return AttemptOutcome.Stop;
        }

        // The installer stops the old service and starts the new one: reconnect once it is back.
        // Still updating until then (CancelAutoReconnect leaves the update alone).
        _flow.UpdateSucceeded();
        _flow.CancelAutoReconnect();
        UpdateState(SessionState.Disconnected, "");
        _ = RunAutoReconnectAsync(TimeSpan.FromSeconds(15), $"원격 도구를 v{to}로 업데이트했습니다. 다시 시작되면 자동으로 연결합니다");
        return AttemptOutcome.Stop; // a loop around this attempt has been replaced by the restart wait
    }

    /// <summary>
    /// Closes a client this attempt does not keep (it waits up to a second for a clean close). False when the attempt
    /// was cancelled meanwhile (Disconnect, or the tab closed): then it must not report anything.
    /// </summary>
    private async Task<bool> DropAsync(AgentClient client, CancellationToken token)
    {
        await client.DisposeAsync();
        return !_isDisposed && !token.IsCancellationRequested;
    }

    private void SaveFingerprint(string fingerprint)
    {
        if (_repository == null) return;
        var repository = _repository;
        var id = _profile.Id;
        _ = Task.Run(async () =>
        {
            try { await repository.UpdateAgentFingerprintAsync(id, fingerprint); }
            catch { }
        });
    }

    private void OnClientDisconnected(AgentClient client, DisconnectReason reason, string message)
    {
        if (_client != client) return;
        _client = null;
        _ = client.DisposeAsync();
        FailTransfers("원격 도구와의 연결이 끊어져 파일 전송이 중단되었습니다.");
        UpdateState(SessionState.Disconnected, reason == DisconnectReason.Normal ? "원격 도구와의 연결이 끊어졌습니다." : message);
    }

    public void Disconnect() => DropConnection("연결 해제됨");

    /// <summary>Ends the wait, the attempt under way and the connection, whichever there are.</summary>
    private void DropConnection(string message)
    {
        _flow.End();
        _connectCts?.Cancel();
        var client = _client;
        _client = null;
        if (client != null) _ = client.DisposeAsync();
        FailTransfers(null);
        UpdateState(SessionState.Disconnected, message);
    }

    public void Activate()
    {
        Visibility = Visibility.Visible;
        _paused = false;
        if (State != SessionState.Connected) return;

        ResumeStream();
        UpdateAudio();
        Dispatcher.BeginInvoke(_clipboard.ApplyPending, DispatcherPriority.Background);
        SyncLocalClipboard();
        Dispatcher.BeginInvoke(() => FocusScreen(), DispatcherPriority.Input);
    }

    public void Deactivate()
    {
        _paused = true;
        ReleaseKeys();
        ReleaseRemoteMouse();
        ReleaseFocus();
        Visibility = Visibility.Collapsed;
        UpdateAudio();
    }

    /// <summary>Sound on only while connected, in front, and not muted; the agent captures only then.</summary>
    private void UpdateAudio()
    {
        bool wanted = _client != null && State == SessionState.Connected && Visibility == Visibility.Visible && _audioEnabled
            && !_connectedToThisPc;
        if (wanted == _audioActive) return;
        _audioActive = wanted;
        _client?.Send(new SetAudio(wanted));
        if (wanted)
        {
            if (!_audio.Start()) ShowTransientNotice("이 PC에서 소리를 재생할 수 없습니다 (출력 장치 없음).");
        }
        else
        {
            _audio.Stop();
        }
    }

    /// <summary>Whether the remote PC's sound is played (toolbar toggle).</summary>
    public bool AudioEnabled
    {
        get => _audioEnabled;
        set
        {
            _audioEnabled = value;
            BtnAudio.Content = value ? "🔊 소리" : "🔇 소리 끔";
            UpdateAudio();
        }
    }

    private void BtnAudio_Click(object sender, RoutedEventArgs e)
    {
        AudioEnabled = !AudioEnabled;
        _settings.AudioEnabled = AudioEnabled;
        SaveSettings();
        FocusScreen();
    }

    /// <summary>Read mode (toolbar toggle): the remote screen is only watched, no input or data goes to it.</summary>
    public bool ViewOnly
    {
        get => _viewOnly;
        set
        {
            if (_viewOnly == value) return;
            if (value)
            {
                // before the flag: held keys and buttons still get their key-up/button-up on the remote PC
                ReleaseKeys();
                ReleaseRemoteMouse();
            }
            _viewOnly = value;
            _clipboard.ViewOnly = value;
            BtnViewOnly.Content = value ? "👁 읽기 모드" : "🖱 조작";
            BtnSendSas.IsEnabled = !value;
            ScreenImage.Cursor = value ? Cursors.Arrow : _remoteCursor;
            UpdateViewOnlyBadge();
            if (!value) SyncLocalClipboard(); // text copied meanwhile goes over now
        }
    }

    private void BtnViewOnly_Click(object sender, RoutedEventArgs e)
    {
        ViewOnly = !ViewOnly;
        _settings.ViewOnly = ViewOnly;
        SaveSettings();
        ShowTransientNotice(ViewOnly
            ? "읽기 모드: 화면만 봅니다. 마우스·키보드·클립보드·파일은 원격 PC로 보내지 않습니다."
            : "조작 모드: 마우스와 키보드를 원격 PC로 보냅니다.");
        FocusScreen();
    }

    /// <summary>
    /// Shown for as long as read mode is on, toolbar or not (hiding it while the toolbar was out made the mode look off).
    /// </summary>
    private void UpdateViewOnlyBadge() =>
        ViewOnlyBadge.Visibility = _viewOnly && State == SessionState.Connected
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>Reminds why clicks do nothing, at most every 5 s.</summary>
    private void NotifyViewOnly()
    {
        long now = Environment.TickCount64;
        if (now - _viewOnlyNoticeTicks < 5000) return;
        _viewOnlyNoticeTicks = now;
        ShowTransientNotice("읽기 모드입니다. 조작하려면 화면 위쪽 도구 모음에서 '👁 읽기 모드'를 눌러 끄세요.");
    }

    private void FocusScreen()
    {
        if (State == SessionState.Connected && IsVisible) Keyboard.Focus(ScreenScroller);
    }

    /// <summary>A hidden tab must not keep keyboard focus, or shortcuts would stop working on this PC.</summary>
    private void ReleaseFocus()
    {
        if (!IsKeyboardFocusWithin) return;
        var window = Window.GetWindow(this);
        if (window != null) Keyboard.Focus(window);
    }

    private void UpdateState(SessionState newState, string message, bool showAgentHelp = false)
    {
        State = newState;
        switch (newState)
        {
            case SessionState.Connecting:
                // While auto-reconnecting, each attempt keeps the waiting text (with its count) and the cancel button
                if (!_flow.IsAutoReconnecting) StatusText.Text = message;
                StatusOverlay.Visibility = Visibility.Visible;
                StatusProgress.Visibility = Visibility.Visible;
                PnlReconnectButtons.Visibility = _flow.IsAutoReconnecting ? Visibility.Visible : Visibility.Collapsed;
                PnlAgentHelpButtons.Visibility = Visibility.Collapsed;
                ScreenScroller.Visibility = Visibility.Hidden;
                break;

            case SessionState.Connected:
                _flow.End();
                StatusOverlay.Visibility = Visibility.Collapsed;
                ScreenScroller.Visibility = Visibility.Visible;
                _statsTimer.Start();
                FocusScreen();
                break;

            default: // Disconnected / Error
                _audioActive = false;
                _audio.Stop();
                ReleaseKeys();
                ReleaseFocus();
                _statsTimer.Stop();
                _toolbarTimer.Stop();
                ToolbarPanel.Visibility = Visibility.Collapsed;
                ToolbarHandle.Visibility = Visibility.Collapsed;
                NoticePanel.Visibility = Visibility.Collapsed;
                ScreenScroller.Visibility = Visibility.Hidden;
                StatusOverlay.Visibility = Visibility.Visible;
                PnlAgentHelpButtons.Visibility = showAgentHelp ? Visibility.Visible : Visibility.Collapsed;
                PnlReconnectButtons.Visibility = Visibility.Visible;
                if (_flow.IsAutoReconnecting)
                {
                    StatusProgress.Visibility = Visibility.Visible;
                    BtnReconnect.Visibility = Visibility.Collapsed;
                    BtnAutoReconnect.Visibility = Visibility.Collapsed;
                    BtnCancelAutoReconnect.Visibility = Visibility.Visible;
                }
                else
                {
                    StatusText.Text = message;
                    StatusProgress.Visibility = Visibility.Collapsed;
                    BtnReconnect.Visibility = Visibility.Visible;
                    BtnAutoReconnect.Visibility = Visibility.Visible;
                    BtnCancelAutoReconnect.Visibility = Visibility.Collapsed;
                }
                break;
        }

        UpdateViewOnlyBadge();
        StateChanged?.Invoke(this, newState);
    }

    private void BtnReconnect_Click(object sender, RoutedEventArgs e)
    {
        _flow.CancelAutoReconnect();
        Connect();
    }

    private async void BtnAutoReconnect_Click(object sender, RoutedEventArgs e)
    {
        string? password = _credentials.GetOrPrompt(_profile, _securityService, _profile.AgentPort);
        // The prompt is modal: the tab may have been closed or connected meanwhile
        if (_isDisposed || State is SessionState.Connected or SessionState.Connecting) return;
        if (string.IsNullOrEmpty(password))
        {
            StatusText.Text = "자동 재연결이 취소되었습니다.";
            return;
        }

        await RunAutoReconnectAsync(TimeSpan.Zero, "원격 PC와 원격 도구가 준비되기를 기다리는 중");
    }

    /// <summary>Retries every 5 s for up to 10 minutes, after <paramref name="initialDelay"/> (replaces a running wait).</summary>
    private async Task RunAutoReconnectAsync(TimeSpan initialDelay, string waitingText)
    {
        BtnReconnect.Visibility = Visibility.Collapsed;
        BtnAutoReconnect.Visibility = Visibility.Collapsed;
        BtnCancelAutoReconnect.Visibility = Visibility.Visible;
        StatusProgress.Visibility = Visibility.Visible;
        if (initialDelay > TimeSpan.Zero) StatusText.Text = $"{waitingText}...";

        var end = await _flow.RunAutoReconnectAsync(initialDelay, attempt =>
        {
            StatusText.Text = $"{waitingText}... ({attempt}/{LiveConnectionFlow.MaxAttempts}회, 최대 10분)";
            return ConnectAsync(fromAutoReconnect: true);
        }, (time, token) => Task.Delay(time, token));

        // The flow has ended the wait already, so the error shows instead of the waiting text (unless the tab moved on
        // meanwhile: closed, or connecting by hand)
        if (end == LoopEnd.GaveUp && !_isDisposed && State is not (SessionState.Connected or SessionState.Connecting))
        {
            UpdateState(SessionState.Error, "원격 PC가 응답하지 않아 자동 재연결을 중단했습니다.");
        }
    }

    /// <summary>
    /// An error that retrying cannot fix (the agent must be installed by hand, a wrong password): ends any auto-reconnect
    /// and update wait first, so the retries stop and the message shows (while auto-reconnecting the overlay keeps its
    /// own text).
    /// </summary>
    private void FailForGood(string message, bool showAgentHelp = false)
    {
        _flow.End();
        UpdateState(SessionState.Error, message, showAgentHelp);
    }

    private void BtnCancelAutoReconnect_Click(object sender, RoutedEventArgs e)
    {
        _flow.End();
        _connectCts?.Cancel(); // an attempt (or an update transfer) under way stops too
        UpdateState(SessionState.Disconnected, "자동 재연결이 취소되었습니다.");
    }

    private void BtnOpenRdp_Click(object sender, RoutedEventArgs e) => OpenAsRdpRequested?.Invoke(_profile);

    private void BtnOpenInstallFolder_Click(object sender, RoutedEventArgs e) => AgentInstallFolder.Open(Window.GetWindow(this));

    // ------------------------------------------------------------------ messages

    /// <summary>Network thread: frames are decoded here, everything else is handled on the UI thread.</summary>
    private void OnMessage(AgentClient client, IMessage message)
    {
        if (message is AudioFrame audioFrame)
        {
            if (_audioActive) _audio.Push(audioFrame.Opus);
            return;
        }

        if (message is Frame frame)
        {
            if (_paused)
            {
                Interlocked.Exchange(ref _skippedFrameId, frame.FrameId); // not acked: the agent waits
                return;
            }
            try { _decodeQueue.Add((client, frame)); }
            catch (InvalidOperationException) { } // disposed
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (_client == client) HandleMessage(message);
        });
    }

    private void HandleMessage(IMessage message)
    {
        switch (message)
        {
            case MonitorList list: ApplyMonitorList(list); break;
            case CursorShape cursor:
                _remoteCursor = CursorFactory.Create(cursor);
                if (!_viewOnly) ScreenImage.Cursor = _remoteCursor;
                break;
            case Status status: ApplyStatus(status); break;
            case ClipboardText clipboard: _clipboard.OnRemoteText(clipboard.Text); break;
            case ClipboardImage image: _clipboard.OnRemoteImageChunk(image); break;
            case FileAccept or FileOffer or FileChunk or FileComplete or FileCancel:
                _transfers.Handle(message);
                break;
            case ClipboardUploadDone done:
                _clipboard.OnCommitDone(done);
                break;
            case ClipboardFileList files:
                _clipboard.OnRemoteFiles(files);
                break;
        }
    }

    private void DecodeLoop()
    {
        foreach (var (client, frame) in _decodeQueue.GetConsumingEnumerable())
        {
            List<(FrameTile Tile, byte[] Pixels)> decoded;
            try
            {
                decoded = DecodeTiles(client, frame);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                decoded = new(); // still rendered (acked), or the agent would wait for this frame forever
            }
            Dispatcher.BeginInvoke(() => RenderFrame(client, frame, decoded), DispatcherPriority.Render);
        }
    }

    /// <summary>Shown again after frames were skipped: the decoder state is stale, start from a key frame.</summary>
    private void ResumeStream()
    {
        long skipped = Interlocked.Exchange(ref _skippedFrameId, 0);
        if (skipped == 0 || _client == null) return;
        ResetDecoder();
        Interlocked.Exchange(ref _lastKeyFrameRequestTicks, Environment.TickCount64);
        _client.Send(new RequestKeyFrame());
        _client.Send(new FrameAck(skipped));
    }

    private List<(FrameTile Tile, byte[] Pixels)> DecodeTiles(AgentClient client, Frame frame)
    {
        var result = new List<(FrameTile, byte[])>(frame.Tiles.Count);
        foreach (var tile in frame.Tiles)
        {
            if (tile.Codec == TileCodec.H264)
            {
                if (DecodeH264(client, frame, tile) is { } picture) result.Add((tile, picture));
                continue;
            }
            if (tile.Codec != TileCodec.Jpeg || tile.Width <= 0 || tile.Height <= 0) continue;
            try
            {
                using var stream = new MemoryStream(tile.Data);
                var decoder = new JpegBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                BitmapSource source = decoder.Frames[0];
                if (source.PixelWidth != tile.Width || source.PixelHeight != tile.Height) continue;
                if (source.Format != PixelFormats.Bgr32) source = new FormatConvertedBitmap(source, PixelFormats.Bgr32, null, 0);
                var pixels = new byte[tile.Width * tile.Height * 4];
                source.CopyPixels(pixels, tile.Width * 4, 0);
                result.Add((tile, pixels));
            }
            catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException or IOException)
            {
                // A broken tile only leaves a stale patch until the next change there
            }
        }
        return result;
    }

    /// <summary>
    /// Decodes a whole-frame H.264 tile. A key frame starts a fresh decoder; when a picture cannot be
    /// produced (lost state, decoder error) a key frame is requested, at most every 2 s.
    /// </summary>
    private byte[]? DecodeH264(AgentClient client, Frame frame, FrameTile tile)
    {
        lock (_decoderLock)
        {
            try
            {
                if (frame.IsKeyFrame || _h264Decoder == null)
                {
                    _h264Decoder?.Dispose();
                    _h264Decoder = null;
                    if (!frame.IsKeyFrame)
                    {
                        RequestKeyFrame(client);
                        return null;
                    }
                    _h264Decoder = new H264Decoder();
                }

                var picture = _pictures.Rent(frame.Width * frame.Height * 4);
                if (_h264Decoder.DecodeInto(tile.Data, frame.Width, frame.Height, picture)) return picture;
                _pictures.Return(picture);
                RequestKeyFrame(client);
                return null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _h264Decoder?.Dispose();
                _h264Decoder = null;
                RequestKeyFrame(client);
                if (ex is System.Runtime.InteropServices.COMException)
                {
                    // No decoder on this PC: ask for JPEG instead
                    Dispatcher.BeginInvoke(() => SwitchCodec(TileCodec.Jpeg, "이 PC에서 H.264를 재생할 수 없어 JPEG 압축으로 바꿨습니다."));
                }
                return null;
            }
        }
    }

    private void RequestKeyFrame(AgentClient client)
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastKeyFrameRequestTicks) < 2000) return;
        Interlocked.Exchange(ref _lastKeyFrameRequestTicks, now);
        client.Send(new RequestKeyFrame());
    }

    private void ResetDecoder()
    {
        lock (_decoderLock)
        {
            _h264Decoder?.Dispose();
            _h264Decoder = null;
        }
    }

    private void SwitchCodec(TileCodec codec, string? notice)
    {
        _codec = codec;
        _updatingCombos = true;
        CboCodec.SelectedIndex = codec == TileCodec.H264 ? 0 : 1;
        _updatingCombos = false;
        _client?.Send(new SetCodec(codec));
        if (notice != null) ShowTransientNotice(notice);
    }

    private void CboCodec_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingCombos || CboCodec.SelectedIndex < 0) return;
        SwitchCodec(CboCodec.SelectedIndex == 0 ? TileCodec.H264 : TileCodec.Jpeg, null);
        _settings.UseJpeg = _codec == TileCodec.Jpeg; // only the user's choice; an automatic fallback is not kept
        SaveSettings();
        FocusScreen();
    }

    private void RenderFrame(AgentClient client, Frame frame, List<(FrameTile Tile, byte[] Pixels)> tiles)
    {
        try
        {
            DrawFrame(client, frame, tiles);
        }
        finally
        {
            foreach (var (_, pixels) in tiles) _pictures.Return(pixels); // WritePixels has copied them
        }
    }

    private void DrawFrame(AgentClient client, Frame frame, List<(FrameTile Tile, byte[] Pixels)> tiles)
    {
        if (_client != client) return;

        if (_bitmap == null || _bitmap.PixelWidth != frame.Width || _bitmap.PixelHeight != frame.Height)
        {
            _bitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Bgr32, null);
            ScreenImage.Source = _bitmap;
            UpdateImageLayout();
        }

        foreach (var (tile, pixels) in tiles)
        {
            if (tile.X < 0 || tile.Y < 0 || tile.X + tile.Width > frame.Width || tile.Y + tile.Height > frame.Height) continue;
            _bitmap.WritePixels(new Int32Rect(tile.X, tile.Y, tile.Width, tile.Height), pixels, tile.Width * 4, 0);
        }

        client.Send(new FrameAck(frame.FrameId));
        _framesThisSecond++;

        if (!_hasFrame)
        {
            _hasFrame = true;
        }
        if (_persistentNoticeCode == AgentStatus.HelperStarting) SetPersistentNotice(null, null);
    }

    private void ResetScreen()
    {
        ResetDecoder();
        Interlocked.Exchange(ref _skippedFrameId, 0);
        _bitmap = null;
        _hasFrame = false;
        ScreenImage.Source = null;
        _remoteCursor = null;
        ScreenImage.Cursor = _viewOnly ? Cursors.Arrow : null;
        _monitors = Array.Empty<MonitorDescriptor>();
        _selectedMonitor = -1;
        _monitorRestored = false;
        _lastMouseX = _lastMouseY = -1;
        _remoteButtonsDown.Clear();
        _persistentNotice = null;
        _persistentNoticeCode = null;
        NoticePanel.Visibility = Visibility.Collapsed;
        _updatingCombos = true;
        CboMonitor.Items.Clear();
        _updatingCombos = false;
    }

    private void ApplyMonitorList(MonitorList list)
    {
        _monitors = list.Monitors;
        _selectedMonitor = list.SelectedIndex;
        _updatingCombos = true;
        CboMonitor.Items.Clear();
        foreach (var m in list.Monitors)
        {
            CboMonitor.Items.Add($"모니터 {m.Index + 1}{(m.IsPrimary ? " (주)" : "")} · {m.Width}×{m.Height}");
        }
        CboMonitor.SelectedIndex = list.SelectedIndex;
        CboMonitor.IsEnabled = list.Monitors.Count > 1;
        _updatingCombos = false;
        UpdateImageLayout();

        // First list of this connection: go back to the monitor chosen last time, if it still exists
        if (!_monitorRestored)
        {
            _monitorRestored = true;
            if (_settings.MonitorIndex is int saved && saved != list.SelectedIndex && saved >= 0 && saved < list.Monitors.Count)
            {
                _client?.Send(new SelectMonitor(saved));
            }
        }
    }

    private void ApplyStatus(Status status)
    {
        switch (status.Code)
        {
            case AgentStatus.Ready:
                SetPersistentNotice(null, null);
                break;
            case AgentStatus.HelperStarting:
                FailTransfers("원격 화면을 다시 준비하는 중이라 파일 전송이 중단되었습니다.");
                SetPersistentNotice(AgentStatus.HelperStarting, status.Text);
                break;
            case AgentStatus.SecureDesktop:
            case AgentStatus.ConsoleLocked:
                SetPersistentNotice(status.Code, status.Text);
                break;
            case AgentStatus.Notice:
                ShowTransientNotice(status.Text);
                break;
        }
    }

    // ------------------------------------------------------------------ notices, toolbar, stats

    private void SetPersistentNotice(AgentStatus? code, string? text)
    {
        _persistentNoticeCode = code;
        _persistentNotice = string.IsNullOrEmpty(text) ? null : text;
        if (!_noticeTimer.IsEnabled) ShowPersistentNotice();
    }

    private void ShowPersistentNotice()
    {
        TxtNotice.Text = _persistentNotice ?? "";
        NoticePanel.Visibility = _persistentNotice != null && State == SessionState.Connected ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowTransientNotice(string text)
    {
        if (State != SessionState.Connected) return;
        TxtNotice.Text = text;
        NoticePanel.Visibility = Visibility.Visible;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    private void ShowToolbarBriefly()
    {
        ShowToolbar();
        _toolbarTimer.Interval = TimeSpan.FromSeconds(3);
        _toolbarTimer.Start();
    }

    /// <summary>Shown until the mouse leaves it; the hide timer starts on MouseLeave.</summary>
    private void ShowToolbar()
    {
        if (State != SessionState.Connected) return;
        _toolbarTimer.Stop();
        ToolbarPanel.Visibility = Visibility.Visible;
        ToolbarHandle.Visibility = Visibility.Collapsed;
    }

    private void HideToolbarIfIdle()
    {
        _toolbarTimer.Stop();
        if (ToolbarPanel.IsMouseOver || IsToolbarDropDownOpen)
        {
            // a combo list is open or the mouse is on it: check again shortly instead of staying up for good
            _toolbarTimer.Interval = TimeSpan.FromMilliseconds(900);
            _toolbarTimer.Start();
            return;
        }
        ToolbarPanel.Visibility = Visibility.Collapsed;
        ToolbarHandle.Visibility = State == SessionState.Connected ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Mouse at the top edge of the tab (also over the black bars around a letterboxed screen, which the
    /// screen image itself never sees) brings the toolbar back.
    /// </summary>
    private void RootGrid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (ToolbarPanel.Visibility != Visibility.Visible && e.GetPosition(this).Y <= 6) ShowToolbar();
    }

    private void ToolbarHandle_MouseEnter(object sender, MouseEventArgs e) => ShowToolbar();

    private void ToolbarPanel_MouseLeave(object sender, MouseEventArgs e)
    {
        _toolbarTimer.Stop();
        _toolbarTimer.Interval = TimeSpan.FromMilliseconds(900);
        _toolbarTimer.Start();
    }

    private void UpdateStats()
    {
        _fps = _framesThisSecond;
        _framesThisSecond = 0;
        int latency = _client?.LatencyMs ?? -1;
        TxtStats.Text = latency >= 0 ? $"{latency}ms · {_fps}fps" : $"{_fps}fps";
    }

    private void CboMonitor_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingCombos || CboMonitor.SelectedIndex < 0 || CboMonitor.SelectedIndex == _selectedMonitor) return;
        _client?.Send(new SelectMonitor(CboMonitor.SelectedIndex));
        _settings.MonitorIndex = CboMonitor.SelectedIndex;
        SaveSettings();
        FocusScreen();
    }

    private void CboQuality_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingCombos || CboQuality.SelectedIndex < 0) return;
        _quality = (QualityPreset)CboQuality.SelectedIndex;
        _client?.Send(new SetQuality(_quality));
        _settings.Quality = (int)_quality;
        SaveSettings();
        FocusScreen();
    }

    private void BtnScaleMode_Click(object sender, RoutedEventArgs e)
    {
        _actualSize = !_actualSize;
        BtnScaleMode.Content = _actualSize ? "창에 맞춤" : "원본 크기";
        UpdateImageLayout();
        _settings.ActualSize = _actualSize;
        SaveSettings();
        FocusScreen();
    }

    private void BtnSendSas_Click(object sender, RoutedEventArgs e)
    {
        _client?.Send(new SendSas());
        FocusScreen();
    }

    private void UpdateImageLayout()
    {
        var monitor = CurrentMonitor;
        if (_actualSize && monitor != null)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            ScreenScroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            ScreenScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            ScreenImage.Stretch = Stretch.Fill;
            ScreenImage.Width = monitor.Width / dpi.DpiScaleX;
            ScreenImage.Height = monitor.Height / dpi.DpiScaleY;
        }
        else
        {
            ScreenScroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            ScreenScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            ScreenImage.Stretch = Stretch.Uniform;
            ScreenImage.Width = double.NaN;
            ScreenImage.Height = double.NaN;
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateImageLayout();
    }

    // ------------------------------------------------------------------ mouse

    private bool TryMapToRemote(MouseEventArgs e, out int x, out int y)
    {
        x = y = 0;
        var monitor = CurrentMonitor;
        if (monitor == null || _bitmap == null || ScreenImage.ActualWidth < 1 || ScreenImage.ActualHeight < 1) return false;

        var position = e.GetPosition(ScreenImage);
        x = Math.Clamp((int)(position.X / ScreenImage.ActualWidth * monitor.Width), 0, monitor.Width - 1);
        y = Math.Clamp((int)(position.Y / ScreenImage.ActualHeight * monitor.Height), 0, monitor.Height - 1);
        return true;
    }

    /// <summary>Lets go of buttons held down on the remote PC (read mode turned on, tab hidden mid-drag).</summary>
    private void ReleaseRemoteMouse()
    {
        SendRemoteButtonsUp();
        if (ScreenImage.IsMouseCaptured) ScreenImage.ReleaseMouseCapture();
    }

    /// <summary>
    /// Button-up for every button that went down on the remote PC. Also runs when the capture is taken away
    /// mid-drag (Alt+Tab, another window, tab switch), when this control never sees the button-up.
    /// </summary>
    private void SendRemoteButtonsUp()
    {
        if (_remoteButtonsDown.Count == 0) return;
        if (_client != null)
        {
            int x = Math.Max(_lastMouseX, 0), y = Math.Max(_lastMouseY, 0);
            foreach (var button in _remoteButtonsDown) _client.Send(new MouseInput(x, y, MouseAction.Up, button, 0));
        }
        _remoteButtonsDown.Clear();
    }

    private void ScreenImage_LostMouseCapture(object sender, MouseEventArgs e) => SendRemoteButtonsUp();

    private void ScreenImage_MouseMove(object sender, MouseEventArgs e)
    {
        if (_viewOnly || _client == null || !TryMapToRemote(e, out int x, out int y)) return;
        if (x == _lastMouseX && y == _lastMouseY) return;
        _lastMouseX = x;
        _lastMouseY = y;
        _client.Send(new MouseInput(x, y, MouseAction.Move, ProtocolMouseButton.None, 0));
    }

    private void ScreenScroller_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!ScreenImage.IsMouseOver && !ScreenImage.IsMouseCaptured) return; // scrollbars in 1:1 mode
        FocusScreen();
        if (_viewOnly)
        {
            NotifyViewOnly();
            return;
        }
        if (_client == null || !TryMapToRemote(e, out int x, out int y)) return;

        var button = MapButton(e.ChangedButton);
        _lastMouseX = x;
        _lastMouseY = y;
        _remoteButtonsDown.Add(button);
        ScreenImage.CaptureMouse();
        _client.Send(new MouseInput(x, y, MouseAction.Down, button, 0));
        e.Handled = true;
    }

    private void ScreenScroller_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_viewOnly || (!ScreenImage.IsMouseCaptured && !ScreenImage.IsMouseOver)) return;
        var button = MapButton(e.ChangedButton);
        _remoteButtonsDown.Remove(button);
        if (_client != null && TryMapToRemote(e, out int x, out int y))
        {
            _client.Send(new MouseInput(x, y, MouseAction.Up, button, 0));
        }

        if (e.LeftButton == MouseButtonState.Released && e.RightButton == MouseButtonState.Released
            && e.MiddleButton == MouseButtonState.Released && e.XButton1 == MouseButtonState.Released
            && e.XButton2 == MouseButtonState.Released)
        {
            ScreenImage.ReleaseMouseCapture();
        }
        e.Handled = true;
    }

    private void ScreenScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_viewOnly || _client == null || !TryMapToRemote(e, out int x, out int y)) return; // read mode: scrolls 1:1 view here
        _client.Send(new MouseInput(x, y, MouseAction.Wheel, ProtocolMouseButton.None, e.Delta));
        e.Handled = true;
    }

    private static ProtocolMouseButton MapButton(MouseButton button) => button switch
    {
        MouseButton.Left => ProtocolMouseButton.Left,
        MouseButton.Right => ProtocolMouseButton.Right,
        MouseButton.Middle => ProtocolMouseButton.Middle,
        MouseButton.XButton1 => ProtocolMouseButton.X1,
        MouseButton.XButton2 => ProtocolMouseButton.X2,
        _ => ProtocolMouseButton.None,
    };

    // ------------------------------------------------------------------ keyboard & clipboard

    /// <summary>
    /// Called from the low-level keyboard hook (UI thread) while the app is in the foreground.
    /// Returns true when the key went to the remote PC and must not reach this PC.
    /// </summary>
    public bool HandleKey(KeyHookEvent key)
    {
        if (_viewOnly || _client == null || State != SessionState.Connected || !IsVisible || !ScreenScroller.IsKeyboardFocusWithin)
            return false; // read mode: keys stay on this PC
        return _keyboard.Handle(key);
    }

    private void ReleaseKeys() => _keyboard.ReleaseAll();

    /// <summary>Local clipboard changed (or this tab became active).</summary>
    public void SyncLocalClipboard()
    {
        if (State == SessionState.Connected) _clipboard.SyncLocal();
    }

    // ------------------------------------------------------------------ files

    /// <summary>Token for transfers started now; the transfer panel's Cancel cancels them all.</summary>
    private CancellationToken TransferToken => (_transfersCts ??= new CancellationTokenSource()).Token;

    /// <summary>One panel for the whole copy: overall files/bytes on top, the current file below.</summary>
    private void OnTransferProgress(TransferBatch? batch)
    {
        if (batch == null)
        {
            TransferPanel.Visibility = Visibility.Collapsed;
            return;
        }
        TransferPanel.Visibility = Visibility.Visible;

        bool multiple = batch.FileCount > 1;
        TxtTransferTitle.Text = batch.Title;
        TxtTransferCount.Text = multiple ? $"{batch.CurrentIndex:N0} / {batch.FileCount:N0}개" : "";
        TransferOverall.Visibility = multiple ? Visibility.Visible : Visibility.Collapsed;
        ProgressTransfer.Value = batch.OverallFraction;
        string overall = batch.TotalBytes > 0
            ? $"{LiveTransfers.FormatSize(batch.OverallDone)} / {LiveTransfers.FormatSize(batch.TotalBytes)}"
            : $"{batch.CompletedFiles:N0}개 완료";
        if (batch.BytesPerSecond is double speed && batch.TotalBytes > 0)
        {
            overall += $"  ·  {LiveTransfers.FormatSize((long)speed)}/s";
        }
        TxtTransferOverall.Text = overall;

        TxtTransferFile.Text = batch.CurrentName ?? (multiple ? "다음 파일 준비 중…" : "마무리 중…");
        TxtTransferFileBytes.Text = batch.CurrentName == null ? ""
            : batch.CurrentSize >= 0
                ? $"{LiveTransfers.FormatSize(batch.CurrentDone)} / {LiveTransfers.FormatSize(batch.CurrentSize)}"
                : LiveTransfers.FormatSize(batch.CurrentDone);
        ProgressTransferFile.Value = batch.CurrentName == null ? (multiple ? 0 : 1) : batch.CurrentFraction;
    }

    private void BtnCancelTransfer_Click(object sender, RoutedEventArgs e) => CancelTransfers();

    private void CancelTransfers()
    {
        var cts = _transfersCts;
        _transfersCts = null;
        cts?.Cancel();
        cts?.Dispose();
    }

    private void OnFileDragOver(object sender, DragEventArgs e)
    {
        e.Effects = State == SessionState.Connected && !_viewOnly && e.Data.GetDataPresent(DataFormats.FileDrop)
            ? System.Windows.DragDropEffects.Copy
            : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnFileDrop(object sender, DragEventArgs e)
    {
        if (State != SessionState.Connected || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        if (_viewOnly)
        {
            ShowTransientNotice("읽기 모드에서는 원격 PC로 파일을 보내지 않습니다.");
            return;
        }

        if (paths.Any(Directory.Exists))
        {
            ShowTransientNotice("폴더는 끌어다 놓아 보낼 수 없습니다. 폴더는 복사(Ctrl+C) 후 원격 화면에서 Ctrl+V로 붙여넣으세요.");
        }

        var files = paths.Where(File.Exists).Select(p => new FileInfo(p)).ToList();
        if (files.Count == 0) return;

        var token = TransferToken;
        string? lastRemotePath = null;
        using var progress = _transfers.BeginBatch("원격 PC로 파일 보내는 중", files.Count, files.Sum(f => f.Length));
        foreach (var file in files)
        {
            string name = file.Name;
            long size = file.Length;
            try
            {
                var result = await _transfers.UploadAsync(file.FullName, id => new FileOffer(id, name, size), name, token);
                if (!result.Success)
                {
                    ShowTransientNotice($"보내기 실패 ({name}): {result.Error}");
                    return;
                }
                lastRemotePath = result.RemotePath;
            }
            catch (OperationCanceledException)
            {
                ShowTransientNotice("파일 보내기를 취소했습니다.");
                return;
            }
        }

        ShowTransientNotice(files.Count == 1
            ? $"보내기 완료: {files[0].Name} → 원격 PC {lastRemotePath}"
            : $"보내기 완료: {files.Count}개 → 원격 PC {Path.GetDirectoryName(lastRemotePath)}");
    }

    /// <summary>Ends any transfer (connection lost or helper restarted). <paramref name="reason"/> null = silent.</summary>
    private void FailTransfers(string? reason)
    {
        _transfers.Fail(reason ?? "연결이 끊어졌습니다.");
        CancelTransfers();
        _clipboard.Reset(); // the helper's staging state is gone with it
    }

    // ------------------------------------------------------------------ cleanup

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _flow.End();
        _connectCts?.Cancel();
        ReleaseKeys();
        ReleaseFocus();
        FailTransfers(null);
        _noticeTimer.Stop();
        _toolbarTimer.Stop();
        _statsTimer.Stop();
        _credentials.Forget();

        var client = _client;
        _client = null;
        if (client != null) _ = client.DisposeAsync();
        _decodeQueue.CompleteAdding();
        ResetDecoder();
        _audio.Dispose();
        GC.SuppressFinalize(this);
    }
}
