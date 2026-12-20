using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ComputerUseServer;

public readonly record struct PixelRect(int X, int Y, int Width, int Height);

public readonly record struct PixelPoint(int X, int Y);

/// <summary>
/// Uncompressed 32bpp BGRA pixel buffer in physical window coordinates.
/// Used for fast in-memory diffing (wait_for_change), baseline pixel reads,
/// and lossless cropping without repeated GDI/PNG round-trips.
/// </summary>
public sealed class BgraFrame
{
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public byte[] Pixels { get; }

    public BgraFrame(int width, int height, byte[] pixels, int stride = 0)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        int effectiveStride = stride > 0 ? stride : checked(width * 4);
        if (effectiveStride < width * 4)
            throw new ArgumentOutOfRangeException(nameof(stride));
        if (pixels == null) throw new ArgumentNullException(nameof(pixels));
        long requiredBytes = (long)(height - 1) * effectiveStride + (long)width * 4;
        if (pixels.Length < requiredBytes)
            throw new ArgumentException($"Pixel buffer too small ({pixels.Length} < {requiredBytes}).", nameof(pixels));

        Width = width;
        Height = height;
        Stride = effectiveStride;
        Pixels = pixels;
    }

    /// <summary>
    /// Reads a single physical pixel as 0xRRGGBB (matching codex-io / CSS RGB integer format).
    /// </summary>
    public int ReadPixelRgb(int x, int y)
    {
        if (x < 0 || x >= Width || y < 0 || y >= Height)
        {
            throw new ComputerUseException(
                ComputerUseErrorCodes.InvalidArgument,
                "read_pixels",
                "none",
                $"Pixel coordinate ({x}, {y}) is outside the {Width}x{Height} frame.");
        }

        int off = y * Stride + x * 4;
        int b = Pixels[off];
        int g = Pixels[off + 1];
        int r = Pixels[off + 2];
        return (r << 16) | (g << 8) | b;
    }

    public int[] ReadPixelsRgb(IReadOnlyList<PixelPoint> points)
    {
        var colors = new int[points.Count];
        for (int i = 0; i < points.Count; i++)
        {
            colors[i] = ReadPixelRgb(points[i].X, points[i].Y);
        }
        return colors;
    }

    public Bitmap ToBitmap(PixelRect? crop = null)
    {
        int x = crop?.X ?? 0;
        int y = crop?.Y ?? 0;
        int w = crop?.Width ?? Width;
        int h = crop?.Height ?? Height;

        if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > Width || y + h > Height)
        {
            throw new ArgumentOutOfRangeException(nameof(crop),
                $"Crop rect ({x},{y},{w}x{h}) exceeds frame bounds ({Width}x{Height}).");
        }

        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        try
        {
            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                int rowBytes = w * 4;
                for (int row = 0; row < h; row++)
                {
                    int srcOff = (y + row) * Stride + x * 4;
                    IntPtr dstRow = IntPtr.Add(bd.Scan0, row * bd.Stride);
                    Marshal.Copy(Pixels, srcOff, dstRow, rowBytes);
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
            bmp.Dispose();
            throw;
        }
    }

    public static BgraFrame FromBitmap(Bitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        int stride = checked(w * 4);
        byte[] pixels = new byte[checked(stride * h)];

        var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < h; y++)
            {
                IntPtr srcRow = IntPtr.Add(bd.Scan0, y * bd.Stride);
                Marshal.Copy(srcRow, pixels, y * stride, stride);
            }
        }
        finally
        {
            bmp.UnlockBits(bd);
        }

        return new BgraFrame(w, h, pixels, stride);
    }

    /// <summary>
    /// Extracts a tightly-packed unpremultiplied BgraFrame from a premultiplied BGRA surface buffer.
    /// </summary>
    public static BgraFrame FromPremultipliedBgra(byte[] srcPixels, int srcStride, int width, int height)
    {
        int dstStride = checked(width * 4);
        byte[] dst = new byte[checked(dstStride * height)];

        for (int y = 0; y < height; y++)
        {
            int srcRow = y * srcStride;
            int dstRow = y * dstStride;
            for (int x = 0; x < width; x++)
            {
                int sOff = srcRow + x * 4;
                int dOff = dstRow + x * 4;
                byte b = srcPixels[sOff];
                byte g = srcPixels[sOff + 1];
                byte r = srcPixels[sOff + 2];
                byte a = srcPixels[sOff + 3];

                if (a == 255)
                {
                    dst[dOff] = b;
                    dst[dOff + 1] = g;
                    dst[dOff + 2] = r;
                    dst[dOff + 3] = 255;
                }
                else if (a == 0)
                {
                    if ((r | g | b) == 0)
                    {
                        dst[dOff] = 0;
                        dst[dOff + 1] = 0;
                        dst[dOff + 2] = 0;
                        dst[dOff + 3] = 0;
                    }
                    else
                    {
                        dst[dOff] = b;
                        dst[dOff + 1] = g;
                        dst[dOff + 2] = r;
                        dst[dOff + 3] = 255;
                    }
                }
                else
                {
                    int half = a >> 1;
                    dst[dOff] = (byte)Math.Min(255, (b * 255 + half) / a);
                    dst[dOff + 1] = (byte)Math.Min(255, (g * 255 + half) / a);
                    dst[dOff + 2] = (byte)Math.Min(255, (r * 255 + half) / a);
                    dst[dOff + 3] = a;
                }
            }
        }

        return new BgraFrame(width, height, dst, dstStride);
    }
}

