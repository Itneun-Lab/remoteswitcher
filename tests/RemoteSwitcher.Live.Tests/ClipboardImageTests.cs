using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Files;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Live.Tests;

public class ClipboardImageTests
{
    private static byte[] MakePng(int width, int height)
    {
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                bitmap.SetPixel(x, y, Color.FromArgb(255, (x * 37) % 256, (y * 53) % 256, (x + y) % 256));
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    private static Color[] Pixels(byte[] png)
    {
        using var bitmap = new Bitmap(new MemoryStream(png));
        var pixels = new Color[bitmap.Width * bitmap.Height];
        for (int y = 0; y < bitmap.Height; y++)
            for (int x = 0; x < bitmap.Width; x++)
                pixels[y * bitmap.Width + x] = bitmap.GetPixel(x, y);
        return pixels;
    }

    [Fact]
    public void Chunks_ReassembleIntoTheSameImage()
    {
        byte[] png = new byte[ClipboardImages.ChunkSize * 3 + 123];
        Random.Shared.NextBytes(png);
        var id = Guid.NewGuid();
        var chunks = ClipboardImages.Split(id, png).ToList();
        Assert.Equal(4, chunks.Count);
        Assert.All(chunks, c => Assert.True(c.Data.Length <= ClipboardImages.ChunkSize));

        var assembler = new ClipboardImageAssembler();
        byte[]? done = null;
        foreach (var chunk in chunks)
        {
            Assert.Null(done); // nothing before the last chunk
            done = assembler.Add(chunk);
        }

        Assert.Equal(png, done);
    }

    [Fact]
    public void ANewImage_ReplacesOneStillArriving()
    {
        var assembler = new ClipboardImageAssembler();
        var first = ClipboardImages.Split(Guid.NewGuid(), new byte[ClipboardImages.ChunkSize * 2]).ToList();
        byte[] second = { 1, 2, 3 };

        Assert.Null(assembler.Add(first[0]));
        Assert.Equal(second, assembler.Add(ClipboardImages.Split(Guid.NewGuid(), second).Single()));
        Assert.Null(assembler.Add(first[1])); // the rest of the replaced image is ignored
    }

    [Fact]
    public void ChunksOutOfPlace_OrClaimingTooMuch_AreIgnored()
    {
        var assembler = new ClipboardImageAssembler();
        var id = Guid.NewGuid();

        Assert.Null(assembler.Add(new ClipboardImage(id, 10, 4, new byte[] { 1 }))); // never started
        Assert.Null(assembler.Add(new ClipboardImage(id, ClipboardImages.MaxBytes + 1, 0, new byte[] { 1 })));
        Assert.Null(assembler.Add(new ClipboardImage(id, 4, 0, new byte[] { 1, 2, 3, 4, 5 }))); // longer than announced
        Assert.Null(assembler.Add(new ClipboardImage(id, 4, 0, new byte[] { 1, 2 })));
        Assert.Null(assembler.Add(new ClipboardImage(id, 4, 3, new byte[] { 9 }))); // gap: offset 2 expected
        Assert.Null(assembler.Add(new ClipboardImage(id, 4, 2, new byte[] { 3, 4 }))); // that image was dropped
    }

    [Fact]
    public void Message_SurvivesTheTrip()
    {
        var message = new ClipboardImage(Guid.NewGuid(), 1000, 64, new byte[] { 7, 8, 9 });
        var restored = (ClipboardImage)MessageSerializer.Deserialize(MessageSerializer.Serialize(message));
        Assert.Equal(message, restored);
        Assert.Equal(SendPriority.File, MessagePriorities.For(MessageType.ClipboardImage)); // never ahead of input
    }

    [Fact]
    public void Png_RoundTripsThroughADib_PixelForPixel()
    {
        byte[] png = MakePng(37, 21);

        byte[] dib = ClipboardImages.PngToDib(png);
        byte[] back = ClipboardImages.DibToPng(dib);

        Assert.Equal(40, BinaryPrimitives.ReadInt32LittleEndian(dib)); // plain BITMAPINFOHEADER, what every app reads
        Assert.Equal(Pixels(png), Pixels(back));
    }

    [Fact]
    public void Dib_ShowsTransparentPartsOnWhite_ForAppsThatIgnoreAlpha()
    {
        // Paint's own PNG of its canvas is transparent where it shows white; most apps that read only the DIB
        // ignore alpha and would show those parts black
        using var bitmap = new Bitmap(3, 1, PixelFormat.Format32bppArgb);
        bitmap.SetPixel(0, 0, Color.FromArgb(0, 0, 0, 0));
        bitmap.SetPixel(1, 0, Color.FromArgb(128, 255, 0, 0));
        bitmap.SetPixel(2, 0, Color.FromArgb(255, 10, 20, 30));
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);

        byte[] dib = ClipboardImages.PngToDib(stream.ToArray());

        // one row, B G R A
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, dib[40..44]);
        Assert.Equal(new byte[] { 127, 127, 255, 255 }, dib[44..48]); // half red over white
        Assert.Equal(new byte[] { 30, 20, 10, 255 }, dib[48..52]);
    }

    [Fact]
    public void Dib_WithBitfieldMasks_Converts()
    {
        // 2x1, 32 bpp, BI_BITFIELDS with the masks after a 40-byte header (what Chrome and Snipping Tool write)
        byte[] dib = new byte[40 + 12 + 8];
        BinaryPrimitives.WriteInt32LittleEndian(dib, 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), 1);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(14), 32);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(16), 3); // BI_BITFIELDS
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(40), 0x00FF0000);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(44), 0x0000FF00);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(48), 0x000000FF);
        dib[52] = 0x10; dib[53] = 0x20; dib[54] = 0x30; dib[55] = 0xFF; // B G R X
        dib[56] = 0xAA; dib[57] = 0xBB; dib[58] = 0xCC; dib[59] = 0xFF;

        var pixels = Pixels(ClipboardImages.DibToPng(dib));

        Assert.Equal(Color.FromArgb(255, 0x30, 0x20, 0x10).ToArgb(), pixels[0].ToArgb());
        Assert.Equal(Color.FromArgb(255, 0xCC, 0xBB, 0xAA).ToArgb(), pixels[1].ToArgb());
    }

    [Fact]
    public void Png_ThatWouldDecodeToGigabytes_IsRefused_FromItsHeaderAlone()
    {
        // A few hundred bytes can claim 30000 x 30000 pixels (3.6 GB once decoded)
        byte[] png = MakePng(2, 2);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 30_000);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), 30_000);

        Assert.False(ClipboardImages.IsAcceptablePng(png, out _));
        Assert.Throws<InvalidDataException>(() => ClipboardImages.PngToDib(png));
        Assert.True(ClipboardImages.IsAcceptablePng(MakePng(2, 2), out _));
        Assert.False(ClipboardImages.IsAcceptablePng(new byte[] { 1, 2, 3 }, out _)); // not a PNG at all
    }

    [Fact]
    public void ReadingClipboardData_PrefersTheAppsOwnPng()
    {
        byte[] png = MakePng(3, 3);
        var formats = new Dictionary<string, object>
        {
            [ClipboardImages.PngFormat] = new MemoryStream(png),
            ["DeviceIndependentBitmap"] = new MemoryStream(ClipboardImages.PngToDib(png)),
        };

        var image = ClipboardImages.Read(f => formats.GetValueOrDefault(f));

        Assert.Equal(png, image?.Data);
        Assert.True(image?.IsPng);
    }

    [Fact]
    public void ReadingClipboardData_FallsBackToTheDib_ThenToABitmapObject()
    {
        byte[] dib = ClipboardImages.PngToDib(MakePng(3, 3));
        var dibOnly = ClipboardImages.Read(f => f == "DeviceIndependentBitmap" ? new MemoryStream(dib) : null);
        Assert.Equal(dib, dibOnly?.Data);
        Assert.False(dibOnly?.IsPng);

        using var bitmap = new Bitmap(new MemoryStream(MakePng(3, 3)));
        var fromBitmap = ClipboardImages.Read(f => f == "Bitmap" ? bitmap : null);
        Assert.True(fromBitmap?.IsPng);
        Assert.Equal(Pixels(MakePng(3, 3)), Pixels(fromBitmap!.Value.Data));

        Assert.Null(ClipboardImages.Read(_ => null));
    }

    [Fact]
    public void ToAcceptablePng_ConvertsADib_AndRefusesWhatIsTooLarge()
    {
        byte[] png = MakePng(4, 4);
        Assert.Equal(Pixels(png), Pixels(ClipboardImages.ToAcceptablePng(ClipboardImages.PngToDib(png), isPng: false)));
        Assert.Same(png, ClipboardImages.ToAcceptablePng(png, isPng: true));

        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 30_000);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), 30_000);
        Assert.Throws<InvalidDataException>(() => ClipboardImages.ToAcceptablePng(png, isPng: true));
    }

    [Fact]
    public void Dib_ThatWouldBeTooLarge_IsRefused()
    {
        byte[] dib = new byte[40];
        BinaryPrimitives.WriteInt32LittleEndian(dib, 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), 30_000);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), -30_000); // top-down
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(14), 32);

        Assert.Throws<InvalidDataException>(() => ClipboardImages.DibToPng(dib));
    }
}
