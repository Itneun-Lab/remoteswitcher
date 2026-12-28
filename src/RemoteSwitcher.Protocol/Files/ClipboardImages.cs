using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Protocol.Files;

/// <summary>
/// Copied images travel as PNG. On a clipboard they are offered both as "PNG" (keeps transparency; Office,
/// browsers and chat apps read it) and as CF_DIB (everything else; Windows makes CF_BITMAP from it).
/// Sizes are checked from the headers before anything is decoded: a small file can claim gigabytes of pixels.
/// </summary>
public static class ClipboardImages
{
    /// <summary>Name of the registered clipboard format that holds PNG bytes.</summary>
    public const string PngFormat = "PNG";

    public const int ChunkSize = ProtocolConstants.FileChunkSize;

    /// <summary>Largest PNG sent either way (a busy 4K screenshot is 5–15 MB).</summary>
    public const int MaxBytes = 32 * 1024 * 1024;

    /// <summary>Largest image in pixels (two 4K screens side by side are 16.6 million).</summary>
    public const long MaxPixels = 40_000_000;

    private static ReadOnlySpan<byte> PngSignature => new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    public static IEnumerable<ClipboardImage> Split(Guid id, byte[] png)
    {
        for (int offset = 0; offset < png.Length || offset == 0; offset += ChunkSize)
        {
            int length = Math.Min(ChunkSize, png.Length - offset);
            yield return new ClipboardImage(id, png.Length, offset, png.AsSpan(offset, length).ToArray());
            if (png.Length == 0) yield break;
        }
    }

    /// <summary>
    /// The copied image in clipboard data (WinForms or WPF <c>GetData</c>): the app's own PNG if it offered one,
    /// else its DIB, else a bitmap object (encoded as PNG).
    /// </summary>
    /// <returns>null when there is no image.</returns>
    public static (byte[] Data, bool IsPng)? Read(Func<string, object?> getData)
    {
        if (getData(PngFormat) is MemoryStream png) return (png.ToArray(), true);
        if (getData(DibFormat) is MemoryStream dib) return (dib.ToArray(), false);
        if (getData(BitmapFormat) is Image image)
        {
            using var output = new MemoryStream();
            image.Save(output, ImageFormat.Png);
            return (output.ToArray(), true);
        }
        return null;
    }

    /// <summary>Clipboard data names (the same in WinForms and WPF).</summary>
    public const string DibFormat = "DeviceIndependentBitmap", BitmapFormat = "Bitmap";

    /// <summary>What <see cref="Read"/> found, as a PNG that may be sent.</summary>
    /// <exception cref="InvalidDataException">Unreadable, or larger than allowed (the message says how).</exception>
    public static byte[] ToAcceptablePng(byte[] data, bool isPng)
    {
        byte[] png = isPng ? data : DibToPng(data);
        if (!IsAcceptablePng(png, out string? error)) throw new InvalidDataException(error);
        return png;
    }

