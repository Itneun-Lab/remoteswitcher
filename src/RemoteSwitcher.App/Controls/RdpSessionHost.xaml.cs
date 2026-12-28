using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AxMSTSCLib;
using MSTSCLib;
using RemoteSwitcher.App.Views;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Repositories;
using RemoteSwitcher.Core.Security;
using RemoteSwitcher.Core.Services;
using UserControl = System.Windows.Controls.UserControl;
using Button = System.Windows.Controls.Button;
using ProgressBar = System.Windows.Controls.ProgressBar;
using TextBlock = System.Windows.Controls.TextBlock;

namespace RemoteSwitcher.App.Controls;

public partial class RdpSessionHost : UserControl, ISessionHost
{
    /// <summary>How long a connection attempt may take before the control gives up (its default is 900 s).</summary>
    private const int ConnectTimeoutSeconds = 30;
    /// <summary>Disconnect reason the control reports when that limit runs out.</summary>
    private const int DiscReasonTimeout = 264;

    private AxMsRdpClient9NotSafeForScripting? _rdpClient;
    private HostProfile _profile;
    private ISecurityService _securityService;
    private bool _isDisposed;
    private CancellationTokenSource? _autoReconnectCts;
    private volatile bool _isAutoReconnecting;
    private readonly SessionCredentials _credentials;

    public HostProfile Profile => _profile;
    public ConnectionMode Mode => ConnectionMode.Rdp;
    public FrameworkElement View => this;

    /// <summary>Route Windows key combinations to the remote PC (true) or keep them on this PC (false). Applied on connect.</summary>
    public bool SendWindowsKeysToRemote { get; set; } = true;
    public SessionState State { get; private set; } = SessionState.Disconnected;

    /// <summary>Read when the host is selected; starting or stopping auto-reconnect raises no event.</summary>
    public SessionActivity Activity => _isAutoReconnecting ? SessionActivity.AutoReconnecting : SessionActivity.None;
    public event Action<ISessionHost, SessionState>? StateChanged;

    public void UpdateSecurityService(ISecurityService securityService)
    {
        _securityService = securityService;
    }

    public void UpdateProfile(HostProfile updatedProfile)
    {
        // An import refreshes every open tab: a password typed for this session stays unless the sign-in changed
        if (HostSignIn.Changed(_profile, updatedProfile)) _credentials.Forget();
        _profile = updatedProfile;
        TxtHostName.Text = _profile.Name;
        TxtHostAddress.Text = _profile.Port == 3389 ? _profile.Host : $"{_profile.Host}:{_profile.Port}";
    }

    public RdpSessionHost(HostProfile profile, ISecurityService securityService, IHostProfileRepository? repository = null)
    {
        InitializeComponent();
        _profile = profile;
        _securityService = securityService;
        _credentials = new SessionCredentials(repository);

        TxtHostName.Text = profile.Name;
        TxtHostAddress.Text = profile.Port == 3389 ? profile.Host : $"{profile.Host}:{profile.Port}";

        WfHost.GotFocus += OnWfHostGotFocus;
        PreviewMouseDown += OnPreviewMouseDown;

        Loaded += OnLoaded;
        SizeChanged += RdpSessionHost_SizeChanged;
    }

    private void RdpSessionHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (State == SessionState.Connected && e.NewSize.Width > 100 && e.NewSize.Height > 100)
        {
            RequestDisplayResolutionUpdate();
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        RequestDisplayResolutionUpdate();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        InitRdpClient();
        Connect();
    }

    private void InitRdpClient()
    {
        try
        {
            if (_rdpClient != null) return;

            _rdpClient = new AxMsRdpClient9NotSafeForScripting();
            ((System.ComponentModel.ISupportInitialize)_rdpClient).BeginInit();
            _rdpClient.Dock = System.Windows.Forms.DockStyle.Fill;
            _rdpClient.BackColor = System.Drawing.Color.FromArgb(20, 20, 22); // Ink dark background
            _rdpClient.ForeColor = System.Drawing.Color.White;
            WfHost.Child = _rdpClient;
            ((System.ComponentModel.ISupportInitialize)_rdpClient).EndInit();

            _rdpClient.OnConnected += OnRdpClientConnected;
            _rdpClient.OnLoginComplete += OnRdpClientLoginComplete;
            _rdpClient.OnLogonError += OnRdpClientLogonError;
            _rdpClient.OnDisconnected += OnRdpClientDisconnected;
            _rdpClient.OnFatalError += OnRdpClientFatalError;
        }
        catch (Exception ex)
        {
            UpdateState(SessionState.Error, $"RDP 클라이언트 초기화 실패: {ex.Message}");
        }
    }

