using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinRT;

namespace ComputerUseServer;

/// <summary>
/// Native Windows.Graphics.Capture (WGC) window frame grabber.
/// Captures DirectX/Vulkan/OpenGL games, Chromium/Electron, WinUI 3, UWP, and Win32
/// windows even while occluded, without stealing focus or showing capture borders (Win11+).
/// </summary>
public sealed class WgcCapture : IDisposable
{
    private const uint D3D_DRIVER_TYPE_HARDWARE = 1;
    private const uint D3D_DRIVER_TYPE_WARP = 5;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;

    private const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
    private const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);
    private static readonly TimeSpan InitRetryCooldown = TimeSpan.FromSeconds(5);

    private static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IID_IGraphicsCaptureItem = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");
    private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        uint driverType,
        IntPtr software,
        uint flags,
        IntPtr pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out IntPtr ppDevice,
        out uint pFeatureLevel,
        out IntPtr ppImmediateContext);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(
        IntPtr dxgiDevice,
        out IntPtr graphicsDevice);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [ComImport]
    [Guid("3628e81b-3cac-4c60-b7f4-23ce0e0c3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(IntPtr window, [In] ref Guid iid, out IntPtr result);

        [PreserveSig]
        int CreateForMonitor(IntPtr monitor, [In] ref Guid iid, out IntPtr result);
    }

    private readonly object _initLock = new();
    private IDirect3DDevice? _winrtDevice;
    private IntPtr _d3dDevicePtr;
    private IntPtr _d3dContextPtr;
    private DateTime _lastInitFailureUtc = DateTime.MinValue;

    public bool IsSupported => GraphicsCaptureSession.IsSupported();
    public string? LastError { get; private set; }

    public bool TryWarmUpDevice(out string? error)
    {
        var dev = EnsureDevice();
        error = LastError;
        return dev != null;
    }

    private void ReleaseDeviceResourcesLocked()
    {
        try { _winrtDevice?.Dispose(); } catch { }
        _winrtDevice = null;
        if (_d3dContextPtr != IntPtr.Zero)
        {
            Marshal.Release(_d3dContextPtr);
            _d3dContextPtr = IntPtr.Zero;
        }
        if (_d3dDevicePtr != IntPtr.Zero)
        {
            Marshal.Release(_d3dDevicePtr);
            _d3dDevicePtr = IntPtr.Zero;
        }
    }

    private void InvalidateDevice()
    {
        lock (_initLock)
        {
            ReleaseDeviceResourcesLocked();
            _lastInitFailureUtc = DateTime.MinValue;
        }
    }

    private IDirect3DDevice? EnsureDevice()
    {
        if (_winrtDevice != null) return _winrtDevice;
        lock (_initLock)
        {
            if (_winrtDevice != null) return _winrtDevice;
            if (_lastInitFailureUtc != DateTime.MinValue &&
                DateTime.UtcNow - _lastInitFailureUtc < InitRetryCooldown)
            {
                return null;
            }

            try
            {
                if (!GraphicsCaptureSession.IsSupported())
                {
                    LastError = "GraphicsCaptureSession.IsSupported() returned false.";
                    _lastInitFailureUtc = DateTime.UtcNow;
                    return null;
                }

                int hr = D3D11CreateDevice(
                    IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero,
                    D3D11_CREATE_DEVICE_BGRA_SUPPORT, IntPtr.Zero, 0, D3D11_SDK_VERSION,
                    out _d3dDevicePtr, out _, out _d3dContextPtr);

                if (hr != 0 || _d3dDevicePtr == IntPtr.Zero)
                {
                    hr = D3D11CreateDevice(
                        IntPtr.Zero, D3D_DRIVER_TYPE_WARP, IntPtr.Zero,
                        D3D11_CREATE_DEVICE_BGRA_SUPPORT, IntPtr.Zero, 0, D3D11_SDK_VERSION,
                        out _d3dDevicePtr, out _, out _d3dContextPtr);
                }

                if (hr != 0 || _d3dDevicePtr == IntPtr.Zero)
                {
                    LastError = $"D3D11CreateDevice failed (hr=0x{hr:X8}).";
                    ReleaseDeviceResourcesLocked();
                    _lastInitFailureUtc = DateTime.UtcNow;
                    return null;
                }

                Guid iidDxgi = IID_IDXGIDevice;
                hr = Marshal.QueryInterface(_d3dDevicePtr, in iidDxgi, out IntPtr dxgiDevice);
                if (hr != 0 || dxgiDevice == IntPtr.Zero)
                {
                    LastError = $"QueryInterface(IDXGIDevice) failed (hr=0x{hr:X8}).";
                    ReleaseDeviceResourcesLocked();
                    _lastInitFailureUtc = DateTime.UtcNow;
                    return null;
                }

                try
                {
                    hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out IntPtr inspectable);
                    if (hr != 0 || inspectable == IntPtr.Zero)
                    {
                        LastError = $"CreateDirect3D11DeviceFromDXGIDevice failed (hr=0x{hr:X8}).";
                        ReleaseDeviceResourcesLocked();
                        _lastInitFailureUtc = DateTime.UtcNow;
                        return null;
                    }
                    try
                    {
                        _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
                        LastError = null;
                        _lastInitFailureUtc = DateTime.MinValue;
                    }
                    finally
                    {
                        Marshal.Release(inspectable);
                    }
                }
                finally
                {
                    Marshal.Release(dxgiDevice);
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                ReleaseDeviceResourcesLocked();
                _lastInitFailureUtc = DateTime.UtcNow;
            }
            return _winrtDevice;
        }
    }

    private GraphicsCaptureItem? CreateItemForWindow(IntPtr hwnd)
    {
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        IntPtr hstr = IntPtr.Zero;
        IntPtr factoryPtr = IntPtr.Zero;
        try
        {
            int hrStr = WindowsCreateString(className, className.Length, out hstr);
            if (hrStr != 0)
            {
                LastError = $"WindowsCreateString failed (hr=0x{hrStr:X8}).";
                return null;
            }

            Guid iidInterop = IID_IGraphicsCaptureItemInterop;
            int hrFactory = RoGetActivationFactory(hstr, ref iidInterop, out factoryPtr);
            if (hrFactory != 0 || factoryPtr == IntPtr.Zero)
            {
                LastError = $"RoGetActivationFactory failed (hr=0x{hrFactory:X8}).";
                return null;
            }

            var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factoryPtr);
            try
            {
                Guid iidItem = IID_IGraphicsCaptureItem;
                int hr = interop.CreateForWindow(hwnd, ref iidItem, out IntPtr itemAbi);
                if (hr != 0 || itemAbi == IntPtr.Zero)
                {
                    LastError = $"IGraphicsCaptureItemInterop.CreateForWindow failed (hr=0x{hr:X8}).";
                    return null;
                }
                try
                {
                    return MarshalInterface<GraphicsCaptureItem>.FromAbi(itemAbi);
                }
                finally
                {
                    Marshal.Release(itemAbi);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(interop);
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return null;
        }
        finally
        {
            if (factoryPtr != IntPtr.Zero) Marshal.Release(factoryPtr);
            if (hstr != IntPtr.Zero) WindowsDeleteString(hstr);
        }
    }

    public async Task<Bitmap?> TryCaptureWindowAsync(IntPtr hwnd, int timeoutMs = 850, CancellationToken ct = default)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var device = EnsureDevice();
            if (device == null) return null;

            var item = CreateItemForWindow(hwnd);
            if (item == null || item.Size.Width <= 0 || item.Size.Height <= 0)
                return null;

            Direct3D11CaptureFramePool? framePool = null;
            GraphicsCaptureSession? session = null;
            TypedEventHandler<Direct3D11CaptureFramePool, object>? handler = null;

            try
            {
                framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                    device,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    1,
                    item.Size);

                var tcs = new TaskCompletionSource<Direct3D11CaptureFrame?>(TaskCreationOptions.RunContinuationsAsynchronously);

                handler = (sender, _) =>
                {
                    var frame = sender.TryGetNextFrame();
                    if (frame != null)
                    {
                        if (!tcs.TrySetResult(frame))
                            frame.Dispose();
                    }
                };
                framePool.FrameArrived += handler;

                session = framePool.CreateCaptureSession(item);
                try { session.IsCursorCaptureEnabled = false; } catch { }
                try { session.IsBorderRequired = false; } catch { }

                session.StartCapture();

                using var timeoutCts = new CancellationTokenSource(timeoutMs);
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, ct);
                using var reg = linkedCts.Token.Register(() => tcs.TrySetResult(null));

                using var capturedFrame = await tcs.Task.ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                    ct.ThrowIfCancellationRequested();

                if (capturedFrame == null)
                {
                    LastError = $"WGC frame arrival timed out after {timeoutMs}ms.";
                    return null;
                }

                using var softBmp = await SoftwareBitmap.CreateCopyFromSurfaceAsync(
                    capturedFrame.Surface, BitmapAlphaMode.Premultiplied);

                int w = softBmp.PixelWidth;
                int h = softBmp.PixelHeight;
                if (w <= 0 || h <= 0) return null;

                byte[] pixels = new byte[w * h * 4];
                var winrtBuf = new Windows.Storage.Streams.Buffer((uint)pixels.Length);
                softBmp.CopyToBuffer(winrtBuf);
                using (var reader = DataReader.FromBuffer(winrtBuf))
                {
                    reader.ReadBytes(pixels);
                }

                var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int srcStride = w * 4;
                    if (bd.Stride == srcStride)
                    {
                        Marshal.Copy(pixels, 0, bd.Scan0, pixels.Length);
                    }
                    else
                    {
                        for (int y = 0; y < h; y++)
                        {
                            Marshal.Copy(pixels, y * srcStride, IntPtr.Add(bd.Scan0, y * bd.Stride), srcStride);
                        }
                    }
                }
                finally
                {
                    bmp.UnlockBits(bd);
                }
                LastError = null;
                return bmp;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (COMException comEx) when (attempt == 0 && (comEx.HResult == DXGI_ERROR_DEVICE_REMOVED || comEx.HResult == DXGI_ERROR_DEVICE_RESET || comEx.HResult != 0))
            {
                LastError = $"WGC COM error 0x{comEx.HResult:X8}: {comEx.Message}";
                InvalidateDevice();
            }
            catch (Exception ex) when (attempt == 0)
            {
                LastError = ex.Message;
                InvalidateDevice();
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return null;
            }
            finally
            {
                if (framePool != null && handler != null)
                {
                    try { framePool.FrameArrived -= handler; } catch { }
                }
                try { session?.Dispose(); } catch { }
                try { framePool?.Dispose(); } catch { }
            }
        }

        return null;
    }

    public void Dispose()
    {
        lock (_initLock)
        {
            ReleaseDeviceResourcesLocked();
        }
    }
}
