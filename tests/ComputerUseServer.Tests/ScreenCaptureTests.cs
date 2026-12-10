using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using static ComputerUseServer.NativeMethods;

namespace ComputerUseServer.Tests;

public class ScreenCaptureTests
{
    [Fact]
    public void ComputeWgcCropAndPhysicalOriginHandlesExactExtRect()
    {
        var winRect = new RECT { Left = 100, Top = 100, Right = 916, Bottom = 708 };
        var extRect = new RECT { Left = 108, Top = 100, Right = 908, Bottom = 700 };

        var (crop, origin) = ScreenCapture.ComputeWgcCropAndPhysicalOrigin(new Size(800, 600), winRect, extRect);
        Assert.Null(crop);
        Assert.Equal(extRect.Left, origin.Left);
        Assert.Equal(extRect.Top, origin.Top);
        Assert.Equal(extRect.Right, origin.Right);
        Assert.Equal(extRect.Bottom, origin.Bottom);
    }

    [Fact]
    public void ComputeWgcCropAndPhysicalOriginTrimsDwmFrameWhenMatchingWinRect()
    {
        var winRect = new RECT { Left = 100, Top = 100, Right = 916, Bottom = 708 };
        var extRect = new RECT { Left = 108, Top = 100, Right = 908, Bottom = 700 };

        var (crop, origin) = ScreenCapture.ComputeWgcCropAndPhysicalOrigin(new Size(816, 608), winRect, extRect);
        Assert.NotNull(crop);
        Assert.Equal(new Rectangle(8, 0, 800, 600), crop!.Value);
        Assert.Equal(extRect.Left, origin.Left);
        Assert.Equal(extRect.Top, origin.Top);
        Assert.Equal(extRect.Right, origin.Right);
        Assert.Equal(extRect.Bottom, origin.Bottom);
    }

    [Fact]
    public void ComputeWgcCropAndPhysicalOriginPreservesPhysicalExtRectAndScalesOnDpiMismatch()
    {
        // Window with DWM invisible border (winRect 816x608, extRect 800x600 at Left=108, Top=100).
        var winRect = new RECT { Left = 100, Top = 100, Right = 916, Bottom = 708 };
        var extRect = new RECT { Left = 108, Top = 100, Right = 908, Bottom = 700 };

        // Case 1: DPI-virtualized WGC surface matching extRect aspect (640x480 = 80% of 800x600).
        var (cropScaled, physOriginScaled) = ScreenCapture.ComputeWgcCropAndPhysicalOrigin(new Size(640, 480), winRect, extRect);
        Assert.Null(cropScaled);
        Assert.Equal(extRect.Left, physOriginScaled.Left);
        Assert.Equal(extRect.Top, physOriginScaled.Top);
        Assert.Equal(extRect.Right, physOriginScaled.Right);
        Assert.Equal(extRect.Bottom, physOriginScaled.Bottom);
        Assert.Equal(800, physOriginScaled.Width);
        Assert.Equal(600, physOriginScaled.Height);

        var cachedScaled = new CachedScreenshot
        {
            OriginX = physOriginScaled.Left,
            OriginY = physOriginScaled.Top,
            PhysicalWidth = physOriginScaled.Width,
            PhysicalHeight = physOriginScaled.Height,
            ImageWidth = 640,
            ImageHeight = 480,
            ScaleX = physOriginScaled.Width / 640.0,
            ScaleY = physOriginScaled.Height / 480.0
        };
        Assert.Equal((108, 100), cachedScaled.ToScreenPoint(0, 0));
        Assert.Equal((508, 400), cachedScaled.ToScreenPoint(320, 240));
        Assert.Equal((908, 700), cachedScaled.ToScreenPoint(640, 480));

        // Case 2: Mismatched 750x550 surface (closer to winRect aspect) still preserves physical extRect
        // bounds (800x600 at 108,100) and proportionally trims DWM borders instead of using unscaled 750x550.
        var (cropMismatched, physOriginMismatched) = ScreenCapture.ComputeWgcCropAndPhysicalOrigin(new Size(750, 550), winRect, extRect);
        Assert.Equal(extRect.Left, physOriginMismatched.Left);
        Assert.Equal(extRect.Top, physOriginMismatched.Top);
        Assert.Equal(extRect.Right, physOriginMismatched.Right);
        Assert.Equal(extRect.Bottom, physOriginMismatched.Bottom);
        int effectiveW = cropMismatched?.Width ?? 750;
        int effectiveH = cropMismatched?.Height ?? 550;

        var cachedMismatched = new CachedScreenshot
        {
            OriginX = physOriginMismatched.Left,
            OriginY = physOriginMismatched.Top,
            PhysicalWidth = physOriginMismatched.Width,
            PhysicalHeight = physOriginMismatched.Height,
            ImageWidth = effectiveW,
            ImageHeight = effectiveH,
            ScaleX = physOriginMismatched.Width / (double)effectiveW,
            ScaleY = physOriginMismatched.Height / (double)effectiveH
        };
        Assert.Equal((108, 100), cachedMismatched.ToScreenPoint(0, 0));
        Assert.Equal((908, 700), cachedMismatched.ToScreenPoint(effectiveW, effectiveH));
    }

