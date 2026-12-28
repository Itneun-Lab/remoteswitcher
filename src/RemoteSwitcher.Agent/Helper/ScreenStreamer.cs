using System.Diagnostics;
using RemoteSwitcher.Agent.Helper.Capture;
using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Messages;
using RemoteSwitcher.Protocol.Screen;

namespace RemoteSwitcher.Agent.Helper;

/// <summary>
/// Capture loop on its own thread: follows the input desktop, captures the selected monitor (DXGI, falling
/// back to GDI), sends changed tiles, and waits for acks so a slow link never builds up a backlog.
/// </summary>
public sealed class ScreenStreamer : IDisposable
{
    private static readonly TimeSpan MonitorCheckInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DxgiRetryInterval = TimeSpan.FromSeconds(30);

    // GDI has no change notification and one capture costs ~10 ms of CPU at 1080p (~30 ms wall), so a still
    // screen is captured less often: after this many unchanged frames, every GdiIdleIntervalMs until
    // something changes or input arrives
    private const int GdiIdleAfterFrames = 10;
    private const int GdiIdleIntervalMs = 200;

    private readonly IMessageSink _sink;
    private readonly AgentLog _log;
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly CursorTracker _cursor = new();
    private readonly TileDiffer _differ = new();
    private readonly ITileEncoder _encoder = new JpegTileEncoder();

    private volatile bool _stopping;
    private volatile int _requestedMonitor = -1;
    private volatile QualityPreset _quality = QualityPreset.Normal;
    private readonly KeyFrameFlag _keyFrame = new(initial: true);
    private volatile TileCodec _codec = TileCodec.Jpeg;
    private H264Encoder? _h264;
    private bool _h264Unavailable;
    private bool _fullFrameAfterFallback;
    private long _sentFrameId;
    private long _ackedFrameId;

    public ScreenStreamer(IMessageSink sink, AgentLog log) : this(sink, log, forceGdi: false)
    {
    }

