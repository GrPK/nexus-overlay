using System;

namespace Nexus.Overlay.PerfOverlay;

/// <summary>
/// Software drawing into a 32-bpp premultiplied BGRA buffer (one uint per
/// pixel, 0xAARRGGBB), the format UpdateLayeredWindow composites. Colors
/// passed in are straight (not premultiplied) ARGB.
/// </summary>
internal static class PerfRaster
{
    public const uint Warn = 0xFFFFD43B;
    public const uint Critical = 0xFFFF6060;
    public const uint Outline = 0xFF000000;
    public const uint Baseline = 0xFF7F8792;
    public const uint Spike = 0xFFFF4848;

    /// <summary><paramref name="baseColor"/>, or the warning color for the level when threshold colors are on.</summary>
    public static uint LevelColor(PerfLevel level, uint baseColor, bool thresholds) => !thresholds ? baseColor : level switch
    {
        PerfLevel.Warn => Warn,
        PerfLevel.Critical => Critical,
        _ => baseColor,
    };

    /// <summary><paramref name="rgb"/> with its alpha set to <paramref name="percent"/> of opaque.</summary>
    public static uint WithOpacity(uint rgb, int percent) => ((uint)Math.Clamp(percent, 0, 100) * 255 / 100 << 24) | (rgb & 0x00FFFFFF);

    private static uint Mul(uint a, uint b) => (a * b + 127) / 255;

    /// <summary>Source-over of <paramref name="color"/> at <paramref name="coverage"/> onto one premultiplied pixel.</summary>
    public static uint Over(uint dst, uint color, uint coverage)
    {
        var a = Mul(color >> 24, coverage);
        if (a == 0) return dst;
        var inv = 255 - a;
        var r = Mul((color >> 16) & 0xFF, a) + Mul((dst >> 16) & 0xFF, inv);
        var g = Mul((color >> 8) & 0xFF, a) + Mul((dst >> 8) & 0xFF, inv);
        var b = Mul(color & 0xFF, a) + Mul(dst & 0xFF, inv);
        var outA = a + Mul(dst >> 24, inv);
        return (outA << 24) | (r << 16) | (g << 8) | b;
    }

    /// <summary>Blends an 8-bit coverage mask at (x, y), clipped to <paramref name="clip"/>.</summary>
    public static void BlendMask(Span<uint> dst, int stride, PerfRect clip, int x, int y,
        ReadOnlySpan<byte> mask, int maskWidth, int maskHeight, uint color)
    {
        var x0 = Math.Max(clip.Left, x);
        var y0 = Math.Max(clip.Top, y);
        var x1 = Math.Min(clip.Right, x + maskWidth);
        var y1 = Math.Min(clip.Bottom, y + maskHeight);
        for (var py = y0; py < y1; py++)
        {
            var row = (py - y) * maskWidth - x;
            var line = py * stride;
            for (var px = x0; px < x1; px++)
            {
                var m = mask[row + px];
                if (m != 0) dst[line + px] = Over(dst[line + px], color, m);
            }
        }
    }

    public static void FillRect(Span<uint> dst, int stride, PerfRect clip, PerfRect rect, uint color)
    {
        var x0 = Math.Max(clip.Left, rect.Left);
        var y0 = Math.Max(clip.Top, rect.Top);
        var x1 = Math.Min(clip.Right, rect.Right);
        var y1 = Math.Min(clip.Bottom, rect.Bottom);
        for (var py = y0; py < y1; py++)
            for (var px = x0; px < x1; px++)
                dst[py * stride + px] = Over(dst[py * stride + px], color, 255);
    }

    /// <summary>A rectangle with anti-aliased round corners, for the backing plate.</summary>
    public static void FillRoundRect(Span<uint> dst, int stride, PerfRect rect, int radius, uint color)
    {
        for (var py = rect.Top; py < rect.Bottom; py++)
        {
            for (var px = rect.Left; px < rect.Right; px++)
            {
                var cx = Math.Clamp(px + 0.5, rect.Left + radius, rect.Right - radius);
                var cy = Math.Clamp(py + 0.5, rect.Top + radius, rect.Bottom - radius);
                var dx = px + 0.5 - cx;
                var dy = py + 0.5 - cy;
                var coverage = Math.Clamp(radius + 0.5 - Math.Sqrt(dx * dx + dy * dy), 0, 1);
                if (coverage > 0) dst[py * stride + px] = Over(dst[py * stride + px], color, (uint)Math.Round(coverage * 255));
            }
        }
    }

    /// <summary>A line with a square pen of <paramref name="thickness"/> pixels, no anti-aliasing.</summary>
    public static void Line(Span<uint> dst, int stride, PerfRect clip, int x0, int y0, int x1, int y1, int thickness, uint color)
    {
        var dx = Math.Abs(x1 - x0);
        var dy = -Math.Abs(y1 - y0);
        var sx = x0 < x1 ? 1 : -1;
        var sy = y0 < y1 ? 1 : -1;
        var err = dx + dy;
        var half = thickness / 2;
        while (true)
        {
            FillRect(dst, stride, clip, new PerfRect(x0 - half, y0 - half, x0 - half + thickness, y0 - half + thickness), color);
            if (x0 == x1 && y0 == y1) break;
            var e2 = 2 * err;
            if (e2 >= dy) { err += dy; x0 += sx; }
            if (e2 <= dx) { err += dx; y0 += sy; }
        }
    }

    /// <summary>Grows a coverage mask by <paramref name="radius"/> pixels (max over a disc): the glyph's outline. The result is (w+2r) x (h+2r).</summary>
    public static byte[] Dilate(ReadOnlySpan<byte> mask, int width, int height, int radius)
    {
        var w = width + 2 * radius;
        var h = height + 2 * radius;
        var result = new byte[w * h];
        var reach = radius * radius + radius;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                byte best = 0;
                for (var ky = -radius; ky <= radius && best < 255; ky++)
                {
                    var sy = y - radius + ky;
                    if ((uint)sy >= (uint)height) continue;
                    for (var kx = -radius; kx <= radius; kx++)
                    {
                        if (kx * kx + ky * ky > reach) continue;
                        var sx = x - radius + kx;
                        if ((uint)sx >= (uint)width) continue;
                        var m = mask[sy * width + sx];
                        if (m > best) best = m;
                    }
                }
                result[y * w + x] = best;
            }
        }
        return result;
    }

    /// <summary>A premultiplied pixel as seen over an opaque background: straight RGB.</summary>
    public static (int R, int G, int B) Composite(uint premultiplied, (int R, int G, int B) background)
    {
        var inv = 255 - (premultiplied >> 24);
        return ((int)(((premultiplied >> 16) & 0xFF) + Mul((uint)background.R, inv)),
            (int)(((premultiplied >> 8) & 0xFF) + Mul((uint)background.G, inv)),
            (int)((premultiplied & 0xFF) + Mul((uint)background.B, inv)));
    }

    /// <summary>WCAG relative-luminance contrast ratio of two sRGB colors.</summary>
    public static double Contrast((int R, int G, int B) a, (int R, int G, int B) b)
    {
        static double Channel(int c)
        {
            var s = c / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        static double Luminance((int R, int G, int B) c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        var la = Luminance(a);
        var lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }
}
