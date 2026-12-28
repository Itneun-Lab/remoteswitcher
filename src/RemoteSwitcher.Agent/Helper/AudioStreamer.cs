using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Audio;
using RemoteSwitcher.Protocol.Messages;
using Timer = System.Threading.Timer;

namespace RemoteSwitcher.Agent.Helper;

/// <summary>
/// Sends what the remote PC plays (WASAPI loopback of the default output device) as Opus frames while
/// the viewer has sound on. Follows default-device changes; a failure is reported once and never stops
/// the screen.
/// </summary>
public sealed class AudioStreamer : IDisposable
{
    private static readonly Guid IeeeFloatSubtype = new("00000003-0000-0010-8000-00AA00389B71");
    private static readonly TimeSpan DeviceCheckInterval = TimeSpan.FromSeconds(3);

    private readonly IMessageSink _sink;
    private readonly AgentLog _log;
    private readonly object _lock = new();
    private readonly StereoResampler _resampler = new();
    private readonly short[] _frame = new short[AudioFormat.FrameSamples];
    private OpusFrameEncoder? _encoder;
    private WasapiLoopbackCapture? _capture;
    private Timer? _deviceWatch;
    private string? _deviceId;
    private bool _enabled;
    private bool _reportedFailure;

    public AudioStreamer(IMessageSink sink, AgentLog log)
    {
        _sink = sink;
        _log = log;
    }

    public void SetEnabled(bool enabled)
    {
        lock (_lock)
        {
            _enabled = enabled;
            if (enabled) StartCapture();
            else StopCapture();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _enabled = false;
            StopCapture();
        }
    }

    private void StartCapture()
    {
        if (_capture != null) return;
        try
        {
            using (var devices = new MMDeviceEnumerator())
            {
                _deviceId = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID;
            }

            var capture = new WasapiLoopbackCapture();
            capture.DataAvailable += OnDataAvailable;
            capture.RecordingStopped += OnRecordingStopped;
            _resampler.Reset();
            _encoder = new OpusFrameEncoder();
            capture.StartRecording();
            _capture = capture;
            _deviceWatch ??= new Timer(_ => CheckDefaultDevice(), null, DeviceCheckInterval, DeviceCheckInterval);
            _log.Info($"Sound capture started ({capture.WaveFormat})");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            _log.Warn($"Sound capture unavailable: {ex.Message}");
            if (!_reportedFailure)
            {
                _reportedFailure = true;
                _sink.Send(new Status(AgentStatus.Notice, "원격 PC의 소리를 가져올 수 없습니다 (출력 장치 없음 또는 사용 불가)."));
            }
            _deviceWatch ??= new Timer(_ => CheckDefaultDevice(), null, DeviceCheckInterval, DeviceCheckInterval);
        }
    }

    private void StopCapture()
    {
        _deviceWatch?.Dispose();
        _deviceWatch = null;
        var capture = _capture;
        _capture = null;
        if (capture == null) return;
        capture.DataAvailable -= OnDataAvailable;
        capture.RecordingStopped -= OnRecordingStopped;
        try { capture.StopRecording(); } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        capture.Dispose();
    }

    /// <summary>Restarts on the new default output device (headphones plugged in, device switched).</summary>
    private void CheckDefaultDevice()
    {
        lock (_lock)
        {
            if (!_enabled) return;
            try
            {
                using var devices = new MMDeviceEnumerator();
                string id = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID;
                if (_capture != null && id == _deviceId) return;
                _log.Info("Default sound device changed; restarting capture");
            }
            catch (COMException)
            {
                if (_capture == null) return; // still no device
            }

            StopCapture();
            StartCapture();
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null) _log.Warn($"Sound capture stopped: {e.Exception.Message}");
        // The device watch restarts it while sound is still wanted
        lock (_lock)
        {
            if (ReferenceEquals(sender, _capture)) _capture = null;
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        var capture = sender as WasapiLoopbackCapture;
        var encoder = _encoder;
        if (capture == null || encoder == null || e.BytesRecorded == 0) return;

        var format = capture.WaveFormat;
        bool isFloat = format.BitsPerSample == 32
            && (format.Encoding == WaveFormatEncoding.IeeeFloat || (format is WaveFormatExtensible ext && ext.SubFormat == IeeeFloatSubtype));

        if (isFloat)
        {
            _resampler.Push(MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded)), format.Channels, format.SampleRate);
        }
        else if (format.BitsPerSample == 16)
        {
            var pcm = MemoryMarshal.Cast<byte, short>(e.Buffer.AsSpan(0, e.BytesRecorded));
            var floats = new float[pcm.Length];
            for (int i = 0; i < pcm.Length; i++) floats[i] = pcm[i] / 32768f;
            _resampler.Push(floats, format.Channels, format.SampleRate);
        }
        else
        {
            return; // unusual device formats are skipped
        }

        while (_resampler.TryTakeFrame(_frame))
        {
            _sink.Send(new AudioFrame(encoder.Encode(_frame)));
        }
    }
}
