using SkiaSharp;

namespace Avamux.Neovim.Text;

/// <summary>A typeface to draw a character with, and whether bold or italic has to be faked.</summary>
public readonly record struct FaceChoice(SKTypeface Typeface, bool FakeBold, bool FakeItalic);

/// <summary>
/// The fonts of one view at one scale (FVim's ui.fs font handling): the first family of the spec that exists is the
/// primary font and gives the cell size; the others, then the system's fallback, give characters the primary font
/// lacks (Nerd Font icons, emoji, CJK). Cell metrics are whole device pixels, so rows and columns never drift.
/// Used on the UI thread.
/// </summary>
public sealed class FontSet
{
    private readonly SKTypeface[] _regular;
    private readonly Dictionary<(int Style, int Codepoint), FaceChoice> _faces = new();
    private readonly Dictionary<(SKTypeface, int), SKFont> _fonts = new();
    private readonly SKTypeface?[] _primaryStyles = new SKTypeface?[4];

    public FontSpec Spec { get; }
    public double Scale { get; }
    /// <summary>The size in device pixels.</summary>
    public float PixelSize { get; }
    public int CellWidth { get; }
    public int CellHeight { get; }
    /// <summary>From the top of a cell to the text's baseline, in device pixels.</summary>
    public float Baseline { get; }
    public float UnderlinePosition { get; }
    public float UnderlineThickness { get; }
    public float StrikePosition { get; }
    public SKTypeface Primary => _regular[0];
    public string PrimaryFamily => Primary.FamilyName;

    public FontSet(FontSpec spec, double scale, int lineSpace = 0)
    {
        Spec = spec;
        Scale = scale <= 0 ? 1 : scale;
        PixelSize = (float)(spec.Size * Scale);
        var mgr = SKFontManager.Default;
        var found = new List<SKTypeface>();
        foreach (var family in spec.Families)
        {
            var tf = mgr.MatchFamily(family, SKFontStyle.Normal);
            if (tf is null) continue;
            // fontconfig answers any name with its default: keep only real matches (and the generic names).
            if (!IsGeneric(family) && !tf.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase)) { continue; }
            if (found.All(f => f.FamilyName != tf.FamilyName)) found.Add(tf);
        }
        if (found.Count == 0) found.Add(mgr.MatchFamily("monospace", SKFontStyle.Normal) ?? SKTypeface.Default);
        _regular = [.. found];
        _primaryStyles[0] = _regular[0];

        using var font = NewFont(Primary);
        var m = font.Metrics;
        var advance = font.MeasureText("M");
        CellWidth = Math.Max(1, (int)Math.Round(advance));
        var ascent = (float)Math.Ceiling(-m.Ascent);
        var descent = (float)Math.Ceiling(m.Descent);
        var extra = (int)Math.Round(lineSpace * Scale);
        CellHeight = Math.Max(1, (int)(ascent + descent) + extra);
        Baseline = ascent + extra / 2f;
        UnderlineThickness = Math.Max(1f, (float)Math.Round(m.UnderlineThickness is > 0 and var t ? t : PixelSize / 14f));
        UnderlinePosition = Baseline + Math.Max(1f, (float)Math.Round(m.UnderlinePosition is > 0 and var p ? p : PixelSize / 10f));
        if (UnderlinePosition + UnderlineThickness > CellHeight) UnderlinePosition = CellHeight - UnderlineThickness;
        StrikePosition = Baseline - (float)Math.Round(m.StrikeoutPosition is < 0 and var s ? -s : PixelSize / 3.5f);
    }

    private static bool IsGeneric(string f) => f is "monospace" or "sans-serif" or "serif" or "sans" or "mono";

    /// <summary>Cell size in device-independent pixels.</summary>
    public (double Width, double Height) CellSizeDip => (CellWidth / Scale, CellHeight / Scale);

    public SKFont NewFont(SKTypeface tf) => new(tf, PixelSize)
    {
        Edging = SKFontEdging.Antialias,
        Hinting = SKFontHinting.Slight,
        Subpixel = true,
        LinearMetrics = false,
    };

    /// <summary>A font for a face, shared (used by the UI thread only).</summary>
    public SKFont Font(FaceChoice face)
    {
        var key = (face.Typeface, (face.FakeBold ? 1 : 0) | (face.FakeItalic ? 2 : 0));
        if (_fonts.TryGetValue(key, out var f)) return f;
        f = NewFont(face.Typeface);
        f.Embolden = face.FakeBold;
        if (face.FakeItalic) f.SkewX = -0.2f;
        _fonts[key] = f;
        return f;
    }

    /// <summary>The face to draw a cell's text with, in a style (bold, italic).</summary>
    public FaceChoice Face(string text, bool bold, bool italic)
    {
        var cp = text.Length == 0 ? ' ' : char.IsHighSurrogate(text[0]) && text.Length > 1 ? char.ConvertToUtf32(text[0], text[1]) : text[0];
        var style = (bold ? 1 : 0) | (italic ? 2 : 0);
        if (_faces.TryGetValue((style, cp), out var c)) return c;
        c = Choose(cp, bold, italic, style);
        _faces[(style, cp)] = c;
        return c;
    }

    private FaceChoice Choose(int cp, bool bold, bool italic, int style)
    {
        var primary = PrimaryStyle(style);
        if (cp < 128 || primary.Typeface.ContainsGlyph(cp)) return primary;
        foreach (var tf in _regular.Skip(1))
            if (tf.ContainsGlyph(cp)) return new FaceChoice(tf, bold, italic);
        var fs = new SKFontStyle(bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
        var fallback = SKFontManager.Default.MatchCharacter(Primary.FamilyName, fs, null, cp);
        if (fallback is not null) return new FaceChoice(fallback, bold && !fallback.IsBold, italic && !fallback.IsItalic);
        return primary;
    }

    private FaceChoice PrimaryStyle(int style)
    {
        if (style == 0) return new FaceChoice(Primary, false, false);
        var tf = _primaryStyles[style];
        if (tf is null)
        {
            var bold = (style & 1) != 0;
            var italic = (style & 2) != 0;
            var fs = new SKFontStyle(bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
            tf = SKFontManager.Default.MatchFamily(Primary.FamilyName, fs) ?? Primary;
            _primaryStyles[style] = tf;
        }
        return new FaceChoice(tf, (style & 1) != 0 && !tf.IsBold, (style & 2) != 0 && !tf.IsItalic);
    }

    /// <summary>The families actually in use, for `avim status`.</summary>
    public string Describe() => string.Join(", ", _regular.Select(t => t.FamilyName)) + $" {Spec.Size:0.#}px (cell {CellWidth}x{CellHeight} device px)";
}
