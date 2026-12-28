using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace RemoteSwitcher.Protocol.Screen;

/// <summary>Media Foundation plumbing shared by the H.264 encoder and decoder.</summary>
internal static class MediaFoundationRuntime
{
    private static readonly object Lock = new();
    private static bool _started;

    public static readonly Guid CLSID_MSH264EncoderMFT = new("6CA50344-051A-4DED-9779-A43305165E35");
    public static readonly Guid CLSID_MSH264DecoderMFT = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
    private static readonly Guid IID_IMFTransform = new("BF94C121-5B05-4E6F-8000-BA598961414D");

    public static readonly Guid SubtypeH264 = FourCC("H264");
    public static readonly Guid SubtypeNV12 = FourCC("NV12");

    /// <summary>MF_LOW_LATENCY / CODECAPI_AVLowLatencyMode: no frame reordering or look-ahead.</summary>
    public static readonly Guid LowLatency = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");
    public static readonly Guid MpegSequenceHeader = new("3C036DE7-3AD0-4C9E-9216-EE6D6AC21CB3");

    public const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    public const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);

    public static void EnsureStarted()
    {
        lock (Lock)
        {
            if (_started) return;
            CoInitializeEx(IntPtr.Zero, 0); // MTA; already-initialized results are fine
            MediaFactory.MFStartup(true).CheckError(); // lite: no network sources
            _started = true;
        }
    }

    public static IMFTransform Create(Guid clsid)
    {
        EnsureStarted();
        CoInitializeEx(IntPtr.Zero, 0);
        Guid iid = IID_IMFTransform;
        int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1 /* CLSCTX_INPROC_SERVER */, ref iid, out IntPtr pointer);
        if (hr < 0) throw new COMException("The Media Foundation H.264 codec is not available on this PC.", hr);
        return new IMFTransform(pointer);
    }

    public static ulong Pack(int high, int low) => ((ulong)(uint)high << 32) | (uint)low;

    public static (int High, int Low) Unpack(ulong value) => ((int)(value >> 32), (int)(value & 0xFFFFFFFF));

    public static IMFSample CreateSample(int capacity, out IMFMediaBuffer buffer)
    {
        var sample = MediaFactory.MFCreateSample();
        buffer = MediaFactory.MFCreateMemoryBuffer(Math.Max(1, capacity));
        sample.AddBuffer(buffer);
        return sample;
    }

    /// <summary>
    /// An empty sample for ProcessOutput. Only the sample keeps its buffer: the buffer wrapper from
    /// MFCreateMemoryBuffer holds a reference of its own, and leaving it undisposed leaked one whole
    /// frame of native memory per call (gigabytes within an hour of a live session).
    /// </summary>
    public static IMFSample CreateOutputSample(int capacity)
    {
        var sample = CreateSample(capacity, out var buffer);
        buffer.Dispose();
        return sample;
    }

    /// <summary>
    /// Releases what one ProcessOutput call left us. The returned sample is a new managed wrapper even when
    /// it is the very sample we supplied: releasing both would free that sample twice and corrupt the
    /// codec (the decoder then drops pictures or keeps showing stale ones). Compare native pointers.
    /// </summary>
    public static void ReleaseOutput(ref OutputDataBuffer dataBuffer, IMFSample? supplied)
    {
        var returned = dataBuffer.Sample;
        if (returned != null && (supplied == null || returned.NativePointer != supplied.NativePointer)) returned.Dispose();
        supplied?.Dispose();
        dataBuffer.Events?.Dispose();
    }

    public static byte[] ReadSample(IMFSample sample)
    {
        using var buffer = sample.ConvertToContiguousBuffer();
        buffer.Lock(out IntPtr data, out _, out int length);
        try
        {
            var bytes = new byte[length];
            Marshal.Copy(data, bytes, 0, length);
            return bytes;
        }
        finally
        {
            buffer.Unlock();
        }
    }

    /// <summary>Appends a sample's bytes to <paramref name="destination"/> without a temporary array.</summary>
    public static void AppendSample(IMFSample sample, MemoryStream destination)
    {
        using var buffer = sample.ConvertToContiguousBuffer();
        buffer.Lock(out IntPtr data, out _, out int length);
        try
        {
            int start = (int)destination.Length;
            destination.SetLength(start + length);
            Marshal.Copy(data, destination.GetBuffer(), start, length);
        }
        finally
        {
            buffer.Unlock();
        }
    }

    private static Guid FourCC(string code)
    {
        uint value = (uint)(code[0] | code[1] << 8 | code[2] << 16 | code[3] << 24);
        return new Guid(value, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context, ref Guid iid, out IntPtr pointer);
}

