using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Key = System.Windows.Input.Key;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;
using Button = System.Windows.Controls.Button;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using System.Windows.Threading;
using System.Windows.Interop;
using System.Runtime.InteropServices;
using RemoteSwitcher.Native.Win32;
using RemoteSwitcher.App.Controls;
using RemoteSwitcher.App.Services;
using RemoteSwitcher.App.Views;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Repositories;
using RemoteSwitcher.Core.Security;
using RemoteSwitcher.Core.Services;
using RemoteSwitcher.Native.Keyboard;

namespace RemoteSwitcher.App;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private readonly IHostProfileRepository _repository;
    private readonly ISettingsRepository _settingsRepository;
    private ISecurityService _securityService;
    private readonly IExportImportService _exportImportService;
    private readonly SessionManager _sessionManager;
    private readonly UpdateCoordinator _updates;
    private readonly GlobalKeyboardHookService _keyboardHookService = new();

    private readonly DispatcherTimer _edgeHoverTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private bool _prevSidebarExpandedBeforeFullScreen = true;

    private AppSettings _settings = new();
    private List<HostGroup> _groups = new();
    private List<HostProfile> _hosts = new();
    private bool _isFullScreen = false;
    private bool _isSidebarExpanded = true;
    private bool _isSidebarPeeking = false;
    private double _sidebarWidth = 300;

    // Hover-out grace period: the sidebar hides only after the cursor has stayed away this long,
    // so transient hit-test changes (tooltips, menus, RDP helper windows) cannot make it flicker.
    private static readonly TimeSpan SidebarHideDelay = TimeSpan.FromMilliseconds(300);
    private DateTime? _sidebarLeaveStartedUtc;
    private static readonly uint CurrentProcessId = (uint)Environment.ProcessId;

    // Cached for the 50ms edge-hover timer
    private IntPtr _hwnd;
    private double _dpiScaleX = 1.0;

    // The popup sidebar is only rebuilt when it is about to be shown
    private bool _isFloatingSidebarStale = true;
    private WindowStyle _prevWindowStyle = WindowStyle.SingleBorderWindow;
    private WindowState _prevWindowState = WindowState.Normal;
    /// <summary>Normal (not maximized) position and size before full screen, put back when it ends.</summary>
    private Rect _prevRestoreBounds = Rect.Empty;
    private ResizeMode _prevResizeMode = ResizeMode.CanResize;

    public MainWindow()
    {
        InitializeComponent();

        _repository = new HostProfileRepository();
        _securityService = new DpapiSecurityService();
        _exportImportService = new ExportImportService(_repository);
        _settingsRepository = new SettingsRepository();
        _sessionManager = new SessionManager(ViewportGrid, _securityService, _repository);
        _updates = CreateUpdateCoordinator();

        // Windows logoff/shutdown: never block it with the "close running sessions?" prompt
        System.Windows.Application.Current.SessionEnding += (_, _) => _isWindowsSessionEnding = true;

        // Global Keyboard Hook for the F11 full-screen shortcut
        // Hook callbacks must return quickly (Windows drops slow hooks), so the toggle runs afterwards
        _keyboardHookService.ToggleFullScreenRequested += () => Dispatcher.BeginInvoke(new Action(ToggleFullScreen));

        // Edge Hover Detection Timer (Auto-reveal sidebar on left edge hover)
        _edgeHoverTimer.Tick += OnEdgeHoverTimerTick;

        // Session manager events
        _sessionManager.ActiveSessionChanged += OnActiveSessionChanged;
        _sessionManager.ActiveSessions.CollectionChanged += OnActiveSessionsCollectionChanged;

        // Bind sidebar events for both Docked and HWND Floating Popups
        BindSidebarEvents(Sidebar);
        BindSidebarEvents(FloatingSidebar);

        Loaded += OnMainWindowLoaded;
        Deactivated += OnMainWindowDeactivated;
        StateChanged += OnWindowStateChanged;
        Closed += OnMainWindowClosed;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        _dpiScaleX = VisualTreeHelper.GetDpi(this).DpiScaleX;

        // Live tabs mirror the text clipboard to the remote PC
        if (HwndSource.FromHwnd(_hwnd) is { } source)
        {
            source.AddHook(ClipboardWndProc);
            NativeMethods.AddClipboardFormatListener(_hwnd);
        }
    }

    private IntPtr ClipboardWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_CLIPBOARDUPDATE && _sessionManager.CurrentSession is LiveSessionHost live)
        {
            // Read after the clipboard owner has finished writing
            Dispatcher.BeginInvoke(live.SyncLocalClipboard, DispatcherPriority.Background);
        }
        return IntPtr.Zero;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _dpiScaleX = newDpi.DpiScaleX;
    }

    private void OnMainWindowDeactivated(object? sender, EventArgs e)
    {
        if (!_isSidebarPeeking) return;

        // Activation may have moved to our own floating sidebar popup (e.g. clicking its search box).
        // Check after the activation change settles, and only close the peek if focus truly left the app.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_isSidebarPeeking && !IsOwnWindow(NativeMethods.GetForegroundWindow()))
                UnpeekSidebar();
        }), DispatcherPriority.Background);
    }

    private IntPtr GetFloatingSidebarHandle()
    {
        if (FloatingSidebarPopup.IsOpen && FloatingSidebarPopup.Child != null &&
            PresentationSource.FromVisual(FloatingSidebarPopup.Child) is HwndSource popupSource)
        {
            return popupSource.Handle;
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// True for any window owned by this process: main window, floating sidebar popup, tooltips,
    /// context menus, dialogs and the RDP control's own windows.
    /// </summary>
    private static bool IsOwnWindow(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return false;
        NativeMethods.GetWindowThreadProcessId(handle, out uint pid);
        return pid == CurrentProcessId;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        UpdateRootGridMargin();
    }

    private void UpdateRootGridMargin()
    {
        if (_isFullScreen)
        {
            RootGrid.Margin = new Thickness(0);
        }
        else if (WindowState == WindowState.Maximized)
        {
            // WindowChrome expands outside the visible monitor work area by 6px (ResizeBorderThickness) when maximized.
            // Adding a 6px margin keeps the entire window (including the sidebar footer and titlebar) perfectly inside the taskbar work area.
            RootGrid.Margin = new Thickness(6, 6, 6, 6);
        }
        else
        {
            RootGrid.Margin = new Thickness(0);
        }
    }

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        _edgeHoverTimer.Stop();
        _edgeHoverTimer.Tick -= OnEdgeHoverTimerTick;

        StopUpdates();

        try
        {
            _keyboardHookService.Stop();
            _keyboardHookService.Dispose();
        }
        catch { }
    }

    private void BindSidebarEvents(Views.SidebarOverlay s)
    {
        s.AddHostRequested += OnAddHostRequested;
        s.AddGroupRequested += OnAddGroupRequested;
        s.EditGroupRequested += OnEditGroupRequested;
        s.DeleteGroupRequested += OnDeleteGroupRequested;
        s.HostSelected += OnHostSelected;
        s.HostEditRequested += OnHostEditRequested;
        s.HostDuplicateRequested += OnHostDuplicateRequested;
        s.HostDeleteRequested += OnHostDeleteRequested;
        s.HostConnectRequested += OnHostConnectRequested;
        s.HostDisconnectRequested += OnHostDisconnectRequested;
        s.HostOpenOtherModeRequested += OnHostOpenOtherModeRequested;
        s.AgentInstallFolderRequested += () => AgentInstallFolder.Open(this);
        s.CollapseRequested += OnSidebarToggleRequested;
        s.ResizeDelta += OnSidebarResizeDelta;
        s.ResizeCompleted += OnSidebarResizeCompleted;
        s.LayoutChanged += OnSidebarLayoutChanged;
        s.ToggleFullScreenRequested += ToggleFullScreen;
        s.SettingsRequested += OpenSettingsDialog;
    }

    private async void OnMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _edgeHoverTimer.Start();

            var hwnd = new WindowInteropHelper(this).Handle;
            _keyboardHookService.MainWindowHandle = hwnd;
            // F11 also while the floating sidebar popup has the focus (e.g. its search box)
            _keyboardHookService.FullScreenKeyWindow = GetFloatingSidebarHandle;
            // Keys typed into a focused live tab go to the remote PC (the hook runs on this UI thread)
            _keyboardHookService.KeyInterceptor = key => _sessionManager.CurrentSession is LiveSessionHost live && live.HandleKey(key);
            _keyboardHookService.Start();
        }
        catch { }

        UpdateRootGridMargin();

        _settings = await _settingsRepository.GetSettingsAsync();
        // Not before this line: the update check saves the settings, and saving the defaults would lose the user's
        await StartUpdatesAsync();

        try
        {
            await MigrateLegacyMasterKeyPasswordsAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStorageError("비밀번호 전환 실패", ex);
        }

        await LoadHostsAsync();
    }

    /// <summary>
    /// Earlier versions could store host passwords encrypted with a master password (GitHub Gist sync mode).
    /// Sync is gone, so re-encrypt those passwords with local DPAPI once and drop the master key.
    /// </summary>
    private async Task MigrateLegacyMasterKeyPasswordsAsync()
    {
        HostStoreData store;
        try
        {
            store = await _repository.GetStoreDataAsync();
        }
        catch
        {
            return;
        }

        if (string.IsNullOrEmpty(store.KeyVerificationHash)) return;

        while (true)
        {
            var dialog = new PasswordPromptDialog(
                "🔑 기존 마스터 비밀번호 입력",
                "클라우드 동기화 기능이 제거되어, 저장된 호스트 비밀번호를 이 PC 전용 암호화(DPAPI)로 전환합니다.\n이전에 설정한 마스터 비밀번호를 입력해주세요.\n\n취소하면 저장된 비밀번호는 접속 시 다시 입력해야 합니다.",
                requireConfirm: false)
            {
                Owner = this
            };

            if (dialog.ShowDialog() != true)
            {
                // Give up on the old passwords; they will be prompted (and can be re-saved) on connect
                store.KeyVerificationHash = null;
                await _repository.SaveStoreDataAsync(store);
                return;
            }

            if (!MasterKeySecurityService.VerifyPassword(dialog.Password, store.KeyVerificationHash))
            {
                CustomMessageBox.Show(this, "마스터 비밀번호가 올바르지 않습니다. 다시 입력해주세요.", "비밀번호 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
                continue;
            }

            try
            {
                await _repository.MigratePasswordEncryptionAsync(new MasterKeySecurityService(dialog.Password), _securityService);
                var migrated = await _repository.GetStoreDataAsync();
                migrated.KeyVerificationHash = null;
                migrated.UpdatedAtUtc = DateTime.UtcNow;
                await _repository.SaveStoreDataAsync(migrated);
            }
            catch (Exception ex)
            {
                CustomMessageBox.Show(this, $"비밀번호 전환 중 오류가 발생했습니다:\n{ex.Message}", "오류", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return;
        }
    }

    private async Task LoadHostsAsync()
    {
        _sessionManager.SendWindowsKeysToRemote = _settings.SendWindowsKeysToRemote;
        SetSidebarWidth(_settings.SidebarWidth);
        ApplyViewportMargin(_settings.ViewportMargin, _settings.ViewportMarginColor);

        if (_settings.IsSidebarOpenDefault)
        {
            ExpandSidebar();
        }
        else
        {
            CollapseSidebar();
        }

        if (!await TryLoadHostDataAsync()) return;
        RefreshSidebarHosts();
        UpdateUIState();
        ShowRecoveryNotice();

        // Connect on startup hosts. Not after an automatic update: it only installs while no session is open, so the
        // user had closed them, and connecting would pop up sign-in prompts while they work in another app
        if (_settings.AutoConnectOnStartup && !App.StartedByAutomaticUpdate)
        {
            var startupHosts = _hosts.Where(h => h.ConnectOnStartup).ToList();
            foreach (var host in startupHosts)
            {
                var session = _sessionManager.GetOrCreateSession(host);
                if (_sessionManager.CurrentSession == null)
                {
                    _sessionManager.SwitchToSession(session);
                }
            }
        }
    }

    /// <param name="syncSessions">After an import: hosts with an open tab may be gone or have changed.</param>
    private async Task ReloadHostsAsync(bool syncSessions = false)
    {
        if (!await TryLoadHostDataAsync()) return;
        if (syncSessions) _sessionManager.SyncWithHosts(_hosts);
        RefreshSidebarHosts();
        UpdateUIState();
        ShowRecoveryNotice();
    }

    /// <summary>Says so when the host file was damaged, instead of just showing fewer (or no) hosts.</summary>
    private void ShowRecoveryNotice()
    {
        if (_repository.TakeRecoveryNotice() is not { } recovery) return;

        string message = recovery.RestoredFromBackup
            ? "호스트 목록 파일(hosts.json)이 손상되어 직전 백업에서 복구했습니다. 마지막으로 바꾼 내용은 빠져 있을 수 있습니다."
            : "호스트 목록 파일(hosts.json)이 손상되었고 쓸 수 있는 백업이 없어 빈 목록으로 시작합니다.";
        if (recovery.CorruptCopyPath != null)
        {
            message += $"\n\n손상된 파일의 사본:\n{recovery.CorruptCopyPath}";
        }

        CustomMessageBox.Show(this, message, "호스트 목록 복구", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async Task<bool> TryLoadHostDataAsync()
    {
        try
        {
            // One read gives groups and hosts from the same snapshot of the file
            var store = await _repository.GetStoreDataAsync();
            _groups = store.Groups;
            _hosts = store.Hosts;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CustomMessageBox.Show(
                this,
                $"호스트 목록 파일을 읽을 수 없습니다. 다른 프로그램이 파일을 사용 중인지 확인한 뒤 앱을 다시 시작해주세요.\n\n{ex.Message}",
                "호스트 목록 읽기 실패",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }
    }

    private Dictionary<Guid, SessionStatus> SessionStatuses() =>
        _sessionManager.ActiveSessions.ToDictionary(s => s.Profile.Id, s => new SessionStatus(s.State, s.Activity));

    private void RefreshSidebarHosts()
    {
        var states = SessionStatuses();
        var activeId = _sessionManager.CurrentSession?.Profile.Id;
        Sidebar.SetData(_groups, _hosts, activeId, states);

        if (FloatingSidebarPopup.IsOpen)
        {
            FloatingSidebar.SetData(_groups, _hosts, activeId, states);
            _isFloatingSidebarStale = false;
        }
        else
        {
            _isFloatingSidebarStale = true;
        }
    }

    /// <summary>Brings the popup sidebar up to date right before it is shown.</summary>
    private void RefreshFloatingSidebarIfStale()
    {
        if (!_isFloatingSidebarStale) return;
        FloatingSidebar.SetData(_groups, _hosts, _sessionManager.CurrentSession?.Profile.Id, SessionStatuses());
        _isFloatingSidebarStale = false;
    }

    private void OnActiveSessionsCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null)
        {
            foreach (ISessionHost session in e.NewItems)
            {
                session.StateChanged += OnSessionStateChanged;
                if (session is LiveSessionHost live) live.OpenAsRdpRequested += OnOpenAsRdpRequested;
            }
        }

        if (e.OldItems != null)
        {
            foreach (ISessionHost session in e.OldItems)
            {
                session.StateChanged -= OnSessionStateChanged;
                if (session is LiveSessionHost live) live.OpenAsRdpRequested -= OnOpenAsRdpRequested;
            }
        }

        UpdateUIState();
    }

    private void OnOpenAsRdpRequested(HostProfile profile)
    {
        // Deferred: the live tab raising this is closed by the switch
        Dispatcher.BeginInvoke(() => OpenSession(profile, ConnectionMode.Rdp));
    }

    /// <summary>
    /// Opens (or switches to) a host's tab, optionally the other way than its saved mode, and connects it unless it is
    /// connected or on its way, or connecting now would cut an agent update short.
    /// </summary>
    private void OpenSession(HostProfile profile, ConnectionMode? mode = null)
    {
        // About to close for an update without asking: a tab opened now would be cut off unannounced
        if (_isHandingOver) return;

        var session = _sessionManager.GetOrCreateSession(profile, mode);
        _sessionManager.SwitchToSession(session);
        if (!new SessionStatus(session.State, session.Activity).IgnoresConnectRequest)
        {
            session.Connect();
        }
    }

    private void OnSessionStateChanged(ISessionHost session, SessionState state)
    {
        Dispatcher.Invoke(() =>
        {
            var status = new SessionStatus(state, session.Activity);
            Sidebar.UpdateSessionState(session.Profile.Id, status);
            FloatingSidebar.UpdateSessionState(session.Profile.Id, status);
        });
    }

    private void OnActiveSessionChanged(ISessionHost? session)
    {
        Sidebar.SetActiveHost(session?.Profile.Id);
        FloatingSidebar.SetActiveHost(session?.Profile.Id);
        UpdateUIState();
        UpdateWindowTitle(session);
    }

    private void UpdateWindowTitle(ISessionHost? activeSession)
    {
        if (activeSession != null)
        {
            Title = $"{activeSession.Profile.Name} ({activeSession.Profile.Host}) - RemoteSwitcher";
            TxtAppTitle.Text = $"RemoteSwitcher - {activeSession.Profile.Name}";
        }
        else
        {
            Title = "RemoteSwitcher";
            TxtAppTitle.Text = "RemoteSwitcher";
        }
    }

    private void UpdateUIState()
    {
        bool hasSessions = _sessionManager.ActiveSessions.Count > 0;
        WelcomePanel.Visibility = hasSessions ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnSidebarToggleRequested()
    {
        if (_isSidebarPeeking)
        {
            ExpandSidebar(); // From hover overlay -> Pinned expanded
        }
        else if (_isSidebarExpanded)
        {
            CollapseSidebar(); // From pinned expanded -> Collapsed
        }
        else
        {
            ExpandSidebar();
        }
    }

    public void ToggleSidebar()
    {
        OnSidebarToggleRequested();
    }

    public void ExpandSidebar()
    {
        _isSidebarExpanded = true;
        _isSidebarPeeking = false;

        Sidebar.SetSidebarState(true);
        FloatingSidebar.SetSidebarState(true);

        FloatingSidebarPopup.IsOpen = false;

        int m = Math.Max(4, _settings.ViewportMargin);
        if (!_isFullScreen)
        {
            Sidebar.Visibility = Visibility.Visible;
            ViewportOuterBorder.Margin = new Thickness(_sidebarWidth + m, m, m, m);
            ViewportOuterBorder.BorderThickness = new Thickness(1);
        }
        else
        {
            Sidebar.Visibility = Visibility.Collapsed;
            ViewportOuterBorder.Margin = new Thickness(m, m, m, m);
            ViewportOuterBorder.BorderThickness = new Thickness(1);
            RefreshFloatingSidebarIfStale();
            OpenFloatingSidebar();
        }

        // Focus only the docked sidebar. Focusing the popup-hosted sidebar would activate the popup HWND,
        // deactivating the main window and triggering the hover logic to close it again.
        if (!_isFullScreen)
        {
            Dispatcher.BeginInvoke(new Action(() => Sidebar.Focus()), DispatcherPriority.Input);
        }
    }

    public void CollapseSidebar()
    {
        _isSidebarExpanded = false;
        _isSidebarPeeking = false;

        Sidebar.SetSidebarState(false);
        FloatingSidebar.SetSidebarState(false);

        Sidebar.Visibility = Visibility.Collapsed;
        FloatingSidebarPopup.IsOpen = false;

        int m = Math.Max(4, _settings.ViewportMargin);
        ViewportOuterBorder.Margin = new Thickness(m, m, m, m);
        ViewportOuterBorder.BorderThickness = new Thickness(1);
    }

    public void PeekSidebar()
    {
        if (_isSidebarExpanded) return;
        _isSidebarPeeking = true;

        FloatingSidebar.SetSidebarState(false); // Show Pin Expand (▶) icon while hovering
        RefreshFloatingSidebarIfStale();
        OpenFloatingSidebar();
    }

    /// <summary>Opens the floating sidebar over the left edge of the content area.</summary>
    private void OpenFloatingSidebar()
    {
        // A popup goes on the monitor its placement rectangle overlaps most. Without one, Relative placement uses
        // the bare top-left point of the content, and a maximized window puts that point 1.5-2 px past the monitor
        // edge (its frame overhang is larger than RootGrid's margin), so with a monitor to the left the sidebar
        // opened over there. The area the sidebar is about to cover keeps it on the window's own monitor.
        FloatingSidebarPopup.PlacementRectangle = new Rect(0, 0, _sidebarWidth, Math.Max(1, MainContentGrid.ActualHeight));
        FloatingSidebarPopup.IsOpen = true;
    }

    public void UnpeekSidebar()
    {
        if (!_isSidebarPeeking || _isSidebarExpanded) return;
        _isSidebarPeeking = false;

        FloatingSidebarPopup.IsOpen = false;
    }

    public void ToggleFullScreen()
    {
        var hwnd = new WindowInteropHelper(this).Handle;

        if (!_isFullScreen)
        {
            _prevWindowStyle = WindowStyle;
            _prevWindowState = WindowState;
            // Before WindowState = Normal and the monitor-sized bounds below overwrite it
            _prevRestoreBounds = RestoreBounds;
            _prevResizeMode = ResizeMode;
            _prevSidebarExpandedBeforeFullScreen = _isSidebarExpanded;

            CustomTitleBar.Visibility = Visibility.Collapsed;
            UpdatePopup.IsOpen = false; // its button is gone with the title bar

            // Remove non-client caption drag area and resize borders in full screen mode
            if (MainWindowChrome != null)
            {
                MainWindowChrome.CaptionHeight = 0;
                MainWindowChrome.ResizeBorderThickness = new Thickness(0);
            }

            CollapseSidebar();

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Normal;

            // Position window to cover entire physical monitor (including taskbar and multi-monitor setup)
            if (hwnd != IntPtr.Zero)
            {
                IntPtr hMonitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
                if (hMonitor != IntPtr.Zero)
                {
                    var mi = new NativeMethods.MONITORINFO();
                    mi.cbSize = Marshal.SizeOf(typeof(NativeMethods.MONITORINFO));
                    if (NativeMethods.GetMonitorInfo(hMonitor, ref mi))
                    {
                        int x = mi.rcMonitor.Left;
                        int y = mi.rcMonitor.Top;
                        int width = mi.rcMonitor.Right - mi.rcMonitor.Left;
                        int height = mi.rcMonitor.Bottom - mi.rcMonitor.Top;

                        // Sync Win32 window position
                        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOP, x, y, width, height, NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_FRAMECHANGED);

                        // Sync WPF DIP bounds accurately to eliminate multi-monitor edge bleed
                        var source = PresentationSource.FromVisual(this);
                        double dpiScaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
                        double dpiScaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

                        Left = x / dpiScaleX;
                        Top = y / dpiScaleY;
                        Width = width / dpiScaleX;
                        Height = height / dpiScaleY;
                    }
                }
            }

            _isFullScreen = true;
            UpdateRootGridMargin();
            int mFull = Math.Max(4, _settings.ViewportMargin);
            ViewportOuterBorder.Margin = new Thickness(mFull, mFull, mFull, mFull);
            ViewportOuterBorder.BorderThickness = new Thickness(1);
            Sidebar.SetFullScreenState(true);
            FloatingSidebar.SetFullScreenState(true);
        }
        else
        {
            CustomTitleBar.Visibility = Visibility.Visible;

            if (MainWindowChrome != null)
            {
                MainWindowChrome.CaptionHeight = 32;
                MainWindowChrome.ResizeBorderThickness = new Thickness(6);
            }

            WindowStyle = _prevWindowStyle;
            ResizeMode = _prevResizeMode;

            // The size and place from before full screen: un-maximizing later must not give a window over the taskbar
            if (!_prevRestoreBounds.IsEmpty)
            {
                Left = _prevRestoreBounds.Left;
                Top = _prevRestoreBounds.Top;
                Width = _prevRestoreBounds.Width;
                Height = _prevRestoreBounds.Height;
            }

            if (_prevWindowState == WindowState.Maximized)
            {
                WindowState = WindowState.Maximized;
                TxtTitlebarMaximizeIcon.Text = "❐";
            }
            else
            {
                WindowState = WindowState.Normal;
                TxtTitlebarMaximizeIcon.Text = "□";
                if (hwnd != IntPtr.Zero)
                {
                    // Redraw the frame that full screen removed (WindowStyle changes alone do not when not maximized)
                    NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_FRAMECHANGED);
                }
            }
            _isFullScreen = false;
            UpdateRootGridMargin();
            ViewportOuterBorder.BorderThickness = new Thickness(1);
            Sidebar.SetFullScreenState(false);
            FloatingSidebar.SetFullScreenState(false);

            // Restore previous sidebar state
            if (_prevSidebarExpandedBeforeFullScreen)
            {
                ExpandSidebar();
            }
            else
            {
                CollapseSidebar();
            }
        }
    }

    private void MainContentGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && _isFullScreen)
        {
            e.Handled = true;
            ToggleFullScreen();
        }
    }

    private void BtnTitlebarHelp_Click(object sender, RoutedEventArgs e)
    {
        new HelpDialog { Owner = this }.ShowDialog();
    }

    private void BtnTitlebarMinimize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void BtnTitlebarMaximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = (WindowState == WindowState.Maximized) ? WindowState.Normal : WindowState.Maximized;
        TxtTitlebarMaximizeIcon.Text = (WindowState == WindowState.Maximized) ? "❐" : "□";
    }

    private void BtnTitlebarClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnEdgeHoverTimerTick(object? sender, EventArgs e)
    {
        // Sidebar docked and pinned open: there is nothing to reveal or hide
        if (_isSidebarExpanded && !_isFullScreen)
        {
            _sidebarLeaveStartedUtc = null;
            return;
        }

        // Window must be visible and not minimized, and one of our windows must be foreground.
        // Activation may legitimately sit on the floating sidebar popup, so IsActive alone is not a reliable signal.
        var hwnd = _hwnd;
        var foreground = NativeMethods.GetForegroundWindow();
        if (WindowState == WindowState.Minimized || hwnd == IntPtr.Zero ||
            !IsOwnWindow(foreground) ||
            !NativeMethods.GetWindowRect(hwnd, out var rect) ||
            !NativeMethods.GetCursorPos(out var pt))
        {
            RequestSidebarHide(immediate: true);
            return;
        }

        bool isSidebarShownAsOverlay = _isSidebarPeeking || (_isFullScreen && _isSidebarExpanded);
        bool isInsideWindow = pt.X >= rect.Left && pt.X <= rect.Right && pt.Y >= rect.Top && pt.Y <= rect.Bottom;
        var windowUnderCursor = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = pt.X, Y = pt.Y });
        bool isOverOwnWindow = IsOwnWindow(windowUnderCursor);

        int sidebarRightPx = (int)Math.Ceiling(_sidebarWidth * _dpiScaleX);
        int distanceFromLeft = pt.X - rect.Left;

        // Left edge hover zone threshold (based on configured ViewportMargin, minimum 28px)
        int hoverZoneThreshold = Math.Max(28, _settings.ViewportMargin + 16);

        if (isSidebarShownAsOverlay)
        {
            // Keep the overlay while the cursor is anywhere over the sidebar band (including slight overshoot past
            // the screen edge onto a neighbouring monitor), or while a button is held (e.g. resizing it).
            bool isOverSidebarBand = isOverOwnWindow &&
                                     pt.Y >= rect.Top && pt.Y <= rect.Bottom &&
                                     distanceFromLeft <= sidebarRightPx + 20;
            bool isOvershootLeft = distanceFromLeft < 0 && distanceFromLeft > -40 && pt.Y >= rect.Top && pt.Y <= rect.Bottom;
            // Our own popups (the sidebar's context menus, tooltips) can extend past the sidebar band
            bool isOverOwnPopup = isOverOwnWindow && NativeMethods.GetAncestor(windowUnderCursor, NativeMethods.GA_ROOT) != hwnd;

            if (isOverSidebarBand || isOvershootLeft || isOverOwnPopup || IsAnyMouseButtonDown())
            {
                _sidebarLeaveStartedUtc = null;
            }
            else
            {
                RequestSidebarHide(immediate: false);
            }
            return;
        }

        _sidebarLeaveStartedUtc = null;

        // Left edge hover reveals the sidebar (fullscreen, or windowed while collapsed).
        // Only when the main window itself is in front: not while a dialog (host edit, settings) is open over it.
        bool isMainWindowForeground = NativeMethods.GetAncestor(foreground, NativeMethods.GA_ROOT) == hwnd;
        if (!_isSidebarExpanded && isMainWindowForeground && isInsideWindow && isOverOwnWindow && distanceFromLeft <= hoverZoneThreshold)
        {
            PeekSidebar();
        }
    }

    /// <summary>Hides the overlay sidebar, after the grace period unless <paramref name="immediate"/>.</summary>
    private void RequestSidebarHide(bool immediate)
    {
        if (!_isSidebarPeeking && !(_isFullScreen && _isSidebarExpanded))
        {
            _sidebarLeaveStartedUtc = null;
            return;
        }

        if (!immediate)
        {
            _sidebarLeaveStartedUtc ??= DateTime.UtcNow;
            if (DateTime.UtcNow - _sidebarLeaveStartedUtc.Value < SidebarHideDelay) return;
        }

        _sidebarLeaveStartedUtc = null;
        if (_isSidebarPeeking) UnpeekSidebar();
        else CollapseSidebar();
    }

    private static bool IsAnyMouseButtonDown()
    {
        return Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed;
    }

    private void OnSidebarResizeDelta(double horizontalChange)
    {
        SetSidebarWidth(_sidebarWidth + horizontalChange);
    }

    private async void OnSidebarResizeCompleted()
    {
        _settings.SidebarWidth = _sidebarWidth;
        try
        {
            await _settingsRepository.SaveSettingsAsync(_settings);
        }
        catch
        {
            // Width persistence is best-effort
        }
    }

    private void SetSidebarWidth(double width)
    {
        _sidebarWidth = Math.Clamp(width, AppSettings.MinSidebarWidth, AppSettings.MaxSidebarWidth);
        Sidebar.Width = _sidebarWidth;
        FloatingSidebar.Width = _sidebarWidth;

        if (_isSidebarExpanded && !_isFullScreen)
        {
            int m = Math.Max(4, _settings.ViewportMargin);
            ViewportOuterBorder.Margin = new Thickness(_sidebarWidth + m, m, m, m);
        }
    }

    private void BtnTitlebarToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        ToggleSidebar();
    }

    /// <summary>
    /// Runs a change to the stored hosts/groups, reports storage failures (locked file, no permission)
    /// instead of letting them reach the global error handler, and refreshes the list either way.
    /// </summary>
    private async Task ChangeHostDataAsync(string failureTitle, Func<Task> change)
    {
        try
        {
            await change();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowStorageError(failureTitle, ex);
        }

        await ReloadHostsAsync();
    }

    private void ShowStorageError(string title, Exception ex)
    {
        CustomMessageBox.Show(
            this,
            $"저장하지 못했습니다. 다른 프로그램이 파일을 사용 중이거나 쓰기 권한이 없는지 확인해주세요.\n\n{ex.Message}",
            title,
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private async void OpenSettingsDialog()
    {
        var dialog = new SettingsDialog(_settings, _repository, _securityService, _exportImportService, _updates) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            // Written by the update check, possibly while the dialog was open
            dialog.ResultSettings.LastUpdateCheck = _settings.LastUpdateCheck;
            dialog.ResultSettings.FailedUpdateVersion = _settings.FailedUpdateVersion;
            _settings = dialog.ResultSettings;
            try
            {
                await _settingsRepository.SaveSettingsAsync(_settings);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The new settings still apply for this session
                ShowStorageError("설정 저장 실패", ex);
            }

            if (_settings.IsSidebarOpenDefault)
            {
                ExpandSidebar();
            }
            else
            {
                CollapseSidebar();
            }

            _sessionManager.SendWindowsKeysToRemote = _settings.SendWindowsKeysToRemote;
            ApplyViewportMargin(_settings.ViewportMargin, _settings.ViewportMarginColor);

            // Immediately reload hosts and refresh sidebar UI
            await ReloadHostsAsync(syncSessions: dialog.HostDataChanged);
        }
        else if (dialog.HostDataChanged)
        {
            await ReloadHostsAsync(syncSessions: true);
        }
    }

    private void ApplyViewportMargin(int margin, string? hexColor = null)
    {
        int m = Math.Max(4, margin);
        if (_isSidebarExpanded && !_isFullScreen)
        {
            ViewportOuterBorder.Margin = new Thickness(_sidebarWidth + m, m, m, m);
        }
        else
        {
            ViewportOuterBorder.Margin = new Thickness(m, m, m, m);
        }

        string colorStr = !string.IsNullOrWhiteSpace(hexColor) ? hexColor : _settings.ViewportMarginColor;
        if (string.IsNullOrWhiteSpace(colorStr) || !colorStr.StartsWith("#"))
        {
            colorStr = "#141416";
        }

        try
        {
            var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(colorStr)!;
            MainContentGrid.Background = brush;
            ViewportOuterBorder.Background = brush;
            ViewportGrid.Background = brush;
        }
        catch { }
    }

    private void BtnWelcomeAddHost_Click(object sender, RoutedEventArgs e)
    {
        OnAddHostRequested(null);
    }

    private async void OnAddHostRequested(Guid? defaultGroupId)
    {
        var dialog = new HostEditDialog(_securityService, _groups, defaultGroupId: defaultGroupId,
            defaultSmartSizing: _settings.DefaultSmartSizing) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.ResultProfile != null)
        {
            await AddHostAsync("호스트 추가 실패", dialog.ResultProfile, dialog.NewlyCreatedGroups);
        }
    }

    private async void OnHostDuplicateRequested(HostProfile source)
    {
        // As for editing: the sidebar's copy can be older than the file
        try { source = await _repository.GetByIdAsync(source.Id) ?? source; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var dialog = new HostEditDialog(_securityService, _groups,
            profile: HostDuplication.CreateDraft(source, _hosts), isCopy: true) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.ResultProfile != null)
        {
            await AddHostAsync("호스트 복제 실패", HostDuplication.Finish(source, dialog.ResultProfile),
                dialog.NewlyCreatedGroups, afterId: source.Id);
        }
    }

    private async Task AddHostAsync(string failureTitle, HostProfile profile, IReadOnlyList<HostGroup> newGroups, Guid? afterId = null)
    {
        await ChangeHostDataAsync(failureTitle, async () =>
        {
            await SaveNewGroupsAsync(newGroups);

            // New hosts go to the end of their group
            profile.Order = NextHostOrder(profile.GroupId, profile.Id);
            await _repository.SaveAsync(profile);

            // A copy goes right after its source instead
            if (afterId is { } sourceId) await TryMoveAfterAsync(sourceId, profile.Id);
        });

        ExpandSidebar();
    }

    /// <summary>
    /// Best effort: the copy is saved by now, so failing to move it must not be reported as a failed copy
    /// (trying again would make a second one). It then stays at the end of its group.
    /// </summary>
    private async Task TryMoveAfterAsync(Guid sourceId, Guid copyId)
    {
        try
        {
            var layout = HostDuplication.LayoutAfter(await _repository.GetStoreDataAsync(), sourceId, copyId);
            if (layout.Count > 0) await _repository.UpdateLayoutAsync([], layout);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            App.LogNote($"복제한 호스트를 원본 뒤로 옮기지 못해 그룹 끝에 둡니다: {ex.Message}");
        }
    }

    private async void OnAddGroupRequested(Guid? parentGroupId)
    {
        var dialog = new GroupEditDialog(_groups, defaultParentId: parentGroupId) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.ResultGroup != null)
        {
            var newGroup = dialog.ResultGroup;
            await ChangeHostDataAsync("그룹 추가 실패", async () =>
            {
                newGroup.Order = NextGroupOrder(newGroup.ParentId, newGroup.Id);
                await _repository.SaveGroupAsync(newGroup);
            });

            ExpandSidebar();
        }
    }

    private async void OnEditGroupRequested(HostGroup group)
    {
        Guid? oldParentId = group.ParentId;
        var dialog = new GroupEditDialog(_groups, editingGroup: group) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.ResultGroup != null)
        {
            var editedGroup = dialog.ResultGroup;
            await ChangeHostDataAsync("그룹 수정 실패", async () =>
            {
                if (editedGroup.ParentId != oldParentId)
                {
                    editedGroup.Order = NextGroupOrder(editedGroup.ParentId, editedGroup.Id);
                }
                await _repository.SaveGroupAsync(editedGroup);
            });
        }
    }

    private int NextHostOrder(Guid? groupId, Guid excludeId) =>
        _hosts.Where(h => h.GroupId == groupId && h.Id != excludeId).Select(h => h.Order + 1).DefaultIfEmpty(0).Max();

    /// <summary>Groups made inside the host dialog, in creation order so a parent exists before its child.</summary>
    private async Task SaveNewGroupsAsync(IReadOnlyList<HostGroup> newGroups)
    {
        foreach (var group in newGroups)
        {
            int order = NextGroupOrder(group.ParentId, group.Id);
            // siblings made in the same dialog are not in _groups yet
            foreach (var earlier in newGroups.TakeWhile(g => g != group))
            {
                if (earlier.ParentId == group.ParentId) order = Math.Max(order, earlier.Order + 1);
            }
            group.Order = order;
            await _repository.SaveGroupAsync(group);
        }
    }

    private int NextGroupOrder(Guid? parentId, Guid excludeId) =>
        _groups.Where(g => g.ParentId == parentId && g.Id != excludeId).Select(g => g.Order + 1).DefaultIfEmpty(0).Max();

    private async void OnSidebarLayoutChanged(IReadOnlyList<LayoutEntry> groups, IReadOnlyList<LayoutEntry> hosts)
    {
        await ChangeHostDataAsync("이동 실패", () => _repository.UpdateLayoutAsync(groups, hosts));
    }

    private async void OnDeleteGroupRequested(HostGroup group)
    {
        var result = CustomMessageBox.Show(
            this,
            $"'{group.Name}' 그룹을 삭제하시겠습니까?\n\n[예]를 누르면 그룹만 삭제되고 하위 호스트는 상위로 이동합니다.\n[아니오]를 누르면 삭제를 취소합니다.",
            "그룹 삭제 확인",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            await ChangeHostDataAsync("그룹 삭제 실패", () => _repository.DeleteGroupAsync(group.Id, deleteChildHostsAndGroups: false));
        }
    }

    private void OnHostSelected(HostProfile profile)
    {
        var activeSession = _sessionManager.ActiveSessions.FirstOrDefault(s => s.Profile.Id == profile.Id);

        if (activeSession != null && new SessionStatus(activeSession.State, activeSession.Activity).IsInUse)
        {
            // 연결됐거나 연결·업데이트·자동 재연결 중인 세션은 묻지 않고 그 탭으로 전환 (탭에 진행 상황이 보임)
            _sessionManager.SwitchToSession(activeSession);
        }
        else
        {
            // 미실행 또는 연결 안 된 항목은 확인 후 연결 실행
            var result = CustomMessageBox.Show(
                this,
                profile.Mode == ConnectionMode.Live
                    ? $"'{profile.Name}' ({profile.Host}) 호스트에 라이브(원격 도구)로 연결하시겠습니까?"
                    : $"'{profile.Name}' ({profile.Host}) 호스트에 원격 데스크톱으로 연결하시겠습니까?",
                "원격 연결 확인",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result == MessageBoxResult.Yes)
            {
                OpenSession(profile);
            }
        }
    }

    private async void OnHostEditRequested(HostProfile profile)
    {
        // The sidebar's copy can be older than the file (a certificate pinned on first connect since)
        try { profile = await _repository.GetByIdAsync(profile.Id) ?? profile; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var dialog = new HostEditDialog(_securityService, _groups, profile: profile) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.ResultProfile != null)
        {
            var edited = dialog.ResultProfile;
            var newGroups = dialog.NewlyCreatedGroups;
            bool fingerprintReset = dialog.FingerprintReset;
            await ChangeHostDataAsync("호스트 수정 실패", async () =>
            {
                await SaveNewGroupsAsync(newGroups);

                // Moved to another group: place it at the end there
                if (edited.GroupId != profile.GroupId)
                {
                    edited.Order = NextHostOrder(edited.GroupId, edited.Id);
                }

                await _repository.SaveAsync(edited);
                if (fingerprintReset)
                {
                    // SaveAsync kept the stored pin (it cannot tell a reset from an older copy): clear it here
                    await _repository.UpdateAgentFingerprintAsync(edited.Id, null);
                    edited.AgentCertFingerprint = null;
                }
                _sessionManager.UpdateHostProfile(edited);
            });
        }
    }

    private async void OnHostDeleteRequested(HostProfile profile)
    {
        var result = CustomMessageBox.Show(
            this,
            $"'{profile.Name}' ({profile.Host}) 호스트를 목록에서 삭제하시겠습니까?\n삭제 후에는 복구할 수 없습니다.",
            "호스트 삭제 확인",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            await ChangeHostDataAsync("호스트 삭제 실패", async () =>
            {
                // Delete first: if that fails, the live session is left alone
                await _repository.DeleteAsync(profile.Id);
                _sessionManager.CloseSession(profile.Id);
            });
        }
    }

    private void OnHostConnectRequested(HostProfile profile) => OpenSession(profile);

    private void OnHostOpenOtherModeRequested(HostProfile profile)
    {
        // Matches the menu text, which is based on the host's saved mode
        OpenSession(profile, profile.Mode == ConnectionMode.Live ? ConnectionMode.Rdp : ConnectionMode.Live);
    }

    private void OnHostDisconnectRequested(HostProfile profile)
    {
        _sessionManager.CloseSession(profile.Id);
        UpdateUIState();
    }

    private bool _isWindowsSessionEnding;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;

        // The update closes the window itself once the helper is up. Leaving before that would let a new start get in
        // ahead of the helper, which then gives up
        if (_isHandingOver && !_closingForUpdate && !_isWindowsSessionEnding)
        {
            e.Cancel = true;
            return;
        }

        var runningSessions = _sessionManager.ActiveSessions
            .Where(s => s.State is SessionState.Connected or SessionState.Connecting or SessionState.Reconnecting)
            .ToList();

        // Updating: the popup the user clicked already warned about the open connections
        if (runningSessions.Count > 0 && !_isWindowsSessionEnding && !_closingForUpdate)
        {
            const int maxListed = 5;
            var names = runningSessions.Take(maxListed).Select(s => $"  • {s.Profile.Name}");
            string list = string.Join(Environment.NewLine, names);
            if (runningSessions.Count > maxListed)
            {
                list += $"{Environment.NewLine}  … 외 {runningSessions.Count - maxListed}개";
            }

            var result = CustomMessageBox.Show(
                this,
                $"실행 중인 원격 연결이 {runningSessions.Count}개 있습니다.{Environment.NewLine}{Environment.NewLine}{list}{Environment.NewLine}{Environment.NewLine}모든 연결을 끊고 프로그램을 종료하시겠습니까?",
                "종료 확인",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }

        try
        {
            foreach (var session in _sessionManager.ActiveSessions.ToList())
            {
                // Dispose disconnects and releases the ActiveX control
                session.StateChanged -= OnSessionStateChanged;
                session.Dispose();
            }
        }
        catch { }

        // Last, and only for a close that goes through
        _updates.OnAppClosing(_isWindowsSessionEnding);
    }
}