/// <summary>
/// SIMD-accelerated minimal changed bounding-box calculator for BGRA frames.
/// </summary>
public static class PixelDiff
{
    public static string FormatHexRgb(int rgb) => $"#{(rgb & 0xFFFFFF):X6}";

    private static bool PixelsDiffer(ReadOnlySpan<byte> a, int aOff, ReadOnlySpan<byte> b, int bOff, bool ignoreAlpha)
    {
        if (a[aOff] != b[bOff] || a[aOff + 1] != b[bOff + 1] || a[aOff + 2] != b[bOff + 2])
            return true;
        return !ignoreAlpha && a[aOff + 3] != b[bOff + 3];
    }

    /// <summary>
    /// Computes the minimal bounding rectangle of all pixels within <paramref name="searchRegion"/>
    /// that differ between <paramref name="before"/> and <paramref name="after"/>.
    /// By default ignores alpha-channel-only differences (e.g. GDI/PrintWindow alpha=0 vs WGC alpha=255)
    /// while preserving full SIMD fast-skip for identical 4-byte rows.
    /// Returns false when every pixel in the search region is visually identical.
    /// </summary>
    public static bool ComputeChangedBounds(
        BgraFrame before,
        BgraFrame after,
        PixelRect? searchRegion,
        out PixelRect changed,
        bool ignoreAlpha = true)
    {
        changed = default;
        if (before.Width != after.Width || before.Height != after.Height)
        {
            changed = new PixelRect(0, 0, after.Width, after.Height);
            return true;
        }

        PixelRect region = searchRegion ?? new PixelRect(0, 0, before.Width, before.Height);
        int rLeft = Math.Clamp(region.X, 0, before.Width);
        int rTop = Math.Clamp(region.Y, 0, before.Height);
        int rRight = Math.Clamp(region.X + region.Width, 0, before.Width);
        int rBottom = Math.Clamp(region.Y + region.Height, 0, before.Height);

        if (rLeft >= rRight || rTop >= rBottom)
            return false;

        int minX = rRight;
        int minY = rBottom;
        int maxX = rLeft;
        int maxY = rTop;
        int regionBytes = (rRight - rLeft) * 4;

        ReadOnlySpan<byte> beforeBuf = before.Pixels;
        ReadOnlySpan<byte> afterBuf = after.Pixels;

        for (int y = rTop; y < rBottom; y++)
        {
            int bOff = y * before.Stride + rLeft * 4;
            int aOff = y * after.Stride + rLeft * 4;
            var bSpan = beforeBuf.Slice(bOff, regionBytes);
            var aSpan = afterBuf.Slice(aOff, regionBytes);

            // Fast vectorized whole-row skip via ReadOnlySpan.SequenceEqual.
            if (bSpan.SequenceEqual(aSpan))
                continue;

            int first = rLeft;
            int rel = 0;
            while (first < rRight && !PixelsDiffer(bSpan, rel, aSpan, rel, ignoreAlpha))
            {
                first++;
                rel += 4;
            }

            if (first >= rRight)
                continue; // Row differed only in alpha channel.

            int last = rRight - 1;
            int endRel = (last - rLeft) * 4;
            while (last > first && !PixelsDiffer(bSpan, endRel, aSpan, endRel, ignoreAlpha))
            {
                last--;
                endRel -= 4;
            }

            if (first < minX) minX = first;
            if (last + 1 > maxX) maxX = last + 1;
            if (minY == rBottom) minY = y;
            maxY = y + 1;
        }

        if (minY == rBottom)
            return false;

        changed = new PixelRect(minX, minY, maxX - minX, maxY - minY);
        return true;
    }