[ComImport, Guid("901DB4C7-31CE-41A2-85DC-8FA0BF41B8DA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICodecAPI
{
    [PreserveSig] int IsSupported(ref Guid api);
    [PreserveSig] int IsModifiable(ref Guid api);
    [PreserveSig] int GetParameterRange(ref Guid api, IntPtr min, IntPtr max, IntPtr step);
    [PreserveSig] int GetParameterValues(ref Guid api, IntPtr values, IntPtr count);
    [PreserveSig] int GetDefaultValue(ref Guid api, IntPtr value);
    [PreserveSig] int GetValue(ref Guid api, IntPtr value);
    [PreserveSig] int SetValue(ref Guid api, ref object value);
}

/// <summary>
/// BT.601 limited-range conversion between 32-bit BGRA and NV12. Encoder and decoder use the same
/// matrix, so colours survive the round trip.
/// </summary>
public static class Nv12
{
    public static unsafe void FromBgra(ReadOnlySpan<byte> bgra, int width, int height, int stride, byte* nv12, int paddedWidth, int paddedHeight)
    {
        fixed (byte* src = bgra)
        {
            byte* yPlane = nv12;
            byte* uvPlane = nv12 + paddedWidth * paddedHeight;
            for (int y = 0; y < paddedHeight; y++)
            {
                byte* row = src + Math.Min(y, height - 1) * stride;
                byte* yRow = yPlane + y * paddedWidth;
                for (int x = 0; x < paddedWidth; x++)
                {
                    byte* p = row + Math.Min(x, width - 1) * 4;
                    yRow[x] = (byte)(((66 * p[2] + 129 * p[1] + 25 * p[0] + 128) >> 8) + 16);
                }
            }

            for (int y = 0; y < paddedHeight / 2; y++)
            {
                byte* row0 = src + Math.Min(y * 2, height - 1) * stride;
                byte* row1 = src + Math.Min(y * 2 + 1, height - 1) * stride;
                byte* uvRow = uvPlane + y * paddedWidth;
                for (int x = 0; x < paddedWidth / 2; x++)
                {
                    int x0 = Math.Min(x * 2, width - 1) * 4, x1 = Math.Min(x * 2 + 1, width - 1) * 4;
                    int b = row0[x0] + row0[x1] + row1[x0] + row1[x1];
                    int g = row0[x0 + 1] + row0[x1 + 1] + row1[x0 + 1] + row1[x1 + 1];
                    int r = row0[x0 + 2] + row0[x1 + 2] + row1[x0 + 2] + row1[x1 + 2];
                    uvRow[x * 2] = (byte)(((-38 * r - 74 * g + 112 * b + 512) >> 10) + 128);
                    uvRow[x * 2 + 1] = (byte)(((112 * r - 94 * g - 18 * b + 512) >> 10) + 128);
                }
            }
        }
    }

    public static unsafe void ToBgra(byte* nv12, int stride, int planeHeight, byte[] bgra, int width, int height)
    {
        byte* yPlane = nv12;
        byte* uvPlane = nv12 + stride * planeHeight;
        fixed (byte* dst = bgra)
        {
            for (int y = 0; y < height; y++)
            {
                byte* yRow = yPlane + y * stride;
                byte* uvRow = uvPlane + (y / 2) * stride;
                byte* outRow = dst + y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int c = 298 * (yRow[x] - 16);
                    int d = uvRow[x & ~1] - 128;
                    int e = uvRow[(x & ~1) + 1] - 128;
                    byte* o = outRow + x * 4;
                    o[0] = Clamp((c + 516 * d + 128) >> 8);
                    o[1] = Clamp((c - 100 * d - 208 * e + 128) >> 8);
                    o[2] = Clamp((c + 409 * e + 128) >> 8);
                    o[3] = 255;
                }
            }
        }
    }

    private static byte Clamp(int value) => (byte)(value < 0 ? 0 : value > 255 ? 255 : value);
}

/// <summary>
/// Microsoft's software H.264 encoder in low-latency baseline mode: every input frame yields its output
/// right away (no B-frames, no look-ahead). Create a new instance to start with a key frame.
/// Not available on every Windows edition: construction throws, callers fall back to JPEG.
/// </summary>
public sealed class H264Encoder : IDisposable
{
    private static readonly Guid AVEncCommonRateControlMode = new("1C0608E9-370C-4710-8A58-CB6181C42423");
    private static readonly Guid AVEncCommonMeanBitRate = new("F7222374-2144-4815-B550-A37F8E12EE52");

    private readonly IMFTransform _transform;
    private readonly int _fps;
    private long _frameIndex;
    private readonly MemoryStream _encoded = new();
    private readonly int _inputSize;
    private IMFSample? _inputSample;
    private IMFMediaBuffer? _inputBuffer;
    private byte[]? _sequenceHeader;
    private bool _sentFirst;

    public H264Encoder(int width, int height, int fps, int bitrate)
    {
        Width = width;
        Height = height;
        PaddedWidth = (width + 1) & ~1;
        PaddedHeight = (height + 1) & ~1;
        _fps = Math.Max(1, fps);
        _inputSize = PaddedWidth * PaddedHeight * 3 / 2;

        _transform = MediaFoundationRuntime.Create(MediaFoundationRuntime.CLSID_MSH264EncoderMFT);
        try
        {
            ConfigureLowLatency(bitrate);

            using (var output = MediaFactory.MFCreateMediaType())
            {
                output.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                output.Set(MediaTypeAttributeKeys.Subtype, MediaFoundationRuntime.SubtypeH264);
                output.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)bitrate);
                output.Set(MediaTypeAttributeKeys.FrameSize, MediaFoundationRuntime.Pack(PaddedWidth, PaddedHeight));
                output.Set(MediaTypeAttributeKeys.FrameRate, MediaFoundationRuntime.Pack(_fps, 1));
                output.Set(MediaTypeAttributeKeys.PixelAspectRatio, MediaFoundationRuntime.Pack(1, 1));
                output.Set(MediaTypeAttributeKeys.InterlaceMode, 2u /* progressive */);
                output.Set(MediaTypeAttributeKeys.Mpeg2Profile, 66u /* baseline: no B-frames */);
                _transform.SetOutputType(0, output, 0);
            }

            using (var input = MediaFactory.MFCreateMediaType())
            {
                input.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                input.Set(MediaTypeAttributeKeys.Subtype, MediaFoundationRuntime.SubtypeNV12);
                input.Set(MediaTypeAttributeKeys.FrameSize, MediaFoundationRuntime.Pack(PaddedWidth, PaddedHeight));
                input.Set(MediaTypeAttributeKeys.FrameRate, MediaFoundationRuntime.Pack(_fps, 1));
                input.Set(MediaTypeAttributeKeys.PixelAspectRatio, MediaFoundationRuntime.Pack(1, 1));
                input.Set(MediaTypeAttributeKeys.InterlaceMode, 2u);
                _transform.SetInputType(0, input, 0);
            }

            try
            {
                using var current = _transform.GetOutputCurrentType(0);
                var header = current.GetBlob(MediaFoundationRuntime.MpegSequenceHeader);
                if (header.Length > 0) _sequenceHeader = header;
            }
            catch (SharpGenException) { }

            _transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
        }
        catch
        {
            _transform.Dispose();
            throw;
        }
    }

    public int Width { get; }
    public int Height { get; }
    public int PaddedWidth { get; }
    public int PaddedHeight { get; }

    /// <summary>True when an encoder can be created on this PC.</summary>
    public static bool IsAvailable()
    {
        try
        {
            using var probe = new H264Encoder(64, 64, 10, 500_000);
            return probe.Encode(new byte[64 * 64 * 4], 256) is { Length: > 0 };
        }
        catch (Exception ex) when (ex is COMException or SharpGenException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Encodes one BGRA frame; the result is an Annex-B access unit (the first one is a key frame).</summary>
    /// <exception cref="InvalidOperationException">The encoder held the frame back or failed.</exception>
    public unsafe byte[] Encode(ReadOnlySpan<byte> bgra, int stride)
    {
        int size = _inputSize;
        // One input sample and buffer for the encoder's life; each wrapper is disposed once, in Dispose
        if (_inputSample == null)
        {
            _inputSample = MediaFoundationRuntime.CreateSample(size, out var created);
            _inputBuffer = created;
        }
        var sample = _inputSample;
        var buffer = _inputBuffer!;
        buffer.Lock(out IntPtr data, out _, out _);
        try
        {
            Nv12.FromBgra(bgra, Width, Height, stride, (byte*)data, PaddedWidth, PaddedHeight);
        }
        finally
        {
            buffer.Unlock();
        }
        buffer.CurrentLength = size;

        long duration = 10_000_000L / _fps;
        sample.SampleTime = _frameIndex * duration;
        sample.SampleDuration = duration;
        _frameIndex++;

        _transform.ProcessInput(0, sample, 0);

        _encoded.SetLength(0);
        while (true)
        {
            var info = _transform.GetOutputStreamInfo(0);
            bool providesSamples = (info.Flags & (int)OutputStreamInfoFlags.OutputStreamProvidesSamples) != 0;
            IMFSample? outSample = providesSamples ? null : MediaFoundationRuntime.CreateOutputSample(Math.Max(info.Size, size));
            var dataBuffer = new OutputDataBuffer { StreamID = 0, Sample = outSample! };
            Result result = _transform.ProcessOutput(ProcessOutputFlags.None, 1, ref dataBuffer, out _);
            try
            {
                if (result.Code == MediaFoundationRuntime.MF_E_TRANSFORM_NEED_MORE_INPUT) break;
                result.CheckError();
                var produced = dataBuffer.Sample;
                if (produced != null) MediaFoundationRuntime.AppendSample(produced, _encoded);
            }
            finally
            {
                MediaFoundationRuntime.ReleaseOutput(ref dataBuffer, outSample);
            }
        }

        if (_encoded.Length == 0) throw new InvalidOperationException("The H.264 encoder did not return the frame (not low latency).");

        byte[] encoded = _encoded.ToArray();
        if (!_sentFirst)
        {
            _sentFirst = true;
            // Make the key frame self-contained: SPS/PPS in front when the encoder keeps them in the media type
            if (_sequenceHeader != null && !ContainsNal(encoded, 7)) encoded = _sequenceHeader.Concat(encoded).ToArray();
        }
        return encoded;
    }

    public void Dispose()
    {
        try { _transform.ProcessMessage(TMessageType.MessageNotifyEndStreaming, UIntPtr.Zero); } catch (SharpGenException) { }
        _transform.Dispose();
        _inputBuffer?.Dispose();
        _inputBuffer = null;
        _inputSample?.Dispose();
        _inputSample = null;
        _encoded.Dispose();
    }

    private void ConfigureLowLatency(int bitrate)
    {
        try
        {
            var api = (ICodecAPI)Marshal.GetObjectForIUnknown(_transform.NativePointer);
            try
            {
                Guid key = MediaFoundationRuntime.LowLatency;
                object on = true;
                api.SetValue(ref key, ref on);
                key = AVEncCommonRateControlMode;
                object cbr = 0u; // eAVEncCommonRateControlMode_CBR: steady size per frame
                api.SetValue(ref key, ref cbr);
                key = AVEncCommonMeanBitRate;
                object rate = (uint)bitrate;
                api.SetValue(ref key, ref rate);
            }
            finally
            {
                Marshal.ReleaseComObject(api);
            }
        }
        catch (Exception ex) when (ex is InvalidCastException or COMException) { }
    }

    internal static bool ContainsNal(byte[] data, int nalType)
    {
        for (int i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1 && (data[i + 3] & 0x1F) == nalType) return true;
        }
        return false;
    }
}

