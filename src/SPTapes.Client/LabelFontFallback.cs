using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SPTapes.Client;

/// <summary>
/// Rasterizes label glyphs that are missing from the baked handwriting atlas,
/// such as Chinese, Japanese and Korean characters, with the Windows font
/// engine. Each glyph is drawn once and cached for the life of the process.
/// </summary>
internal static class LabelFontFallback
{
    // Same base size as the baked atlas, so both kinds of glyph share metrics.
    private const int BaseSize = 48;

    // Drawing cell. It holds the largest glyph and its bearings around the pen.
    private const int CellWidth = 112;
    private const int CellHeight = 112;
    private const int PenX = 24;
    private const int BaselineY = 80;

    private const uint GgiMarkNonExistingGlyphs = 1;
    private const int Transparent = 1;
    private const uint TextAlignBaseline = 24;
    private const uint AntialiasedQuality = 4;
    private const int FontWeight = 600;

    // White background of the cell. Text is drawn in black, so the coverage
    // of one pixel is 255 minus its red channel.
    private static readonly byte[] WhiteCell = new byte[CellWidth * CellHeight * 4];

    private static readonly Dictionary<char, LabelGlyph> Cache = new();
    private static readonly Dictionary<string, IntPtr> Fonts = new(StringComparer.Ordinal);

    static LabelFontFallback()
    {
        Array.Fill(WhiteCell, (byte)255);
    }

