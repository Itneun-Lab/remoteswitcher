using System.IO;
using System.Windows.Input;
using RemoteSwitcher.Protocol.Messages;
using Cursor = System.Windows.Input.Cursor;
using Cursors = System.Windows.Input.Cursors;

namespace RemoteSwitcher.App.Controls;

/// <summary>Turns the remote cursor image into a local WPF cursor (an in-memory 32-bit .cur file).</summary>
public static class CursorFactory
{
    public static Cursor Create(CursorShape shape)
    {
        if (shape.Width <= 0 || shape.Height <= 0 || shape.Width > 256 || shape.Height > 256
            || shape.Bgra.Length < shape.Width * shape.Height * 4)
        {
            return Cursors.None;
        }

        int width = shape.Width, height = shape.Height;
        int maskStride = ((width + 31) / 32) * 4;
        int pixelBytes = width * height * 4;
        int maskBytes = maskStride * height;
        int imageBytes = 40 + pixelBytes + maskBytes;

        using var stream = new MemoryStream();
        using (var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            // ICONDIR
            w.Write((ushort)0);
            w.Write((ushort)2); // cursor
            w.Write((ushort)1);
            // ICONDIRENTRY
            w.Write((byte)(width >= 256 ? 0 : width));
            w.Write((byte)(height >= 256 ? 0 : height));
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write((ushort)Math.Clamp(shape.HotX, 0, width - 1));
            w.Write((ushort)Math.Clamp(shape.HotY, 0, height - 1));
            w.Write(imageBytes);
            w.Write(22);
            // BITMAPINFOHEADER (height doubled: XOR image + AND mask)
            w.Write(40);
            w.Write(width);
            w.Write(height * 2);
            w.Write((ushort)1);
            w.Write((ushort)32);
            w.Write(0);
            w.Write(pixelBytes + maskBytes);
            w.Write(0); w.Write(0); w.Write(0); w.Write(0);
            // Pixels, bottom-up
            for (int y = height - 1; y >= 0; y--)
            {
                w.Write(shape.Bgra, y * width * 4, width * 4);
            }
            // AND mask: all zero, transparency comes from alpha
            w.Write(new byte[maskBytes]);
        }

        stream.Position = 0;
        try
        {
            return new Cursor(stream);
        }
        catch
        {
            return Cursors.Arrow;
        }
    }
}