    private void DestroyRdpClientInternal()
    {
        try
        {
            if (_rdpClient != null)
            {
                try
                {
                    if (_rdpClient.Connected != 0)
                    {
                        _rdpClient.Disconnect();
                    }
                }
                catch { }

                _rdpClient.OnConnected -= OnRdpClientConnected;
                _rdpClient.OnLoginComplete -= OnRdpClientLoginComplete;
                _rdpClient.OnLogonError -= OnRdpClientLogonError;
                _rdpClient.OnDisconnected -= OnRdpClientDisconnected;
                _rdpClient.OnFatalError -= OnRdpClientFatalError;

                WfHost.Child = null;
                _rdpClient.Dispose();
                _rdpClient = null;
            }
        }
        catch { }
    }

    private void OnWfHostGotFocus(object? sender, EventArgs e) => FocusRdp();
    private void OnPreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e) => FocusRdp();

    private void OnRdpClientConnected(object? sender, EventArgs e)
    {
        UpdateState(SessionState.Connected, "연결됨");
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                if (_rdpClient != null)
                {
                    _rdpClient.AdvancedSettings7.SmartSizing = _profile.SmartSizing;
                    RequestDisplayResolutionUpdate();
                    FocusRdp();
                }
            }
            catch { }
        }), DispatcherPriority.Loaded);
    }

    // A password typed with "save" checked is stored only now, so a wrong one never reaches hosts.json
    private void OnRdpClientLoginComplete(object? sender, EventArgs e) =>
        _credentials.ConfirmLogon(_profile, _securityService);

    // Without network level authentication the remote logon screen takes over, and whatever is typed there is
    // not the password held here
    private void OnRdpClientLogonError(object? sender, AxMSTSCLib.IMsTscAxEvents_OnLogonErrorEvent e)
    {
        if (!RdpDisconnectReasons.IsLogonProgress(e.lError))
        {
            _credentials.DiscardPendingSave();
        }
    }

    private void OnRdpClientDisconnected(object? sender, AxMSTSCLib.IMsTscAxEvents_OnDisconnectedEvent e)
    {
        int extendedReason = 0;
        try { extendedReason = (int)(_rdpClient?.ExtendedDisconnectReason ?? 0); } catch { }

        var failure = RdpDisconnectReasons.ClassifyLogonFailure(e.discReason, extendedReason);
        if (failure != RdpLogonFailure.None)
        {
            if (failure == RdpLogonFailure.PasswordRejected)
            {
                _credentials.Reject(_profile);
            }
            else
            {
                _credentials.Forget();
            }

            // Retrying by itself would repeat the refused logon and could lock the account
            CancelAutoReconnect();
            UpdateState(SessionState.Disconnected, DescribeLogonFailure(failure, e.discReason, extendedReason));
            return;
        }

        // 264 while still connecting = overallConnectionTimeout ran out (see Connect)
        string message = e.discReason == DiscReasonTimeout && State == SessionState.Connecting
            ? $"원격 PC가 {ConnectTimeoutSeconds}초 안에 응답하지 않았습니다. 켜지는 중이면 잠시 후 다시 연결해 주세요. (코드: {e.discReason})"
            : $"연결 끊김 (코드: {e.discReason})";
        UpdateState(SessionState.Disconnected, message);
    }

    private string DescribeLogonFailure(RdpLogonFailure failure, int reason, int extendedReason)
    {
        // The control describes account problems itself (in the OS language), but has no text for some codes
        string? description = null;
        try { description = _rdpClient?.GetErrorDescription((uint)reason, (uint)extendedReason); } catch { }
        if (string.IsNullOrWhiteSpace(description))
        {
            description = "로그온하지 못했습니다. 사용자 이름과 비밀번호를 확인해 주세요.";
        }

        string next = failure == RdpLogonFailure.PasswordRejected ? " 다시 연결하면 비밀번호를 다시 묻습니다." : "";
        return $"{description.Trim()}{next} (코드: {reason})";
    }

    private void OnRdpClientFatalError(object? sender, AxMSTSCLib.IMsTscAxEvents_OnFatalErrorEvent e)
    {
        UpdateState(SessionState.Error, $"치명적 오류 (코드: {e.errorCode})");
    }

    public void Connect()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(Connect);
            return;
        }

        if (State == SessionState.Connected || State == SessionState.Connecting)
        {
            return;
        }

        try
        {
            // MsRdpClient ActiveX 인스턴스는 한번 끊긴 후 재사용 시 COM 내부 소켓 불일치로 즉시 OnDisconnected를 발생시킵니다.
            // 따라서 재연결 시 안전하게 컨트롤을 재생성합니다.
            ReleaseRdpFocus();
            if (_rdpClient != null)
            {
                DestroyRdpClientInternal();
            }

            InitRdpClient();

            if (_rdpClient == null)
            {
                UpdateState(SessionState.Error, "RDP 클라이언트를 초기화할 수 없습니다.");
                return;
            }

            UpdateState(SessionState.Connecting, "호스트에 보안 연결하는 중...");

            _rdpClient.Server = _profile.Host;
            _rdpClient.UserName = _profile.Username;

            // Start the session at the viewport's real size, so it never begins stretched
            var (desktopWidth, desktopHeight, scaleFactor) = GetTargetDisplaySize(allowScreenFallback: true)!.Value;
            _rdpClient.DesktopWidth = desktopWidth;
            _rdpClient.DesktopHeight = desktopHeight;
            try
            {
                var extendedSettings = (IMsRdpExtendedSettings)_rdpClient.GetOcx();
                object desktopScale = scaleFactor;
                object deviceScale = ToDeviceScaleFactor(scaleFactor);
                extendedSettings.set_Property("DesktopScaleFactor", ref desktopScale);
                extendedSettings.set_Property("DeviceScaleFactor", ref deviceScale);
            }
            catch { }

            // The new connection starts at this size; later changes are pushed by RequestDisplayResolutionUpdate
            _appliedWidth = desktopWidth;
            _appliedHeight = desktopHeight;
            _appliedScaleFactor = scaleFactor;

            if (_profile.Port != 3389)
            {
                _rdpClient.AdvancedSettings7.RDPPort = _profile.Port;
            }

            string? password = GetOrPromptPassword();
            if (string.IsNullOrEmpty(password))
            {
                UpdateState(SessionState.Disconnected, "연결이 취소되었습니다.");
                return;
            }

            _rdpClient.AdvancedSettings7.ClearTextPassword = password;

            try
            {
                // 0 = apply key combinations on this PC, 1 = on the remote PC, 2 = remote only in the control's own fullscreen
                // (this app never uses that fullscreen, so 2 effectively meant "nowhere useful")
                _rdpClient.SecuredSettings2.KeyboardHookMode = SendWindowsKeysToRemote ? 1 : 0;
            }
            catch { }

            _rdpClient.AdvancedSettings7.SmartSizing = _profile.SmartSizing;
            _rdpClient.AdvancedSettings7.ConnectToAdministerServer = _profile.ConnectToConsole;
            _rdpClient.AdvancedSettings7.EnableCredSspSupport = true;
            // 2 = warn when the remote PC's certificate cannot be verified (mstsc's own default). The control's default, 0,
            // connected to anything that answered without a word. The warning offers "don't ask again" for that PC
            _rdpClient.AdvancedSettings7.AuthenticationLevel = 2;

            // --- Clipboard & File Transfer (File Copy/Paste over RDP) ---
            _rdpClient.AdvancedSettings7.RedirectClipboard = _profile.RedirectClipboard;
            _rdpClient.AdvancedSettings7.RedirectDrives = _profile.RedirectDrives; // Required for Windows Explorer File Copy & Paste
            _rdpClient.AdvancedSettings7.RedirectPrinters = false;
            _rdpClient.AdvancedSettings7.RedirectPorts = false;
            _rdpClient.AdvancedSettings7.RedirectSmartCards = false;
            _rdpClient.AdvancedSettings7.RedirectPOSDevices = false;

            // --- Performance & Background Throttling Optimizations ---
            _rdpClient.AdvancedSettings7.BitmapPersistence = 1; // Persistent Bitmap Caching (Instant switching)
            _rdpClient.AdvancedSettings7.Compress = 1;          // Enable packet compression
            _rdpClient.AdvancedSettings7.SmoothScroll = 0;      // Disable unnecessary smooth scrolling animations

            // A PC that is still booting can accept the connection and then never answer; the control's default
            // limit is 900 s, so the tab sat on "connecting". Give up after 30 s (disconnect reason 264).
            // The TCP phase has its own shorter limit (singleConnectionTimeout), which is left as is.
            try { _rdpClient.AdvancedSettings9.overallConnectionTimeout = ConnectTimeoutSeconds; } catch { }

            _rdpClient.Connect();
        }
        catch (Exception ex)
        {
            UpdateState(SessionState.Error, $"연결 실패: {ex.Message}");
        }
    }

    // --- Display resolution: keep the remote desktop at the viewport's size (in physical pixels) ---

    private int _appliedWidth;
    private int _appliedHeight;
    private uint _appliedScaleFactor;
    private DispatcherTimer? _resizeTimer;
    private int _resizeAttempts;

    private static readonly TimeSpan ResizeDebounce = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan ResizeRetryInterval = TimeSpan.FromMilliseconds(500);
    // The display channel is not ready for a moment after connecting, and calls throw until it is
    private const int MaxResizeAttempts = 20;

    private static readonly uint[] DesktopScaleFactors = { 100, 125, 150, 175, 200, 250, 300, 400, 500 };

    /// <summary>
    /// Asks for the remote desktop to be resized to the current viewport. Debounced (window drags fire many
    /// size changes) and retried while the server is not ready, so a failed early call is never treated as applied.
    /// </summary>
    public void RequestDisplayResolutionUpdate()
    {
        if (_rdpClient == null || State != SessionState.Connected) return;

        if (_resizeTimer == null)
        {
            _resizeTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
            _resizeTimer.Tick += OnResizeTimerTick;
        }

        _resizeAttempts = 0;
        _resizeTimer.Stop();
        _resizeTimer.Interval = ResizeDebounce;
        _resizeTimer.Start();
    }

    private void OnResizeTimerTick(object? sender, EventArgs e)
    {
        _resizeTimer?.Stop();

        // Hidden (background) sessions are resized when they are activated again
        if (_rdpClient == null || State != SessionState.Connected || !IsVisible) return;

        // A tiny (or not yet laid out) viewport keeps the current remote size
        var target = GetTargetDisplaySize(allowScreenFallback: false);
        if (target is null) return;
        var (width, height, scaleFactor) = target.Value;
        if (width == _appliedWidth && height == _appliedHeight && scaleFactor == _appliedScaleFactor) return;

        try
        {
            // RDP 8.1+ dynamic resolution
            _rdpClient.UpdateSessionDisplaySettings(
                (uint)width,
                (uint)height,
                (uint)width,
                (uint)height,
                0,
                scaleFactor,
                ToDeviceScaleFactor(scaleFactor));

            _appliedWidth = width;
            _appliedHeight = height;
            _appliedScaleFactor = scaleFactor;
        }
        catch
        {
            // Not ready yet (or the server has no dynamic resolution): try again shortly, then give up
            if (++_resizeAttempts < MaxResizeAttempts && _resizeTimer != null)
            {
                _resizeTimer.Interval = ResizeRetryInterval;
                _resizeTimer.Start();
            }
        }
    }

    /// <summary>
    /// The viewport size in physical pixels (WPF sizes are DIPs; RDP wants device pixels) and the matching
    /// remote scale factor, so the remote desktop has the viewport's exact shape and stays sharp on high-DPI displays.
    /// When the viewport is tiny or not laid out, returns the screen size if <paramref name="allowScreenFallback"/>
    /// (a connection needs some size to start with), otherwise null.
    /// </summary>
    private (int Width, int Height, uint ScaleFactor)? GetTargetDisplaySize(bool allowScreenFallback)
    {
        double width = ActualWidth;
        double height = ActualHeight;

        // A session that was just added has not been laid out yet; it will fill its container
        if ((width <= 100 || height <= 100) && Parent is FrameworkElement container)
        {
            width = container.ActualWidth;
            height = container.ActualHeight;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        int pixelWidth = (int)Math.Round(width * dpi.DpiScaleX);
        int pixelHeight = (int)Math.Round(height * dpi.DpiScaleY);

        if (pixelWidth <= 100 || pixelHeight <= 100)
        {
            if (!allowScreenFallback) return null;

            pixelWidth = RemoteSwitcher.Native.Win32.NativeMethods.GetSystemMetrics(0);  // SM_CXSCREEN
            pixelHeight = RemoteSwitcher.Native.Win32.NativeMethods.GetSystemMetrics(1); // SM_CYSCREEN
            if (pixelWidth <= 0 || pixelHeight <= 0)
            {
                pixelWidth = 1920;
                pixelHeight = 1080;
            }
        }

        // RDP limits: 200..8192 pixels, and the width must be even
        pixelWidth = Math.Clamp(pixelWidth, 200, 8192) & ~1;
        pixelHeight = Math.Clamp(pixelHeight, 200, 8192);

        uint requestedScale = (uint)Math.Round(dpi.DpiScaleX * 100);
        uint scaleFactor = DesktopScaleFactors.OrderBy(f => Math.Abs((int)f - (int)requestedScale)).First();

        return (pixelWidth, pixelHeight, scaleFactor);
    }

    private static uint ToDeviceScaleFactor(uint desktopScaleFactor) =>
        desktopScaleFactor >= 200 ? 180u : desktopScaleFactor >= 125 ? 140u : 100u;

    public void Activate()
    {
        Visibility = Visibility.Visible;
        if (State == SessionState.Connected)
        {
            WfHost.Visibility = Visibility.Visible;
            if (WfHost.Handle != IntPtr.Zero)
            {
                RemoteSwitcher.Native.Win32.NativeMethods.ShowWindow(WfHost.Handle, RemoteSwitcher.Native.Win32.NativeMethods.SW_SHOW);
            }

            try
            {
                if (_rdpClient != null)
                {
                    _rdpClient.AdvancedSettings7.SmartSizing = _profile.SmartSizing;
                    RequestDisplayResolutionUpdate();
                }
            }
            catch { }

            FocusRdp();
        }
    }

    public void Deactivate()
    {
        ReleaseRdpFocus();
        Visibility = Visibility.Collapsed;
        if (WfHost.Handle != IntPtr.Zero)
        {
            RemoteSwitcher.Native.Win32.NativeMethods.ShowWindow(WfHost.Handle, RemoteSwitcher.Native.Win32.NativeMethods.SW_HIDE);
        }
    }

    public void Disconnect()
    {
        CancelAutoReconnect();
        try
        {
            if (_rdpClient != null && _rdpClient.Connected != 0)
            {
                _rdpClient.Disconnect();
            }
        }
        catch { }
        UpdateState(SessionState.Disconnected, "연결 해제됨");
    }

    public void FocusRdp()
    {
        // A background tab that finishes connecting must not take the keys typed into the visible one
        if (State == SessionState.Connected && Visibility == Visibility.Visible)
        {
            try
            {
                WfHost.Focus();
                _rdpClient?.Focus();

                if (_rdpClient != null && _rdpClient.Handle != IntPtr.Zero)
                {
                    RemoteSwitcher.Native.Win32.NativeMethods.SetFocus(_rdpClient.Handle);
                }
                else if (WfHost.Handle != IntPtr.Zero)
                {
                    RemoteSwitcher.Native.Win32.NativeMethods.SetFocus(WfHost.Handle);
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// Hiding a window does not move keyboard focus off it. Focus left on a hidden RDP control keeps
    /// feeding it keys (a still-connected one even gets Windows key combinations), so shortcuts stop
    /// working on this PC. Hands focus back to the app window when it is inside this session.
    /// </summary>
    private void ReleaseRdpFocus()
    {
        try
        {
            IntPtr hostHandle = WfHost.Handle;
            if (hostHandle == IntPtr.Zero) return;

            IntPtr focus = RemoteSwitcher.Native.Win32.NativeMethods.GetFocus();
            bool focusInSession = WfHost.IsKeyboardFocusWithin
                || (focus != IntPtr.Zero && (focus == hostHandle || RemoteSwitcher.Native.Win32.NativeMethods.IsChild(hostHandle, focus)));
            if (!focusInSession) return;

            var window = Window.GetWindow(this);
            if (window == null) return;

            if (PresentationSource.FromVisual(window) is System.Windows.Interop.HwndSource source)
            {
                RemoteSwitcher.Native.Win32.NativeMethods.SetFocus(source.Handle);
            }
            // Also move WPF focus off WfHost, or WPF would hand it straight back to the RDP control
            System.Windows.Input.Keyboard.Focus(window);
        }
        catch { }
    }

    private void UpdateState(SessionState newState, string message)
    {
        State = newState;
        Dispatcher.Invoke(() =>
        {
            if (newState == SessionState.Connecting)
            {
                if (!_isAutoReconnecting)
                {
                    CancelAutoReconnect();
                }
                StatusText.Text = message;
                WfHost.Visibility = Visibility.Hidden;
                StatusOverlay.Visibility = Visibility.Visible;
                StatusProgress.Visibility = Visibility.Visible;
                PnlReconnectButtons.Visibility = Visibility.Collapsed;
            }
            else if (newState == SessionState.Connected)
            {
                _isAutoReconnecting = false;
                CancelAutoReconnect();
                StatusText.Text = message;
                StatusOverlay.Visibility = Visibility.Collapsed;
                WfHost.Visibility = Visibility.Visible;
                FocusRdp();
            }
            else // Disconnected or Error
            {
                ReleaseRdpFocus();
                WfHost.Visibility = Visibility.Hidden;
                StatusOverlay.Visibility = Visibility.Visible;

                if (_isAutoReconnecting)
                {
                    // 자동 재연결이 진행 중이면, 중간에 일시적인 연결 실패가 발생해도
                    // 버튼들을 복구하지 않고 계속 재시도/대기 상태와 취소 버튼을 유지합니다.
                    StatusProgress.Visibility = Visibility.Visible;
                    PnlReconnectButtons.Visibility = Visibility.Visible;
                    BtnReconnect.Visibility = Visibility.Collapsed;
                    BtnAutoReconnect.Visibility = Visibility.Collapsed;
                    BtnCancelAutoReconnect.Visibility = Visibility.Visible;
                }
                else
                {
                    StatusText.Text = message;
                    StatusProgress.Visibility = Visibility.Collapsed;
                    PnlReconnectButtons.Visibility = Visibility.Visible;
                    BtnReconnect.Visibility = Visibility.Visible;
                    BtnAutoReconnect.Visibility = Visibility.Visible;
                    BtnCancelAutoReconnect.Visibility = Visibility.Collapsed;
                }
            }

            StateChanged?.Invoke(this, newState);
        });
    }

    private void BtnReconnect_Click(object sender, RoutedEventArgs e)
    {
        CancelAutoReconnect();
        Connect();
    }

    private void BtnCancelAutoReconnect_Click(object sender, RoutedEventArgs e)
    {
        CancelAutoReconnect();
        StatusText.Text = "자동 재연결이 취소되었습니다.";
        StatusProgress.Visibility = Visibility.Collapsed;
        BtnReconnect.Visibility = Visibility.Visible;
        BtnAutoReconnect.Visibility = Visibility.Visible;
        BtnCancelAutoReconnect.Visibility = Visibility.Collapsed;
    }

    private string? GetOrPromptPassword() =>
        _credentials.GetOrPrompt(_profile, _securityService, _profile.Port, saveAfterLogon: true);

    private async void BtnAutoReconnect_Click(object sender, RoutedEventArgs e)
    {
        // 자동 재연결 시작 전 비밀번호 확인 (미저장 시 시작 시점에 1회 입력받아 세션 메모리에 캐싱)
        string? password = GetOrPromptPassword();
        if (string.IsNullOrEmpty(password))
        {
            StatusText.Text = "자동 재연결이 취소되었습니다.";
            return;
        }

        CancelAutoReconnect();
        _isAutoReconnecting = true;
        _autoReconnectCts = new CancellationTokenSource();
        var token = _autoReconnectCts.Token;

        BtnReconnect.Visibility = Visibility.Collapsed;
        BtnAutoReconnect.Visibility = Visibility.Collapsed;
        BtnCancelAutoReconnect.Visibility = Visibility.Visible;
        StatusProgress.Visibility = Visibility.Visible;

        const int maxAttempts = 120; // 5초 간격 * 120회 = 약 600초 (10분) 대기

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (token.IsCancellationRequested || !_isAutoReconnecting) return;

            StatusText.Text = $"원격 PC 재부팅 대기 중... ({attempt}/{maxAttempts}회, 최대 10분)";

            // Read on every attempt: the host may be edited or imported over while waiting, and Connect uses the new one
            string host = _profile.Host;
            int port = _profile.Port > 0 ? _profile.Port : 3389;

            bool portOpened = false;
            try
            {
                using var tcpClient = new System.Net.Sockets.TcpClient();
                var connectTask = tcpClient.ConnectAsync(host, port);
                var completedTask = await Task.WhenAny(connectTask, Task.Delay(2500, token));

                if (completedTask == connectTask && tcpClient.Connected)
                {
                    portOpened = true;
                }
            }
            catch
            {
                // 포트 아직 미개방 (재부팅 중 또는 응답 없음)
            }

            if (token.IsCancellationRequested || !_isAutoReconnecting) return;

            if (portOpened)
            {
                StatusText.Text = $"원격 데스크톱 서비스 감지됨! 접속 시도 중... ({attempt}/{maxAttempts}회)";

                try
                {
                    await Task.Delay(1500, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (token.IsCancellationRequested || !_isAutoReconnecting) return;

                Connect();

                // 연결 시도 후 최대 8초 동안 결과 모니터링
                for (int sec = 0; sec < 8; sec++)
                {
                    if (token.IsCancellationRequested || !_isAutoReconnecting) return;

                    if (State == SessionState.Connected)
                    {
                        _isAutoReconnecting = false;
                        CancelAutoReconnect();
                        return;
                    }

                    if (State == SessionState.Error || State == SessionState.Disconnected)
                    {
                        // 아직 서비스 준비 미완료 등으로 일시 끊김 발생 -> 다음 주기에서 재시도
                        break;
                    }

                    try
                    {
                        await Task.Delay(1000, token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }

                if (State == SessionState.Connected)
                {
                    _isAutoReconnecting = false;
                    CancelAutoReconnect();
                    return;
                }
            }

            if (token.IsCancellationRequested || !_isAutoReconnecting) return;

            try
            {
                await Task.Delay(5000, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        if (token.IsCancellationRequested) return;

        _isAutoReconnecting = false;
        StatusText.Text = "원격 PC가 응답하지 않아 자동 재연결을 중단했습니다.";
        StatusProgress.Visibility = Visibility.Collapsed;
        BtnReconnect.Visibility = Visibility.Visible;
        BtnAutoReconnect.Visibility = Visibility.Visible;
        BtnCancelAutoReconnect.Visibility = Visibility.Collapsed;
    }

    private void CancelAutoReconnect()
    {
        _isAutoReconnecting = false;
        if (_autoReconnectCts != null)
        {
            try
            {
                _autoReconnectCts.Cancel();
                _autoReconnectCts.Dispose();
            }
            catch { }
            _autoReconnectCts = null;
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _credentials.Forget();
        CancelAutoReconnect();
        ReleaseRdpFocus();

        try
        {
            WfHost.GotFocus -= OnWfHostGotFocus;
            PreviewMouseDown -= OnPreviewMouseDown;
            Loaded -= OnLoaded;
            SizeChanged -= RdpSessionHost_SizeChanged;
            _resizeTimer?.Stop();

            DestroyRdpClientInternal();
            WfHost.Dispose();
        }
        catch { }

        GC.SuppressFinalize(this);
    }
}
