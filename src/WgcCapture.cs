using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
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
    private bool _initAttempted;

    public bool IsSupported => GraphicsCaptureSession.IsSupported();

    private IDirect3DDevice? EnsureDevice()
    {
        if (_winrtDevice != null) return _winrtDevice;
        lock (_initLock)
        {
            if (_winrtDevice != null) return _winrtDevice;
            if (_initAttempted) return null;
            _initAttempted = true;

            try
            {
                if (!GraphicsCaptureSession.IsSupported()) return null;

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

                if (hr != 0 || _d3dDevicePtr == IntPtr.Zero) return null;

                Guid iidDxgi = IID_IDXGIDevice;
                hr = Marshal.QueryInterface(_d3dDevicePtr, in iidDxgi, out IntPtr dxgiDevice);
                if (hr != 0 || dxgiDevice == IntPtr.Zero) return null;

                try
                {
                    hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out IntPtr inspectable);
                    if (hr != 0 || inspectable == IntPtr.Zero) return null;
                    try
                    {
                        _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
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
            catch
            {
                _winrtDevice = null;
            }
            return _winrtDevice;
        }
    }

    private static GraphicsCaptureItem? CreateItemForWindow(IntPtr hwnd)
    {
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        IntPtr hstr = IntPtr.Zero;
        IntPtr factoryPtr = IntPtr.Zero;
        try
        {
            if (WindowsCreateString(className, className.Length, out hstr) != 0)
                return null;

            Guid iidInterop = IID_IGraphicsCaptureItemInterop;
            if (RoGetActivationFactory(hstr, ref iidInterop, out factoryPtr) != 0 || factoryPtr == IntPtr.Zero)
                return null;

            var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factoryPtr);
            try
            {
                Guid iidItem = IID_IGraphicsCaptureItem;
                int hr = interop.CreateForWindow(hwnd, ref iidItem, out IntPtr itemAbi);
                if (hr != 0 || itemAbi == IntPtr.Zero) return null;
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
        catch
        {
            return null;
        }
        finally
        {
            if (factoryPtr != IntPtr.Zero) Marshal.Release(factoryPtr);
            if (hstr != IntPtr.Zero) WindowsDeleteString(hstr);
        }
    }

    public async Task<Bitmap?> TryCaptureWindowAsync(IntPtr hwnd, int timeoutMs = 850)
    {
        var device = EnsureDevice();
        if (device == null) return null;

        var item = CreateItemForWindow(hwnd);
        if (item == null || item.Size.Width <= 0 || item.Size.Height <= 0)
            return null;

        Direct3D11CaptureFramePool? framePool = null;
        GraphicsCaptureSession? session = null;

        try
        {
            framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                device,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                1,
                item.Size);

            var tcs = new TaskCompletionSource<Direct3D11CaptureFrame?>(TaskCreationOptions.RunContinuationsAsynchronously);

            framePool.FrameArrived += (sender, _) =>
            {
                var frame = sender.TryGetNextFrame();
                if (frame != null)
                {
                    if (!tcs.TrySetResult(frame))
                        frame.Dispose();
                }
            };

            session = framePool.CreateCaptureSession(item);
            try { session.IsCursorCaptureEnabled = false; } catch { }
            try { session.IsBorderRequired = false; } catch { }

            session.StartCapture();

            using var cts = new CancellationTokenSource(timeoutMs);
            using var reg = cts.Token.Register(() => tcs.TrySetResult(null));

            using var capturedFrame = await tcs.Task.ConfigureAwait(false);
            if (capturedFrame == null) return null;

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
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { session?.Dispose(); } catch { }
            try { framePool?.Dispose(); } catch { }
        }
    }

    public void Dispose()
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
}
