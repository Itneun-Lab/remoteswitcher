using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Protocol.Screen;

public interface ITileEncoder
{
    TileCodec Codec { get; }

    /// <summary>Encodes <paramref name="rect"/> of a 32-bit BGRA frame.</summary>
    byte[] Encode(ReadOnlySpan<byte> bgra, int stride, RectI rect, int quality);
}

/// <summary>JPEG tiles through GDI+. Available on every Windows edition, including Server Core-less VMs without a GPU.</summary>
public sealed class JpegTileEncoder : ITileEncoder
{
    private static readonly ImageCodecInfo JpegCodec =
        ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    public TileCodec Codec => TileCodec.Jpeg;

    public byte[] Encode(ReadOnlySpan<byte> bgra, int stride, RectI rect, int quality)
    {
        using var bitmap = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppRgb);
        var data = bitmap.LockBits(new Rectangle(0, 0, rect.Width, rect.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            int rowBytes = rect.Width * 4;
            for (int y = 0; y < rect.Height; y++)
            {
                var source = bgra.Slice((rect.Y + y) * stride + rect.X * 4, rowBytes);
                unsafe
                {
                    var target = new Span<byte>((byte*)data.Scan0 + (long)y * data.Stride, rowBytes);
                    source.CopyTo(target);
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(Encoder.Quality, (long)Math.Clamp(quality, 1, 100));
        using var output = new MemoryStream();
        bitmap.Save(output, JpegCodec, parameters);
        return output.ToArray();
    }
}

public sealed record QualitySettings(int JpegQuality, int ScaleDivisor, int MaxFps)
{
    public static QualitySettings For(QualityPreset preset) => preset switch
    {
        QualityPreset.High => new QualitySettings(85, 1, 30),
        QualityPreset.Low => new QualitySettings(50, 2, 10),
        _ => new QualitySettings(70, 1, 20),
    };
}

public static class ImageScaler
{
    /// <summary>Halves a BGRA image with a 2×2 box filter. Odd trailing rows/columns are dropped.</summary>
    public static void HalfSize(ReadOnlySpan<byte> source, int width, int height, int sourceStride, Span<byte> target, out int targetWidth, out int targetHeight, out int targetStride)
    {
        targetWidth = width / 2;
        targetHeight = height / 2;
        targetStride = targetWidth * 4;
        if (target.Length < targetStride * targetHeight) throw new ArgumentException("Target buffer is too small.", nameof(target));

        for (int y = 0; y < targetHeight; y++)
        {
            var row0 = source.Slice(y * 2 * sourceStride);
            var row1 = source.Slice((y * 2 + 1) * sourceStride);
            var outRow = target.Slice(y * targetStride);
            for (int x = 0; x < targetWidth; x++)
            {
                int s = x * 8;
                int t = x * 4;
                outRow[t] = (byte)((row0[s] + row0[s + 4] + row1[s] + row1[s + 4] + 2) >> 2);
                outRow[t + 1] = (byte)((row0[s + 1] + row0[s + 5] + row1[s + 1] + row1[s + 5] + 2) >> 2);
                outRow[t + 2] = (byte)((row0[s + 2] + row0[s + 6] + row1[s + 2] + row1[s + 6] + 2) >> 2);
                outRow[t + 3] = 255;
            }
        }
    }
}