    [Fact]
    public void ComputeWgcCropAndPhysicalOriginProportionallyTrimsScaledDwmBorder()
    {
        // 150% DPI window: physical winRect 1224x912 (12px L/R/B border), extRect 1200x900;
        // WGC delivers 2/3-scaled bitmap matching winRect aspect (816x608).
        var winRect = new RECT { Left = 100, Top = 200, Right = 1324, Bottom = 1112 };
        var extRect = new RECT { Left = 112, Top = 200, Right = 1312, Bottom = 1100 };

        var (crop, physOrigin) = ScreenCapture.ComputeWgcCropAndPhysicalOrigin(new Size(816, 608), winRect, extRect);
        Assert.NotNull(crop);
        Assert.Equal(new Rectangle(8, 0, 800, 600), crop!.Value);
        Assert.Equal(extRect.Left, physOrigin.Left);
        Assert.Equal(extRect.Top, physOrigin.Top);
        Assert.Equal(extRect.Width, physOrigin.Width);
        Assert.Equal(extRect.Height, physOrigin.Height);
    }

    [Fact]
    public void RegionInspectResultSerializesAllFieldsAsCamelCaseJson()
    {
        var result = new RegionInspectResult
        {
            Status = "ok",
            Window = new WindowInfo { Id = 42, Title = "Demo" },
            Region = "dialog_bottom",
            Screenshot = new ScreenshotInfo { Id = "ss_1", WindowId = 42, Width = 800, Height = 200, Format = "png" },
            Ocr = new List<OcrLineInfo>
            {
                new() { Text = "확인", X = 10, Y = 20, Width = 40, Height = 16, CoordinateSpace = "image_pixels", ScreenshotId = "ss_1" }
            },
            OcrText = "확인",
            OcrLanguage = "ko-KR",
            ScreenCurtain = new ScreenCurtainInfo { Active = true, Provider = "SenseReader", Process = "xvsrd.exe" },
            ScreenCurtainActive = true,
            Warnings = new List<string> { "Screen Curtain is active." }
        };

        string json = JsonSerializer.Serialize(result);
        var obj = JsonNode.Parse(json)!.AsObject();

        // Exact camelCase property names required for MCP clients and sky.inspect_region
        Assert.Equal("ok", obj["status"]?.GetValue<string>());
        Assert.Equal("dialog_bottom", obj["region"]?.GetValue<string>());
        Assert.Equal("ss_1", obj["screenshot"]?["id"]?.GetValue<string>());
        Assert.Equal("확인", obj["ocrText"]?.GetValue<string>());
        Assert.Equal("ko-KR", obj["ocrLanguage"]?.GetValue<string>());
        Assert.True(obj["screenCurtainActive"]?.GetValue<bool>());
        Assert.Equal("SenseReader", obj["screenCurtain"]?["provider"]?.GetValue<string>());
        Assert.Single(obj["warnings"]!.AsArray());
        Assert.Single(obj["ocr"]!.AsArray());

        // Ensure no PascalCase duplicates leak into JSON
        Assert.False(obj.ContainsKey("Status"));
        Assert.False(obj.ContainsKey("Screenshot"));
        Assert.False(obj.ContainsKey("OcrText"));
        Assert.False(obj.ContainsKey("OcrLanguage"));
        Assert.False(obj.ContainsKey("ScreenCurtainActive"));
        Assert.False(obj.ContainsKey("Warnings"));
    }

