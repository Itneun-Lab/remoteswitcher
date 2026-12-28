using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using RemoteSwitcher.Native.Win32;

namespace RemoteSwitcher.Native.Keyboard;

/// <summary>A key event seen by the low-level hook.</summary>
public readonly record struct KeyHookEvent(int VirtualKey, int ScanCode, bool IsKeyUp, bool IsExtended);

public class GlobalKeyboardHookService : IDisposable
{
    private IntPtr _hookId = IntPtr.Zero;
    private readonly NativeMethods.LowLevelKeyboardProc _proc;
    private bool _isF11Down;

    public IntPtr MainWindowHandle { get; set; } = IntPtr.Zero;

    public event Action? ToggleFullScreenRequested;

    /// <summary>
    /// Another window of the app where F11 should work too: the popup holding the floating sidebar. A WPF popup has
    /// no owner window, so it cannot be told apart by walking up from it.
    /// </summary>
    public Func<IntPtr>? FullScreenKeyWindow { get; set; }

    /// <summary>
    /// Called (on the UI thread, inside the hook) for every non-injected key while the app is in the
    /// foreground; return true to swallow the key. Must be fast. Used to send keys to a live session.
    /// </summary>
    public Func<KeyHookEvent, bool>? KeyInterceptor { get; set; }

    private const int LLKHF_EXTENDED = 0x01;
    private const int LLKHF_INJECTED = 0x10;
    private const int LLKHF_UP = 0x80;

    public GlobalKeyboardHookService()
    {
        _proc = HookCallback;
    }

    public void Start()
    {
        if (_hookId != IntPtr.Zero)
            return;

        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        _hookId = NativeMethods.SetWindowsHookEx(
            NativeMethods.WH_KEYBOARD_LL,
            _proc,
            NativeMethods.GetModuleHandle(curModule?.ModuleName),
            0);
    }

    public void Stop()
    {
        if (_hookId != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // Runs for every key press system-wide and must return fast: Windows drops hooks that are slow.
        // Windows key combinations are routed by the RDP control itself (SecuredSettings2.KeyboardHookMode).
        if (nCode >= 0 && Marshal.ReadInt32(lParam) == NativeMethods.VK_F11)
        {
            bool isKeyDown = wParam == (IntPtr)NativeMethods.WM_KEYDOWN || wParam == (IntPtr)NativeMethods.WM_SYSKEYDOWN;
            if (!isKeyDown)
            {
                _isF11Down = false;
            }
            else if (IsFullScreenKeyForApp())
            {
                // Holding F11 auto-repeats key-downs: toggle once per press. Subscribers must not do heavy work
                // here (MainWindow defers the toggle to its dispatcher).
                if (!_isF11Down)
                {
                    _isF11Down = true;
                    ToggleFullScreenRequested?.Invoke();
                }
                return (IntPtr)1;
            }
        }

        var interceptor = KeyInterceptor;
        if (nCode >= 0 && interceptor != null)
        {
            int flags = Marshal.ReadInt32(lParam, 8);
            if ((flags & LLKHF_INJECTED) == 0 && IsMainWindowForeground())
            {
                var key = new KeyHookEvent(
                    Marshal.ReadInt32(lParam),
                    Marshal.ReadInt32(lParam, 4),
                    (flags & LLKHF_UP) != 0,
                    (flags & LLKHF_EXTENDED) != 0);
                try
                {
                    if (interceptor(key)) return (IntPtr)1;
                }
                catch
                {
                    // never let an exception escape a hook callback
                }
            }
        }

        return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    private bool IsMainWindowForeground()
    {
        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (MainWindowHandle == IntPtr.Zero || fg == IntPtr.Zero) return false;
        return fg == MainWindowHandle || NativeMethods.GetAncestor(fg, NativeMethods.GA_ROOT) == MainWindowHandle;
    }

    private bool IsFullScreenKeyForApp()
    {
        IntPtr popup = IntPtr.Zero;
        try { popup = FullScreenKeyWindow?.Invoke() ?? IntPtr.Zero; }
        catch { } // never let an exception escape a hook callback

        return AcceptsFullScreenKey(
            NativeMethods.GetForegroundWindow(), MainWindowHandle, popup, NativeMethods.GetAncestor, IsWindowEnabled);
    }

    /// <summary>
    /// Whether F11 toggles full screen with <paramref name="foreground"/> in front. Wider than the check for
    /// <see cref="KeyInterceptor"/>: keys typed in the sidebar or a dialog must not go to the remote PC.
    /// </summary>
    public static bool AcceptsFullScreenKey(
        IntPtr foreground,
        IntPtr mainWindow,
        IntPtr popupWindow,
        Func<IntPtr, uint, IntPtr> getAncestor,
        Func<IntPtr, bool> isEnabled)
    {
        if (mainWindow == IntPtr.Zero || foreground == IntPtr.Zero) return false;
        if (foreground == mainWindow || getAncestor(foreground, NativeMethods.GA_ROOT) == mainWindow) return true;

        bool ours = foreground == popupWindow || getAncestor(foreground, NativeMethods.GA_ROOTOWNER) == mainWindow;
        // A modal dialog disables the main window: F11 must not act behind it
        return ours && isEnabled(mainWindow);
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hWnd);

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }
}
