using RemoteSwitcher.Protocol.Screen;

namespace RemoteSwitcher.Live.Tests;

/// <summary>Round trips through the Windows H.264 codecs; skipped where Media Foundation has no encoder.</summary>
public class H264CodecTests
{
    private static readonly bool Available = H264Encoder.IsAvailable();

    private static byte[] Solid(int width, int height, byte b, byte g, byte r)
    {
        var frame = new byte[width * height * 4];
        for (int i = 0; i < frame.Length; i += 4) { frame[i] = b; frame[i + 1] = g; frame[i + 2] = r; frame[i + 3] = 255; }
        return frame;
    }

    [Theory]
    [InlineData(200, 120)]
    [InlineData(183, 101)]   // odd: padded to even inside the encoder, cropped back by the decoder
    [InlineData(1366, 768)]  // not a multiple of 16 (decoders output 1376×768 / 1366×784 planes)
    public void EveryFrameComesStraightBack_WithItsColours(int width, int height)
    {
        if (!Available) return;

        using var encoder = new H264Encoder(width, height, 20, 2_000_000);
        using var decoder = new H264Decoder();
        var colours = new (byte B, byte G, byte R)[] { (0, 0, 255), (0, 255, 0), (255, 0, 0), (40, 160, 220), (255, 255, 255) };

        for (int i = 0; i < colours.Length; i++)
        {
            var (b, g, r) = colours[i];
            byte[] encoded = encoder.Encode(Solid(width, height, b, g, r), width * 4);
            if (i == 0) Assert.True(H264Encoder.ContainsNal(encoded, 7), "the first frame must carry SPS");

            // One frame in, one picture out: nothing may be held back
            byte[]? picture = decoder.Decode(encoded, width, height);
            Assert.NotNull(picture);

            foreach (var (x, y) in new[] { (0, 0), (width - 1, height - 1), (width / 2, height / 2) })
            {
                int o = (y * width + x) * 4;
                Assert.InRange(picture![o], b - 12, b + 12);
                Assert.InRange(picture[o + 1], g - 12, g + 12);
                Assert.InRange(picture[o + 2], r - 12, r + 12);
            }
        }
    }

    private static byte[] Pattern(int width, int height, int shift)
    {
        var frame = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int o = (y * width + x) * 4;
            frame[o] = (byte)(120 + ((x + shift) / 8 % 2) * 60);
            frame[o + 1] = (byte)(y * 255 / height);
            frame[o + 2] = (byte)(x * 255 / width);
            frame[o + 3] = 255;
        }
        return frame;
    }

    private static double Psnr(byte[] a, byte[] b)
    {
        double se = 0;
        long n = 0;
        for (int i = 0; i < a.Length; i += 4)
        for (int c = 0; c < 3; c++) { double d = a[i + c] - b[i + c]; se += d * d; n++; }
        return 10 * Math.Log10(255.0 * 255 / Math.Max(se / n, 1e-9));
    }

    /// <summary>
    /// A black key frame then real pictures (what a remote PC sends when its first capture is blank),
    /// decoded back to back as they arrive from the network. Regression: releasing the decoder's output
    /// sample twice made it drop the second picture and keep the black one as its reference.
    /// </summary>
    [Fact]
    public void DecodeInto_OneReusedBuffer_HoldsEachNewPicture()
    {
        if (!Available) return;
        const int width = 320, height = 180;
        using var encoder = new H264Encoder(width, height, 20, 2_000_000);
        using var decoder = new H264Decoder();
        var buffer = new byte[width * height * 4];

        foreach (var (b, g, r) in new (byte, byte, byte)[] { (0, 0, 255), (0, 255, 0), (255, 0, 0), (255, 255, 255) })
        {
            byte[] encoded = encoder.Encode(Solid(width, height, b, g, r), width * 4);
            Assert.True(decoder.DecodeInto(encoded, width, height, buffer));
            int o = (height / 2 * width + width / 2) * 4;
            Assert.InRange(buffer[o], b - 12, b + 12);
            Assert.InRange(buffer[o + 1], g - 12, g + 12);
            Assert.InRange(buffer[o + 2], r - 12, r + 12);
        }
    }

    [Fact]
    public void DecodesAStreamBackToBack_FromABlackKeyFrame()
    {
        if (!Available) return;
        const int width = 1024, height = 768;

        var sources = new[] { Solid(width, height, 0, 0, 0), Pattern(width, height, 0), Pattern(width, height, 0), Pattern(width, height, 4), Pattern(width, height, 8) };
        var stream = new List<byte[]>();
        using (var encoder = new H264Encoder(width, height, 20, 1_100_000))
        {
            foreach (var source in sources) stream.Add(encoder.Encode(source, width * 4));
        }

        for (int pass = 0; pass < 2; pass++)
        {
            using var decoder = new H264Decoder();
            for (int i = 0; i < stream.Count; i++)
            {
                byte[]? picture = decoder.Decode(stream[i], width, height);
                Assert.NotNull(picture);
                if (i >= 2) Assert.True(Psnr(sources[i], picture!) > 30, $"frame {i}: {Psnr(sources[i], picture!):0.0} dB");
            }
        }
    }

    /// <summary>
    /// Each ProcessOutput call used to leave its output buffer behind (one frame of native memory, ~8 MB at
    /// 1080p, in both the app and the remote agent): 59 GB after two hours of a live tab.
    /// </summary>
    [Fact]
    public void EncodingAndDecoding_DoNotGrowNativeMemory()
    {
        if (!Available) return;
        const int width = 1280, height = 720, frames = 120;

        using var encoder = new H264Encoder(width, height, 30, 4_000_000);
        using var decoder = new H264Decoder();
        void Run(int count, int offset)
        {
            for (int i = 0; i < count; i++)
            {
                byte[] encoded = encoder.Encode(Pattern(width, height, offset + i), width * 4);
                decoder.Decode(encoded, width, height);
            }
        }

        Run(10, 0); // warm up the codecs
        long before = PrivateBytesAfterGc();
        Run(frames, 10);
        long grown = PrivateBytesAfterGc() - before;

        // leaking, this grows by more than 2 × 1.4 MB per frame (~330 MB)
        Assert.True(grown < 80L * 1024 * 1024, $"private memory grew by {grown / 1048576} MB over {frames} frames");
    }

    private static long PrivateBytesAfterGc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return process.PrivateMemorySize64;
    }

    [Fact]
    public void NewEncoderStartsWithAKeyFrameAFreshDecoderCanUse()
    {
        if (!Available) return;

        using (var first = new H264Encoder(160, 96, 20, 1_000_000))
        {
            first.Encode(Solid(160, 96, 10, 20, 30), 160 * 4);
            first.Encode(Solid(160, 96, 30, 20, 10), 160 * 4);
        }

        using var second = new H264Encoder(160, 96, 20, 1_000_000);
        using var decoder = new H264Decoder();
        Assert.NotNull(decoder.Decode(second.Encode(Solid(160, 96, 200, 100, 50), 160 * 4), 160, 96));
    }
}