/// <summary>Microsoft's H.264 decoder in low-latency mode, producing BGRA frames.</summary>
public sealed class H264Decoder : IDisposable
{
    private readonly IMFTransform _transform;
    private int _outputWidth, _outputHeight, _outputStride;

    public H264Decoder()
    {
        _transform = MediaFoundationRuntime.Create(MediaFoundationRuntime.CLSID_MSH264DecoderMFT);
        try
        {
            try
            {
                using var attributes = _transform.Attributes; // a new wrapper (one COM reference) per get
                attributes.Set(MediaFoundationRuntime.LowLatency, 1u);
            }
            catch (SharpGenException) { }

            using (var input = MediaFactory.MFCreateMediaType())
            {
                input.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                input.Set(MediaTypeAttributeKeys.Subtype, MediaFoundationRuntime.SubtypeH264);
                _transform.SetInputType(0, input, 0);
            }
            SelectNv12Output();
            _transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
        }
        catch
        {
            _transform.Dispose();
            throw;
        }
    }

    /// <summary>Decodes one access unit into a <paramref name="width"/>×<paramref name="height"/> BGRA image, or null when no picture came out.</summary>
    public byte[]? Decode(byte[] data, int width, int height)
    {
        var bgra = new byte[width * height * 4];
        return DecodeInto(data, width, height, bgra) ? bgra : null;
    }

