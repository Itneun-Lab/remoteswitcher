using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using RemoteSwitcher.Agent.Helper.Capture;
using RemoteSwitcher.Agent.Native;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Agent.Helper;

public static class InputMath
{
    /// <summary>Maps a virtual-screen pixel to SendInput's 0..65535 absolute range (MOUSEEVENTF_VIRTUALDESK).</summary>
    public static int ToAbsolute(int pixel, int virtualOrigin, int virtualSize)
    {
        if (virtualSize <= 1) return 0;
        long offset = Math.Clamp(pixel - virtualOrigin, 0, virtualSize - 1);
        return (int)((offset * 65535 + (virtualSize - 1) / 2) / (virtualSize - 1));
    }
}

/// <summary>
/// Replays viewer input with SendInput on a dedicated thread that follows the input desktop, so clicks and
/// keys reach the sign-in screen and UAC prompts too.
/// </summary>
public sealed class InputInjector : IDisposable
{
    private readonly Func<MonitorInfo?> _currentMonitor;
    private readonly AgentLog _log;
    private readonly BlockingCollection<IMessage> _queue = new(new ConcurrentQueue<IMessage>(), 4096);
    private readonly Thread _thread;
    private readonly HashSet<ushort> _keysDown = new();
    private readonly HashSet<MouseButton> _buttonsDown = new();

    public InputInjector(Func<MonitorInfo?> currentMonitor, AgentLog log)
    {
        _currentMonitor = currentMonitor;
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "InputInjector" };
    }

    public void Start() => _thread.Start();

    public void Enqueue(IMessage message)
    {
        if (!_queue.IsAddingCompleted) _queue.TryAdd(message);
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        if (_thread.IsAlive) _thread.Join(TimeSpan.FromSeconds(2));
    }

    private void Run()
    {
        using var desktop = new DesktopSwitcher();
        try
        {
            foreach (var message in _queue.GetConsumingEnumerable())
            {
                desktop.Sync();
                try
                {
                    switch (message)
                    {
                        case MouseInput mouse: InjectMouse(mouse); break;
                        case KeyInput key: InjectKey(key); break;
                    }
                }
                catch (Exception ex)
                {
                    _log.Warn($"Input injection failed: {ex.Message}");
                }
            }
        }
        finally
        {
            // The lock screen or a UAC prompt may have taken over since the last message: a release sent to the
            // old desktop is lost and the key stays down
            desktop.Sync();
            ReleaseEverything();
        }
    }

    /// <summary>A viewer that disappears mid-drag must not leave keys or buttons held down.</summary>
    private void ReleaseEverything()
    {
        foreach (var vk in _keysDown.ToArray()) InjectKey(new KeyInput(vk, 0, KeyFlags.KeyUp));
        foreach (var button in _buttonsDown.ToArray())
        {
            InjectMouse(new MouseInput(0, 0, MouseAction.Up, button, 0), moveFirst: false);
        }
    }

    private void InjectMouse(MouseInput input, bool moveFirst = true)
    {
        var monitor = _currentMonitor();
        if (monitor == null) return;

        int vx = AgentNative.GetSystemMetrics(AgentNative.SM_XVIRTUALSCREEN);
        int vy = AgentNative.GetSystemMetrics(AgentNative.SM_YVIRTUALSCREEN);
        int vw = AgentNative.GetSystemMetrics(AgentNative.SM_CXVIRTUALSCREEN);
        int vh = AgentNative.GetSystemMetrics(AgentNative.SM_CYVIRTUALSCREEN);

        int x = monitor.X + Math.Clamp(input.X, 0, monitor.Width - 1);
        int y = monitor.Y + Math.Clamp(input.Y, 0, monitor.Height - 1);

        var mi = new AgentNative.MOUSEINPUT
        {
            dx = InputMath.ToAbsolute(x, vx, vw),
            dy = InputMath.ToAbsolute(y, vy, vh),
            dwFlags = moveFirst ? AgentNative.MOUSEEVENTF_MOVE | AgentNative.MOUSEEVENTF_ABSOLUTE | AgentNative.MOUSEEVENTF_VIRTUALDESK : 0,
        };

        switch (input.Action)
        {
            case MouseAction.Down:
            case MouseAction.Up:
                bool down = input.Action == MouseAction.Down;
                (uint flags, int data) = input.Button switch
                {
                    MouseButton.Left => (down ? AgentNative.MOUSEEVENTF_LEFTDOWN : AgentNative.MOUSEEVENTF_LEFTUP, 0),
                    MouseButton.Right => (down ? AgentNative.MOUSEEVENTF_RIGHTDOWN : AgentNative.MOUSEEVENTF_RIGHTUP, 0),
                    MouseButton.Middle => (down ? AgentNative.MOUSEEVENTF_MIDDLEDOWN : AgentNative.MOUSEEVENTF_MIDDLEUP, 0),
                    MouseButton.X1 => (down ? AgentNative.MOUSEEVENTF_XDOWN : AgentNative.MOUSEEVENTF_XUP, 1),
                    MouseButton.X2 => (down ? AgentNative.MOUSEEVENTF_XDOWN : AgentNative.MOUSEEVENTF_XUP, 2),
                    _ => (0u, 0),
                };
                mi.dwFlags |= flags;
                mi.mouseData = data;
                if (down) _buttonsDown.Add(input.Button); else _buttonsDown.Remove(input.Button);
                break;
            case MouseAction.Wheel:
                mi.dwFlags |= AgentNative.MOUSEEVENTF_WHEEL;
                mi.mouseData = input.WheelDelta;
                break;
            case MouseAction.HorizontalWheel:
                mi.dwFlags |= AgentNative.MOUSEEVENTF_HWHEEL;
                mi.mouseData = input.WheelDelta;
                break;
        }

        if (mi.dwFlags == 0) return;
        Send(new AgentNative.INPUT { type = AgentNative.INPUT_MOUSE, u = new AgentNative.INPUTUNION { mi = mi } });
    }

    private void InjectKey(KeyInput input)
    {
        bool up = (input.Flags & KeyFlags.KeyUp) != 0;
        var ki = new AgentNative.KEYBDINPUT
        {
            wVk = input.VirtualKey,
            wScan = input.ScanCode,
            dwFlags = (up ? AgentNative.KEYEVENTF_KEYUP : 0) | ((input.Flags & KeyFlags.Extended) != 0 ? AgentNative.KEYEVENTF_EXTENDEDKEY : 0),
        };
        if (input.VirtualKey == 0) ki.dwFlags |= AgentNative.KEYEVENTF_SCANCODE;

        if (up) _keysDown.Remove(input.VirtualKey); else _keysDown.Add(input.VirtualKey);
        Send(new AgentNative.INPUT { type = AgentNative.INPUT_KEYBOARD, u = new AgentNative.INPUTUNION { ki = ki } });
    }

    private void Send(AgentNative.INPUT input)
    {
        if (AgentNative.SendInput(1, new[] { input }, Marshal.SizeOf<AgentNative.INPUT>()) == 0)
        {
            _log.Warn($"SendInput failed ({Marshal.GetLastWin32Error()})");
        }
    }
}
