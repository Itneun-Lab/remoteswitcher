using System.Runtime.InteropServices;
using RemoteSwitcher.Agent.Native;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Agent.Helper;

/// <summary>Reports the cursor image when it changes (the viewer shows it as its own local cursor).</summary>
public sealed class CursorTracker
{
    private IntPtr _lastCursor = new(-1);
    private bool _lastVisible = true;

    public void Reset() => _lastCursor = new IntPtr(-1);

    /// <returns>A new shape, or null when nothing changed.</returns>
    public CursorShape? Poll()
    {
        var info = new AgentNative.CURSORINFO { cbSize = Marshal.SizeOf<AgentNative.CURSORINFO>() };
        if (!AgentNative.GetCursorInfo(ref info)) return null;

        bool visible = (info.flags & AgentNative.CURSOR_SHOWING) != 0 && info.hCursor != IntPtr.Zero;
        if (!visible)
        {
            if (!_lastVisible) return null;
            _lastVisible = false;
            _lastCursor = IntPtr.Zero;
            return new CursorShape(0, 0, 0, 0, Array.Empty<byte>());
        }

        if (_lastVisible && info.hCursor == _lastCursor) return null;
        _lastVisible = true;
        _lastCursor = info.hCursor;
        return Extract(info.hCursor);
    }

    private static CursorShape? Extract(IntPtr cursor)
    {
        if (!AgentNative.GetIconInfo(cursor, out var iconInfo)) return null;
        try
        {
            if (iconInfo.hbmColor != IntPtr.Zero)
            {
                AgentNative.GetObject(iconInfo.hbmColor, Marshal.SizeOf<AgentNative.BITMAP>(), out var bitmap);
                int width = bitmap.bmWidth, height = bitmap.bmHeight;
                byte[] color = ReadBitmap(iconInfo.hbmColor, width, height);

                bool hasAlpha = false;
                for (int i = 3; i < color.Length; i += 4)
                {
                    if (color[i] != 0) { hasAlpha = true; break; }
                }

                if (!hasAlpha && iconInfo.hbmMask != IntPtr.Zero)
                {
                    // Old-style color cursor: transparency comes from the AND mask
                    byte[] mask = ReadBitmap(iconInfo.hbmMask, width, height);
                    for (int i = 0; i < color.Length; i += 4)
                    {
                        color[i + 3] = mask[i] == 0 ? (byte)255 : (byte)0;
                    }
                }
                return new CursorShape(width, height, iconInfo.xHotspot, iconInfo.yHotspot, color);
            }

            if (iconInfo.hbmMask != IntPtr.Zero)
            {
                // Monochrome: the mask is AND on top of XOR, twice the cursor height
                AgentNative.GetObject(iconInfo.hbmMask, Marshal.SizeOf<AgentNative.BITMAP>(), out var bitmap);
                int width = bitmap.bmWidth, height = bitmap.bmHeight / 2;
                byte[] both = ReadBitmap(iconInfo.hbmMask, width, height * 2);
                var result = new byte[width * height * 4];
                for (int i = 0; i < width * height; i++)
                {
                    bool and = both[i * 4] != 0;
                    bool xor = both[(i + width * height) * 4] != 0;
                    int o = i * 4;
                    if (and && !xor) continue; // transparent
                    byte v = !and && xor ? (byte)255 : (byte)0; // white, black, or inverted (shown black)
                    result[o] = result[o + 1] = result[o + 2] = v;
                    result[o + 3] = 255;
                }
                return new CursorShape(width, height, iconInfo.xHotspot, iconInfo.yHotspot, result);
            }

            return null;
        }
        finally
        {
            if (iconInfo.hbmColor != IntPtr.Zero) AgentNative.DeleteObject(iconInfo.hbmColor);
            if (iconInfo.hbmMask != IntPtr.Zero) AgentNative.DeleteObject(iconInfo.hbmMask);
        }
    }

    private static byte[] ReadBitmap(IntPtr bitmap, int width, int height)
    {
        var header = new AgentNative.BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<AgentNative.BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height,
            biPlanes = 1,
            biBitCount = 32,
        };
        var pixels = new byte[width * height * 4];
        IntPtr dc = AgentNative.GetDC(IntPtr.Zero);
        try
        {
            AgentNative.GetDIBits(dc, bitmap, 0, (uint)height, pixels, ref header, 0);
        }
        finally
        {
            AgentNative.ReleaseDC(IntPtr.Zero, dc);
        }
        return pixels;
    }
}