    /// <summary>A PNG within <see cref="MaxBytes"/> and <see cref="MaxPixels"/>, judged from its header.</summary>
    public static bool IsAcceptablePng(byte[] png, out string? error)
    {
        error = null;
        if (png.Length < 24 || !png.AsSpan(0, 8).SequenceEqual(PngSignature) || !png.AsSpan(12, 4).SequenceEqual("IHDR"u8))
        {
            error = "PNG 이미지가 아닙니다.";
            return false;
        }
        if (png.Length > MaxBytes)
        {
            error = $"이미지가 너무 큽니다 ({png.Length / (1024 * 1024)} MB, 최대 {MaxBytes / (1024 * 1024)} MB).";
            return false;
        }
        long width = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16));
        long height = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20));
        if (width <= 0 || height <= 0 || width * height > MaxPixels)
        {
            error = $"이미지가 너무 큽니다 ({width} x {height}).";
            return false;
        }
        return true;
    }

    /// <summary>PNG → 32-bit bottom-up CF_DIB (BITMAPINFOHEADER + pixels).</summary>
    /// <exception cref="InvalidDataException">Not a usable PNG, or too large.</exception>
    public static byte[] PngToDib(byte[] png)
    {
        if (!IsAcceptablePng(png, out string? error)) throw new InvalidDataException(error);
        Bitmap decoded;
        try { decoded = new Bitmap(new MemoryStream(png)); }
        catch (ArgumentException ex) { throw new InvalidDataException("이미지를 읽을 수 없습니다.", ex); }

        using (decoded)
        {
            int width = decoded.Width, height = decoded.Height;
            int stride = width * 4;
            byte[] dib = new byte[40 + stride * height];
            var header = dib.AsSpan();
            BinaryPrimitives.WriteInt32LittleEndian(header, 40);
            BinaryPrimitives.WriteInt32LittleEndian(header[4..], width);
            BinaryPrimitives.WriteInt32LittleEndian(header[8..], height); // positive: bottom-up rows
            BinaryPrimitives.WriteInt16LittleEndian(header[12..], 1);
            BinaryPrimitives.WriteInt16LittleEndian(header[14..], 32);
            BinaryPrimitives.WriteInt32LittleEndian(header[20..], stride * height); // BI_RGB, size of the pixels

            var data = decoded.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < height; y++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, dib, 40 + (height - 1 - y) * stride, stride);
                }
            }
            finally
            {
                decoded.UnlockBits(data);
            }
            FlattenOnWhite(dib.AsSpan(40));
            return dib;
        }
    }

    /// <summary>
    /// Transparent parts shown on white, as apps put them in their own DIB (Paint, Office): most apps that read
    /// only the DIB ignore alpha and would show them black. Apps that keep transparency read the PNG.
    /// </summary>
    private static void FlattenOnWhite(Span<byte> bgra)
    {
        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            int alpha = bgra[i + 3];
            if (alpha == 255) continue;
            int white = 255 * (255 - alpha) + 127;
            bgra[i] = (byte)((bgra[i] * alpha + white) / 255);
            bgra[i + 1] = (byte)((bgra[i + 1] * alpha + white) / 255);
            bgra[i + 2] = (byte)((bgra[i + 2] * alpha + white) / 255);
            bgra[i + 3] = 255;
        }
    }

    /// <summary>CF_DIB / CF_DIBV5 bytes → PNG.</summary>
    /// <exception cref="InvalidDataException">Not a usable bitmap, or too large.</exception>
    public static byte[] DibToPng(byte[] dib)
    {
        if (dib.Length < 40) throw new InvalidDataException("비트맵 정보가 올바르지 않습니다.");
        var span = dib.AsSpan();
        int headerSize = BinaryPrimitives.ReadInt32LittleEndian(span);
        int width = BinaryPrimitives.ReadInt32LittleEndian(span[4..]);
        int height = BinaryPrimitives.ReadInt32LittleEndian(span[8..]);
        int bitCount = BinaryPrimitives.ReadInt16LittleEndian(span[14..]);
        int compression = BinaryPrimitives.ReadInt32LittleEndian(span[16..]);
        int colorsUsed = BinaryPrimitives.ReadInt32LittleEndian(span[32..]);
        if (headerSize < 40 || headerSize > dib.Length || width <= 0 || height == 0 || (long)width * Math.Abs((long)height) > MaxPixels)
            throw new InvalidDataException($"이미지가 너무 크거나 올바르지 않습니다 ({width} x {height}).");

        // A BMP file is the DIB behind a 14-byte file header that says where the pixels start
        const int BI_BITFIELDS = 3, BI_ALPHABITFIELDS = 6;
        int masks = headerSize == 40 ? compression switch { BI_BITFIELDS => 12, BI_ALPHABITFIELDS => 16, _ => 0 } : 0;
        int palette = (colorsUsed > 0 ? colorsUsed : bitCount <= 8 ? 1 << bitCount : 0) * 4;
        int pixelOffset = 14 + headerSize + masks + palette;
        if (pixelOffset - 14 > dib.Length) throw new InvalidDataException("비트맵 정보가 올바르지 않습니다.");

        byte[] file = new byte[14 + dib.Length];
        file[0] = (byte)'B';
        file[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(2), file.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(10), pixelOffset);
        dib.CopyTo(file, 14);

        try
        {
            using var bitmap = new Bitmap(new MemoryStream(file));
            using var output = new MemoryStream();
            bitmap.Save(output, ImageFormat.Png);
            return output.ToArray();
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("이미지를 읽을 수 없습니다.", ex);
        }
    }
}

/// <summary>
/// Puts the pieces of one <see cref="ClipboardImage"/> back together. Pieces must arrive in order (one
/// connection keeps them in order); a new image replaces one still arriving, and anything out of place drops it.
/// </summary>
public sealed class ClipboardImageAssembler
{
    private Guid _id;
    private byte[]? _buffer;
    private int _received;

    /// <returns>The whole PNG when <paramref name="chunk"/> completed it, else null.</returns>
    public byte[]? Add(ClipboardImage chunk)
    {
        if (chunk.Offset == 0)
        {
            _buffer = null;
            if (chunk.TotalLength < 0 || chunk.TotalLength > ClipboardImages.MaxBytes) return null;
            _id = chunk.Id;
            _buffer = new byte[chunk.TotalLength];
            _received = 0;
        }

        var buffer = _buffer;
        if (buffer == null || chunk.Id != _id || chunk.TotalLength != buffer.Length
            || chunk.Offset != _received || chunk.Data.Length > buffer.Length - _received)
        {
            _buffer = null;
            return null;
        }

        chunk.Data.CopyTo(buffer, _received);
        _received += chunk.Data.Length;
        if (_received < buffer.Length) return null;
        _buffer = null;
        return buffer;
    }

    public void Reset() => _buffer = null;
}