    /// <summary>
    /// Decodes one access unit into <paramref name="destination"/> (at least width×height×4 bytes, rows of
    /// width×4), so a caller can reuse one buffer per picture size. False when no picture came out.
    /// </summary>
    public unsafe bool DecodeInto(byte[] data, int width, int height, byte[] destination)
    {
        if (destination.Length < width * height * 4) throw new ArgumentException("The destination is smaller than the picture.", nameof(destination));
        using (var sample = MediaFoundationRuntime.CreateSample(data.Length, out var buffer))
        using (buffer)
        {
            buffer.Lock(out IntPtr pointer, out _, out _);
            try { Marshal.Copy(data, 0, pointer, data.Length); }
            finally { buffer.Unlock(); }
            buffer.CurrentLength = data.Length;
            _transform.ProcessInput(0, sample, 0);
        }

        bool picture = false;
        for (int guard = 0; guard < 8; guard++)
        {
            var info = _transform.GetOutputStreamInfo(0);
            bool providesSamples = (info.Flags & (int)OutputStreamInfoFlags.OutputStreamProvidesSamples) != 0;
            int capacity = Math.Max(info.Size, _outputStride * _outputHeight * 3 / 2);
            IMFSample? outSample = providesSamples ? null : MediaFoundationRuntime.CreateOutputSample(Math.Max(capacity, 1));
            var dataBuffer = new OutputDataBuffer { StreamID = 0, Sample = outSample! };
            Result result = _transform.ProcessOutput(ProcessOutputFlags.None, 1, ref dataBuffer, out _);
            try
            {
                if (result.Code == MediaFoundationRuntime.MF_E_TRANSFORM_NEED_MORE_INPUT) break;
                if (result.Code == MediaFoundationRuntime.MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    SelectNv12Output();
                    continue;
                }
                result.CheckError();

                var produced = dataBuffer.Sample;
                if (produced == null) continue;
                using var contiguous = produced.ConvertToContiguousBuffer();
                contiguous.Lock(out IntPtr nv12, out _, out _);
                try
                {
                    int w = Math.Min(width, _outputWidth), h = Math.Min(height, _outputHeight);
                    if (w == width && h == height)
                    {
                        Nv12.ToBgra((byte*)nv12, _outputStride, _outputHeight, destination, width, height);
                        picture = true;
                    }
                }
                finally
                {
                    contiguous.Unlock();
                }
            }
            finally
            {
                MediaFoundationRuntime.ReleaseOutput(ref dataBuffer, outSample);
            }
        }
        return picture;
    }

    public void Dispose()
    {
        try { _transform.ProcessMessage(TMessageType.MessageNotifyEndStreaming, UIntPtr.Zero); } catch (SharpGenException) { }
        _transform.Dispose();
    }

    private void SelectNv12Output()
    {
        for (int i = 0; ; i++)
        {
            IMFMediaType type;
            try { type = _transform.GetOutputAvailableType(0, i); }
            catch (SharpGenException) { throw new InvalidOperationException("The H.264 decoder offers no NV12 output."); }

            using (type)
            {
                if (type.GetGUID(MediaTypeAttributeKeys.Subtype) != MediaFoundationRuntime.SubtypeNV12) continue;
                _transform.SetOutputType(0, type, 0);
                (_outputWidth, _outputHeight) = MediaFoundationRuntime.Unpack(type.GetUInt64(MediaTypeAttributeKeys.FrameSize));
                int stride = 0;
                try { stride = (int)type.GetUInt32(MediaTypeAttributeKeys.DefaultStride); } catch (SharpGenException) { }
                _outputStride = stride > 0 ? stride : _outputWidth;
                return;
            }
        }
    }
}
