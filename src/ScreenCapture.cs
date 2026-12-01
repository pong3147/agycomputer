using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using static ComputerUseServer.NativeMethods;

namespace ComputerUseServer;

internal readonly record struct BlankAnalysis(bool IsAllTransparent, bool IsAllBlack, bool IsUniformColor);

public sealed class RegionInspectResult
{
    public string Status { get; set; } = "ok";
    public WindowInfo? Window { get; set; }
    public string Region { get; set; } = "";
    public ScreenshotInfo? Screenshot { get; set; }
    public List<OcrLineInfo>? Ocr { get; set; }
    public string? OcrText { get; set; }
}

public sealed class ScreenCapture : IDisposable
{
    private readonly string _tempDir;
    private readonly WgcCapture _wgc = new();
    private int _saveCounter;
    private const int DefaultMaxRetainedTempFiles = 80;

    public bool IsWgcSupported => _wgc.IsSupported;
    public string? WgcLastError => _wgc.LastError;

    public bool TryWarmUpWgc(out string? error) => _wgc.TryWarmUpDevice(out error);

    public ScreenCapture()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "antigravity_computer_use");
        Directory.CreateDirectory(_tempDir);
        PruneTempFiles(_tempDir, DefaultMaxRetainedTempFiles);
    }

    public List<MonitorInfoDto> ListMonitors()
    {
        var monitors = new List<MonitorInfoDto>();
        int idx = 0;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(hMon, ref mi))
            {
                monitors.Add(new MonitorInfoDto
                {
                    Index = idx++,
                    IsPrimary = (mi.dwFlags & MONITORINFOF_PRIMARY) != 0,
                    X = mi.rcMonitor.Left,
                    Y = mi.rcMonitor.Top,
                    Width = mi.rcMonitor.Width,
                    Height = mi.rcMonitor.Height
                });
            }
            return true;
        }, IntPtr.Zero);
        return monitors;
    }

    internal static (Rectangle? CropRect, RECT OriginRect) ComputeWgcCropAndOrigin(Size bmpSize, RECT winRect, RECT extRect)
    {
        if (Math.Abs(bmpSize.Width - extRect.Width) <= 2 && Math.Abs(bmpSize.Height - extRect.Height) <= 2)
        {
            return (null, extRect);
        }

        if (Math.Abs(bmpSize.Width - winRect.Width) <= 2 && Math.Abs(bmpSize.Height - winRect.Height) <= 2)
        {
            int cropX = Math.Clamp(extRect.Left - winRect.Left, 0, Math.Max(0, bmpSize.Width - 1));
            int cropY = Math.Clamp(extRect.Top - winRect.Top, 0, Math.Max(0, bmpSize.Height - 1));
            int cropW = Math.Clamp(extRect.Width, 1, bmpSize.Width - cropX);
            int cropH = Math.Clamp(extRect.Height, 1, bmpSize.Height - cropY);

            if (cropX > 0 || cropY > 0 || cropW < bmpSize.Width || cropH < bmpSize.Height)
            {
                return (new Rectangle(cropX, cropY, cropW, cropH), extRect);
            }
            return (null, extRect);
        }

        // Fallback: preserve alignment with captured bitmap origin rather than pairing uncropped pixels with shifted extRect.
        var fallbackOrigin = new RECT
        {
            Left = winRect.Left,
            Top = winRect.Top,
            Right = winRect.Left + bmpSize.Width,
            Bottom = winRect.Top + bmpSize.Height
        };
        return (null, fallbackOrigin);
    }

    /// <summary>
    /// Captures full physical-resolution visible bitmap of a window using 3-tier fallback:
    /// 1) Windows.Graphics.Capture (WGC - works for DirectX/Vulkan/OpenGL games & occluded windows)
    /// 2) PrintWindow(PW_RENDERFULLCONTENT) (occluded-safe Win32/Electron/UWP)
    /// 3) CopyFromScreen (visible screen fallback)
    /// </summary>
    private async Task<(Bitmap? Bitmap, RECT ExtRect, string Method)> CaptureRawWindowBitmapAsync(
        IntPtr hwnd,
        bool preferWgc = true,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsWindow(hwnd) || IsIconic(hwnd))
            return (null, default, "none");

        if (!GetWindowRect(hwnd, out RECT winRect) || winRect.Width <= 0 || winRect.Height <= 0)
            return (null, default, "none");

        RECT extRect = WindowManager.GetVisibleBounds(hwnd);
        if (extRect.Width <= 0 || extRect.Height <= 0)
            extRect = winRect;

        int cropX = Math.Clamp(extRect.Left - winRect.Left, 0, Math.Max(0, winRect.Width - 1));
        int cropY = Math.Clamp(extRect.Top - winRect.Top, 0, Math.Max(0, winRect.Height - 1));
        int cropW = Math.Clamp(extRect.Width, 1, winRect.Width - cropX);
        int cropH = Math.Clamp(extRect.Height, 1, winRect.Height - cropY);

        Bitmap? darkWgcFallback = null;
        RECT darkWgcOrigin = extRect;

        // Tier 1: Windows.Graphics.Capture (WGC)
        if (preferWgc && _wgc.IsSupported)
        {
            Bitmap? wgcBmp = await _wgc.TryCaptureWindowAsync(hwnd, ct: ct).ConfigureAwait(false);
            if (wgcBmp != null)
            {
                var (cropRect, originRect) = ComputeWgcCropAndOrigin(wgcBmp.Size, winRect, extRect);
                Bitmap candidate = wgcBmp;
                if (cropRect.HasValue)
                {
                    candidate = wgcBmp.Clone(cropRect.Value, PixelFormat.Format32bppArgb);
                    wgcBmp.Dispose();
                }

                var analysis = AnalyzeBitmapBlank(candidate);
                if (!analysis.IsAllTransparent && !analysis.IsAllBlack)
                {
                    return (candidate, originRect, "wgc");
                }

                if (analysis.IsAllBlack && !analysis.IsAllTransparent)
                {
                    // Could be a genuinely pitch-black loading screen; keep as fallback if PrintWindow/screen also yield nothing.
                    darkWgcFallback = candidate;
                    darkWgcOrigin = originRect;
                }
                else
                {
                    candidate.Dispose();
                }
            }
        }

        // Tier 2: PrintWindow(PW_RENDERFULLCONTENT)
        try
        {
            ct.ThrowIfCancellationRequested();
            using var fullBmp = new Bitmap(winRect.Width, winRect.Height, PixelFormat.Format32bppArgb);
            bool pwOk;
            using (var g = Graphics.FromImage(fullBmp))
            {
                IntPtr hdc = g.GetHdc();
                try { pwOk = PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT); }
                finally { g.ReleaseHdc(hdc); }
            }

            if (pwOk)
            {
                var cropped = fullBmp.Clone(new Rectangle(cropX, cropY, cropW, cropH), PixelFormat.Format32bppArgb);
                var analysis = AnalyzeBitmapBlank(cropped);
                if (!analysis.IsAllTransparent && !analysis.IsUniformColor)
                {
                    darkWgcFallback?.Dispose();
                    return (cropped, extRect, "print_window");
                }
                cropped.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            darkWgcFallback?.Dispose();
            throw;
        }
        catch { }

        // Tier 3: Screen region fallback
        try
        {
            ct.ThrowIfCancellationRequested();
            var fallback = new Bitmap(extRect.Width, extRect.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(fallback))
            {
                g.CopyFromScreen(extRect.Left, extRect.Top, 0, 0, new Size(extRect.Width, extRect.Height), CopyPixelOperation.SourceCopy);
            }
            var analysis = AnalyzeBitmapBlank(fallback);
            if (!analysis.IsAllTransparent && !analysis.IsAllBlack)
            {
                darkWgcFallback?.Dispose();
                return (fallback, extRect, "screen_fallback");
            }
            if (darkWgcFallback != null)
            {
                fallback.Dispose();
                return (darkWgcFallback, darkWgcOrigin, "wgc");
            }
            return (fallback, extRect, "screen_fallback");
        }
        catch (OperationCanceledException)
        {
            darkWgcFallback?.Dispose();
            throw;
        }
        catch
        {
            if (darkWgcFallback != null)
                return (darkWgcFallback, darkWgcOrigin, "wgc");
            return (null, extRect, "failed");
        }
    }

    public async Task<(ScreenshotInfo? Info, CachedScreenshot? Cached)> CaptureWindowAsync(
        WindowInfo win,
        SessionState state,
        int maxWidth = 1440,
        int zIndex = 0,
        bool isPopup = false,
        IReadOnlyList<CachedElement>? annotateElements = null,
        string? outputPath = null,
        bool preferWgc = true,
        string format = "png",
        int quality = 85,
        bool preserveLosslessForOcr = false,
        CancellationToken ct = default)
    {
        IntPtr hwnd = new(win.Id);
        var (cropped, extRect, captureMethod) = await CaptureRawWindowBitmapAsync(hwnd, preferWgc, ct).ConfigureAwait(false);
        if (cropped == null)
            return (null, null);

        try
        {
            int physW = cropped.Width;
            int physH = cropped.Height;

            if (maxWidth > 0 && physW > maxWidth)
            {
                int newW = maxWidth;
                int newH = Math.Max(1, (int)Math.Round(physH * (newW / (double)physW)));
                var resized = ResizeBitmap(cropped, newW, newH);
                cropped.Dispose();
                cropped = resized;
            }

            double scaleX = physW / (double)cropped.Width;
            double scaleY = physH / (double)cropped.Height;

            if (annotateElements != null && annotateElements.Count > 0)
            {
                DrawSetOfMarks(cropped, annotateElements, extRect.Left, extRect.Top, scaleX, scaleY);
            }

            return SaveAndRegister(
                cropped, state, win.Id, extRect.Left, extRect.Top, physW, physH,
                zIndex, captureMethod, isPopup, outputPath, format, quality, preserveLosslessForOcr);
        }
        finally
        {
            cropped.Dispose();
        }
    }

    /// <summary>
    /// Captures a specific region of a window at full native resolution, optionally upscales it (zoom),
    /// registers its exact screenshot_id mapping for clicking, and runs native Korean/English Windows OCR.
    /// Ideal for game HUDs, minimaps, HP/MP bars, dialogue boxes, item tooltips, and small UI areas.
    /// </summary>
    public async Task<RegionInspectResult> CaptureRegionAsync(
        WindowInfo win,
        SessionState state,
        string? regionPreset = null,
        double? x = null,
        double? y = null,
        double? width = null,
        double? height = null,
        double zoom = 2.0,
        bool includeOcr = true,
        bool preferWgc = true,
        string format = "png",
        int quality = 85,
        CancellationToken ct = default)
    {
        IntPtr hwnd = new(win.Id);
        var (fullBmp, extRect, captureMethod) = await CaptureRawWindowBitmapAsync(hwnd, preferWgc, ct).ConfigureAwait(false);
        if (fullBmp == null)
            throw new InvalidOperationException($"Failed to capture window {win.Id} ('{win.Title}') for region inspection.");

        try
        {
            int fw = fullBmp.Width;
            int fh = fullBmp.Height;
            var (rx, ry, rw, rh, label) = ResolveRegionRect(fw, fh, regionPreset, x, y, width, height);

            using var regionBmp = fullBmp.Clone(new Rectangle(rx, ry, rw, rh), PixelFormat.Format32bppArgb);

            double clampedZoom = Math.Clamp(zoom, 0.5, 4.0);
            int targetW = Math.Clamp((int)Math.Round(rw * clampedZoom), 16, 2200);
            int targetH = Math.Clamp((int)Math.Round(rh * clampedZoom), 16, 2200);

            Bitmap outputBmp = (targetW != rw || targetH != rh)
                ? ResizeBitmap(regionBmp, targetW, targetH)
                : regionBmp;

            try
            {
                int originX = extRect.Left + rx;
                int originY = extRect.Top + ry;
                var (info, cached) = SaveAndRegister(
                    outputBmp, state, win.Id, originX, originY, rw, rh,
                    zIndex: 0, captureMethod: $"{captureMethod}_region", isPopup: false, outputPath: null,
                    format: format, quality: quality, preserveLosslessForOcr: includeOcr);

                if (cached != null)
                    state.SaveDesktopScreenshot(cached);

                List<OcrLineInfo>? ocrLines = null;
                string? ocrText = null;
                byte[]? ocrSource = info.LosslessPngBytes ?? info.ImageBytes;
                if (includeOcr && ocrSource != null)
                {
                    ocrLines = await RunWindowsOcrAsync(ocrSource).ConfigureAwait(false);
                    if (ocrLines.Count > 0)
                        ocrText = string.Join("\n", ocrLines.Select(l => l.Text));
                }

                return new RegionInspectResult
                {
                    Status = "ok",
                    Window = win,
                    Region = label,
                    Screenshot = info,
                    Ocr = ocrLines,
                    OcrText = ocrText
                };
            }
            finally
            {
                if (!ReferenceEquals(outputBmp, regionBmp))
                    outputBmp.Dispose();
            }
        }
        finally
        {
            fullBmp.Dispose();
        }
    }

    private static (int X, int Y, int W, int H, string Label) ResolveRegionRect(
        int fw, int fh, string? preset, double? x, double? y, double? w, double? h)
    {
        if (x.HasValue && y.HasValue && w.HasValue && h.HasValue)
        {
            bool normalized = x.Value <= 1.0 && y.Value <= 1.0 && w.Value <= 1.0 && h.Value <= 1.0 &&
                              x.Value >= 0 && y.Value >= 0 && w.Value > 0 && h.Value > 0;
            int px = normalized ? (int)Math.Round(x.Value * fw) : (int)Math.Round(x.Value);
            int py = normalized ? (int)Math.Round(y.Value * fh) : (int)Math.Round(y.Value);
            int pw = normalized ? (int)Math.Round(w.Value * fw) : (int)Math.Round(w.Value);
            int ph = normalized ? (int)Math.Round(h.Value * fh) : (int)Math.Round(h.Value);

            px = Math.Clamp(px, 0, Math.Max(0, fw - 1));
            py = Math.Clamp(py, 0, Math.Max(0, fh - 1));
            pw = Math.Clamp(pw, 1, fw - px);
            ph = Math.Clamp(ph, 1, fh - py);
            return (px, py, pw, ph, $"custom({px},{py},{pw}x{ph})");
        }

        string p = (preset ?? "center").Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
        (double nx, double ny, double nw, double nh) = p switch
        {
            "top_left" or "minimap_tl" => (0.0, 0.0, 0.35, 0.35),
            "top_right" or "minimap_tr" => (0.65, 0.0, 0.35, 0.35),
            "bottom_left" or "minimap_bl" => (0.0, 0.65, 0.35, 0.35),
            "bottom_right" or "minimap_br" => (0.65, 0.65, 0.35, 0.35),
            "top" or "hud_top" => (0.0, 0.0, 1.0, 0.28),
            "bottom" or "dialog_bottom" or "subtitle" => (0.05, 0.65, 0.90, 0.34),
            "left" => (0.0, 0.0, 0.45, 1.0),
            "right" => (0.55, 0.0, 0.45, 1.0),
            "center" => (0.20, 0.20, 0.60, 0.60),
            "full" => (0.0, 0.0, 1.0, 1.0),
            _ => (0.20, 0.20, 0.60, 0.60)
        };

        int rx = Math.Clamp((int)Math.Round(nx * fw), 0, Math.Max(0, fw - 1));
        int ry = Math.Clamp((int)Math.Round(ny * fh), 0, Math.Max(0, fh - 1));
        int rw = Math.Clamp((int)Math.Round(nw * fw), 1, fw - rx);
        int rh = Math.Clamp((int)Math.Round(nh * fh), 1, fh - ry);
        return (rx, ry, rw, rh, p);
    }

    public ScreenshotInfo CaptureDesktop(
        SessionState state,
        int? monitorIndex = null,
        bool drawGrid = false,
        bool drawCursor = true,
        int maxWidth = 1600,
        string? outputPath = null,
        string format = "png",
        int quality = 85)
    {
        int capX, capY, capW, capH;
        var monitors = ListMonitors();

        if (monitorIndex == -1)
        {
            capX = GetSystemMetrics(SM_XVIRTUALSCREEN);
            capY = GetSystemMetrics(SM_YVIRTUALSCREEN);
            capW = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            capH = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        }
        else if (monitorIndex.HasValue && monitorIndex.Value >= 0 && monitorIndex.Value < monitors.Count)
        {
            var m = monitors[monitorIndex.Value];
            capX = m.X; capY = m.Y; capW = m.Width; capH = m.Height;
        }
        else
        {
            var primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
            if (primary != null)
            {
                capX = primary.X; capY = primary.Y; capW = primary.Width; capH = primary.Height;
            }
            else
            {
                capX = 0; capY = 0;
                capW = GetSystemMetrics(SM_CXSCREEN);
                capH = GetSystemMetrics(SM_CYSCREEN);
            }
        }

        using var rawBmp = new Bitmap(capW, capH, PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(rawBmp);
            g.CopyFromScreen(capX, capY, 0, 0, new Size(capW, capH), CopyPixelOperation.SourceCopy);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Desktop screen capture failed ({ex.Message}). Ensure the Windows desktop is unlocked and the server is running on an interactive desktop (via MCP, not a sandboxed shell).",
                ex);
        }

        Bitmap finalBmp = rawBmp;
        bool ownsFinal = false;
        if (maxWidth > 0 && capW > maxWidth)
        {
            int newW = maxWidth;
            int newH = Math.Max(1, (int)Math.Round(capH * (newW / (double)capW)));
            finalBmp = ResizeBitmap(rawBmp, newW, newH);
            ownsFinal = true;
        }

        try
        {
            double scaleX = capW / (double)finalBmp.Width;
            double scaleY = capH / (double)finalBmp.Height;

            if (drawGrid || drawCursor)
            {
                DrawOptionalOverlay(finalBmp, capX, capY, scaleX, scaleY, drawGrid, drawCursor);
            }

            var (info, cached) = SaveAndRegister(
                finalBmp, state, windowId: 0, capX, capY, capW, capH,
                zIndex: 0, captureMethod: "desktop_screen", isPopup: false, outputPath: outputPath,
                format: format, quality: quality);
            if (cached != null)
                state.SaveDesktopScreenshot(cached);
            return info;
        }
        finally
        {
            if (ownsFinal) finalBmp.Dispose();
        }
    }

    internal static (byte[] Bytes, string MimeType, string Extension) EncodeBitmap(Bitmap bmp, string format = "png", int quality = 85)
    {
        string norm = (format ?? "png").Trim().ToLowerInvariant();
        if (norm is "jpeg" or "jpg")
        {
            var codec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
            if (codec != null)
            {
                using var ms = new MemoryStream();
                using var ep = new EncoderParameters(1);
                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Math.Clamp(quality, 30, 100));
                bmp.Save(ms, codec, ep);
                return (ms.ToArray(), "image/jpeg", ".jpg");
            }
        }

        using var pngMs = new MemoryStream();
        bmp.Save(pngMs, ImageFormat.Png);
        return (pngMs.ToArray(), "image/png", ".png");
    }

    internal static int PruneTempFiles(string directory, int maxRetained = DefaultMaxRetainedTempFiles)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return 0;

        int deleted = 0;
        try
        {
            var files = Directory.EnumerateFiles(directory, "ss_*.*")
                .Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                .Select(f => new FileInfo(f))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .ToList();

            foreach (var fi in files.Skip(Math.Max(0, maxRetained)))
            {
                try
                {
                    fi.Delete();
                    deleted++;
                }
                catch { }
            }
        }
        catch { }

        return deleted;
    }

    private (ScreenshotInfo Info, CachedScreenshot Cached) SaveAndRegister(
        Bitmap bmp,
        SessionState state,
        long windowId,
        int originX,
        int originY,
        int physW,
        int physH,
        int zIndex,
        string captureMethod,
        bool isPopup,
        string? outputPath,
        string format = "png",
        int quality = 85,
        bool preserveLosslessForOcr = false)
    {
        double scaleX = physW / (double)bmp.Width;
        double scaleY = physH / (double)bmp.Height;

        var (encodedBytes, mimeType, ext) = EncodeBitmap(bmp, format, quality);
        byte[]? losslessPngBytes = null;
        if (preserveLosslessForOcr)
        {
            if (mimeType == "image/png")
            {
                losslessPngBytes = encodedBytes;
            }
            else
            {
                (losslessPngBytes, _, _) = EncodeBitmap(bmp, "png", 100);
            }
        }

        string ssId = state.NextScreenshotId();
        string savePath = string.IsNullOrWhiteSpace(outputPath)
            ? Path.Combine(_tempDir, $"{ssId}{ext}")
            : Path.GetFullPath(outputPath);

        string? dir = Path.GetDirectoryName(savePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        File.WriteAllBytes(savePath, encodedBytes);

        if (string.IsNullOrWhiteSpace(outputPath) && Interlocked.Increment(ref _saveCounter) % 10 == 0)
        {
            PruneTempFiles(_tempDir, DefaultMaxRetainedTempFiles);
        }

        var cached = new CachedScreenshot
        {
            Id = ssId,
            WindowId = windowId,
            OriginX = originX,
            OriginY = originY,
            PhysicalWidth = physW,
            PhysicalHeight = physH,
            ImageWidth = bmp.Width,
            ImageHeight = bmp.Height,
            ScaleX = scaleX,
            ScaleY = scaleY,
            CapturedAtUtc = DateTime.UtcNow
        };

        var info = new ScreenshotInfo
        {
            Id = ssId,
            WindowId = windowId,
            Path = savePath.Replace('\\', '/'),
            Width = bmp.Width,
            Height = bmp.Height,
            PhysicalWidth = physW,
            PhysicalHeight = physH,
            OriginX = originX,
            OriginY = originY,
            ScaleX = Math.Round(scaleX, 4),
            ScaleY = Math.Round(scaleY, 4),
            ZIndex = zIndex,
            CaptureMethod = captureMethod,
            IsPopup = isPopup,
            ImageBytes = encodedBytes,
            LosslessPngBytes = losslessPngBytes,
            MimeType = mimeType
        };

        return (info, cached);
    }

    private static Bitmap ResizeBitmap(Bitmap src, int newW, int newH)
    {
        var resized = new Bitmap(newW, newH, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(resized);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(src, 0, 0, newW, newH);
        return resized;
    }

    public (bool Available, string? Language) ProbeWindowsOcr()
    {
        try
        {
            var engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine == null) return (false, null);
            return (true, engine.RecognizerLanguage?.LanguageTag);
        }
        catch
        {
            return (false, null);
        }
    }

    public async Task<List<OcrLineInfo>> RunWindowsOcrAsync(byte[] pngBytes)
    {
        var results = new List<OcrLineInfo>();
        try
        {
            var engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine == null) return results;

            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(pngBytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(stream);
            using var softBmp = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            var ocrResult = await engine.RecognizeAsync(softBmp);

            foreach (var line in ocrResult.Lines)
            {
                if (string.IsNullOrWhiteSpace(line.Text) || line.Words.Count == 0) continue;
                double minX = line.Words.Min(w => w.BoundingRect.X);
                double minY = line.Words.Min(w => w.BoundingRect.Y);
                double maxX = line.Words.Max(w => w.BoundingRect.X + w.BoundingRect.Width);
                double maxY = line.Words.Max(w => w.BoundingRect.Y + w.BoundingRect.Height);

                results.Add(new OcrLineInfo
                {
                    Text = line.Text.Trim(),
                    X = (int)Math.Round(minX),
                    Y = (int)Math.Round(minY),
                    Width = (int)Math.Round(maxX - minX),
                    Height = (int)Math.Round(maxY - minY)
                });
            }
        }
        catch { }
        return results;
    }

    internal static BlankAnalysis AnalyzeBitmapBlank(Bitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        if (w <= 0 || h <= 0)
            return new BlankAnalysis(true, true, true);

        int stepX = Math.Max(1, w / 16);
        int stepY = Math.Max(1, h / 16);
        bool allTransparent = true;
        bool allBlack = true;
        bool uniform = true;
        uint? firstArgb = null;

        var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = Math.Abs(bd.Stride);
            byte[] row = new byte[w * 4];
            for (int y = stepY / 2; y < h; y += stepY)
            {
                IntPtr rowPtr = bd.Stride >= 0
                    ? IntPtr.Add(bd.Scan0, y * bd.Stride)
                    : IntPtr.Add(bd.Scan0, (h - 1 - y) * stride);
                Marshal.Copy(rowPtr, row, 0, row.Length);

                for (int x = stepX / 2; x < w; x += stepX)
                {
                    int off = x * 4;
                    byte b = row[off];
                    byte g = row[off + 1];
                    byte r = row[off + 2];
                    byte a = row[off + 3];

                    if (a != 0) allTransparent = false;
                    if (r != 0 || g != 0 || b != 0) allBlack = false;

                    uint argb = ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
                    if (firstArgb == null) firstArgb = argb;
                    else if (argb != firstArgb.Value) uniform = false;

                    if (!allTransparent && !allBlack && !uniform)
                        return new BlankAnalysis(false, false, false);
                }
            }
        }
        finally
        {
            bmp.UnlockBits(bd);
        }

        return new BlankAnalysis(allTransparent, allBlack, uniform);
    }

    private static void DrawSetOfMarks(
        Bitmap bmp,
        IReadOnlyList<CachedElement> elements,
        int originX,
        int originY,
        double scaleX,
        double scaleY)
    {
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        using var borderPen = new Pen(Color.FromArgb(190, 239, 68, 68), 1.5f);
        using var bgBrush = new SolidBrush(Color.FromArgb(215, 220, 38, 38));
        using var textBrush = new SolidBrush(Color.White);

        foreach (var el in elements)
        {
            if (el.Actions.Count == 0 && !el.HasFocus) continue;
            if (el.ScreenWidth <= 2 || el.ScreenHeight <= 2) continue;

            float rx = (float)((el.ScreenX - originX) / scaleX);
            float ry = (float)((el.ScreenY - originY) / scaleY);
            float rw = (float)(el.ScreenWidth / scaleX);
            float rh = (float)(el.ScreenHeight / scaleY);

            if (rx + rw < 0 || ry + rh < 0 || rx > bmp.Width || ry > bmp.Height) continue;

            g.DrawRectangle(borderPen, rx, ry, rw, rh);

            string label = el.Index.ToString();
            var sz = g.MeasureString(label, font);
            float bx = Math.Clamp(rx, 0, Math.Max(0, bmp.Width - sz.Width - 4));
            float by = Math.Clamp(ry - sz.Height + 2, 0, Math.Max(0, bmp.Height - sz.Height));
            g.FillRectangle(bgBrush, bx, by, sz.Width + 2, sz.Height - 1);
            g.DrawString(label, font, textBrush, bx + 1, by);
        }
    }

    private static void DrawOptionalOverlay(
        Bitmap bmp,
        int originX,
        int originY,
        double scaleX,
        double scaleY,
        bool drawGrid,
        bool drawCursor)
    {
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        if (drawGrid)
        {
            using var minorPen = new Pen(Color.FromArgb(70, 0, 200, 255), 1);
            using var majorPen = new Pen(Color.FromArgb(110, 255, 60, 60), 1);
            using var bgBrush = new SolidBrush(Color.FromArgb(170, 0, 0, 0));
            using var txtBrush = new SolidBrush(Color.Yellow);
            using var font = new Font("Consolas", 8f, FontStyle.Bold);

            for (int x = 100; x < bmp.Width; x += 100)
            {
                g.DrawLine(x % 500 == 0 ? majorPen : minorPen, x, 0, x, bmp.Height);
                g.FillRectangle(bgBrush, x + 2, 2, 34, 14);
                g.DrawString(x.ToString(), font, txtBrush, x + 3, 2);
            }
            for (int y = 100; y < bmp.Height; y += 100)
            {
                g.DrawLine(y % 500 == 0 ? majorPen : minorPen, 0, y, bmp.Width, y);
                g.FillRectangle(bgBrush, 2, y + 2, 34, 14);
                g.DrawString(y.ToString(), font, txtBrush, 3, y + 2);
            }
        }

        if (drawCursor && GetCursorPos(out POINT pt))
        {
            float cx = (float)((pt.X - originX) / scaleX);
            float cy = (float)((pt.Y - originY) / scaleY);
            if (cx >= 0 && cy >= 0 && cx < bmp.Width && cy < bmp.Height)
            {
                using var pen = new Pen(Color.FromArgb(220, 255, 40, 40), 2f);
                g.DrawEllipse(pen, cx - 8, cy - 8, 16, 16);
                g.DrawLine(pen, cx - 13, cy, cx + 13, cy);
                g.DrawLine(pen, cx, cy - 13, cx, cy + 13);
            }
        }
    }

    public void Dispose()
    {
        _wgc.Dispose();
    }
}
