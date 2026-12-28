using Concentus;
using Concentus.Enums;

namespace RemoteSwitcher.Protocol.Audio;

/// <summary>Sound on the wire: Opus, 48 kHz, stereo, 20 ms frames.</summary>
public static class AudioFormat
{
    public const int SampleRate = 48_000;
    public const int Channels = 2;
    public const int FrameSamplesPerChannel = 960; // 20 ms
    public const int FrameSamples = FrameSamplesPerChannel * Channels;
    public const int Bitrate = 96_000;
}

/// <summary>
/// Turns whatever the sound device delivers (any rate, any channel count, float samples) into 48 kHz
/// stereo 16-bit frames of 20 ms. Linear interpolation, state kept between calls so there are no clicks
/// at buffer boundaries.
/// </summary>
public sealed class StereoResampler
{
    private readonly Queue<short> _output = new();
    private double _position;          // position in the input stream, in input frames
    private float _lastLeft, _lastRight;
    private bool _hasLast;

    /// <param name="interleaved">Float samples, <paramref name="channels"/> per frame.</param>
    public void Push(ReadOnlySpan<float> interleaved, int channels, int sampleRate)
    {
        if (channels <= 0 || sampleRate <= 0) return;
        int frames = interleaved.Length / channels;
        if (frames == 0) return;

        double step = (double)sampleRate / AudioFormat.SampleRate;
        // Positions are relative to the frame before this buffer (index -1 = last frame of the previous one)
        while (true)
        {
            double index = _position - 1;
            int i0 = (int)Math.Floor(index);
            if (i0 + 1 >= frames) break;
            double t = index - i0;

            (float l0, float r0) = i0 < 0 ? (_hasLast ? _lastLeft : 0, _hasLast ? _lastRight : 0) : Frame(interleaved, channels, i0);
            (float l1, float r1) = Frame(interleaved, channels, i0 + 1);
            _output.Enqueue(ToShort(l0 + (l1 - l0) * t));
            _output.Enqueue(ToShort(r0 + (r1 - r0) * t));
            _position += step;
        }

        (_lastLeft, _lastRight) = Frame(interleaved, channels, frames - 1);
        _hasLast = true;
        _position -= frames;
    }

    /// <summary>Takes one 20 ms frame when enough samples are buffered.</summary>
    public bool TryTakeFrame(short[] frame)
    {
        if (_output.Count < AudioFormat.FrameSamples) return false;
        for (int i = 0; i < AudioFormat.FrameSamples; i++) frame[i] = _output.Dequeue();
        return true;
    }

    public void Reset()
    {
        _output.Clear();
        _position = 0;
        _hasLast = false;
    }

    /// <summary>Stereo view of one frame: mono is duplicated, extra channels (surround) are dropped.</summary>
    private static (float Left, float Right) Frame(ReadOnlySpan<float> samples, int channels, int frame)
    {
        int o = frame * channels;
        return channels == 1 ? (samples[o], samples[o]) : (samples[o], samples[o + 1]);
    }

    private static short ToShort(double value) => (short)Math.Clamp(Math.Round(value * 32767), short.MinValue, short.MaxValue);
}

public sealed class OpusFrameEncoder
{
    private readonly IOpusEncoder _encoder;
    private readonly byte[] _buffer = new byte[4000];

    public OpusFrameEncoder()
    {
        _encoder = OpusCodecFactory.CreateEncoder(AudioFormat.SampleRate, AudioFormat.Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        _encoder.Bitrate = AudioFormat.Bitrate;
    }

    public byte[] Encode(short[] frame)
    {
        int length = _encoder.Encode(frame, AudioFormat.FrameSamplesPerChannel, _buffer, _buffer.Length);
        return _buffer.AsSpan(0, length).ToArray();
    }
}

public sealed class OpusFrameDecoder
{
    private readonly IOpusDecoder _decoder = OpusCodecFactory.CreateDecoder(AudioFormat.SampleRate, AudioFormat.Channels);
    private readonly short[] _pcm = new short[AudioFormat.FrameSamples];

    /// <returns>Interleaved stereo 16-bit samples of one frame (shared buffer, copy before keeping).</returns>
    public ReadOnlySpan<short> Decode(byte[] packet)
    {
        int samples = _decoder.Decode(packet, _pcm, AudioFormat.FrameSamplesPerChannel, false);
        return _pcm.AsSpan(0, samples * AudioFormat.Channels);
    }
}
