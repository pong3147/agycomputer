using System.Diagnostics;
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

    internal const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
    internal const int DXGI_ERROR_DEVICE_HUNG = unchecked((int)0x887A0006);
    internal const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);
    internal const int DXGI_ERROR_DRIVER_INTERNAL_ERROR = unchecked((int)0x887A0020);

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

    private sealed class DeviceResources
    {
        public IDirect3DDevice WinrtDevice { get; }
        private IntPtr _d3dDevicePtr;
        private IntPtr _d3dContextPtr;
        private int _refCount = 1;

        public DeviceResources(IDirect3DDevice winrtDevice, IntPtr d3dDevicePtr, IntPtr d3dContextPtr)
        {
            WinrtDevice = winrtDevice;
            _d3dDevicePtr = d3dDevicePtr;
            _d3dContextPtr = d3dContextPtr;
        }

        public bool TryAddRef()
        {
            while (true)
            {
                int cur = Volatile.Read(ref _refCount);
                if (cur <= 0) return false;
                if (Interlocked.CompareExchange(ref _refCount, cur + 1, cur) == cur)
                    return true;
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) != 0)
                return;

            try { WinrtDevice.Dispose(); } catch { }
            IntPtr ctx = Interlocked.Exchange(ref _d3dContextPtr, IntPtr.Zero);
            if (ctx != IntPtr.Zero)
            {
                try { Marshal.Release(ctx); } catch { }
            }
            IntPtr dev = Interlocked.Exchange(ref _d3dDevicePtr, IntPtr.Zero);
            if (dev != IntPtr.Zero)
            {
                try { Marshal.Release(dev); } catch { }
            }
        }
    }

    private sealed class DeviceLease : IDisposable
    {
        private DeviceResources? _resources;

        public DeviceLease(DeviceResources resources)
        {
            _resources = resources;
        }

        public DeviceResources Resources => _resources ?? throw new ObjectDisposedException(nameof(DeviceLease));
        public IDirect3DDevice Device => Resources.WinrtDevice;

        public void Dispose()
        {
            Interlocked.Exchange(ref _resources, null)?.Release();
        }
    }

    private readonly object _initLock = new();
    private DeviceResources? _currentDevice;
    private bool _disposed;
    private DateTime _lastInitFailureUtc = DateTime.MinValue;

    public bool IsSupported
    {
        get
        {
            try
            {
                return GraphicsCaptureSession.IsSupported();
            }
            catch (Exception ex)
            {
                LastError = $"GraphicsCaptureSession.IsSupported() failed: {ex.Message}";
                return false;
            }
        }
    }

    public string? LastError { get; private set; }

    internal static bool IsDeviceLostHResult(int hresult) =>
        hresult == DXGI_ERROR_DEVICE_REMOVED ||
        hresult == DXGI_ERROR_DEVICE_HUNG ||
        hresult == DXGI_ERROR_DEVICE_RESET ||
        hresult == DXGI_ERROR_DRIVER_INTERNAL_ERROR;

    internal static bool IsDeviceLostException(Exception ex)
    {
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            if (IsDeviceLostHResult(cur.HResult))
                return true;
        }
        return false;
    }

    public bool TryWarmUpDevice(out string? error)
    {
        using var lease = AcquireDeviceLease();
        error = LastError;
        return lease != null;
    }

    private static void ReleaseRawPtrs(ref IntPtr devicePtr, ref IntPtr contextPtr)
    {
        if (contextPtr != IntPtr.Zero)
        {
            try { Marshal.Release(contextPtr); } catch { }
            contextPtr = IntPtr.Zero;
        }
        if (devicePtr != IntPtr.Zero)
        {
            try { Marshal.Release(devicePtr); } catch { }
            devicePtr = IntPtr.Zero;
        }
    }

    private void InvalidateDevice(DeviceResources? failedDevice = null)
    {
        DeviceResources? toRelease = null;
        lock (_initLock)
        {
            if (_currentDevice != null && (failedDevice == null || ReferenceEquals(_currentDevice, failedDevice)))
            {
                toRelease = _currentDevice;
                _currentDevice = null;
            }
            _lastInitFailureUtc = DateTime.MinValue;
        }
        toRelease?.Release();
    }

    private DeviceLease? AcquireDeviceLease()
    {
        lock (_initLock)
        {
            if (_disposed)
            {
                LastError = "WgcCapture has been disposed.";
                return null;
            }

            if (_currentDevice != null && _currentDevice.TryAddRef())
            {
                return new DeviceLease(_currentDevice);
            }

            if (_lastInitFailureUtc != DateTime.MinValue &&
                DateTime.UtcNow - _lastInitFailureUtc < InitRetryCooldown)
            {
                return null;
            }

            IntPtr d3dDevicePtr = IntPtr.Zero;
            IntPtr d3dContextPtr = IntPtr.Zero;
            try
            {
                bool supported;
                try
                {
                    supported = GraphicsCaptureSession.IsSupported();
                }
                catch (Exception ex)
                {
                    LastError = $"GraphicsCaptureSession.IsSupported() failed: {ex.Message}";
                    _lastInitFailureUtc = DateTime.UtcNow;
                    return null;
                }

                if (!supported)
                {
                    LastError = "GraphicsCaptureSession.IsSupported() returned false.";
                    _lastInitFailureUtc = DateTime.UtcNow;
                    return null;
                }

                int hr = D3D11CreateDevice(
                    IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero,
                    D3D11_CREATE_DEVICE_BGRA_SUPPORT, IntPtr.Zero, 0, D3D11_SDK_VERSION,
                    out d3dDevicePtr, out _, out d3dContextPtr);

                if (hr != 0 || d3dDevicePtr == IntPtr.Zero)
                {
                    ReleaseRawPtrs(ref d3dDevicePtr, ref d3dContextPtr);
                    hr = D3D11CreateDevice(
                        IntPtr.Zero, D3D_DRIVER_TYPE_WARP, IntPtr.Zero,
                        D3D11_CREATE_DEVICE_BGRA_SUPPORT, IntPtr.Zero, 0, D3D11_SDK_VERSION,
                        out d3dDevicePtr, out _, out d3dContextPtr);
                }

                if (hr != 0 || d3dDevicePtr == IntPtr.Zero)
                {
                    LastError = $"D3D11CreateDevice failed (hr=0x{hr:X8}).";
                    ReleaseRawPtrs(ref d3dDevicePtr, ref d3dContextPtr);
                    _lastInitFailureUtc = DateTime.UtcNow;
                    return null;
                }

                Guid iidDxgi = IID_IDXGIDevice;
                hr = Marshal.QueryInterface(d3dDevicePtr, in iidDxgi, out IntPtr dxgiDevice);
                if (hr != 0 || dxgiDevice == IntPtr.Zero)
                {
                    LastError = $"QueryInterface(IDXGIDevice) failed (hr=0x{hr:X8}).";
                    ReleaseRawPtrs(ref d3dDevicePtr, ref d3dContextPtr);
                    _lastInitFailureUtc = DateTime.UtcNow;
                    return null;
                }

                IDirect3DDevice winrtDevice;
                try
                {
                    hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out IntPtr inspectable);
                    if (hr != 0 || inspectable == IntPtr.Zero)
                    {
                        LastError = $"CreateDirect3D11DeviceFromDXGIDevice failed (hr=0x{hr:X8}).";
                        ReleaseRawPtrs(ref d3dDevicePtr, ref d3dContextPtr);
                        _lastInitFailureUtc = DateTime.UtcNow;
                        return null;
                    }
                    try
                    {
                        winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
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

                var created = new DeviceResources(winrtDevice, d3dDevicePtr, d3dContextPtr);
                d3dDevicePtr = IntPtr.Zero;
                d3dContextPtr = IntPtr.Zero;
                _currentDevice = created;
                LastError = null;
                _lastInitFailureUtc = DateTime.MinValue;

                created.TryAddRef();
                return new DeviceLease(created);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                ReleaseRawPtrs(ref d3dDevicePtr, ref d3dContextPtr);
                _lastInitFailureUtc = DateTime.UtcNow;
                return null;
            }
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

    private static async Task<(byte[] Pixels, int TexW, int ContentW, int ContentH)?> ReadFramePixelsAsync(
        Direct3D11CaptureFrame frame,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var contentSize = frame.ContentSize;
        using var softBmp = await SoftwareBitmap.CreateCopyFromSurfaceAsync(
            frame.Surface, BitmapAlphaMode.Premultiplied).AsTask(ct).ConfigureAwait(false);

        int texW = softBmp.PixelWidth;
        int texH = softBmp.PixelHeight;
        if (texW <= 0 || texH <= 0)
            return null;

        int contentW = contentSize.Width > 0 ? Math.Min(texW, contentSize.Width) : texW;
        int contentH = contentSize.Height > 0 ? Math.Min(texH, contentSize.Height) : texH;
        if (contentW <= 0 || contentH <= 0)
            return null;

        byte[] pixels = new byte[texW * texH * 4];
        var winrtBuf = new Windows.Storage.Streams.Buffer((uint)pixels.Length);
        softBmp.CopyToBuffer(winrtBuf);
        using (var reader = DataReader.FromBuffer(winrtBuf))
        {
            reader.ReadBytes(pixels);
        }

        return (pixels, texW, contentW, contentH);
    }

    internal static (bool IsAllTransparent, bool IsAllBlack) InspectBgraBufferBlank(
        byte[] pixels,
        int texWidth,
        int contentWidth,
        int contentHeight)
    {
        if (contentWidth <= 0 || contentHeight <= 0 || texWidth <= 0)
            return (true, true);

        int stepX = Math.Max(1, contentWidth / 64);
        int stepY = Math.Max(1, contentHeight / 64);
        int stride = texWidth * 4;
        bool allTransparent = true;
        bool allBlack = true;

        for (int y = stepY / 2; y < contentHeight; y += stepY)
        {
            int rowOff = y * stride;
            for (int x = stepX / 2; x < contentWidth; x += stepX)
            {
                int off = rowOff + x * 4;
                if (off + 3 >= pixels.Length) continue;
                byte b = pixels[off];
                byte g = pixels[off + 1];
                byte r = pixels[off + 2];
                byte a = pixels[off + 3];
                if (a != 0) allTransparent = false;
                if ((r | g | b) != 0) allBlack = false;
                if (!allTransparent && !allBlack)
                    return (false, false);
            }
        }

        // Dense fallback check on genuinely dark/blank buffers so thin high-contrast text is not missed.
        if (allTransparent || allBlack)
        {
            int fineStepX = Math.Max(1, contentWidth / 256);
            int fineStepY = Math.Max(1, contentHeight / 256);
            for (int y = 0; y < contentHeight; y += fineStepY)
            {
                int rowOff = y * stride;
                for (int x = 0; x < contentWidth; x += fineStepX)
                {
                    int off = rowOff + x * 4;
                    if (off + 3 >= pixels.Length) continue;
                    byte b = pixels[off];
                    byte g = pixels[off + 1];
                    byte r = pixels[off + 2];
                    byte a = pixels[off + 3];
                    if (a != 0) allTransparent = false;
                    if ((r | g | b) != 0) allBlack = false;
                    if (!allTransparent && !allBlack)
                        return (false, false);
                }
            }
        }

        return (allTransparent, allBlack);
    }

    internal static unsafe void UnpremultiplyCopyBgra(
        byte[] srcPixels,
        int srcPixelWidth,
        int copyWidth,
        int copyHeight,
        IntPtr destScan0,
        int destStride)
    {
        int srcStride = srcPixelWidth * 4;
        fixed (byte* srcBase = srcPixels)
        {
            for (int y = 0; y < copyHeight; y++)
            {
                byte* srcRow = srcBase + (long)y * srcStride;
                byte* dstRow = (byte*)destScan0 + (long)y * destStride;
                for (int x = 0; x < copyWidth; x++)
                {
                    int off = x * 4;
                    byte b = srcRow[off];
                    byte g = srcRow[off + 1];
                    byte r = srcRow[off + 2];
                    byte a = srcRow[off + 3];

                    if (a == 255)
                    {
                        dstRow[off] = b;
                        dstRow[off + 1] = g;
                        dstRow[off + 2] = r;
                        dstRow[off + 3] = 255;
                    }
                    else if (a == 0)
                    {
                        if ((r | g | b) == 0)
                        {
                            dstRow[off] = 0;
                            dstRow[off + 1] = 0;
                            dstRow[off + 2] = 0;
                            dstRow[off + 3] = 0;
                        }
                        else
                        {
                            // Preserve visible RGB when a DX/GDI surface leaves alpha=0.
                            dstRow[off] = b;
                            dstRow[off + 1] = g;
                            dstRow[off + 2] = r;
                            dstRow[off + 3] = 255;
                        }
                    }
                    else
                    {
                        int half = a >> 1;
                        dstRow[off] = (byte)Math.Min(255, (b * 255 + half) / a);
                        dstRow[off + 1] = (byte)Math.Min(255, (g * 255 + half) / a);
                        dstRow[off + 2] = (byte)Math.Min(255, (r * 255 + half) / a);
                        dstRow[off + 3] = a;
                    }
                }
            }
        }
    }

    private static Bitmap BuildBitmapFromBgra(byte[] pixels, int texWidth, int contentWidth, int contentHeight)
    {
        var bmp = new Bitmap(contentWidth, contentHeight, PixelFormat.Format32bppArgb);
        try
        {
            var bd = bmp.LockBits(new Rectangle(0, 0, contentWidth, contentHeight), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                UnpremultiplyCopyBgra(pixels, texWidth, contentWidth, contentHeight, bd.Scan0, bd.Stride);
            }
            finally
            {
                bmp.UnlockBits(bd);
            }
            return bmp;
        }
        catch
        {
            bmp.Dispose();
            throw;
        }
    }

    public async Task<Bitmap?> TryCaptureWindowAsync(IntPtr hwnd, int timeoutMs = 850, CancellationToken ct = default)
    {
        int clampedTimeoutMs = Math.Clamp(timeoutMs, 100, 10000);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var lease = AcquireDeviceLease();
            if (lease == null) return null;

            var item = CreateItemForWindow(hwnd);
            if (item == null || item.Size.Width <= 0 || item.Size.Height <= 0)
                return null;

            Direct3D11CaptureFramePool? framePool = null;
            GraphicsCaptureSession? session = null;
            TypedEventHandler<Direct3D11CaptureFramePool, object>? handler = null;
            TypedEventHandler<GraphicsCaptureItem, object>? closedHandler = null;

            var frameLock = new object();
            Direct3D11CaptureFrame? pendingFrame = null;
            TaskCompletionSource<Direct3D11CaptureFrame?>? waiter = null;
            Exception? callbackError = null;
            bool itemClosed = false;
            bool inboxDisposed = false;

            Task<Direct3D11CaptureFrame?> WaitForNextFrameAsync(int waitMs)
            {
                TaskCompletionSource<Direct3D11CaptureFrame?> tcs;
                lock (frameLock)
                {
                    if (pendingFrame != null)
                    {
                        var immediate = pendingFrame;
                        pendingFrame = null;
                        return Task.FromResult<Direct3D11CaptureFrame?>(immediate);
                    }
                    if (callbackError != null)
                        return Task.FromException<Direct3D11CaptureFrame?>(callbackError);
                    if (itemClosed || inboxDisposed || waitMs <= 0)
                        return Task.FromResult<Direct3D11CaptureFrame?>(null);

                    tcs = new TaskCompletionSource<Direct3D11CaptureFrame?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    waiter = tcs;
                }

                return AwaitWithTimeoutAsync(tcs, waitMs);
            }

            async Task<Direct3D11CaptureFrame?> AwaitWithTimeoutAsync(
                TaskCompletionSource<Direct3D11CaptureFrame?> tcs,
                int waitMs)
            {
                using var timeoutCts = new CancellationTokenSource(waitMs);
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, ct);
                using var reg = linkedCts.Token.Register(() =>
                {
                    lock (frameLock)
                    {
                        if (ReferenceEquals(waiter, tcs))
                            waiter = null;
                    }
                    tcs.TrySetResult(null);
                });

                var frame = await tcs.Task.ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    frame?.Dispose();
                    ct.ThrowIfCancellationRequested();
                }
                return frame;
            }

            try
            {
                framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                    lease.Device,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    2,
                    item.Size);

                handler = (sender, _) =>
                {
                    try
                    {
                        var frame = sender.TryGetNextFrame();
                        if (frame == null) return;

                        TaskCompletionSource<Direct3D11CaptureFrame?>? toComplete = null;
                        Direct3D11CaptureFrame? toDispose = null;
                        lock (frameLock)
                        {
                            if (inboxDisposed || itemClosed || callbackError != null)
                            {
                                toDispose = frame;
                            }
                            else if (waiter != null)
                            {
                                toComplete = waiter;
                                waiter = null;
                            }
                            else
                            {
                                toDispose = pendingFrame;
                                pendingFrame = frame;
                            }
                        }

                        toDispose?.Dispose();
                        if (toComplete != null && !toComplete.TrySetResult(frame))
                        {
                            frame.Dispose();
                        }
                    }
                    catch (Exception ex)
                    {
                        TaskCompletionSource<Direct3D11CaptureFrame?>? toFail = null;
                        lock (frameLock)
                        {
                            callbackError ??= ex;
                            toFail = waiter;
                            waiter = null;
                        }
                        toFail?.TrySetException(ex);
                    }
                };

                closedHandler = (_, _) =>
                {
                    try
                    {
                        TaskCompletionSource<Direct3D11CaptureFrame?>? toComplete = null;
                        lock (frameLock)
                        {
                            itemClosed = true;
                            toComplete = waiter;
                            waiter = null;
                        }
                        toComplete?.TrySetResult(null);
                    }
                    catch { }
                };

                framePool.FrameArrived += handler;
                item.Closed += closedHandler;

                session = framePool.CreateCaptureSession(item);
                try { session.IsCursorCaptureEnabled = false; } catch { }
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
                {
                    try { session.IsBorderRequired = false; } catch { }
                }

                var sw = Stopwatch.StartNew();
                session.StartCapture();

                using var firstFrame = await WaitForNextFrameAsync(clampedTimeoutMs).ConfigureAwait(false);
                if (firstFrame == null)
                {
                    bool wasClosed;
                    lock (frameLock) { wasClosed = itemClosed; }
                    LastError = wasClosed
                        ? "Target window closed during WGC capture."
                        : $"WGC frame arrival timed out after {clampedTimeoutMs}ms.";
                    return null;
                }

                var best = await ReadFramePixelsAsync(firstFrame, ct).ConfigureAwait(false);
                if (best == null)
                {
                    LastError = "WGC captured an empty frame surface.";
                    return null;
                }

                var (firstTransparent, firstBlack) = InspectBgraBufferBlank(
                    best.Value.Pixels, best.Value.TexW, best.Value.ContentW, best.Value.ContentH);

                // First-frame warmup: if the initial frame is blank/all-zero, wait briefly within timeout budget for a second frame.
                if (firstTransparent || firstBlack)
                {
                    bool closedNow;
                    lock (frameLock) { closedNow = itemClosed; }
                    int remainingMs = Math.Min(220, clampedTimeoutMs - (int)sw.ElapsedMilliseconds);
                    if (!closedNow && remainingMs >= 30)
                    {
                        using var secondFrame = await WaitForNextFrameAsync(remainingMs).ConfigureAwait(false);
                        if (secondFrame != null)
                        {
                            var secondData = await ReadFramePixelsAsync(secondFrame, ct).ConfigureAwait(false);
                            if (secondData != null)
                            {
                                var (secondTransparent, secondBlack) = InspectBgraBufferBlank(
                                    secondData.Value.Pixels, secondData.Value.TexW, secondData.Value.ContentW, secondData.Value.ContentH);

                                bool secondBetter =
                                    (!secondTransparent && !secondBlack) ||
                                    (firstTransparent && !secondTransparent);
                                if (secondBetter)
                                {
                                    best = secondData;
                                }
                            }
                        }
                    }
                }

                var bmp = BuildBitmapFromBgra(
                    best.Value.Pixels,
                    best.Value.TexW,
                    best.Value.ContentW,
                    best.Value.ContentH);
                LastError = null;
                return bmp;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt == 0 && IsDeviceLostException(ex))
            {
                LastError = $"WGC device lost (hr=0x{ex.HResult:X8}): {ex.Message}";
                InvalidateDevice(lease.Resources);
            }
            catch (COMException comEx)
            {
                LastError = $"WGC COM error 0x{comEx.HResult:X8}: {comEx.Message}";
                return null;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return null;
            }
            finally
            {
                Direct3D11CaptureFrame? leftover;
                TaskCompletionSource<Direct3D11CaptureFrame?>? pendingWaiter;
                lock (frameLock)
                {
                    inboxDisposed = true;
                    leftover = pendingFrame;
                    pendingFrame = null;
                    pendingWaiter = waiter;
                    waiter = null;
                }
                leftover?.Dispose();
                pendingWaiter?.TrySetResult(null);

                if (closedHandler != null)
                {
                    try { item.Closed -= closedHandler; } catch { }
                }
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
        DeviceResources? toRelease;
        lock (_initLock)
        {
            _disposed = true;
            toRelease = _currentDevice;
            _currentDevice = null;
        }
        toRelease?.Release();
    }
}
