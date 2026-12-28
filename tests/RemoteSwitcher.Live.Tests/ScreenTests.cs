using System.Drawing;
using RemoteSwitcher.Protocol.Screen;

namespace RemoteSwitcher.Live.Tests;

public class TileDifferTests
{
    private static byte[] Frame(int width, int height, byte fill = 0) => Enumerable.Repeat(fill, width * height * 4).ToArray();

    private static void SetPixel(byte[] frame, int width, int x, int y, byte value)
    {
        int offset = (y * width + x) * 4;
        frame[offset] = frame[offset + 1] = frame[offset + 2] = value;
    }

    [Fact]
    public void IdenticalFrames_HaveNoChanges()
    {
        var differ = new TileDiffer(64);
        Assert.Empty(differ.Diff(Frame(200, 100), Frame(200, 100), 200, 100, 800));
    }

    [Fact]
    public void EmptyPrevious_YieldsWholeFrame()
    {
        var differ = new TileDiffer(64);
        Assert.Equal(new[] { new RectI(0, 0, 200, 100) }, differ.Diff(ReadOnlySpan<byte>.Empty, Frame(200, 100), 200, 100, 800));
    }

    [Fact]
    public void OnePixelChange_YieldsItsBlock()
    {
        var differ = new TileDiffer(64);
        var previous = Frame(200, 100);
        var current = Frame(200, 100);
        SetPixel(current, 200, 70, 10, 255);

        Assert.Equal(new[] { new RectI(64, 0, 64, 64) }, differ.Diff(previous, current, 200, 100, 800));
    }

    [Fact]
    public void AdjacentBlocks_AreMergedAndEdgeBlocksClipped()
    {
        var differ = new TileDiffer(64);
        var previous = Frame(200, 100);
        var current = Frame(200, 100);
        SetPixel(current, 200, 100, 80, 1);  // block (1,1)
        SetPixel(current, 200, 199, 99, 1);  // block (3,1), clipped to 8×36
        SetPixel(current, 200, 150, 70, 1);  // block (2,1) joins the run

        Assert.Equal(new[] { new RectI(64, 64, 136, 36) }, differ.Diff(previous, current, 200, 100, 800));
    }

    [Fact]
    public void SeparateRuns_StaySeparate()
    {
        var differ = new TileDiffer(64);
        var previous = Frame(256, 64);
        var current = Frame(256, 64);
        SetPixel(current, 256, 0, 0, 1);
        SetPixel(current, 256, 200, 0, 1);

        Assert.Equal(new[] { new RectI(0, 0, 64, 64), new RectI(192, 0, 64, 64) }, differ.Diff(previous, current, 256, 64, 1024));
    }
}

public class JpegTileEncoderTests
{
    [Fact]
    public void EncodesTheRequestedRegionAsJpeg()
    {
        int width = 100, height = 80, stride = width * 4;
        var frame = new byte[stride * height];
        for (int i = 0; i < frame.Length; i += 4) { frame[i] = 0; frame[i + 1] = 0; frame[i + 2] = 255; frame[i + 3] = 255; } // red

        byte[] jpeg = new JpegTileEncoder().Encode(frame, stride, new RectI(10, 20, 40, 30), 80);

        Assert.Equal(0xFF, jpeg[0]);
        Assert.Equal(0xD8, jpeg[1]);
        using var image = new Bitmap(new MemoryStream(jpeg));
        Assert.Equal(40, image.Width);
        Assert.Equal(30, image.Height);
        var pixel = image.GetPixel(20, 15);
        Assert.True(pixel.R > 200 && pixel.G < 60 && pixel.B < 60, $"Expected red, got {pixel}");
    }

    [Fact]
    public void HalfSize_AveragesBlocks()
    {
        byte[] source = new byte[4 * 2 * 4]; // 4×2
        for (int x = 0; x < 4; x++)
        {
            byte v = (byte)(x < 2 ? 100 : 200);
            for (int y = 0; y < 2; y++) { int o = (y * 4 + x) * 4; source[o] = source[o + 1] = source[o + 2] = v; }
        }
        var target = new byte[2 * 1 * 4];

        ImageScaler.HalfSize(source, 4, 2, 16, target, out int w, out int h, out int stride);

        Assert.Equal((2, 1, 8), (w, h, stride));
        Assert.Equal(100, target[0]);
        Assert.Equal(200, target[4]);
    }
}