    /// <param name="forceGdi">Never use DXGI (measuring the GDI path on a PC that has DXGI).</param>
    internal ScreenStreamer(IMessageSink sink, AgentLog log, bool forceGdi)
    {
        _forceGdi = forceGdi;
        _sink = sink;
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "ScreenStreamer" };
    }

    /// <summary>The monitor being streamed; input coordinates are relative to it.</summary>
    public MonitorInfo? CurrentMonitor { get; private set; }

    public void Start() => _thread.Start();

    public void SelectMonitor(int index)
    {
        _requestedMonitor = index;
        _wake.Set();
    }

    /// <summary>H.264 when the viewer asks and the PC has an encoder; JPEG otherwise.</summary>
    public void SetCodec(TileCodec codec)
    {
        _codec = codec;
        _h264Unavailable = false;
        _keyFrame.Request();
        _wake.Set();
    }

    public void SetQuality(QualityPreset preset)
    {
        _quality = preset;
        _keyFrame.Request();
        _wake.Set();
    }

    /// <summary>Mouse or keyboard input from the viewer: a change on screen is likely, capture at full rate again.</summary>
    public void OnInput()
    {
        if (_inputSeen) return;
        _inputSeen = true;
        _wake.Set();
    }

    private volatile bool _inputSeen;
    private readonly bool _forceGdi;

    public void RequestKeyFrame()
    {
        _keyFrame.Request();
        _wake.Set();
    }

    public void OnAck(long frameId)
    {
        long acked;
        do
        {
            acked = Interlocked.Read(ref _ackedFrameId);
            if (frameId <= acked) return;
        } while (Interlocked.CompareExchange(ref _ackedFrameId, frameId, acked) != acked);
        _wake.Set();
    }

    public void Dispose()
    {
        _stopping = true;
        _wake.Set();
        if (_thread.IsAlive) _thread.Join(TimeSpan.FromSeconds(3));
    }

    private void Run()
    {
        using var desktop = new DesktopSwitcher();
        ICaptureSource? source = null;
        IReadOnlyList<MonitorInfo> monitors = Array.Empty<MonitorInfo>();
        int selected = -1;
        byte[] raw = Array.Empty<byte>();
        byte[] scaled = Array.Empty<byte>();
        byte[] previous = Array.Empty<byte>();
        bool hasImage = false;
        var dxgiPolicy = new DxgiFailurePolicy(DxgiRetryInterval);
        bool onGdiFallback = false;
        var backoff = new FailureBackoff();
        var monitorCheck = Stopwatch.StartNew();
        var frameClock = Stopwatch.StartNew();
        bool firstLoop = true;
        int unchangedGdiFrames = 0;

        try
        {
            while (!_stopping)
            {
                try
                {
                    // 1. Flow control: wait for the viewer to draw what we sent
                    if (Interlocked.Read(ref _sentFrameId) - Interlocked.Read(ref _ackedFrameId) >= ProtocolConstants.MaxFramesInFlight)
                    {
                        _wake.WaitOne(100);
                        continue;
                    }

                    // 2. Follow the input desktop (sign-in screen, UAC)
                    if (desktop.Sync() || firstLoop)
                    {
                        if (!firstLoop) _log.Info($"Input desktop is now '{desktop.CurrentName}'");
                        DisposeSource(ref source);
                        hasImage = false;
                        dxgiPolicy.Reset();
                        _cursor.Reset();
                        _keyFrame.Request();
                        _sink.Send(desktop.IsSecureDesktop
                            ? new Status(AgentStatus.SecureDesktop, "원격 PC가 보안 화면(로그인·잠금·UAC)을 표시하고 있습니다.")
                            : new Status(AgentStatus.Ready, ""));
                    }

                    // 3. Monitor layout and selection
                    if (firstLoop || monitorCheck.Elapsed > MonitorCheckInterval || _requestedMonitor >= 0)
                    {
                        monitorCheck.Restart();
                        var current = MonitorEnumerator.GetMonitors();
                        int requested = Interlocked.Exchange(ref _requestedMonitor, -1);
                        bool layoutChanged = !current.SequenceEqual(monitors);

                        int newSelection = requested >= 0 && requested < current.Count ? requested
                            : selected >= 0 && selected < current.Count ? selected
                            : Math.Max(0, current.ToList().FindIndex(m => m.IsPrimary));

                        if (layoutChanged || newSelection != selected)
                        {
                            monitors = current;
                            selected = newSelection;
                            DisposeSource(ref source);
                            hasImage = false;
                            _keyFrame.Request();
                            _sink.Send(new MonitorList(monitors.Select(m => m.ToDescriptor()).ToList(), selected));
                        }
                    }
                    firstLoop = false;

                    if (monitors.Count == 0)
                    {
                        _wake.WaitOne(500);
                        continue;
                    }

                    // 4. Capture source. On the GDI fallback DXGI is probed when due; GDI keeps the picture
                    //    coming until DXGI actually works, so a PC without DXGI never stalls
                    if (source is GdiCaptureSource && onGdiFallback && !_forceGdi && dxgiPolicy.CanUseDxgi(DateTime.UtcNow)
                        && TryCreateDxgi(monitors[selected], dxgiPolicy) is { } probed)
                    {
                        DisposeSource(ref source);
                        source = probed;
                        onGdiFallback = false;
                        if (SeedFromGdi(probed.Monitor, raw)) probed.MarkSeeded();
                    }
                    if (source == null)
                    {
                        var monitor = monitors[selected];
                        source = CreateSource(monitor, dxgiPolicy, out onGdiFallback);
                        if (source == null)
                        {
                            _wake.WaitOne(500);
                            continue;
                        }
                        CurrentMonitor = monitor;
                        int size = monitor.Width * monitor.Height * 4;
                        if (raw.Length != size) raw = new byte[size];

                        // DXGI reports only changes: a still screen (sign-in screen, idle desktop) would send
                        // nothing at all. Start from a GDI snapshot so the viewer sees the screen right away.
                        if (source is DxgiCaptureSource dxgi && SeedFromGdi(monitor, raw))
                        {
                            dxgi.MarkSeeded();
                            hasImage = true;
                        }
                    }

                    var settings = QualitySettings.For(_quality);
                    int interval = 1000 / settings.MaxFps;

                    // Pace before capturing so the picture we send is as fresh as possible
                    if (_inputSeen)
                    {
                        _inputSeen = false;
                        unchangedGdiFrames = 0;
                    }
                    bool gdiIdle = unchangedGdiFrames >= GdiIdleAfterFrames && source is GdiCaptureSource;
                    WaitForNextFrame(frameClock, interval, gdiIdle ? Math.Max(interval, GdiIdleIntervalMs) : interval);

                    CaptureStatus status;
                    try
                    {
                        status = source.Capture(raw, timeoutMs: Math.Max(interval, 15));
                        if (source is DxgiCaptureSource) dxgiPolicy.Captured(DateTime.UtcNow);
                    }
                    catch (CaptureLostException ex)
                    {
                        _log.Warn($"Capture lost ({source.GetType().Name}): {ex.Message}");
                        // Routine (mode change, full-screen app, desktop switch): DXGI is recreated right away;
                        // if it keeps getting lost, GDI fills in between growing retries
                        if (source is DxgiCaptureSource && dxgiPolicy.RecordFailure(DateTime.UtcNow) is { } wait && wait > TimeSpan.Zero)
                            _log.Warn($"DXGI keeps failing, GDI for the next {wait.TotalSeconds:0} s");
                        DisposeSource(ref source);
                        hasImage = false;
                        _keyFrame.Request();
                        _wake.WaitOne(100);
                        continue;
                    }

                    if (status == CaptureStatus.NewFrame) frameClock.Restart();
                    if (_cursor.Poll() is { } cursor) _sink.Send(cursor);

                    if (status == CaptureStatus.NewFrame) hasImage = true;
                    if (!hasImage || (status == CaptureStatus.NoChange && !_keyFrame.IsRequested)) continue;

                    // 5. Scale, diff, encode, send
                    var monitorInfo = source.Monitor;
                    byte[] frame = raw;
                    int width = monitorInfo.Width, height = monitorInfo.Height, stride = width * 4;
                    if (settings.ScaleDivisor == 2)
                    {
                        int scaledSize = (width / 2) * (height / 2) * 4;
                        if (scaled.Length != scaledSize) scaled = new byte[scaledSize];
                        ImageScaler.HalfSize(raw, width, height, stride, scaled, out width, out height, out stride);
                        frame = scaled;
                    }

                    bool keyFrame = _keyFrame.Consume();
                    IReadOnlyList<RectI> rects = keyFrame || previous.Length != frame.Length
                        ? new[] { new RectI(0, 0, width, height) }
                        : _differ.Diff(previous, frame, width, height, stride);

                    if (previous.Length != frame.Length) previous = new byte[frame.Length];
                    Buffer.BlockCopy(frame, 0, previous, 0, frame.Length);
                    // Unchanged GDI frame: the next pass paces on the frame clock (slower once the screen stays still)
                    if (rects.Count == 0)
                    {
                        unchangedGdiFrames++;
                        continue;
                    }
                    unchangedGdiFrames = 0;

                    if (_codec == TileCodec.H264 && !_h264Unavailable
                        && TryEncodeH264(frame, width, height, stride, settings, keyFrame, out var h264Tile, out bool isKey))
                    {
                        long h264Id = Interlocked.Increment(ref _sentFrameId);
                        _sink.Send(new Frame(h264Id, width, height, isKey, new[] { h264Tile }));
                        continue;
                    }
                    if (_fullFrameAfterFallback)
                    {
                        _fullFrameAfterFallback = false;
                        // Just fell back from H.264: the viewer needs a complete JPEG picture
                        rects = new[] { new RectI(0, 0, width, height) };
                        keyFrame = true;
                    }

                    var tiles = new FrameTile[rects.Count];
                    int quality = settings.JpegQuality;
                    byte[] encodeSource = frame;
                    int encodeStride = stride;
                    Parallel.For(0, rects.Count, i =>
                    {
                        var r = rects[i];
                        tiles[i] = new FrameTile(r.X, r.Y, r.Width, r.Height, _encoder.Codec, _encoder.Encode(encodeSource, encodeStride, r, quality));
                    });

                    long id = Interlocked.Increment(ref _sentFrameId);
                    _sink.Send(new Frame(id, width, height, keyFrame, tiles));
                }
                catch (Exception ex) when (!_stopping && ex is not OutOfMemoryException)
                {
                    // Never leave the viewer with a frozen picture: start over from a clean state
                    var delay = backoff.Next(DateTime.UtcNow);
                    _log.Error($"Screen streamer failed, restarting capture in {delay.TotalMilliseconds:0} ms", ex);
                    DisposeSource(ref source);
                    hasImage = false;
                    previous = Array.Empty<byte>();
                    _h264?.Dispose();
                    _h264 = null;
                    _keyFrame.Request();
                    SleepUnlessStopping(delay);
                }
            }
        }
        catch (Exception ex)
        {
            _log.Error("Screen streamer stopped", ex);
        }
        finally
        {
            DisposeSource(ref source);
            _h264?.Dispose();
            _h264 = null;
        }
    }

    /// <summary>
    /// Waits out the rest of the frame interval (<paramref name="idleInterval"/> while the GDI screen is still,
    /// back to <paramref name="interval"/> as soon as input arrives); a key-frame or monitor request cuts it short.
    /// </summary>
    private void WaitForNextFrame(Stopwatch frameClock, int interval, int idleInterval)
    {
        while (!_stopping)
        {
            int target = _inputSeen ? interval : idleInterval;
            int remaining = target - (int)frameClock.ElapsedMilliseconds;
            if (remaining <= 0 || _keyFrame.IsRequested || _requestedMonitor >= 0) return;
            _wake.WaitOne(remaining);
        }
    }

    private void SleepUnlessStopping(TimeSpan delay)
    {
        var elapsed = Stopwatch.StartNew();
        while (!_stopping && elapsed.Elapsed < delay) Thread.Sleep(50);
    }

    /// <summary>
    /// Encodes the whole frame. A new encoder (key frame) is made for a key-frame request or a size or
    /// quality change. Any failure switches this session to JPEG.
    /// </summary>
    private bool TryEncodeH264(byte[] frame, int width, int height, int stride, QualitySettings settings, bool keyFrame, out FrameTile tile, out bool isKey)
    {
        tile = null!;
        isKey = false;
        try
        {
            int bitrate = BitrateFor(width, height, settings);
            if (_h264 == null || keyFrame || _h264.Width != width || _h264.Height != height || _h264Bitrate != bitrate)
            {
                _h264?.Dispose();
                _h264 = null;
                _h264 = new H264Encoder(width, height, settings.MaxFps, bitrate);
                _h264Bitrate = bitrate;
                isKey = true;
            }

            tile = new FrameTile(0, 0, width, height, TileCodec.H264, _h264.Encode(frame, stride));
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Warn($"H.264 unavailable, using JPEG: {ex.Message}");
            _h264?.Dispose();
            _h264 = null;
            _h264Unavailable = true;
            _fullFrameAfterFallback = true;
            _sink.Send(new Status(AgentStatus.Notice, "원격 PC에서 H.264 압축을 사용할 수 없어 JPEG로 전송합니다."));
            return false;
        }
    }

    private int _h264Bitrate;

    private DxgiCaptureSource? TryCreateDxgi(MonitorInfo monitor, DxgiFailurePolicy policy)
    {
        try
        {
            var source = new DxgiCaptureSource(monitor);
            policy.Started(DateTime.UtcNow);
            return source;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var wait = policy.RecordFailure(DateTime.UtcNow);
            _log.Warn($"DXGI capture unavailable ({ex.Message}); GDI meanwhile, DXGI again in {wait.TotalSeconds:0} s");
            return null;
        }
    }

    /// <summary>Bits per pixel per frame by preset, within sane bounds.</summary>
    private static int BitrateFor(int width, int height, QualitySettings settings)
    {
        double bitsPerPixel = settings.JpegQuality >= 85 ? 0.10 : settings.JpegQuality >= 70 ? 0.07 : 0.05;
        double bitrate = width * (double)height * settings.MaxFps * bitsPerPixel;
        return (int)Math.Clamp(bitrate, 300_000, 20_000_000);
    }

    /// <summary>
    /// DXGI when the policy allows and it can be created; GDI otherwise, with <paramref name="gdiFallback"/>
    /// telling the loop to probe DXGI again later. Null only when GDI fails too.
    /// </summary>
    private ICaptureSource? CreateSource(MonitorInfo monitor, DxgiFailurePolicy policy, out bool gdiFallback)
    {
        gdiFallback = false;
        if (!_forceGdi && policy.CanUseDxgi(DateTime.UtcNow) && TryCreateDxgi(monitor, policy) is { } dxgi) return dxgi;

        gdiFallback = true;
        try
        {
            return new GdiCaptureSource(monitor);
        }
        catch (Exception ex)
        {
            _log.Error("GDI capture unavailable", ex);
            return null;
        }
    }

    private bool SeedFromGdi(MonitorInfo monitor, byte[] buffer)
    {
        try
        {
            using var gdi = new GdiCaptureSource(monitor);
            gdi.Capture(buffer, 0);
            return true;
        }
        catch (CaptureLostException ex)
        {
            _log.Warn($"Could not take the first screen image with GDI: {ex.Message}");
            return false;
        }
    }

    private static void DisposeSource(ref ICaptureSource? source)
    {
        try { source?.Dispose(); } catch { }
        source = null;
    }
}
