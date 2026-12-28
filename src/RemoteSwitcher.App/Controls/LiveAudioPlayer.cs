using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using RemoteSwitcher.Protocol.Audio;

namespace RemoteSwitcher.App.Controls;

/// <summary>
/// Plays the remote PC's sound. Latency is bounded: when more than <see cref="MaxBuffered"/> is waiting
/// (e.g. after a network stall) the backlog is dropped instead of playing ever later.
/// </summary>
internal sealed class LiveAudioPlayer : IDisposable
{
    private static readonly TimeSpan MaxBuffered = TimeSpan.FromMilliseconds(300);

    private readonly object _lock = new();
    private WasapiOut? _output;
    private BufferedWaveProvider? _buffer;
    private OpusFrameDecoder? _decoder;

    public bool IsPlaying
    {
        get { lock (_lock) return _output != null; }
    }

    /// <returns>False when this PC has no usable output device.</returns>
    public bool Start()
    {
        lock (_lock)
        {
            if (_output != null) return true;
            try
            {
                _buffer = new BufferedWaveProvider(new WaveFormat(AudioFormat.SampleRate, 16, AudioFormat.Channels))
                {
                    BufferDuration = TimeSpan.FromSeconds(2),
                    DiscardOnBufferOverflow = true,
                    ReadFully = true, // silence while nothing arrives
                };
                _decoder = new OpusFrameDecoder();
                var output = new WasapiOut(AudioClientShareMode.Shared, true, 60);
                output.Init(_buffer);
                output.Play();
                _output = output;
                return true;
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
            {
                _buffer = null;
                _decoder = null;
                return false;
            }
        }
    }

    /// <summary>Network thread: one Opus packet of 20 ms.</summary>
    public void Push(byte[] packet)
    {
        lock (_lock)
        {
            if (_buffer == null || _decoder == null) return;
            try
            {
                var pcm = _decoder.Decode(packet);
                if (_buffer.BufferedDuration > MaxBuffered) _buffer.ClearBuffer();
                var bytes = MemoryMarshal.AsBytes(pcm);
                _buffer.AddSamples(bytes.ToArray(), 0, bytes.Length);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                // A damaged packet is just a 20 ms gap
            }
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            var output = _output;
            _output = null;
            _buffer = null;
            _decoder = null;
            if (output == null) return;
            try { output.Stop(); } catch (COMException) { }
            output.Dispose();
        }
    }

    public void Dispose() => Stop();
}
