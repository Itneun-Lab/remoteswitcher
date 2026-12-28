using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace RemoteSwitcher.Agent.Helper.Capture;

/// <summary>
/// DXGI Desktop Duplication: GPU copy of the output, and AcquireNextFrame tells us when nothing changed.
/// Throws <see cref="CaptureLostException"/> on mode changes, desktop switches or unsupported setups.
/// </summary>
public sealed class DxgiCaptureSource : ICaptureSource
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDXGIOutputDuplication _duplication;
    private readonly ID3D11Texture2D _staging;
    private bool _hasFrame;

    public DxgiCaptureSource(MonitorInfo monitor)
    {
        Monitor = monitor;
        IDXGIFactory1? factory = null;
        IDXGIAdapter1? adapter = null;
        IDXGIOutput? output = null;
        try
        {
            factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            (adapter, output) = FindOutput(factory, monitor.DeviceName)
                ?? throw new CaptureLostException($"No DXGI output for {monitor.DeviceName}.");

            if (output.Description.Rotation is not (ModeRotation.Identity or ModeRotation.Unspecified))
                throw new CaptureLostException("Rotated outputs are captured with GDI.");

            var result = D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 },
                out ID3D11Device? device, out ID3D11DeviceContext? context);
            if (result.Failure || device == null || context == null)
                throw new CaptureLostException($"D3D11CreateDevice failed ({result.Code:X8}).");
            _device = device;
            _context = context;

            using var output1 = output.QueryInterface<IDXGIOutput1>();
            _duplication = output1.DuplicateOutput(_device);

            _staging = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)monitor.Width,
                Height = (uint)monitor.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                CPUAccessFlags = CpuAccessFlags.Read,
                BindFlags = BindFlags.None,
            });
        }
        catch (Exception ex) when (ex is SharpGenException or COMException)
        {
            DisposeCore();
            throw new CaptureLostException($"DXGI duplication unavailable: {ex.Message}", ex);
        }
        catch
        {
            DisposeCore();
            throw;
        }
        finally
        {
            output?.Dispose();
            adapter?.Dispose();
            factory?.Dispose();
        }
    }

    public MonitorInfo Monitor { get; }

    /// <summary>
    /// The caller already has the current image (a GDI snapshot): from now on only real screen updates
    /// count. Without it, a first frame that is only a pointer move is taken as the image, and on the
    /// sign-in screen that surface is black.
    /// </summary>
    public void MarkSeeded() => _hasFrame = true;

    public CaptureStatus Capture(byte[] buffer, int timeoutMs)
    {
        Result result;
        IDXGIResource? resource = null;
        try
        {
            result = _duplication.AcquireNextFrame((uint)Math.Max(0, timeoutMs), out OutduplFrameInfo info, out resource);
            if (result.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code)
            {
                return CaptureStatus.NoChange;
            }
            if (result.Failure)
            {
                throw new CaptureLostException($"AcquireNextFrame failed ({result.Code:X8}).");
            }

            try
            {
                // Pointer-only updates do not change the image; the first frame always has an image
                if (info.LastPresentTime == 0 && _hasFrame) return CaptureStatus.NoChange;

                using (var texture = resource!.QueryInterface<ID3D11Texture2D>())
                {
                    _context.CopyResource(_staging, texture);
                }

                var mapped = _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    int rowBytes = Monitor.Width * 4;
                    for (int y = 0; y < Monitor.Height; y++)
                    {
                        Marshal.Copy(mapped.DataPointer + (nint)(y * (long)mapped.RowPitch), buffer, y * rowBytes, rowBytes);
                    }
                }
                finally
                {
                    _context.Unmap(_staging, 0);
                }

                _hasFrame = true;
                return CaptureStatus.NewFrame;
            }
            finally
            {
                _duplication.ReleaseFrame();
            }
        }
        catch (SharpGenException ex)
        {
            throw new CaptureLostException($"DXGI capture lost: {ex.Message}", ex);
        }
        finally
        {
            resource?.Dispose();
        }
    }

    public void Dispose() => DisposeCore();

    private void DisposeCore()
    {
        _staging?.Dispose();
        _duplication?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
    }

    private static (IDXGIAdapter1, IDXGIOutput)? FindOutput(IDXGIFactory1 factory, string deviceName)
    {
        for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1 adapter).Success; a++)
        {
            for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput output).Success; o++)
            {
                if (string.Equals(output.Description.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
                {
                    return (adapter, output);
                }
                output.Dispose();
            }
            adapter.Dispose();
        }
        return null;
    }
}