    /// <summary>
    /// Computes changed bounds comparing a sub-region frame (<paramref name="afterRegion"/>, covering
    /// <paramref name="region"/> in full-frame coordinates) directly against a full-window baseline
    /// (<paramref name="beforeFull"/>) without copying pixels outside <paramref name="region"/>.
    /// </summary>
    public static bool ComputeChangedBoundsAgainstRegion(
        BgraFrame beforeFull,
        BgraFrame afterRegion,
        PixelRect region,
        out PixelRect changedInFullCoords,
        bool ignoreAlpha = true)
    {
        changedInFullCoords = default;
        if (region.X < 0 || region.Y < 0 ||
            region.Width <= 0 || region.Height <= 0 ||
            region.X + region.Width > beforeFull.Width ||
            region.Y + region.Height > beforeFull.Height ||
            afterRegion.Width != region.Width ||
            afterRegion.Height != region.Height)
        {
            return false;
        }

        int minX = region.Width;
        int minY = region.Height;
        int maxX = 0;
        int maxY = 0;
        int rowBytes = region.Width * 4;

        ReadOnlySpan<byte> beforeBuf = beforeFull.Pixels;
        ReadOnlySpan<byte> afterBuf = afterRegion.Pixels;

        for (int y = 0; y < region.Height; y++)
        {
            int bOff = (region.Y + y) * beforeFull.Stride + region.X * 4;
            int aOff = y * afterRegion.Stride;
            var bSpan = beforeBuf.Slice(bOff, rowBytes);
            var aSpan = afterBuf.Slice(aOff, rowBytes);

            if (bSpan.SequenceEqual(aSpan))
                continue;

            int first = 0;
            int rel = 0;
            while (first < region.Width && !PixelsDiffer(bSpan, rel, aSpan, rel, ignoreAlpha))
            {
                first++;
                rel += 4;
            }

            if (first >= region.Width)
                continue;

            int last = region.Width - 1;
            int endRel = last * 4;
            while (last > first && !PixelsDiffer(bSpan, endRel, aSpan, endRel, ignoreAlpha))
            {
                last--;
                endRel -= 4;
            }

            if (first < minX) minX = first;
            if (last + 1 > maxX) maxX = last + 1;
            if (minY == region.Height) minY = y;
            maxY = y + 1;
        }

        if (minY == region.Height)
            return false;

        changedInFullCoords = new PixelRect(region.X + minX, region.Y + minY, maxX - minX, maxY - minY);
        return true;
    }
}
