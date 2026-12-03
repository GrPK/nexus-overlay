using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Nexus.Overlay.PerfOverlay;

/// <summary>One rasterized glyph: its coverage mask and the dilated outline mask, offsets from the pen position and cell top.</summary>
internal sealed class PerfGlyph
{
    public int Advance;
    public int FillX, FillY, FillW, FillH;
    public byte[] Fill = Array.Empty<byte>();
    public int LineX, LineY, LineW, LineH;
    public byte[] Outline = Array.Empty<byte>();
}

/// <summary>
/// Rasterizes each glyph once per font size with GDI (grayscale anti-aliasing,
/// white on black, coverage read from the DIB) and caches the masks, so a
/// frame is composed by blending cached masks; no text API runs per update.
/// Digits share the widest digit's advance so values do not jitter.
/// </summary>
internal sealed unsafe class PerfGlyphAtlas : IDisposable
{
    private const string Face = "Bahnschrift";
    private const string FallbackFace = "Segoe UI";
    private const int FwBold = 700;
    private const uint AntialiasedQuality = 4;

    private sealed class FontFace
    {
        public IntPtr Font;
        public PerfFontMetrics Metrics;
        public int DigitAdvance;
        public readonly Dictionary<char, PerfGlyph> Glyphs = new();
    }

    private readonly FontFace[] _faces = new FontFace[3];
    private readonly IntPtr _dc;
    private IntPtr _bitmap;
    private IntPtr _oldBitmap;
    private IntPtr _oldFont;
    private uint* _bits;
    private int _bitsWidth;
    private int _bitsHeight;

    public double Scale { get; }
    public int OutlineRadius { get; }

    public bool Outlined { get; }

    public PerfGlyphAtlas(double scale, bool outlined)
    {
        Scale = scale;
        Outlined = outlined;
        OutlineRadius = outlined ? PerfOverlayLayout.Outline(scale) : 0;
        _dc = CreateCompatibleDC(IntPtr.Zero);
        SetBkMode(_dc, 1 /* TRANSPARENT */);
        SetTextColor(_dc, 0x00FFFFFF);
        _faces[(int)PerfFont.Label] = CreateFace(PerfOverlayLayout.LabelEmPx);
        _faces[(int)PerfFont.Value] = CreateFace(PerfOverlayLayout.ValueEmPx);
        _faces[(int)PerfFont.Unit] = CreateFace(PerfOverlayLayout.UnitEmPx);
    }

    public PerfFontMetrics Metrics(PerfFont font) => _faces[(int)font].Metrics;

    public int Measure(PerfFont font, string text) => Measure(font, text.AsSpan());

    public int Measure(PerfFont font, ReadOnlySpan<char> text)
    {
        var width = 0;
        foreach (var c in text) width += Glyph(font, c).Advance;
        return width;
    }

    /// <summary>Rasterizes the digits, separators and every character the clock can print, so no tick rasterizes a glyph.</summary>
    public void Prewarm()
    {
        foreach (var c in "0123456789.:") Glyph(PerfFont.Value, c);
        foreach (var sample in PerfFormat.ClockSamples)
            foreach (var c in sample) Glyph(PerfFont.Value, c);
    }

    public PerfGlyph Glyph(PerfFont font, char c)
    {
        var face = _faces[(int)font];
        if (!face.Glyphs.TryGetValue(c, out var glyph))
        {
            glyph = Rasterize(face, c);
            face.Glyphs[c] = glyph;
        }
        return glyph;
    }

    private FontFace CreateFace(int emPx)
    {
        var px = Math.Max(6, (int)Math.Round(emPx * Scale));
        var font = CreateFontW(-px, 0, 0, 0, FwBold, 0, 0, 0, 1 /* DEFAULT_CHARSET */, 0, 0, AntialiasedQuality, 0, Face);
        var previous = SelectObject(_dc, font);
        if (_oldFont == IntPtr.Zero) _oldFont = previous;
        if (!FaceIs(Face))
        {
            var fallback = CreateFontW(-px, 0, 0, 0, FwBold, 0, 0, 0, 1, 0, 0, AntialiasedQuality, 0, FallbackFace);
            // DeleteObject fails on a font still selected into a DC, so the fallback goes in first.
            SelectObject(_dc, fallback);
            DeleteObject(font);
            font = fallback;
        }
        TEXTMETRICW tm;
        GetTextMetricsW(_dc, &tm);
        var digit = 0;
        for (var c = '0'; c <= '9'; c++) digit = Math.Max(digit, Extent(c));
        return new FontFace
        {
            Font = font,
            Metrics = new PerfFontMetrics(tm.tmAscent, tm.tmInternalLeading, tm.tmHeight),
            DigitAdvance = digit,
        };
    }

