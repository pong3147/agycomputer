using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinRT;

namespace ComputerUseServer;

/// <summary>
/// Native Windows.Graphics.Capture (WGC) window frame grabber with:
/// - Persistent per-window WGC capture session reuse (LRU + idle/closed pruning)
/// - Direct D3D11 staging-texture GPU partial-region & 1x1 pixel readback
/// - Event-driven frame arrival waiting (afterSerial) for fast diff & pixel polling
/// - Automatic device-lost recovery, Win11 borderless capture, and SoftwareBitmap fallback
/// </summary>
public sealed class WgcCapture : IDisposable
{
    private const uint D3D_DRIVER_TYPE_HARDWARE = 1;
    private const uint D3D_DRIVER_TYPE_WARP = 5;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;

    // Verified against Windows 10 SDK (d3d11.h / dxgiformat.h)
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const uint D3D11_USAGE_STAGING = 3;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_MAP_READ = 1;
    private const int PointsPerRowBatch = 4096;
    private const int PersistentFramePoolBuffers = 3;
    internal const int MaxCachedSessions = 4;
    private static readonly TimeSpan SessionIdleTtl = TimeSpan.FromSeconds(30);

    internal const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
    internal const int DXGI_ERROR_DEVICE_HUNG = unchecked((int)0x887A0006);
    internal const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);
    internal const int DXGI_ERROR_DRIVER_INTERNAL_ERROR = unchecked((int)0x887A0020);

    private static readonly TimeSpan InitRetryCooldown = TimeSpan.FromSeconds(5);

    private static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IID_IGraphicsCaptureItem = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");
    private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
    private static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_SAMPLE_DESC
    {
        public uint Count;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public DXGI_SAMPLE_DESC SampleDesc;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_BOX
    {
        public uint Left;
        public uint Top;
        public uint Front;
        public uint Right;
        public uint Bottom;
        public uint Back;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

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

    private sealed class StagingSlot
    {
        public IntPtr TexturePtr;
        public int Width;
        public int Height;

        public void Release()
        {
            IntPtr ptr = Interlocked.Exchange(ref TexturePtr, IntPtr.Zero);
            Width = 0;
            Height = 0;
            if (ptr != IntPtr.Zero)
            {
                try { Marshal.Release(ptr); } catch { }
            }
        }
    }

    private sealed class DeviceResources
    {
        public IDirect3DDevice WinrtDevice { get; }
        private readonly object _contextLock = new();
        private readonly StagingSlot _fullStage = new();
        private readonly StagingSlot _regionStage = new();
        private readonly StagingSlot _pointsStage = new();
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

        public unsafe bool TryExtractSurfaceTexture(IDirect3DSurface surface, out IntPtr texturePtr, out int texWidth, out int texHeight)
        {
            texturePtr = IntPtr.Zero;
            texWidth = 0;
            texHeight = 0;

            IntPtr surfaceAbi = IntPtr.Zero;
            IntPtr accessPtr = IntPtr.Zero;
            try
            {
                surfaceAbi = MarshalInterface<IDirect3DSurface>.FromManaged(surface);
                if (surfaceAbi == IntPtr.Zero) return false;

                Guid iidAccess = IID_IDirect3DDxgiInterfaceAccess;
                int hr = Marshal.QueryInterface(surfaceAbi, in iidAccess, out accessPtr);
                if (hr != 0 || accessPtr == IntPtr.Zero) return false;

                // IDirect3DDxgiInterfaceAccess::GetInterface is vtable slot 3 (IUnknown 0..2).
                IntPtr* vtbl = *(IntPtr**)accessPtr;
                var getInterface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtbl[3];
                Guid iidTex = IID_ID3D11Texture2D;
                IntPtr rawTex = IntPtr.Zero;
                hr = getInterface(accessPtr, &iidTex, &rawTex);
                if (hr != 0 || rawTex == IntPtr.Zero) return false;

                // ID3D11Texture2D::GetDesc is vtable slot 10.
                IntPtr* texVtbl = *(IntPtr**)rawTex;
                var getDesc = (delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, void>)texVtbl[10];
                D3D11_TEXTURE2D_DESC desc;
                getDesc(rawTex, &desc);

                if (desc.Width == 0 || desc.Height == 0)
                {
                    Marshal.Release(rawTex);
                    return false;
                }

                texturePtr = rawTex;
                texWidth = (int)desc.Width;
                texHeight = (int)desc.Height;
                return true;
            }
            catch
            {
                if (texturePtr != IntPtr.Zero)
                {
                    try { Marshal.Release(texturePtr); } catch { }
                    texturePtr = IntPtr.Zero;
                }
                return false;
            }
            finally
            {
                if (accessPtr != IntPtr.Zero)
                {
                    try { Marshal.Release(accessPtr); } catch { }
                }
                if (surfaceAbi != IntPtr.Zero)
                {
                    try { Marshal.Release(surfaceAbi); } catch { }
                }
            }
        }

        private unsafe bool EnsureStagingLocked(StagingSlot slot, int width, int height, out int lastHr)
        {
            lastHr = 0;
            if (slot.TexturePtr != IntPtr.Zero && slot.Width >= width && slot.Height >= height)
                return true;

            IntPtr devPtr = Volatile.Read(ref _d3dDevicePtr);
            if (devPtr == IntPtr.Zero) return false;

            slot.Release();

            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = D3D11_USAGE_STAGING,
                BindFlags = 0,
                CPUAccessFlags = D3D11_CPU_ACCESS_READ,
                MiscFlags = 0
            };

            // ID3D11Device::CreateTexture2D is vtable slot 5.
            IntPtr* devVtbl = *(IntPtr**)devPtr;
            var createTex = (delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, IntPtr, IntPtr*, int>)devVtbl[5];
            IntPtr newTex = IntPtr.Zero;
            lastHr = createTex(devPtr, &desc, IntPtr.Zero, &newTex);
            if (lastHr != 0 || newTex == IntPtr.Zero)
                return false;

            slot.TexturePtr = newTex;
            slot.Width = width;
            slot.Height = height;
            return true;
        }

        public unsafe bool TryReadRegionBgra(
            Direct3D11CaptureFrame frame,
            PixelRect? region,
            out byte[]? premulPixels,
            out int copyWidth,
            out int copyHeight,
            out int contentWidth,
            out int contentHeight,
            out int hrOut)
        {
            premulPixels = null;
            copyWidth = 0;
            copyHeight = 0;
            contentWidth = 0;
            contentHeight = 0;
            hrOut = 0;

            if (!TryExtractSurfaceTexture(frame.Surface, out IntPtr srcTex, out int texW, out int texH))
                return false;

            try
            {
                var contentSize = frame.ContentSize;
                contentWidth = contentSize.Width > 0 ? Math.Min(texW, contentSize.Width) : texW;
                contentHeight = contentSize.Height > 0 ? Math.Min(texH, contentSize.Height) : texH;
                if (contentWidth <= 0 || contentHeight <= 0)
                    return false;

                int rx = region?.X ?? 0;
                int ry = region?.Y ?? 0;
                int rw = region?.Width ?? contentWidth;
                int rh = region?.Height ?? contentHeight;

                if (rx < 0 || ry < 0 || rw <= 0 || rh <= 0 || rx + rw > contentWidth || ry + rh > contentHeight)
                    return false;

                bool isFull = rx == 0 && ry == 0 && rw == contentWidth && rh == contentHeight;

                lock (_contextLock)
                {
                    IntPtr ctxPtr = Volatile.Read(ref _d3dContextPtr);
                    if (ctxPtr == IntPtr.Zero) return false;

                    var stage = isFull ? _fullStage : _regionStage;
                    if (!EnsureStagingLocked(stage, rw, rh, out hrOut))
                        return false;

                    IntPtr* ctxVtbl = *(IntPtr**)ctxPtr;
                    // ID3D11DeviceContext::CopySubresourceRegion is vtable slot 46.
                    var copySub = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, uint, IntPtr, uint, D3D11_BOX*, void>)ctxVtbl[46];
                    var box = new D3D11_BOX
                    {
                        Left = (uint)rx,
                        Top = (uint)ry,
                        Front = 0,
                        Right = (uint)(rx + rw),
                        Bottom = (uint)(ry + rh),
                        Back = 1
                    };
                    copySub(ctxPtr, stage.TexturePtr, 0, 0, 0, 0, srcTex, 0, &box);

                    // ID3D11DeviceContext::Map is vtable slot 14; Unmap is slot 15.
                    var mapFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)ctxVtbl[14];
                    var unmapFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)ctxVtbl[15];

                    D3D11_MAPPED_SUBRESOURCE mapped;
                    hrOut = mapFn(ctxPtr, stage.TexturePtr, 0, D3D11_MAP_READ, 0, &mapped);
                    if (hrOut != 0 || mapped.pData == IntPtr.Zero)
                        return false;

                    try
                    {
                        int dstStride = checked(rw * 4);
                        byte[] buf = new byte[checked(dstStride * rh)];
                        byte* srcBase = (byte*)mapped.pData;
                        uint rowPitch = mapped.RowPitch;
                        fixed (byte* dstBase = buf)
                        {
                            for (int y = 0; y < rh; y++)
                            {
                                System.Buffer.MemoryCopy(
                                    srcBase + (long)y * rowPitch,
                                    dstBase + (long)y * dstStride,
                                    dstStride,
                                    dstStride);
                            }
                        }

                        premulPixels = buf;
                        copyWidth = rw;
                        copyHeight = rh;
                        return true;
                    }
                    finally
                    {
                        unmapFn(ctxPtr, stage.TexturePtr, 0);
                    }
                }
            }
            finally
            {
                Marshal.Release(srcTex);
            }
        }

        public unsafe bool TrySamplePointsRgb(
            Direct3D11CaptureFrame frame,
            IReadOnlyList<PixelPoint> points,
            out int[]? colors,
            out int contentWidth,
            out int contentHeight,
            out int hrOut)
        {
            colors = null;
            contentWidth = 0;
            contentHeight = 0;
            hrOut = 0;

            if (!TryExtractSurfaceTexture(frame.Surface, out IntPtr srcTex, out int texW, out int texH))
                return false;

            try
            {
                var contentSize = frame.ContentSize;
                contentWidth = contentSize.Width > 0 ? Math.Min(texW, contentSize.Width) : texW;
                contentHeight = contentSize.Height > 0 ? Math.Min(texH, contentSize.Height) : texH;
                if (contentWidth <= 0 || contentHeight <= 0)
                    return false;

                for (int i = 0; i < points.Count; i++)
                {
                    var pt = points[i];
                    if (pt.X < 0 || pt.X >= contentWidth || pt.Y < 0 || pt.Y >= contentHeight)
                    {
                        throw new ComputerUseException(
                            ComputerUseErrorCodes.InvalidArgument,
                            "read_pixels",
                            "none",
                            $"Pixel coordinate ({pt.X}, {pt.Y}) is outside the {contentWidth}x{contentHeight} window frame.");
                    }
                }

                var result = new int[points.Count];
                lock (_contextLock)
                {
                    IntPtr ctxPtr = Volatile.Read(ref _d3dContextPtr);
                    if (ctxPtr == IntPtr.Zero) return false;

                    IntPtr* ctxVtbl = *(IntPtr**)ctxPtr;
                    var copySub = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, uint, IntPtr, uint, D3D11_BOX*, void>)ctxVtbl[46];
                    var mapFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)ctxVtbl[14];
                    var unmapFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)ctxVtbl[15];

                    for (int offset = 0; offset < points.Count; offset += PointsPerRowBatch)
                    {
                        int count = Math.Min(points.Count - offset, PointsPerRowBatch);
                        if (!EnsureStagingLocked(_pointsStage, count, 1, out hrOut))
                            return false;

                        for (int i = 0; i < count; i++)
                        {
                            var pt = points[offset + i];
                            var box = new D3D11_BOX
                            {
                                Left = (uint)pt.X,
                                Top = (uint)pt.Y,
                                Front = 0,
                                Right = (uint)(pt.X + 1),
                                Bottom = (uint)(pt.Y + 1),
                                Back = 1
                            };
                            copySub(ctxPtr, _pointsStage.TexturePtr, 0, (uint)i, 0, 0, srcTex, 0, &box);
                        }

                        D3D11_MAPPED_SUBRESOURCE mapped;
                        hrOut = mapFn(ctxPtr, _pointsStage.TexturePtr, 0, D3D11_MAP_READ, 0, &mapped);
                        if (hrOut != 0 || mapped.pData == IntPtr.Zero)
                            return false;

                        try
                        {
                            byte* row = (byte*)mapped.pData;
                            for (int i = 0; i < count; i++)
                            {
                                byte b = row[i * 4];
                                byte g = row[i * 4 + 1];
                                byte r = row[i * 4 + 2];
                                byte a = row[i * 4 + 3];
                                if (a > 0 && a < 255)
                                {
                                    int half = a >> 1;
                                    b = (byte)Math.Min(255, (b * 255 + half) / a);
                                    g = (byte)Math.Min(255, (g * 255 + half) / a);
                                    r = (byte)Math.Min(255, (r * 255 + half) / a);
                                }
                                result[offset + i] = (r << 16) | (g << 8) | b;
                            }
                        }
                        finally
                        {
                            unmapFn(ctxPtr, _pointsStage.TexturePtr, 0);
                        }
                    }
                }

                colors = result;
                return true;
            }
            finally
            {
                Marshal.Release(srcTex);
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) != 0)
                return;

            lock (_contextLock)
            {
                _fullStage.Release();
                _regionStage.Release();
                _pointsStage.Release();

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

    private sealed class PersistentSession : IDisposable
    {
        private static long _nextSessionId;
        private readonly object _frameLock = new();
        private readonly SemaphoreSlim _opLock = new(1, 1);
        private readonly DeviceLease _deviceLease;
        private readonly GraphicsCaptureItem _item;
        private Direct3D11CaptureFramePool? _pool;
        private GraphicsCaptureSession? _session;
        private TypedEventHandler<Direct3D11CaptureFramePool, object>? _frameHandler;
        private TypedEventHandler<GraphicsCaptureItem, object>? _closedHandler;
        private Direct3D11CaptureFrame? _latestFrame;
        private long _latestSerial;
        private SizeInt32 _poolSize;
        private SizeInt32 _lastItemSize;
        private bool _itemClosed;
        private bool _disposed;
        private bool _disposeRequested;
        private bool _disposedCore;
        private int _activeUsers;
        private Exception? _callbackError;
        private TaskCompletionSource<long>? _waiter;
        private long _inputMarkerRelativeTicks;
        private bool _warmedUp;

        public long SessionId { get; } = Interlocked.Increment(ref _nextSessionId);
        public IntPtr Hwnd { get; }
        public uint Pid { get; }
        public DeviceResources DeviceResources => _deviceLease.Resources;
        public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;

        public bool IsClosed
        {
            get { lock (_frameLock) return _itemClosed || _disposed || _disposeRequested; }
        }

        public bool TryAcquireUse()
        {
            lock (_frameLock)
            {
                if (_disposeRequested || _disposed || _itemClosed)
                    return false;
                _activeUsers++;
                return true;
            }
        }

        public void ReleaseUse()
        {
            bool shouldDisposeCore = false;
            lock (_frameLock)
            {
                if (_activeUsers > 0)
                    _activeUsers--;
                if (_activeUsers == 0 && _disposeRequested && !_disposedCore)
                {
                    _disposedCore = true;
                    shouldDisposeCore = true;
                }
            }
            if (shouldDisposeCore)
                DisposeCore();
        }

        public PersistentSession(IntPtr hwnd, uint pid, DeviceLease deviceLease, GraphicsCaptureItem item)
        {
            Hwnd = hwnd;
            Pid = pid;
            _deviceLease = deviceLease;
            _item = item;
            _lastItemSize = item.Size;

            _closedHandler = (_, _) =>
            {
                TaskCompletionSource<long>? toWake;
                lock (_frameLock)
                {
                    _itemClosed = true;
                    toWake = _waiter;
                    _waiter = null;
                }
                toWake?.TrySetResult(-1);
            };
            _item.Closed += _closedHandler;

            StartStreamLocked(item.Size);
        }

        public void MarkInputTime()
        {
            long relTicks = GetCurrentSystemRelativeTicks();
            Interlocked.Exchange(ref _inputMarkerRelativeTicks, relTicks);
        }

        private static long GetCurrentSystemRelativeTicks()
        {
            long qpc = Stopwatch.GetTimestamp();
            long freq = Stopwatch.Frequency;
            if (freq <= 0) return 0;
            long sec = qpc / freq;
            long rem = qpc % freq;
            return sec * TimeSpan.TicksPerSecond + (rem * TimeSpan.TicksPerSecond) / freq;
        }

        private void StartStreamLocked(SizeInt32 size)
        {
            StopStreamLocked();
            if (size.Width <= 0 || size.Height <= 0)
                throw new InvalidOperationException("Target window has zero size for WGC capture.");

            var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                _deviceLease.Device,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                PersistentFramePoolBuffers,
                size);

            TypedEventHandler<Direct3D11CaptureFramePool, object> handler = (sender, _) =>
            {
                OnFrameArrived(sender);
            };
            pool.FrameArrived += handler;

            var session = pool.CreateCaptureSession(_item);
            try { session.IsCursorCaptureEnabled = false; } catch { }
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
            {
                try { session.IsBorderRequired = false; } catch { }
            }

            _pool = pool;
            _frameHandler = handler;
            _session = session;
            _poolSize = size;
            _lastItemSize = size;
            _callbackError = null;
            session.StartCapture();
        }

        private void StopStreamLocked()
        {
            Direct3D11CaptureFrame? leftover;
            TaskCompletionSource<long>? pendingWaiter;
            lock (_frameLock)
            {
                leftover = _latestFrame;
                _latestFrame = null;
                pendingWaiter = _waiter;
                _waiter = null;
            }
            leftover?.Dispose();
            pendingWaiter?.TrySetResult(-1);

            if (_pool != null && _frameHandler != null)
            {
                try { _pool.FrameArrived -= _frameHandler; } catch { }
            }
            _frameHandler = null;
            try { _session?.Dispose(); } catch { }
            _session = null;
            try { _pool?.Dispose(); } catch { }
            _pool = null;
        }

        private void OnFrameArrived(Direct3D11CaptureFramePool sender)
        {
            TaskCompletionSource<long>? toWake = null;
            long wakeSerial = 0;
            Exception? wakeErr = null;
            var toDispose = new List<Direct3D11CaptureFrame>();

            lock (_frameLock)
            {
                if (_disposed || _itemClosed)
                {
                    try
                    {
                        while (sender.TryGetNextFrame() is { } dropped)
                            toDispose.Add(dropped);
                    }
                    catch { }
                }
                else
                {
                    try
                    {
                        bool gotNewFrame = false;
                        while (sender.TryGetNextFrame() is { } nextFrame)
                        {
                            if (_latestFrame != null)
                                toDispose.Add(_latestFrame);
                            _latestFrame = nextFrame;
                            _latestSerial++;
                            gotNewFrame = true;
                        }
                        if (ShouldWakeWaiter(gotNewFrame, _latestFrame != null, _waiter != null))
                        {
                            toWake = _waiter;
                            _waiter = null;
                            wakeSerial = _latestSerial;
                        }
                    }
                    catch (Exception ex)
                    {
                        _callbackError ??= ex;
                        if (_waiter != null)
                        {
                            toWake = _waiter;
                            _waiter = null;
                            wakeErr = ex;
                        }
                    }
                }
            }

            foreach (var d in toDispose)
            {
                try { d.Dispose(); } catch { }
            }

            if (toWake != null)
            {
                if (wakeErr != null) toWake.TrySetException(wakeErr);
                else toWake.TrySetResult(wakeSerial);
            }
        }

        private void DrainPoolLocked()
        {
            var pool = _pool;
            if (pool == null) return;
            var toDispose = new List<Direct3D11CaptureFrame>();
            lock (_frameLock)
            {
                if (_disposed || _itemClosed) return;
                while (pool.TryGetNextFrame() is { } nextFrame)
                {
                    if (_latestFrame != null)
                        toDispose.Add(_latestFrame);
                    _latestFrame = nextFrame;
                    _latestSerial++;
                }
            }
            foreach (var d in toDispose)
            {
                try { d.Dispose(); } catch { }
            }
        }

        private async Task<bool> WaitForSerialGreaterThanAsync(long minSerial, int timeoutMs, CancellationToken ct)
        {
            TaskCompletionSource<long> tcs;
            lock (_frameLock)
            {
                if (_callbackError != null)
                    throw _callbackError;
                if (_disposed || _itemClosed)
                    return false;
                if (_latestFrame != null && _latestSerial > minSerial)
                    return true;
                if (timeoutMs <= 0)
                    return false;

                tcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiter = tcs;
            }

            using var timeoutCts = new CancellationTokenSource(timeoutMs);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, ct);
            using var reg = linkedCts.Token.Register(() =>
            {
                lock (_frameLock)
                {
                    if (ReferenceEquals(_waiter, tcs))
                        _waiter = null;
                }
                tcs.TrySetResult(0);
            });

            long result = await tcs.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return result > minSerial;
        }

        public async Task<T?> WithFrameAsync<T>(
            long afterSerial,
            int timeoutMs,
            bool warmupBlankCheck,
            Func<Direct3D11CaptureFrame, long, bool, Task<T>> reader,
            CancellationToken ct)
        {
            await _opLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (IsClosed) return default;
                LastUsedUtc = DateTime.UtcNow;

                var sw = Stopwatch.StartNew();
                int clampedTimeout = Math.Clamp(timeoutMs, 1, 10000);

                // Refresh stream if window resized; on post-input regular reads, briefly wait for a fresh DWM frame without tearing down the stream.
                var currentItemSize = _item.Size;
                bool itemResized = currentItemSize.Width != _lastItemSize.Width ||
                                   currentItemSize.Height != _lastItemSize.Height;
                long pendingInputTicks = afterSerial == 0
                    ? Interlocked.Exchange(ref _inputMarkerRelativeTicks, 0)
                    : 0;

                DrainPoolLocked();

                bool needRestart = itemResized && currentItemSize.Width > 0 && currentItemSize.Height > 0;
                if (!needRestart && pendingInputTicks > 0 && clampedTimeout > 1)
                {
                    bool frameIsFresh;
                    long curSerial;
                    lock (_frameLock)
                    {
                        curSerial = _latestSerial;
                        frameIsFresh = _latestFrame != null &&
                                       _latestFrame.SystemRelativeTime.Ticks >= pendingInputTicks;
                    }
                    if (!frameIsFresh)
                    {
                        // Give DWM a short chance to deliver a natural post-input frame, then reuse latest cached frame if static.
                        int waitBudget = Math.Min(90, clampedTimeout);
                        await WaitForSerialGreaterThanAsync(curSerial, waitBudget, ct).ConfigureAwait(false);
                    }
                }

                if (needRestart)
                {
                    var restartSize = _item.Size;
                    if (restartSize.Width <= 0 || restartSize.Height <= 0)
                        return default;
                    StartStreamLocked(restartSize);
                }

                long targetAfter = afterSerial;
                for (int resizeAttempt = 0; resizeAttempt < 3; resizeAttempt++)
                {
                    DrainPoolLocked();
                    int remaining = Math.Max(0, clampedTimeout - (int)sw.ElapsedMilliseconds);

                    bool haveFrame;
                    lock (_frameLock)
                    {
                        if (_callbackError != null) throw _callbackError;
                        haveFrame = _latestFrame != null && _latestSerial > targetAfter;
                    }

                    if (!haveFrame)
                    {
                        if (remaining <= 0)
                            return default;
                        bool arrived = await WaitForSerialGreaterThanAsync(targetAfter, remaining, ct).ConfigureAwait(false);
                        if (!arrived)
                            return default;
                    }

                    // Detach frame reference under lock so FrameArrived cannot dispose it while we read GPU pixels!
                    Direct3D11CaptureFrame? frame = null;
                    long serial = 0;
                    lock (_frameLock)
                    {
                        if (_disposed || _itemClosed || _latestFrame == null)
                            return default;
                        frame = _latestFrame;
                        _latestFrame = null;
                        serial = _latestSerial;
                    }

                    try
                    {
                        var content = frame.ContentSize;
                        if (content.Width > 0 && content.Height > 0 &&
                            (content.Width != _poolSize.Width || content.Height != _poolSize.Height))
                        {
                            // Frame content size differs from pool texture; recreate pool cleanly and grab next frame.
                            frame.Dispose();
                            frame = null;
                            StartStreamLocked(content);
                            targetAfter = serial;
                            continue;
                        }

                        bool isFirstWarmup = warmupBlankCheck && !_warmedUp;
                        T result = await reader(frame, serial, isFirstWarmup).ConfigureAwait(false);
                        _warmedUp = true;
                        return result;
                    }
                    finally
                    {
                        // Put back as latest ONLY if nothing newer arrived while reading, so subsequent reads
                        // without afterSerial can reuse the already-present frame with zero latency.
                        if (frame != null)
                        {
                            bool shouldDispose = true;
                            lock (_frameLock)
                            {
                                if (!_disposed && !_itemClosed && _latestFrame == null && _latestSerial == serial)
                                {
                                    _latestFrame = frame;
                                    shouldDispose = false;
                                }
                            }
                            if (shouldDispose)
                            {
                                try { frame.Dispose(); } catch { }
                            }
                        }
                    }
                }

                return default;
            }
            finally
            {
                try { _opLock.Release(); } catch (ObjectDisposedException) { }
            }
        }

        public void RequestDispose()
        {
            TaskCompletionSource<long>? pendingWaiter = null;
            bool shouldDisposeCore = false;
            lock (_frameLock)
            {
                if (_disposeRequested) return;
                _disposeRequested = true;
                _disposed = true;
                pendingWaiter = _waiter;
                _waiter = null;
                if (_activeUsers == 0 && !_disposedCore)
                {
                    _disposedCore = true;
                    shouldDisposeCore = true;
                }
            }
            pendingWaiter?.TrySetResult(-1);
            if (shouldDisposeCore)
                DisposeCore();
        }

        public void Dispose() => RequestDispose();

        private void DisposeCore()
        {
            if (_closedHandler != null)
            {
                try { _item.Closed -= _closedHandler; } catch { }
                _closedHandler = null;
            }

            StopStreamLocked();
            _deviceLease.Dispose();
            try { _opLock.Dispose(); } catch { }
        }
    }

    private readonly object _initLock = new();
    private readonly object _sessionsLock = new();
    private readonly Dictionary<IntPtr, PersistentSession> _sessions = new();
    private DeviceResources? _currentDevice;
    private int _disposed;
    private DateTime _lastInitFailureUtc = DateTime.MinValue;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal static bool ShouldWakeWaiter(bool gotNewFrame, bool hasLatestFrame, bool hasWaiter) =>
        gotNewFrame && hasLatestFrame && hasWaiter;

    internal int CachedSessionCount
    {
        get { lock (_sessionsLock) return _sessions.Count; }
    }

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

    public void NotifyWindowInput(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        lock (_sessionsLock)
        {
            if (_sessions.TryGetValue(hwnd, out var session))
            {
                session.MarkInputTime();
            }
        }
    }

    public void InvalidateSession(IntPtr hwnd)
    {
        PersistentSession? removed = null;
        lock (_sessionsLock)
        {
            if (_sessions.Remove(hwnd, out var s))
                removed = s;
        }
        removed?.Dispose();
    }

    public void PruneIdleAndClosedSessions()
    {
        var toDispose = new List<PersistentSession>();
        DateTime now = DateTime.UtcNow;

        lock (_sessionsLock)
        {
            if (_sessions.Count == 0) return;
            var staleKeys = new List<IntPtr>();
            foreach (var kv in _sessions)
            {
                var s = kv.Value;
                bool expired = (now - s.LastUsedUtc) > SessionIdleTtl;
                bool dead = s.IsClosed || !NativeMethods.IsWindow(s.Hwnd) || NativeMethods.IsIconic(s.Hwnd);
                if (!dead)
                {
                    NativeMethods.GetWindowThreadProcessId(s.Hwnd, out uint livePid);
                    if (livePid == 0 || livePid != s.Pid)
                        dead = true;
                }
                if (expired || dead)
                {
                    staleKeys.Add(kv.Key);
                    toDispose.Add(s);
                }
            }
            foreach (var k in staleKeys)
                _sessions.Remove(k);
        }

        foreach (var s in toDispose)
            s.Dispose();
    }

    private void ClearAllSessions()
    {
        List<PersistentSession> all;
        lock (_sessionsLock)
        {
            all = _sessions.Values.ToList();
            _sessions.Clear();
        }
        foreach (var s in all)
            s.Dispose();
    }

    private PersistentSession? TryAcquireSession(IntPtr hwnd)
    {
        if (IsDisposed || hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd) || NativeMethods.IsIconic(hwnd))
            return null;

        NativeMethods.GetWindowThreadProcessId(hwnd, out uint livePid);
        if (livePid == 0) return null;

        PruneIdleAndClosedSessions();

        lock (_sessionsLock)
        {
            if (IsDisposed) return null;
            if (_sessions.TryGetValue(hwnd, out var existing) &&
                !existing.IsClosed &&
                existing.Pid == livePid &&
                existing.TryAcquireUse())
            {
                existing.LastUsedUtc = DateTime.UtcNow;
                return existing;
            }
        }

        var lease = AcquireDeviceLease();
        if (lease == null) return null;

        GraphicsCaptureItem? item = CreateItemForWindow(hwnd);
        if (item == null || item.Size.Width <= 0 || item.Size.Height <= 0)
        {
            lease.Dispose();
            return null;
        }

        PersistentSession created;
        try
        {
            created = new PersistentSession(hwnd, livePid, lease, item);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            lease.Dispose();
            return null;
        }

        var toDispose = new List<PersistentSession>();
        PersistentSession? acquired = null;
        lock (_sessionsLock)
        {
            if (IsDisposed)
            {
                toDispose.Add(created);
            }
            else if (created.TryAcquireUse())
            {
                if (_sessions.TryGetValue(hwnd, out var old))
                {
                    toDispose.Add(old);
                    _sessions.Remove(hwnd);
                }

                while (_sessions.Count >= MaxCachedSessions)
                {
                    var oldest = _sessions.OrderBy(kv => kv.Value.LastUsedUtc).First();
                    toDispose.Add(oldest.Value);
                    _sessions.Remove(oldest.Key);
                }

                _sessions[hwnd] = created;
                acquired = created;
            }
            else
            {
                toDispose.Add(created);
            }
        }

        foreach (var d in toDispose)
            d.RequestDispose();

        return acquired;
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
        ClearAllSessions();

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
            if (IsDisposed)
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

    private static async Task<(byte[] Pixels, int TexW, int ContentW, int ContentH)?> ReadFramePixelsFallbackAsync(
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

    private static async Task<(byte[] Pixels, int Stride, int CopyW, int CopyH, int FullW, int FullH)?> ReadFramePremultipliedAsync(
        DeviceResources device,
        Direct3D11CaptureFrame frame,
        PixelRect? region,
        CancellationToken ct)
    {
        if (device.TryReadRegionBgra(
                frame,
                region,
                out byte[]? gpuPixels,
                out int copyW,
                out int copyH,
                out int contentW,
                out int contentH,
                out int hr))
        {
            return (gpuPixels!, copyW * 4, copyW, copyH, contentW, contentH);
        }

        if (hr != 0 && IsDeviceLostHResult(hr))
        {
            throw new COMException($"D3D11 readback failed with device-lost HRESULT 0x{hr:X8}.", hr);
        }

        // SoftwareBitmap fallback if D3D11 interop unavailable on unusual driver.
        var soft = await ReadFramePixelsFallbackAsync(frame, ct).ConfigureAwait(false);
        if (soft == null) return null;

        int fw = soft.Value.ContentW;
        int fh = soft.Value.ContentH;
        if (!region.HasValue)
        {
            return (soft.Value.Pixels, soft.Value.TexW * 4, fw, fh, fw, fh);
        }

        var r = region.Value;
        if (r.X < 0 || r.Y < 0 || r.Width <= 0 || r.Height <= 0 || r.X + r.Width > fw || r.Y + r.Height > fh)
            return null;

        int srcStride = soft.Value.TexW * 4;
        int dstStride = r.Width * 4;
        byte[] cropped = new byte[dstStride * r.Height];
        for (int y = 0; y < r.Height; y++)
        {
            System.Buffer.BlockCopy(soft.Value.Pixels, (r.Y + y) * srcStride + r.X * 4, cropped, y * dstStride, dstStride);
        }
        return (cropped, dstStride, r.Width, r.Height, fw, fh);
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

    public async Task<(BgraFrame Frame, int FullWidth, int FullHeight, long Serial, long SessionId)?> TryCaptureWindowBgraAsync(
        IntPtr hwnd,
        PixelRect? region = null,
        long afterSerial = 0,
        int timeoutMs = 850,
        CancellationToken ct = default)
    {
        int clampedTimeoutMs = Math.Clamp(timeoutMs, 1, 10000);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var session = TryAcquireSession(hwnd);
            if (session == null) return null;

            try
            {
                var sw = Stopwatch.StartNew();
                var captured = await session.WithFrameAsync<(byte[] Pixels, int Stride, int CopyW, int CopyH, int FullW, int FullH, long Serial, bool NeedsWarmup)?>(
                    afterSerial: afterSerial,
                    timeoutMs: clampedTimeoutMs,
                    warmupBlankCheck: afterSerial == 0 && !region.HasValue,
                    reader: async (frame, serial, isFirstWarmup) =>
                    {
                        var data = await ReadFramePremultipliedAsync(session.DeviceResources, frame, region, ct).ConfigureAwait(false);
                        if (data == null) return null;
                        bool needsWarmup = false;
                        if (isFirstWarmup)
                        {
                            var (allT, allB) = InspectBgraBufferBlank(data.Value.Pixels, data.Value.Stride / 4, data.Value.CopyW, data.Value.CopyH);
                            needsWarmup = allT || allB;
                        }
                        return (data.Value.Pixels, data.Value.Stride, data.Value.CopyW, data.Value.CopyH, data.Value.FullW, data.Value.FullH, serial, needsWarmup);
                    },
                    ct: ct).ConfigureAwait(false);

                if (captured == null)
                {
                    if (session.IsClosed) InvalidateSession(hwnd);
                    LastError = session.IsClosed
                        ? "Target window closed during WGC capture."
                        : $"WGC frame arrival timed out after {clampedTimeoutMs}ms.";
                    return null;
                }

                var best = captured.Value;

                // First-frame warmup on newly created session if initial frame is blank/all-zero.
                if (best.NeedsWarmup)
                {
                    int remainingMs = Math.Min(220, clampedTimeoutMs - (int)sw.ElapsedMilliseconds);
                    if (remainingMs >= 30 && !session.IsClosed)
                    {
                        var second = await session.WithFrameAsync<(byte[] Pixels, int Stride, int CopyW, int CopyH, int FullW, int FullH, long Serial)?>(
                            afterSerial: best.Serial,
                            timeoutMs: remainingMs,
                            warmupBlankCheck: false,
                            reader: async (frame, serial, _) =>
                            {
                                var data = await ReadFramePremultipliedAsync(session.DeviceResources, frame, region, ct).ConfigureAwait(false);
                                return data == null ? null : (data.Value.Pixels, data.Value.Stride, data.Value.CopyW, data.Value.CopyH, data.Value.FullW, data.Value.FullH, serial);
                            },
                            ct: ct).ConfigureAwait(false);

                        if (second != null)
                        {
                            var (firstT, firstB) = InspectBgraBufferBlank(best.Pixels, best.Stride / 4, best.CopyW, best.CopyH);
                            var (secT, secB) = InspectBgraBufferBlank(second.Value.Pixels, second.Value.Stride / 4, second.Value.CopyW, second.Value.CopyH);
                            if ((!secT && !secB) || (firstT && !secT))
                            {
                                best = (second.Value.Pixels, second.Value.Stride, second.Value.CopyW, second.Value.CopyH, second.Value.FullW, second.Value.FullH, second.Value.Serial, false);
                            }
                        }
                    }
                }

                var bgra = BgraFrame.FromPremultipliedBgra(best.Pixels, best.Stride, best.CopyW, best.CopyH);
                LastError = null;
                return (bgra, best.FullW, best.FullH, best.Serial, session.SessionId);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ComputerUseException)
            {
                throw;
            }
            catch (Exception ex) when (attempt == 0 && IsDeviceLostException(ex))
            {
                LastError = $"WGC device lost (hr=0x{ex.HResult:X8}): {ex.Message}";
                InvalidateDevice(session.DeviceResources);
            }
            catch (COMException comEx)
            {
                InvalidateSession(hwnd);
                LastError = $"WGC COM error 0x{comEx.HResult:X8}: {comEx.Message}";
                return null;
            }
            catch (Exception ex)
            {
                InvalidateSession(hwnd);
                LastError = ex.Message;
                return null;
            }
            finally
            {
                session.ReleaseUse();
            }
        }

        return null;
    }

    public async Task<(int[] Colors, int FullWidth, int FullHeight, long Serial)?> TrySampleWindowPixelsAsync(
        IntPtr hwnd,
        IReadOnlyList<PixelPoint> points,
        long afterSerial = 0,
        int waitMs = 0,
        CancellationToken ct = default)
    {
        if (points == null || points.Count == 0)
            throw new ComputerUseException(ComputerUseErrorCodes.InvalidArgument, "read_pixels", "none", "At least one pixel point is required.");

        int effectiveTimeout = waitMs > 0 ? Math.Clamp(waitMs, 10, 10000) : 850;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var session = TryAcquireSession(hwnd);
            if (session == null) return null;

            try
            {
                async Task<(int[] Colors, int FullW, int FullH, long Serial)?> ReadPointsFromFrame(
                    Direct3D11CaptureFrame frame,
                    long serial,
                    bool _)
                {
                    if (session.DeviceResources.TrySamplePointsRgb(
                            frame,
                            points,
                            out int[]? colors,
                            out int fullW,
                            out int fullH,
                            out int hr))
                    {
                        return (colors!, fullW, fullH, serial);
                    }

                    if (hr != 0 && IsDeviceLostHResult(hr))
                        throw new COMException($"D3D11 point sample failed with device-lost HRESULT 0x{hr:X8}.", hr);

                    // Fallback to full SoftwareBitmap copy if D3D11 staging failed.
                    var data = await ReadFramePixelsFallbackAsync(frame, ct).ConfigureAwait(false);
                    if (data == null) return null;
                    var bgra = BgraFrame.FromPremultipliedBgra(data.Value.Pixels, data.Value.TexW * 4, data.Value.ContentW, data.Value.ContentH);
                    return (bgra.ReadPixelsRgb(points), data.Value.ContentW, data.Value.ContentH, serial);
                }

                var sampled = await session.WithFrameAsync<(int[] Colors, int FullW, int FullH, long Serial)?>(
                    afterSerial: waitMs > 0 ? afterSerial : 0,
                    timeoutMs: effectiveTimeout,
                    warmupBlankCheck: false,
                    reader: ReadPointsFromFrame,
                    ct: ct).ConfigureAwait(false);

                // If waiting for a newer frame timed out, immediately read the already-cached frame with zero extra wait.
                if (sampled == null && waitMs > 0 && afterSerial > 0 && !session.IsClosed)
                {
                    sampled = await session.WithFrameAsync<(int[] Colors, int FullW, int FullH, long Serial)?>(
                        afterSerial: 0,
                        timeoutMs: 1,
                        warmupBlankCheck: false,
                        reader: ReadPointsFromFrame,
                        ct: ct).ConfigureAwait(false);
                }

                if (sampled != null)
                {
                    LastError = null;
                    return sampled;
                }

                if (session.IsClosed) InvalidateSession(hwnd);
                return null;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ComputerUseException)
            {
                throw;
            }
            catch (Exception ex) when (attempt == 0 && IsDeviceLostException(ex))
            {
                LastError = $"WGC device lost (hr=0x{ex.HResult:X8}): {ex.Message}";
                InvalidateDevice(session.DeviceResources);
            }
            catch (COMException comEx)
            {
                InvalidateSession(hwnd);
                LastError = $"WGC COM error 0x{comEx.HResult:X8}: {comEx.Message}";
                return null;
            }
            catch (Exception ex)
            {
                InvalidateSession(hwnd);
                LastError = ex.Message;
                return null;
            }
            finally
            {
                session.ReleaseUse();
            }
        }

        return null;
    }

    public async Task<Bitmap?> TryCaptureWindowAsync(IntPtr hwnd, int timeoutMs = 850, CancellationToken ct = default)
    {
        var captured = await TryCaptureWindowBgraAsync(hwnd, region: null, afterSerial: 0, timeoutMs: timeoutMs, ct: ct)
            .ConfigureAwait(false);
        if (captured == null) return null;
        return captured.Value.Frame.ToBitmap();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        ClearAllSessions();

        DeviceResources? toRelease;
        lock (_initLock)
        {
            toRelease = _currentDevice;
            _currentDevice = null;
        }
        toRelease?.Release();
    }
}
