using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using RemoteSwitcher.Core.Services;
using RemoteSwitcher.Core.Update;
using MessageBox = System.Windows.MessageBox;

namespace RemoteSwitcher.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : System.Windows.Application
{
    private static readonly string ErrorLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RemoteSwitcher", "error.log");

    // The same error repeating (e.g. from a timer or layout pass) must not turn into an endless stream of dialogs
    private static readonly TimeSpan RepeatedErrorQuietPeriod = TimeSpan.FromSeconds(30);
    private bool _isShowingError;
    private string? _lastErrorKey;
    private DateTime _lastErrorShownUtc;

    private SingleInstanceGuard? _instance;

    // The helper started by "install when the app closes", waited for in OnExit
    private static volatile UpdateLaunch? _closingLaunch;
    private static volatile bool _startedWhileClosing;

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
    private const int ASFW_ANY = -1;

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hwnd, ref WindowPlacement placement);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPlacement(IntPtr hwnd, ref WindowPlacement placement);
    private const int WPF_RESTORETOMAXIMIZED = 0x0002;
    private const int SW_SHOWMINNOACTIVE = 7;

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length, Flags, ShowCmd;
        public int MinX, MinY, MaxX, MaxY;
        public int Left, Top, Right, Bottom;
    }

    /// <summary>
    /// The update helper started this process after an installation the app decided on by itself: the user is doing
    /// something else, so nothing may take the focus. Set before the main window is made.
    /// </summary>
    public static bool StartedByAutomaticUpdate { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        StartedByAutomaticUpdate = e.Args.Contains(UpdateHelper.AutomaticUpdateArgument);

        // An installer is replacing this app's files: holding any of them would make it fail. No window, no dialog,
        // the helper's panel is on screen already, and it starts the app again when it is done
        if (UpdateHelper.IsInstalling())
        {
            UpdateHelper.RequestRelaunch();
            Shutdown();
            return;
        }

        // Already running: let that copy take the foreground (this process may, it was just started by the
        // user) and bring it forward instead of opening a second window
        AllowSetForegroundWindow(ASFW_ANY);
        _instance = SingleInstanceGuard.TryAcquire("RemoteSwitcher.App", OnStartedAgain);
        if (_instance == null)
        {
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;

        // Created here rather than through StartupUri, which would still build it (hook, host list) for a
        // second copy that is shutting down
        var window = new MainWindow();
        if (StartedByAutomaticUpdate) ShowQuietly(window);
        else window.Show();
    }

    // In the taskbar only, without taking the focus. WPF refuses to show a maximized window that way, so it starts
    // minimized and is marked to come up maximized when the user restores it
    private static void ShowQuietly(Window window)
    {
        window.ShowActivated = false;
        window.WindowState = WindowState.Minimized;
        window.Show();
        // Show() on a maximized window throws while this is false, and BringMainWindowForward calls it again
        window.ShowActivated = true;

        var hwnd = new WindowInteropHelper(window).Handle;
        var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        if (!GetWindowPlacement(hwnd, ref placement)) return;
        placement.Flags |= WPF_RESTORETOMAXIMIZED;
        placement.ShowCmd = SW_SHOWMINNOACTIVE;
        SetWindowPlacement(hwnd, ref placement);
    }

    /// <summary>Keeps the process, and with it the single-instance lock, until the helper is up.</summary>
    internal static void WaitForHelperOnExit(UpdateLaunch launch) => _closingLaunch = launch;

    protected override void OnExit(ExitEventArgs e)
    {
        WaitForClosingHelper();
        _instance?.Dispose();
        base.OnExit(e);
    }

    // Until the helper holds its mutex a new start would run normally, and the helper would give up on it (-3).
    // The lock held here makes such a start end at once. The window and the keyboard hook are gone by now, so
    // blocking this thread stalls nothing
    private static void WaitForClosingHelper()
    {
        if (_closingLaunch is not { } launch) return;

        using (launch)
        {
            var wait = launch.WaitReady(TimeSpan.FromSeconds(10));
            if (wait != HelperWait.Ready) LogNote($"업데이트 도우미의 준비를 확인하지 못하고 종료합니다: {wait}");

            // That start was turned away, so the helper has to start the app once it has installed. Asked only now,
            // because the helper deletes the request when it takes over
            if (wait == HelperWait.Ready && _startedWhileClosing) UpdateHelper.RequestRelaunch();
        }
    }

    // A second copy asked this one to come forward. Runs on a thread-pool thread
    private void OnStartedAgain()
    {
        // Closing for an update: no window to bring forward, but the app to start again afterwards
        if (_closingLaunch is not null) _startedWhileClosing = true;
        else Dispatcher.BeginInvoke(BringMainWindowForward);
    }

    private void BringMainWindowForward()
    {
        if (MainWindow is not { } window) return;
        if (window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(window); // back to maximized if it was
        window.Show();
        window.Activate();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        LogError(e.Exception);

        string key = $"{e.Exception.GetType().FullName}|{e.Exception.Message}";
        bool isRepeat = key == _lastErrorKey && DateTime.UtcNow - _lastErrorShownUtc < RepeatedErrorQuietPeriod;
        if (_isShowingError || isRepeat) return;

        _isShowingError = true;
        _lastErrorKey = key;
        try
        {
            MessageBox.Show(
                $"오류가 발생했습니다:\n{e.Exception.Message}\n\n상세 내용은 로그 파일에 기록되었습니다:\n{ErrorLogPath}",
                "RemoteSwitcher 오류",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _lastErrorShownUtc = DateTime.UtcNow;
            _isShowingError = false;
        }
    }

    private void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            LogError(ex);
            MessageBox.Show(
                $"치명적 오류가 발생했습니다:\n{ex.Message}\n\n상세 내용은 로그 파일에 기록되었습니다:\n{ErrorLogPath}",
                "RemoteSwitcher 치명적 오류",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    /// <summary>One line in error.log for something worth knowing that is not an exception.</summary>
    internal static void LogNote(string text) => AppendToErrorLog(text);

    private static void LogError(Exception ex) => AppendToErrorLog(ex.ToString());

    private static void AppendToErrorLog(string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ErrorLogPath)!);

            // Keep the log small: start over once it passes 1 MB
            var info = new FileInfo(ErrorLogPath);
            if (info.Exists && info.Length > 1024 * 1024)
            {
                info.Delete();
            }

            File.AppendAllText(ErrorLogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never throw from the error handler
        }
    }
}