    private bool FaceIs(string name)
    {
        var buffer = stackalloc char[64];
        var n = GetTextFaceW(_dc, 64, buffer);
        var length = 0;
        while (length < n && length < 64 && buffer[length] != '\0') length++;
        return new string(buffer, 0, length).Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    private int Extent(char c)
    {
        SIZE size;
        GetTextExtentPoint32W(_dc, &c, 1, &size);
        return size.cx;
    }

    private PerfGlyph Rasterize(FontFace face, char c)
    {
        SelectObject(_dc, face.Font);
        var advance = Extent(c);
        var pad = face.Metrics.Height / 2;
        var w = advance + 2 * pad;
        var h = face.Metrics.Height;
        EnsureBits(w, h);
        for (var y = 0; y < h; y++)
            new Span<uint>(_bits + y * _bitsWidth, w).Clear();
        TextOutW(_dc, pad, 0, &c, 1);
        GdiFlush();

        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                if (Coverage(_bits[y * _bitsWidth + x]) == 0) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }

        var isDigit = c is >= '0' and <= '9';
        var glyph = new PerfGlyph { Advance = isDigit ? face.DigitAdvance : advance };
        if (maxX < 0) return glyph;
        var fw = maxX - minX + 1;
        var fh = maxY - minY + 1;
        var fill = new byte[fw * fh];
        for (var y = 0; y < fh; y++)
            for (var x = 0; x < fw; x++)
                fill[y * fw + x] = Coverage(_bits[(minY + y) * _bitsWidth + minX + x]);
        var r = OutlineRadius;
        glyph.FillX = minX - pad + (isDigit ? (face.DigitAdvance - advance) / 2 : 0);
        glyph.FillY = minY;
        glyph.FillW = fw;
        glyph.FillH = fh;
        glyph.Fill = fill;
        if (r > 0)
        {
            glyph.Outline = PerfRaster.Dilate(fill, fw, fh, r);
            glyph.LineX = glyph.FillX - r;
            glyph.LineY = glyph.FillY - r;
            glyph.LineW = fw + 2 * r;
            glyph.LineH = fh + 2 * r;
        }
        return glyph;
    }

    // Grayscale anti-aliasing writes equal channels; max() also tolerates a tinted result.
    private static byte Coverage(uint bgra) =>
        (byte)Math.Max((bgra >> 16) & 0xFF, Math.Max((bgra >> 8) & 0xFF, bgra & 0xFF));

    private void EnsureBits(int w, int h)
    {
        if (_bitmap != IntPtr.Zero && w <= _bitsWidth && h <= _bitsHeight) return;
        var width = Math.Max(w, _bitsWidth);
        var height = Math.Max(h, _bitsHeight);
        var info = new BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER),
            biWidth = width,
            biHeight = -height,
            biPlanes = 1,
            biBitCount = 32,
        };
        void* bits;
        var bitmap = CreateDIBSection(_dc, &info, 0, &bits, IntPtr.Zero, 0);
        if (bitmap == IntPtr.Zero) throw new InvalidOperationException($"CreateDIBSection failed err={Marshal.GetLastWin32Error()}");
        var old = SelectObject(_dc, bitmap);
        if (_bitmap == IntPtr.Zero) _oldBitmap = old;
        else DeleteObject(_bitmap);
        _bitmap = bitmap;
        _bits = (uint*)bits;
        _bitsWidth = width;
        _bitsHeight = height;
    }

    public void Dispose()
    {
        if (_bitmap != IntPtr.Zero)
        {
            SelectObject(_dc, _oldBitmap);
            DeleteObject(_bitmap);
            _bitmap = IntPtr.Zero;
        }
        if (_oldFont != IntPtr.Zero) SelectObject(_dc, _oldFont);
        foreach (var face in _faces)
            if (face is not null && face.Font != IntPtr.Zero) DeleteObject(face.Font);
        DeleteDC(_dc);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TEXTMETRICW
    {
        public int tmHeight, tmAscent, tmDescent, tmInternalLeading, tmExternalLeading, tmAveCharWidth, tmMaxCharWidth,
            tmWeight, tmOverhang, tmDigitizedAspectX, tmDigitizedAspectY;
        public ushort tmFirstChar, tmLastChar, tmDefaultChar, tmBreakChar;
        public byte tmItalic, tmUnderlined, tmStruckOut, tmPitchAndFamily, tmCharSet;
    }

    [DllImport("gdi32.dll", SetLastError = true)] internal static extern IntPtr CreateDIBSection(IntPtr hdc, BITMAPINFOHEADER* bmi, uint usage, void** bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] internal static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] internal static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] internal static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] internal static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(IntPtr hdc, uint color);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern bool TextOutW(IntPtr hdc, int x, int y, char* text, int count);
    [DllImport("gdi32.dll")] private static extern bool GetTextExtentPoint32W(IntPtr hdc, char* text, int count, SIZE* size);
    [DllImport("gdi32.dll")] private static extern bool GetTextMetricsW(IntPtr hdc, TEXTMETRICW* tm);
    [DllImport("gdi32.dll")] private static extern int GetTextFaceW(IntPtr hdc, int count, char* face);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFontW(int h, int w, int esc, int orient, int weight, uint italic, uint underline,
        uint strike, uint charset, uint outPrec, uint clipPrec, uint quality, uint pitchFamily, string face);
}
