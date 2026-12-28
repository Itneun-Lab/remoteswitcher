using RemoteSwitcher.Protocol.Audio;

namespace RemoteSwitcher.Live.Tests;

/// <summary>Synthetic PCM only: nothing is captured from or played to this PC's sound devices.</summary>
public class AudioTests
{
    private static float[] Sine(int sampleRate, int channels, double seconds, double frequency = 440)
    {
        int frames = (int)(sampleRate * seconds);
        var samples = new float[frames * channels];
        for (int i = 0; i < frames; i++)
        {
            float v = (float)(0.5 * Math.Sin(2 * Math.PI * frequency * i / sampleRate));
            for (int c = 0; c < channels; c++) samples[i * channels + c] = v;
        }
        return samples;
    }

    [Theory]
    [InlineData(48_000, 2)]
    [InlineData(44_100, 2)]
    [InlineData(44_100, 1)]
    [InlineData(96_000, 6)] // surround: only front left/right are kept
    public void Resampler_Produces48kStereoFramesAtTheRightRate(int rate, int channels)
    {
        var resampler = new StereoResampler();
        var input = Sine(rate, channels, 1.0);

        // Feed in uneven chunks, as a sound device does
        int chunk = 1234 * channels;
        for (int offset = 0; offset < input.Length; offset += chunk)
        {
            resampler.Push(input.AsSpan(offset, Math.Min(chunk, input.Length - offset)), channels, rate);
        }

        var frame = new short[AudioFormat.FrameSamples];
        int frames = 0;
        double energy = 0;
        while (resampler.TryTakeFrame(frame))
        {
            frames++;
            foreach (short s in frame) energy += (double)s * s;
        }

        Assert.InRange(frames, 48, 50); // 1 s ≈ 50 frames of 20 ms
        double rms = Math.Sqrt(energy / (frames * AudioFormat.FrameSamples)) / 32767;
        Assert.InRange(rms, 0.30, 0.40);   // a 0.5 sine has RMS 0.354
    }

    [Fact]
    public void Opus_RoundTripKeepsTheSignal()
    {
        var resampler = new StereoResampler();
        resampler.Push(Sine(48_000, 2, 0.5), 2, 48_000);
        var encoder = new OpusFrameEncoder();
        var decoder = new OpusFrameDecoder();

        var frame = new short[AudioFormat.FrameSamples];
        double input = 0, output = 0;
        int count = 0;
        while (resampler.TryTakeFrame(frame))
        {
            byte[] packet = encoder.Encode(frame);
            Assert.InRange(packet.Length, 1, 1500);
            var decoded = decoder.Decode(packet);
            Assert.Equal(AudioFormat.FrameSamples, decoded.Length);
            if (++count > 5) // past the codec's start-up delay
            {
                foreach (short s in frame) input += (double)s * s;
                foreach (short s in decoded) output += (double)s * s;
            }
        }

        Assert.True(count >= 20);
        Assert.InRange(output / input, 0.7, 1.3);
    }
}
