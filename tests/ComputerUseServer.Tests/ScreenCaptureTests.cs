using System.Drawing;
using System.Drawing.Imaging;
using Xunit;
using static ComputerUseServer.NativeMethods;

namespace ComputerUseServer.Tests;

public class ScreenCaptureTests
{
    [Fact]
    public void ComputeWgcCropAndOriginHandlesExactExtRect()
    {
        var winRect = new RECT { Left = 100, Top = 100, Right = 916, Bottom = 708 };
        var extRect = new RECT { Left = 108, Top = 100, Right = 908, Bottom = 700 };

        var (crop, origin) = ScreenCapture.ComputeWgcCropAndOrigin(new Size(800, 600), winRect, extRect);
        Assert.Null(crop);
        Assert.Equal(extRect.Left, origin.Left);
        Assert.Equal(extRect.Top, origin.Top);
    }

    [Fact]
    public void ComputeWgcCropAndOriginTrimsDwmFrameWhenMatchingWinRect()
    {
        var winRect = new RECT { Left = 100, Top = 100, Right = 916, Bottom = 708 };
        var extRect = new RECT { Left = 108, Top = 100, Right = 908, Bottom = 700 };

        var (crop, origin) = ScreenCapture.ComputeWgcCropAndOrigin(new Size(816, 608), winRect, extRect);
        Assert.NotNull(crop);
        Assert.Equal(new Rectangle(8, 0, 800, 600), crop!.Value);
        Assert.Equal(extRect.Left, origin.Left);
        Assert.Equal(extRect.Top, origin.Top);
    }

    [Fact]
    public void ComputeWgcCropAndOriginFallsBackToWinOriginOnMismatchedSize()
    {
        var winRect = new RECT { Left = 100, Top = 100, Right = 916, Bottom = 708 };
        var extRect = new RECT { Left = 108, Top = 100, Right = 908, Bottom = 700 };

        var (crop, origin) = ScreenCapture.ComputeWgcCropAndOrigin(new Size(750, 550), winRect, extRect);
        Assert.Null(crop);
        Assert.Equal(100, origin.Left);
        Assert.Equal(100, origin.Top);
        Assert.Equal(850, origin.Right);
        Assert.Equal(650, origin.Bottom);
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
}