    [Fact]
    public void ComputeRegionTargetSizePreservesAspectRatioUnder2200Cap()
    {
        // 1920x1080 dialog_bottom @ zoom=2.0 previously stretched vertically when width clamped to 2200 independently!
        var (_, _, rw, rh, label) = ScreenCapture.ResolveRegionRect(1920, 1080, "dialog_bottom", null, null, null, null);
        Assert.Equal("dialog_bottom", label);

        var (targetW, targetH) = ScreenCapture.ComputeRegionTargetSize(rw, rh, zoom: 2.0);
        Assert.True(Math.Max(targetW, targetH) <= 2200, $"Expected max dimension <= 2200, got {targetW}x{targetH}.");
        Assert.Equal(2200, targetW);

        double srcAspect = rw / (double)rh;
        double dstAspect = targetW / (double)targetH;
        double distortion = Math.Abs(dstAspect - srcAspect) / srcAspect;
        Assert.True(distortion < 0.01, $"Aspect ratio distortion {distortion:P2} exceeded 1% ({rw}x{rh} -> {targetW}x{targetH}).");

        // Tall narrow region also preserves aspect ratio <= 2200
        var (tallW, tallH) = ScreenCapture.ComputeRegionTargetSize(400, 1600, zoom: 2.0);
        Assert.Equal(2200, tallH);
        double tallDist = Math.Abs((tallW / (double)tallH) - (400.0 / 1600.0)) / (400.0 / 1600.0);
        Assert.True(tallDist < 0.01);

        // Small region scales cleanly by exact zoom factor
        var (smallW, smallH) = ScreenCapture.ComputeRegionTargetSize(300, 200, zoom: 2.0);
        Assert.Equal((600, 400), (smallW, smallH));
    }