    internal static bool TryGet(char c, out LabelGlyph glyph)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(c, out glyph))
            {
                return glyph != null;
            }

            glyph = Build(c);
            Cache[c] = glyph;
            return glyph != null;
        }
    }

    /// <summary>Font families to try, in order, for one character.</summary>
    private static string[] FacesFor(char c)
    {
        if ((c >= 0xAC00 && c <= 0xD7AF)
            || (c >= 0x1100 && c <= 0x11FF)
            || (c >= 0x3130 && c <= 0x318F))
        {
            // Hangul syllables, Jamo and compatibility Jamo.
            return new[] { "Malgun Gothic", "Microsoft YaHei", "Segoe UI" };
        }

        if ((c >= 0x3040 && c <= 0x30FF) || (c >= 0x31F0 && c <= 0x31FF))
        {
            // Hiragana and katakana.
            return new[] { "Yu Gothic", "Microsoft YaHei", "Malgun Gothic" };
        }

        if ((c >= 0x2E80 && c <= 0x9FFF)
            || (c >= 0xF900 && c <= 0xFAFF)
            || (c >= 0xFF00 && c <= 0xFFEF))
        {
            // CJK punctuation, radicals, ideographs and full-width forms.
            return new[] { "Microsoft YaHei", "Yu Gothic", "Malgun Gothic" };
        }

        // Latin Extended (for example Vietnamese), Greek and other scripts.
        // Complex scripts that need shaping, such as Thai, Arabic or Indic
        // scripts, have no single-glyph path here and fall back to '?'.
        return new[] { "Segoe UI", "Microsoft YaHei", "Malgun Gothic" };
    }

    private static LabelGlyph Build(char c)
    {
        if (c < 0x20 || char.IsSurrogate(c))
        {
            return null;
        }

        IntPtr hdc = IntPtr.Zero;
        IntPtr bitmap = IntPtr.Zero;
        IntPtr previous = IntPtr.Zero;

        try
        {
            hdc = CreateCompatibleDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero)
            {
                return null;
            }

            var header = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = CellWidth,
                Height = -CellHeight,
                Planes = 1,
                BitCount = 32
            };

            bitmap = CreateDIBSection(hdc, ref header, 0, out var bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero || bits == IntPtr.Zero)
            {
                return null;
            }

            previous = SelectObject(hdc, bitmap);
            var text = c.ToString();

            foreach (var face in FacesFor(c))
            {
                var font = FontFor(face);
                if (font == IntPtr.Zero)
                {
                    continue;
                }

                var oldFont = SelectObject(hdc, font);
                var mapped = GetGlyphIndicesW(hdc, text, 1, out var index, GgiMarkNonExistingGlyphs);
                var glyph = mapped != 0 && mapped != 0xFFFFFFFF && index != 0xFFFF
                    ? Rasterize(hdc, bits, text)
                    : null;
                SelectObject(hdc, oldFont);

                if (glyph != null)
                {
                    return glyph;
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] label font fallback failed for U+{(int)c:X4}: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (previous != IntPtr.Zero)
            {
                SelectObject(hdc, previous);
            }

            if (bitmap != IntPtr.Zero)
            {
                DeleteObject(bitmap);
            }

            if (hdc != IntPtr.Zero)
            {
                DeleteDC(hdc);
            }
        }

        return null;
    }

    private static LabelGlyph Rasterize(IntPtr hdc, IntPtr bits, string text)
    {
        Marshal.Copy(WhiteCell, 0, bits, WhiteCell.Length);

        SetBkMode(hdc, Transparent);
        SetTextColor(hdc, 0);
        SetTextAlign(hdc, TextAlignBaseline);

        if (!GetTextExtentPoint32W(hdc, text, 1, out var size))
        {
            return null;
        }

        if (!TextOutW(hdc, PenX, BaselineY, text, 1))
        {
            return null;
        }

        var pixels = new byte[WhiteCell.Length];
        Marshal.Copy(bits, pixels, 0, pixels.Length);

        var minX = CellWidth;
        var minY = CellHeight;
        var maxX = -1;
        var maxY = -1;

        for (var y = 0; y < CellHeight; y++)
        {
            var row = y * CellWidth * 4;
            for (var x = 0; x < CellWidth; x++)
            {
                // Bytes are blue, green, red, alpha. Coverage is the ink on white.
                if (pixels[row + x * 4 + 2] >= 250)
                {
                    continue;
                }

                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }

        var glyph = new LabelGlyph { Advance = size.Width };

        if (maxX < minX)
        {
            // An empty glyph, such as an ideographic space.
            return glyph;
        }

        var width = maxX - minX + 1;
        var height = maxY - minY + 1;
        var alpha = new byte[width * height];

        for (var y = 0; y < height; y++)
        {
            var row = (minY + y) * CellWidth * 4;
            for (var x = 0; x < width; x++)
            {
                var red = pixels[row + (minX + x) * 4 + 2];
                alpha[y * width + x] = red >= 255 ? (byte)0 : (byte)(255 - red);
            }
        }

        glyph.W = width;
        glyph.H = height;
        glyph.Ox = minX - PenX;
        glyph.Oy = minY - BaselineY;
        glyph.Bitmap = alpha;
        return glyph;
    }

    private static IntPtr FontFor(string face)
    {
        if (Fonts.TryGetValue(face, out var cached))
        {
            return cached;
        }

        var font = CreateFontW(
            -BaseSize,
            0,
            0,
            0,
            FontWeight,
            0,
            0,
            0,
            1, // DEFAULT_CHARSET
            0, // OUT_DEFAULT_PRECIS
            0, // CLIP_DEFAULT_PRECIS
            AntialiasedQuality,
            0, // DEFAULT_PITCH | FF_DONTCARE
            face);

        Fonts[face] = font;
        return font;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Size
    {
        public int Width;
        public int Height;
    }

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFontW(
        int height, int width, int escapement, int orientation, int weight,
        uint italic, uint underline, uint strikeOut, uint charSet,
        uint outPrecision, uint clipPrecision, uint quality, uint pitchAndFamily,
        string faceName);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BitmapInfoHeader header, uint usage, out IntPtr bits,
        IntPtr section, uint offset);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int SetBkMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern uint SetTextColor(IntPtr hdc, uint color);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern uint SetTextAlign(IntPtr hdc, uint align);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool TextOutW(IntPtr hdc, int x, int y, string text, int count);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetTextExtentPoint32W(IntPtr hdc, string text, int count, out Size size);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetGlyphIndicesW(IntPtr hdc, string text, int count, out ushort index, uint flags);
}
