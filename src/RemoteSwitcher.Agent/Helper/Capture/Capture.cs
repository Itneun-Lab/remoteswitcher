using System.Runtime.InteropServices;
using RemoteSwitcher.Agent.Native;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Agent.Helper.Capture;

/// <summary>A monitor in physical pixels (the helper is per-monitor DPI aware).</summary>
public sealed record MonitorInfo(int Index, string DeviceName, int X, int Y, int Width, int Height, bool IsPrimary)
{
    public MonitorDescriptor ToDescriptor() => new(Index, DeviceName, X, Y, Width, Height, IsPrimary);
}

public static class MonitorEnumerator
{
    /// <summary>Monitors ordered left to right, then top to bottom.</summary>
    public static IReadOnlyList<MonitorInfo> GetMonitors()
    {
        var found = new List<(string Device, AgentNative.RECT Bounds, bool Primary)>();
        AgentNative.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr _, ref AgentNative.RECT _, IntPtr _) =>
        {
            var info = new AgentNative.MONITORINFOEX { cbSize = Marshal.SizeOf<AgentNative.MONITORINFOEX>() };
            if (AgentNative.GetMonitorInfo(monitor, ref info))
            {
                found.Add((info.szDevice, info.rcMonitor, (info.dwFlags & AgentNative.MONITORINFOF_PRIMARY) != 0));
            }
            return true;
        }, IntPtr.Zero);

        return found
            .OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top)
            .Select((m, i) => new MonitorInfo(i, m.Device, m.Bounds.Left, m.Bounds.Top,
                m.Bounds.Right - m.Bounds.Left, m.Bounds.Bottom - m.Bounds.Top, m.Primary))
            .ToList();
    }
}

public enum CaptureStatus
{
    /// <summary>The buffer holds a new image.</summary>
    NewFrame,

    /// <summary>Nothing changed since the last frame; the buffer was not touched.</summary>
    NoChange,
}

public interface ICaptureSource : IDisposable
{
    MonitorInfo Monitor { get; }

    /// <summary>Copies the monitor image into <paramref name="buffer"/> (top-down BGRA, stride = width × 4).</summary>
    /// <exception cref="CaptureLostException">The source is no longer usable and must be recreated.</exception>
    CaptureStatus Capture(byte[] buffer, int timeoutMs);
}

public sealed class CaptureLostException : Exception
{
    public CaptureLostException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// BitBlt from the screen DC. Slower than DXGI but works everywhere, including the secure desktop and VMs
/// without a GPU.
/// </summary>
public sealed class GdiCaptureSource : ICaptureSource
{
    private readonly IntPtr _screenDc;
    private readonly IntPtr _memoryDc;
    private readonly IntPtr _bitmap;
    private readonly IntPtr _previousObject;
    private readonly IntPtr _bits;

    public GdiCaptureSource(MonitorInfo monitor)
    {
        Monitor = monitor;
        _screenDc = AgentNative.GetDC(IntPtr.Zero);
        if (_screenDc == IntPtr.Zero) throw new CaptureLostException("GetDC failed.");

        _memoryDc = AgentNative.CreateCompatibleDC(_screenDc);
        var header = new AgentNative.BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<AgentNative.BITMAPINFOHEADER>(),
            biWidth = monitor.Width,
            biHeight = -monitor.Height, // top-down
            biPlanes = 1,
            biBitCount = 32,
        };
        _bitmap = AgentNative.CreateDIBSection(_screenDc, ref header, 0, out _bits, IntPtr.Zero, 0);
        if (_bitmap == IntPtr.Zero)
        {
            Dispose();
            throw new CaptureLostException("CreateDIBSection failed.");
        }
        _previousObject = AgentNative.SelectObject(_memoryDc, _bitmap);
    }

    public MonitorInfo Monitor { get; }

    public CaptureStatus Capture(byte[] buffer, int timeoutMs)
    {
        if (!AgentNative.BitBlt(_memoryDc, 0, 0, Monitor.Width, Monitor.Height, _screenDc, Monitor.X, Monitor.Y,
                AgentNative.SRCCOPY | AgentNative.CAPTUREBLT))
        {
            throw new CaptureLostException($"BitBlt failed ({Marshal.GetLastWin32Error()}).");
        }

        Marshal.Copy(_bits, buffer, 0, Monitor.Width * Monitor.Height * 4);
        return CaptureStatus.NewFrame;
    }

    public void Dispose()
    {
        if (_previousObject != IntPtr.Zero) AgentNative.SelectObject(_memoryDc, _previousObject);
        if (_bitmap != IntPtr.Zero) AgentNative.DeleteObject(_bitmap);
        if (_memoryDc != IntPtr.Zero) AgentNative.DeleteDC(_memoryDc);
        if (_screenDc != IntPtr.Zero) AgentNative.ReleaseDC(IntPtr.Zero, _screenDc);
    }
}