    [Theory]
    [InlineData("dialgo_bottom")]
    [InlineData("minimap_center")]
    [InlineData("unknown_preset_xyz")]
    public void ResolveRegionRectThrowsOnTypoOrUnknownPreset(string badPreset)
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ResolveRegionRect(1920, 1080, badPreset, null, null, null, null));
        Assert.Contains("Unknown region preset", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolveRegionRectThrowsOnPartialOrInvalidCustomCoords()
    {
        // Partial custom coordinates (missing width/height or height)
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ResolveRegionRect(1920, 1080, null, x: 10, y: 20, w: null, h: null));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ResolveRegionRect(1920, 1080, null, x: 10, y: 20, w: 100, h: null));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ResolveRegionRect(1920, 1080, null, x: null, y: null, w: 100, h: 100));

        // Non-positive dimensions, negative origin, or NaN/Infinity
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ResolveRegionRect(1920, 1080, null, x: -5, y: 0, w: 100, h: 100));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ResolveRegionRect(1920, 1080, null, x: 0, y: 0, w: 0, h: 100));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ResolveRegionRect(1920, 1080, null, x: double.NaN, y: 0, w: 100, h: 100));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ResolveRegionRect(1920, 1080, null, x: 0, y: 0, w: double.PositiveInfinity, h: 100));

        // Valid normalized coordinates succeed
        var (rx, ry, rw, rh, _) = ScreenCapture.ResolveRegionRect(1000, 500, null, x: 0.1, y: 0.2, w: 0.5, h: 0.4);
        Assert.Equal((100, 100, 500, 200), (rx, ry, rw, rh));
    }

    [Fact]
    public void AnalyzeRawBgraBufferHandlesNegativeStrideBottomUpWithoutOob()
    {
        const int width = 64;
        const int height = 64;
        const int rowBytes = width * 4;
        byte[] buffer = new byte[height * rowBytes];

        // Fill opaque black (B=0, G=0, R=0, A=255)
        for (int i = 3; i < buffer.Length; i += 4)
            buffer[i] = 255;

        GCHandle pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            // Bottom-up bitmap: Scan0 points to the LAST row in memory, stride is negative.
            IntPtr basePtr = pinned.AddrOfPinnedObject();
            IntPtr scan0BottomUp = IntPtr.Add(basePtr, (height - 1) * rowBytes);

            var blackAnalysis = ScreenCapture.AnalyzeRawBgraBuffer(scan0BottomUp, width, height, -rowBytes);
            Assert.False(blackAnalysis.IsAllTransparent);
            Assert.True(blackAnalysis.IsAllBlack);
            Assert.True(blackAnalysis.IsUniformColor);

            // Paint a bright white pixel on logical bottom row (y = height - 1 => memory offset 0!)
            buffer[0] = 255; // B
            buffer[1] = 255; // G
            buffer[2] = 255; // R
            buffer[3] = 255; // A

            var patterned = ScreenCapture.AnalyzeRawBgraBuffer(scan0BottomUp, width, height, -rowBytes);
            Assert.False(patterned.IsAllTransparent);
            Assert.False(patterned.IsAllBlack);
            Assert.False(patterned.IsUniformColor);
        }
        finally
        {
            pinned.Free();
        }
    }

    [Fact]
    public void AnalyzeBitmapBlankDetectsThinHighContrastTextOnDarkBackground()
    {
        // High-contrast blind-user dark theme: large 1024x1024 pure black canvas with thin bright text
        // placed strictly between coarse 64x64 grid samples (step=16, coarse centers at 8, 24, 40...)
        // so the 256x256 fine pass MUST detect it and never falsely mark the screen blank!
        using var darkTheme = new Bitmap(1024, 1024, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(darkTheme))
        {
            g.Clear(Color.Black);
            // Thin 2px bright yellow line at y=12, x=12..60 (completely misses coarse grid centers y=8 and y=24)
            using var pen = new Pen(Color.Yellow, 2f);
            g.DrawLine(pen, 12, 12, 60, 12);
        }

        var res = ScreenCapture.AnalyzeBitmapBlank(darkTheme);
        Assert.False(res.IsAllTransparent);
        Assert.False(res.IsAllBlack);
        Assert.False(res.IsUniformColor);
    }

    [Fact]
    public void ValidateAndResolveOutputPathRejectsUnsafePathsExtensionsAndFormatMismatches()
    {
        string tempDir = Path.GetTempPath();

        // Reject UNC & SMB paths
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(@"\\server\share\a.png", null, out _));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath("//server/share/a.png", null, out _));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(@"\\?\UNC\server\share\a.png", null, out _));

        // Reject device paths
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(@"\\.\NUL", null, out _));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(@"\\.\PhysicalDrive0", null, out _));

        // Reject Windows DOS reserved device basenames (with or without extensions / trailing dots & spaces)
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(Path.Combine(tempDir, "CON.png"), null, out _));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(Path.Combine(tempDir, "NUL.jpg"), null, out _));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(Path.Combine(tempDir, "PRN.jpeg"), null, out _));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(Path.Combine(tempDir, "AUX.png"), null, out _));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(Path.Combine(tempDir, "COM1.png"), null, out _));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(Path.Combine(tempDir, "LPT9.png"), null, out _));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(Path.Combine(tempDir, "con.extra.png"), null, out _));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(Path.Combine(tempDir, "CON .png"), null, out _));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(Path.Combine(tempDir, "NUL", "shot.png"), null, out _));

        // Reject NTFS Alternate Data Streams
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(Path.Combine(tempDir, "shot.png:secret"), null, out _));

        // Reject '..' traversal
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(Path.Combine(tempDir, "sub", "..", "shot.png"), null, out _));

        // Reject blocked system directory
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(Path.Combine(winDir, "evil.png"), null, out _));

        // Reject non-image extensions
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(Path.Combine(tempDir, "payload.exe"), null, out _));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(Path.Combine(tempDir, "notes.txt"), null, out _));

        // Reject format-extension mismatches
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(Path.Combine(tempDir, "mismatch.png"), "jpeg", out _));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(Path.Combine(tempDir, "mismatch.jpg"), "png", out _));
        Assert.Throws<ArgumentException>(() =>
            ScreenCapture.ValidateAndResolveOutputPath(Path.Combine(tempDir, "mismatch.jpeg"), "png", out _));

        // Accept valid local paths inside Temp and infer/match format accurately
        string validPng = Path.Combine(tempDir, $"valid_{Guid.NewGuid():N}.png");
        string resolvedPng = ScreenCapture.ValidateAndResolveOutputPath(validPng, null, out string pngFmt);
        Assert.Equal(Path.GetFullPath(validPng), resolvedPng);
        Assert.Equal("png", pngFmt);

        string validJpg = Path.Combine(tempDir, $"valid_{Guid.NewGuid():N}.jpg");
        string resolvedJpg = ScreenCapture.ValidateAndResolveOutputPath(validJpg, null, out string jpgFmt);
        Assert.Equal(Path.GetFullPath(validJpg), resolvedJpg);
        Assert.Equal("jpeg", jpgFmt);

        string resolvedExplicit = ScreenCapture.ValidateAndResolveOutputPath(validJpg, "jpeg", out string explicitFmt);
        Assert.Equal(Path.GetFullPath(validJpg), resolvedExplicit);
        Assert.Equal("jpeg", explicitFmt);
    }

    [Fact]
    public void AnalyzeBitmapBlankDistinguishesTransparentBlackWhiteAndPatterned()
    {
        using (var transparent = new Bitmap(64, 64, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(transparent)) g.Clear(Color.FromArgb(0, 0, 0, 0));
            var res = ScreenCapture.AnalyzeBitmapBlank(transparent);
            Assert.True(res.IsAllTransparent);
            Assert.True(res.IsAllBlack);
            Assert.True(res.IsUniformColor);
        }

        using (var black = new Bitmap(64, 64, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(black)) g.Clear(Color.Black);
            var res = ScreenCapture.AnalyzeBitmapBlank(black);
            Assert.False(res.IsAllTransparent);
            Assert.True(res.IsAllBlack);
            Assert.True(res.IsUniformColor);
        }

        using (var white = new Bitmap(64, 64, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(white)) g.Clear(Color.White);
            var res = ScreenCapture.AnalyzeBitmapBlank(white);
            Assert.False(res.IsAllTransparent);
            Assert.False(res.IsAllBlack);
            Assert.True(res.IsUniformColor);
        }

        using (var content = new Bitmap(64, 64, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(content))
            {
                g.Clear(Color.White);
                g.FillRectangle(Brushes.Red, 10, 10, 30, 30);
            }
            var res = ScreenCapture.AnalyzeBitmapBlank(content);
            Assert.False(res.IsAllTransparent);
            Assert.False(res.IsAllBlack);
            Assert.False(res.IsUniformColor);
        }
    }

    [Fact]
    public void PruneTempFilesDeletesOldestBeyondCap()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"agy_test_prune_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var baseTime = DateTime.UtcNow.AddMinutes(-60);
            for (int i = 1; i <= 30; i++)
            {
                string path = Path.Combine(tempDir, $"ss_{i:D3}.png");
                File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
                File.SetLastWriteTimeUtc(path, baseTime.AddMinutes(i));
            }

            int deleted = ScreenCapture.PruneTempFiles(tempDir, maxRetained: 10);
            Assert.Equal(20, deleted);

            var remaining = Directory.GetFiles(tempDir, "ss_*.*").Select(Path.GetFileName).OrderBy(x => x).ToList();
            Assert.Equal(10, remaining.Count);
            Assert.Equal("ss_021.png", remaining[0]);
            Assert.Equal("ss_030.png", remaining[9]);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void NormalizeImageFormatDefaultsToJpegAndSupportsPng()
    {
        Assert.Equal("jpeg", ScreenCapture.NormalizeImageFormat(null));
        Assert.Equal("jpeg", ScreenCapture.NormalizeImageFormat(""));
        Assert.Equal("jpeg", ScreenCapture.NormalizeImageFormat("   "));
        Assert.Equal("jpeg", ScreenCapture.NormalizeImageFormat("jpg"));
        Assert.Equal("jpeg", ScreenCapture.NormalizeImageFormat("JPEG"));
        Assert.Equal("png", ScreenCapture.NormalizeImageFormat("png"));
        Assert.Equal("png", ScreenCapture.NormalizeImageFormat("PNG"));
        Assert.Throws<ArgumentException>(() => ScreenCapture.NormalizeImageFormat("webp"));
    }

    [Fact]
    public void EncodeBitmapSupportsPngAndJpeg()
    {
        using var bmp = new Bitmap(256, 256, PixelFormat.Format32bppArgb);
        var rng = new Random(42);
        for (int y = 0; y < 256; y += 2)
        {
            for (int x = 0; x < 256; x += 2)
            {
                var c = Color.FromArgb(255, rng.Next(256), rng.Next(256), rng.Next(256));
                bmp.SetPixel(x, y, c);
                bmp.SetPixel(x + 1, y, c);
                bmp.SetPixel(x, y + 1, c);
                bmp.SetPixel(x + 1, y + 1, c);
            }
        }

        var (pngBytes, pngMime, pngExt) = ScreenCapture.EncodeBitmap(bmp, "png", 85);
        Assert.Equal("image/png", pngMime);
        Assert.Equal(".png", pngExt);
        Assert.Equal(0x89, pngBytes[0]);

        var (jpgBytes, jpgMime, jpgExt) = ScreenCapture.EncodeBitmap(bmp, "jpeg", 80);
        Assert.Equal("image/jpeg", jpgMime);
        Assert.Equal(".jpg", jpgExt);
        Assert.Equal(0xFF, jpgBytes[0]);
        Assert.Equal(0xD8, jpgBytes[1]);
        Assert.Equal(0xFF, jpgBytes[2]);
        Assert.True(jpgBytes.Length < pngBytes.Length, $"Expected JPEG ({jpgBytes.Length}) < PNG ({pngBytes.Length}) on noisy bitmap.");
    }

    [Fact]
    public void ValidateScreenshotBoundsNotStaleDetectsWindowMoveResizeAndPreservesCroppedRegions()
    {
        var live = new WindowInfo
        {
            Id = 1001,
            Title = "Editor",
            X = 200,
            Y = 150,
            Width = 1000,
            Height = 700,
            IsMinimized = false
        };

        // 1. Exact full-window capture passes (and <= 4px jitter passes)
        var fullShot = new CachedScreenshot
        {
            Id = "ss_1",
            WindowId = 1001,
            OriginX = 200,
            OriginY = 150,
            WindowOriginX = 200,
            WindowOriginY = 150,
            PhysicalWidth = 1000,
            PhysicalHeight = 700,
            WindowWidth = 1000,
            WindowHeight = 700
        };
        ComputerUseService.ValidateScreenshotBoundsNotStale(fullShot, live);

        var slightJitter = new WindowInfo { Id = 1001, Title = "Editor", X = 203, Y = 148, Width = 1002, Height = 698 };
        ComputerUseService.ValidateScreenshotBoundsNotStale(fullShot, slightJitter);

        // 2. Moved window > 4px throws clear InvalidOperationException
        var movedWin = new WindowInfo { Id = 1001, Title = "Editor", X = 260, Y = 150, Width = 1000, Height = 700 };
        var moveEx = Assert.Throws<InvalidOperationException>(() =>
            ComputerUseService.ValidateScreenshotBoundsNotStale(fullShot, movedWin));
        Assert.Contains("moved", moveEx.Message, StringComparison.OrdinalIgnoreCase);

        // 3. Resized window > 4px throws clear InvalidOperationException
        var resizedWin = new WindowInfo { Id = 1001, Title = "Editor", X = 200, Y = 150, Width = 1200, Height = 700 };
        var resizeEx = Assert.Throws<InvalidOperationException>(() =>
            ComputerUseService.ValidateScreenshotBoundsNotStale(fullShot, resizedWin));
        Assert.Contains("resized", resizeEx.Message, StringComparison.OrdinalIgnoreCase);

        // 4. Cropped region capture with explicit WindowOriginX/Y passes when window has not moved,
        //    even though OriginX/Y carry the cropped region offset!
        var regionShot = new CachedScreenshot
        {
            Id = "ss_region",
            WindowId = 1001,
            OriginX = 250,
            OriginY = 605,
            WindowOriginX = 200,
            WindowOriginY = 150,
            PhysicalWidth = 900,
            PhysicalHeight = 238,
            WindowWidth = 1000,
            WindowHeight = 700
        };
        ComputerUseService.ValidateScreenshotBoundsNotStale(regionShot, live);
        Assert.Throws<InvalidOperationException>(() =>
            ComputerUseService.ValidateScreenshotBoundsNotStale(regionShot, movedWin));
        Assert.Throws<InvalidOperationException>(() =>
            ComputerUseService.ValidateScreenshotBoundsNotStale(regionShot, resizedWin));

        // 5. Cropped region capture WITHOUT WindowOriginX/Y must NOT false-positive on OriginX != live.X,
        //    while still catching resize.
        var legacyRegionShot = new CachedScreenshot
        {
            Id = "ss_legacy_region",
            WindowId = 1001,
            OriginX = 250,
            OriginY = 605,
            PhysicalWidth = 900,
            PhysicalHeight = 238,
            WindowWidth = 1000,
            WindowHeight = 700
        };
        ComputerUseService.ValidateScreenshotBoundsNotStale(legacyRegionShot, live);
        Assert.Throws<InvalidOperationException>(() =>
            ComputerUseService.ValidateScreenshotBoundsNotStale(legacyRegionShot, resizedWin));

        // 6. Minimized window throws clear InvalidOperationException
        var minimizedWin = new WindowInfo { Id = 1001, Title = "Editor", X = -32000, Y = -32000, Width = 160, Height = 28, IsMinimized = true };
        var minEx = Assert.Throws<InvalidOperationException>(() =>
            ComputerUseService.ValidateScreenshotBoundsNotStale(fullShot, minimizedWin));
        Assert.Contains("minimized", minEx.Message, StringComparison.OrdinalIgnoreCase);

        // 7. Desktop screenshot (WindowId == 0) skips window staleness check
        var desktopShot = new CachedScreenshot { Id = "ss_desk", WindowId = 0, OriginX = 0, OriginY = 0, WindowWidth = 1920, WindowHeight = 1080 };
        ComputerUseService.ValidateScreenshotBoundsNotStale(desktopShot, movedWin);
    }

    [Fact]
    public void ValidateAndResolveOutputPathRejectsDanglingSymlinkAncestorIfSymlinkCreationAllowed()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"agy_dangling_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        string missingTarget = Path.Combine(tempRoot, "does_not_exist_target");
        string danglingLink = Path.Combine(tempRoot, "dangling_dir");
        try
        {
            try
            {
                Directory.CreateSymbolicLink(danglingLink, missingTarget);
            }
            catch (UnauthorizedAccessException)
            {
                // Developer Mode / SeCreateSymbolicLinkPrivilege not enabled; verify helper still returns false on normal dir.
                Assert.False(ScreenCapture.IsForbiddenReparsePoint(tempRoot));
                return;
            }
            catch (IOException)
            {
                Assert.False(ScreenCapture.IsForbiddenReparsePoint(tempRoot));
                return;
            }

            Assert.True(ScreenCapture.IsForbiddenReparsePoint(danglingLink));
            string targetFile = Path.Combine(danglingLink, "shot.png");
            Assert.Throws<ArgumentException>(() => ScreenCapture.ValidateAndResolveOutputPath(targetFile, "png", out _));
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
