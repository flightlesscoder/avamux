using Avamux.Neovim.Images;
using Avamux.Neovim.Redraw;
using Avamux.Neovim.Text;
using SkiaSharp;

namespace Avamux.Neovim.Grid;

/// <summary>
/// Draws grid rows into SKPictures, in device pixels, on the UI thread (FVim's GridViewModel and Grid view drawing,
/// rewritten for Skia): backgrounds by runs, then text runs placed on the cell grid, then underlines and
/// strikethrough. The render thread only plays the pictures back, so no Skia state is shared between threads.
/// </summary>
public sealed class RowPainter
{
    private readonly SKPaint _fill = new() { IsAntialias = false, Style = SKPaintStyle.Fill };
    private readonly SKPaint _text = new() { IsAntialias = true };
    private readonly SKPaint _line = new() { IsAntialias = true, Style = SKPaintStyle.Stroke };
    private ushort[] _glyphs = new ushort[256];
    private SKPoint[] _points = new SKPoint[256];
    private float[] _widths = new float[16];

    public FontSet Fonts { get; set; }

    public RowPainter(FontSet fonts) { Fonts = fonts; }

    public static SKColor Color(int rgb, byte alpha = 255) => new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, alpha);

    /// <summary>Records one row, <paramref name="width"/> pixels wide (the view's width, so the right margin gets the default background).</summary>
    public SKPicture Paint(NeovimModel model, int row, float width)
    {
        var grid = model.Grid;
        var cw = Fonts.CellWidth;
        var ch = Fonts.CellHeight;
        using var rec = new SKPictureRecorder();
        var canvas = rec.BeginRecording(new SKRect(0, 0, width, ch));
        var text = grid.RowText(row);
        var hls = grid.RowHl(row);
        var cols = grid.Width;

        // Backgrounds, by runs of the same colour; the margin right of the grid is the default background.
        _fill.Color = Color(model.DefaultBg);
        canvas.DrawRect(0, 0, width, ch, _fill);
        var start = 0;
        while (start < cols)
        {
            var bg = model.Colors(hls[start]).Bg;
            var end = start + 1;
            while (end < cols && model.Colors(hls[end]).Bg == bg) end++;
            if (bg != model.DefaultBg)
            {
                _fill.Color = Color(bg);
                canvas.DrawRect(start * cw, 0, (end - start) * cw, ch, _fill);
            }
            start = end;
        }

        // Image placeholder cells: the tile of the image they stand for (over the cell's background).
        DrawPlaceholders(canvas, model, text, hls, cols, cw, ch);

        // Text, by runs of the same face and colour.
        canvas.Save();
        canvas.ClipRect(new SKRect(0, 0, width, ch));
        var c = 0;
        while (c < cols)
        {
            var s = text[c];
            if (s.Length == 0 || s == " " || Placeholders.Is(s)) { c++; continue; }
            var attr = model.Highlight(hls[c]);
            var fg = model.Colors(hls[c]).Fg;
            if (IsBlock(s))
            {
                DrawBlock(canvas, s[0], c * cw, cw, ch, fg);
                c++;
                continue;
            }
            var face = Fonts.Face(s, attr.Has(HlFlags.Bold), attr.Has(HlFlags.Italic));
            var n = 0;
            var e = c;
            for (; e < cols; e++)
            {
                var t = text[e];
                if (t.Length == 0) continue; // the right half of a wide character
                if (t == " " || IsBlock(t) || Placeholders.Is(t)) break;
                if (hls[e] != hls[c] && (model.Colors(hls[e]).Fg != fg || model.Highlight(hls[e]).Flags != attr.Flags)) break;
                if (e != c && Fonts.Face(t, attr.Has(HlFlags.Bold), attr.Has(HlFlags.Italic)) != face) break;
                n = AddGlyphs(face, t, e * cw, n);
            }
            if (n > 0) DrawRun(canvas, face, fg, n);
            c = Math.Max(e, c + 1);
        }
        canvas.Restore();

        // Underlines and strikethrough.
        for (c = 0; c < cols;)
        {
            var attr = model.Highlight(hls[c]);
            if ((attr.Flags & (HlFlags.AnyUnderline | HlFlags.Strikethrough)) == 0) { c++; continue; }
            var e = c + 1;
            while (e < cols && hls[e] == hls[c]) e++;
            var (fg, _, sp) = model.Colors(hls[c]);
            // Without a special colour, lines take the text's colour and undercurl nvim's default special (red).
            DrawDecorations(canvas, attr.Flags, c * cw, e * cw, fg, attr.Sp >= 0 ? sp : fg, attr.Sp >= 0 ? sp : model.DefaultSp);
            c = e;
        }
        return rec.EndRecording();
    }

    private readonly SKPaint _image = new() { IsAntialias = true };
    private static readonly SKSamplingOptions Sampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    /// <summary>
    /// Draws the image tile of each placeholder cell (kitty's Unicode placeholders, nvim's virtual placements): the
    /// image is fitted into the placement's Cols×Rows cells keeping its shape, centred, and each cell shows its part.
    /// Cells of unknown or not yet decoded images keep their background.
    /// </summary>
    private void DrawPlaceholders(SKCanvas canvas, NeovimModel model, ReadOnlySpan<string> text, ReadOnlySpan<int> hls, int cols, int cw, int ch)
    {
        Placeholders.RowReader? reader = null;
        for (var c = 0; c < cols; c++)
        {
            var s = text[c];
            if (reader is null)
            {
                if (!Placeholders.Is(s)) continue;
                reader = new Placeholders.RowReader();
            }
            var attr = model.Highlight(hls[c]);
            if (reader.Next(s, attr.Fg, attr.Sp) is not { } cell) continue;
            if (!model.Images.TryVirtual(cell.ImageId, cell.PlacementId, out var p, out var img, out var key) || img.Image is not { } full) continue;
            var boxW = (float)p.Cols * cw;
            var boxH = (float)p.Rows * ch;
            var scale = Math.Min(boxW / full.Width, boxH / full.Height);
            var dw = full.Width * scale;
            var dh = full.Height * scale;
            var scenes = model.Images;
            if (img.ImageFor((int)Math.Round(dw), (int)Math.Round(dh), () => scenes.RaiseReady(key)) is not { } image) continue;
            var x0 = c * cw - cell.Col * cw + (boxW - dw) / 2;
            var y0 = -cell.Row * ch + (boxH - dh) / 2;
            canvas.Save();
            canvas.ClipRect(new SKRect(c * cw, 0, (c + 1) * cw, ch));
            canvas.DrawImage(image, new SKRect(x0, y0, x0 + dw, y0 + dh), Sampling, _image);
            canvas.Restore();
        }
    }

    /// <summary>
    /// Records the direct placements (images at fixed cells, drawn over all text), lowest z first, clipped to the
    /// grid. A size missing in cells comes from the image's pixels; with one of the two given, the shape is kept.
    /// </summary>
    public SKPicture PaintOverlay(NeovimModel model, float width, float height)
    {
        var cw = Fonts.CellWidth;
        var ch = Fonts.CellHeight;
        using var rec = new SKPictureRecorder();
        var canvas = rec.BeginRecording(new SKRect(0, 0, width, height));
        canvas.ClipRect(new SKRect(0, 0, model.Grid.Width * cw, model.Grid.Height * ch));
        foreach (var p in model.Images.Direct)
        {
            if (model.Images.Get(p.Image) is not { Image: { } full } img) continue;
            var src = new SKRect(0, 0, full.Width, full.Height);
            if (p.Source is { } sr) src.Intersect(new SKRect(sr.Left, sr.Top, sr.Right, sr.Bottom)); // kitty's x, y, w, h, clipped to the image
            if (src.Width <= 0 || src.Height <= 0) continue;
            var (w, h) = ExtentPixels(p.Cols, p.Rows, src.Width, src.Height, cw, ch);
            var image = full;
            if (p.Source is null)
            {
                var scenes = model.Images;
                var key = p.Image;
                if (img.ImageFor((int)Math.Round(w), (int)Math.Round(h), () => scenes.RaiseReady(key)) is not { } scaled) continue;
                image = scaled;
                src = new SKRect(0, 0, image.Width, image.Height);
            }
            var x = p.Col * cw + p.OffsetX;
            var y = p.Row * ch + p.OffsetY;
            canvas.DrawImage(image, src, new SKRect(x, y, x + w, y + h), Sampling, _image);
        }
        return rec.EndRecording();
    }

    /// <summary>The drawn size in pixels of an image placed with an optional size in cells (kitty's rules).</summary>
    public static (float W, float H) ExtentPixels(int? cols, int? rows, float srcW, float srcH, int cw, int ch) => (cols, rows) switch
    {
        ({ } c, { } r) => (c * cw, r * ch),
        ({ } c, null) => (c * cw, c * cw * srcH / srcW),
        (null, { } r) => (r * ch * srcW / srcH, r * ch),
        _ => (srcW, srcH),
    };

    /// <summary>Records the cursor's cell: a block in the cursor's colours, a bar, or an outline when the view has no keyboard.</summary>
    /// <summary>
    /// The input method's composition (preedit), drawn over the cursor until it is committed: nvim's default
    /// colours, underlined, each character one cell (two for wide ones). Width in cells comes back for the caret.
    /// </summary>
    public (SKPicture Picture, int Cells) PaintPreedit(NeovimModel model, string text)
    {
        var cw = Fonts.CellWidth;
        var ch = Fonts.CellHeight;
        var parts = new List<(string Text, int Col)>();
        var col = 0;
        var e = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        while (e.MoveNext())
        {
            var t = e.GetTextElement();
            parts.Add((t, col));
            col += IsWide(t) ? 2 : 1;
        }
        using var rec = new SKPictureRecorder();
        var canvas = rec.BeginRecording(new SKRect(0, 0, Math.Max(1, col) * cw, ch));
        _fill.Color = Color(model.DefaultBg);
        canvas.DrawRect(0, 0, col * cw, ch, _fill);
        var i = 0;
        while (i < parts.Count)
        {
            var face = Fonts.Face(parts[i].Text, false, false);
            var n = 0;
            for (; i < parts.Count && Fonts.Face(parts[i].Text, false, false) == face; i++)
                n = AddGlyphs(face, parts[i].Text, parts[i].Col * cw, n);
            if (n > 0) DrawRun(canvas, face, model.DefaultFg, n);
        }
        DrawDecorations(canvas, HlFlags.Underline, 0, col * cw, model.DefaultFg, model.DefaultFg, model.DefaultFg);
        return (rec.EndRecording(), col);
    }

    /// <summary>East Asian wide and fullwidth characters, and emoji: two cells, as nvim counts them.</summary>
    internal static bool IsWide(string s)
    {
        var r = System.Text.Rune.GetRuneAt(s, 0).Value;
        return r is >= 0x1100 and <= 0x115F or >= 0x2E80 and <= 0x303E or >= 0x3041 and <= 0x33FF or >= 0x3400 and <= 0x4DBF
            or >= 0x4E00 and <= 0x9FFF or >= 0xA000 and <= 0xA4CF or >= 0xAC00 and <= 0xD7A3 or >= 0xF900 and <= 0xFAFF
            or >= 0xFE30 and <= 0xFE4F or >= 0xFF00 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6 or >= 0x1F300 and <= 0x1F64F
            or >= 0x1F900 and <= 0x1F9FF or >= 0x20000 and <= 0x3FFFD;
    }

    public SKPicture PaintCursor(NeovimModel model, bool focused)
    {
        var cw = Fonts.CellWidth;
        var ch = Fonts.CellHeight;
        var grid = model.Grid;
        var row = Math.Clamp(model.CursorRow, 0, grid.Height - 1);
        var col = Math.Clamp(model.CursorCol, 0, grid.Width - 1);
        var text = grid.Text(row, col);
        var wide = col + 1 < grid.Width && grid.Text(row, col + 1).Length == 0 && text.Length > 0;
        var cells = wide ? 2 : 1;
        var hl = grid.Hl(row, col);
        var cell = model.Colors(hl);
        var mode = model.CurrentMode;
        int cursorBg, cursorFg;
        if (mode is { AttrId: > 0 } && model.Highlight(mode.AttrId) is { } ca && (ca.Fg >= 0 || ca.Bg >= 0))
        {
            var (f, b, _) = model.Colors(mode.AttrId);
            (cursorFg, cursorBg) = ca.Has(HlFlags.Reverse) || (ca.Fg < 0 && ca.Bg < 0) ? (cell.Bg, cell.Fg) : (f, b);
        }
        else (cursorFg, cursorBg) = (cell.Bg, cell.Fg);

        using var rec = new SKPictureRecorder();
        var canvas = rec.BeginRecording(new SKRect(0, 0, cw * cells, ch));
        var shape = model.CursorStyleEnabled ? mode?.Shape ?? CursorShape.Block : CursorShape.Block;
        var pct = Math.Clamp(mode?.CellPercentage ?? 100, 1, 100);
        if (!focused)
        {
            _line.Color = Color(cursorBg);
            _line.StrokeWidth = Math.Max(1f, (float)Fonts.Scale);
            var inset = _line.StrokeWidth / 2;
            canvas.DrawRect(inset, inset, cw * cells - _line.StrokeWidth, ch - _line.StrokeWidth, _line);
        }
        else if (shape == CursorShape.Block)
        {
            _fill.Color = Color(cursorBg);
            canvas.DrawRect(0, 0, cw * cells, ch, _fill);
            if (text.Length > 0 && text != " ")
            {
                var attr = model.Highlight(hl);
                var face = Fonts.Face(text, attr.Has(HlFlags.Bold), attr.Has(HlFlags.Italic));
                var n = AddGlyphs(face, text, 0, 0);
                DrawRun(canvas, face, cursorFg, n);
            }
        }
        else if (shape == CursorShape.Vertical)
        {
            _fill.Color = Color(cursorBg);
            canvas.DrawRect(0, 0, Math.Max(1, (int)Math.Round(cw * pct / 100.0)), ch, _fill);
        }
        else
        {
            _fill.Color = Color(cursorBg);
            var h = Math.Max(1, (int)Math.Round(ch * pct / 100.0));
            canvas.DrawRect(0, ch - h, cw * cells, h, _fill);
        }
        return rec.EndRecording();
    }

    /// <summary>Block elements (▀ ▄ █ ▌ ░ ▚ …), drawn as shapes filling the cell, as terminals do: a font's glyph rarely fills a whole cell, which leaves gaps between rows.</summary>
    private static bool IsBlock(string s) => s.Length == 1 && s[0] is >= '\u2580' and <= '\u259F';

    private void DrawBlock(SKCanvas canvas, char b, float x, float w, float h, int fg)
    {
        _fill.Color = Color(fg);
        void R(float fx0, float fy0, float fx1, float fy1) =>
            canvas.DrawRect(SKRect.Create(x + (float)Math.Round(w * fx0), (float)Math.Round(h * fy0), (float)Math.Round(w * fx1) - (float)Math.Round(w * fx0), (float)Math.Round(h * fy1) - (float)Math.Round(h * fy0)), _fill);
        switch (b)
        {
            case '\u2580': R(0, 0, 1, 0.5f); break;
            case >= '\u2581' and <= '\u2588': R(0, 1 - (b - '\u2580') / 8f, 1, 1); break;
            case >= '\u2589' and <= '\u258F': R(0, 0, ('\u2590' - b) / 8f, 1); break;
            case '\u2590': R(0.5f, 0, 1, 1); break;
            case >= '\u2591' and <= '\u2593':
                _fill.Color = Color(fg, (byte)(64 * (b - '\u2590')));
                R(0, 0, 1, 1);
                break;
            case '\u2594': R(0, 0, 1, 1 / 8f); break;
            case '\u2595': R(7 / 8f, 0, 1, 1); break;
            default:
                var q = b switch { '\u2596' => 4, '\u2597' => 8, '\u2598' => 1, '\u2599' => 13, '\u259A' => 9, '\u259B' => 7, '\u259C' => 11, '\u259D' => 2, '\u259E' => 6, _ => 14 };
                if ((q & 1) != 0) R(0, 0, 0.5f, 0.5f);
                if ((q & 2) != 0) R(0.5f, 0, 1, 0.5f);
                if ((q & 4) != 0) R(0, 0.5f, 0.5f, 1);
                if ((q & 8) != 0) R(0.5f, 0.5f, 1, 1);
                break;
        }
    }

    private int AddGlyphs(FaceChoice face, string s, float x, int n)
    {
        var font = Fonts.Font(face);
        var count = font.CountGlyphs(s);
        if (count == 0) return n;
        if (n + count > _glyphs.Length)
        {
            Array.Resize(ref _glyphs, Math.Max(_glyphs.Length * 2, n + count));
            Array.Resize(ref _points, _glyphs.Length);
        }
        var glyphs = _glyphs.AsSpan(n, count);
        font.GetGlyphs(s, glyphs);
        if (count == 1)
        {
            _points[n] = new SKPoint(x, Fonts.Baseline);
        }
        else
        {
            // A cluster (a base and combining marks): the marks follow the base by its advance, as a shaper would place them.
            if (_widths.Length < count) _widths = new float[count];
            font.GetGlyphWidths(glyphs, _widths.AsSpan(0, count), Span<SKRect>.Empty);
            var gx = x;
            for (var i = 0; i < count; i++)
            {
                _points[n + i] = new SKPoint(gx, Fonts.Baseline);
                gx += _widths[i];
            }
        }
        return n + count;
    }

    private void DrawRun(SKCanvas canvas, FaceChoice face, int fg, int n)
    {
        using var builder = new SKTextBlobBuilder();
        var run = builder.AllocatePositionedRun(Fonts.Font(face), n);
        _glyphs.AsSpan(0, n).CopyTo(run.Glyphs);
        _points.AsSpan(0, n).CopyTo(run.Positions);
        using var blob = builder.Build();
        if (blob is null) return;
        _text.Color = Color(fg);
        canvas.DrawText(blob, 0, 0, _text);
    }

    private void DrawDecorations(SKCanvas canvas, HlFlags flags, float x0, float x1, int fg, int sp, int curl)
    {
        var t = Fonts.UnderlineThickness;
        var y = Fonts.UnderlinePosition + t / 2;
        _line.StrokeWidth = t;
        _line.Color = Color(sp);
        _line.PathEffect = null;
        if ((flags & HlFlags.Underline) != 0) canvas.DrawLine(x0, y, x1, y, _line);
        if ((flags & HlFlags.Underdouble) != 0)
        {
            var y2 = Math.Max(y - 2 * t, Fonts.Baseline + t / 2);
            canvas.DrawLine(x0, y, x1, y, _line);
            canvas.DrawLine(x0, y2, x1, y2, _line);
        }
        if ((flags & HlFlags.Underdotted) != 0)
        {
            using var dots = SKPathEffect.CreateDash([t, t * 2], 0);
            _line.PathEffect = dots;
            canvas.DrawLine(x0, y, x1, y, _line);
            _line.PathEffect = null;
        }
        if ((flags & HlFlags.Underdashed) != 0)
        {
            using var dashes = SKPathEffect.CreateDash([t * 4, t * 2], 0);
            _line.PathEffect = dashes;
            canvas.DrawLine(x0, y, x1, y, _line);
            _line.PathEffect = null;
        }
        if ((flags & HlFlags.Undercurl) != 0)
        {
            _line.Color = Color(curl);
            // A wave of half-cell periods, below the baseline.
            var amp = Math.Max(1.5f, t * 1.2f);
            var period = Math.Max(4f, Fonts.CellWidth / 2f);
            var cy = Math.Min(y, Fonts.CellHeight - amp - t / 2);
            using var path = new SKPath();
            path.MoveTo(x0, cy);
            for (var x = x0; x < x1; x += period)
                path.QuadTo(x + period / 2, (((int)((x - x0) / period)) & 1) == 0 ? cy - amp * 2 : cy + amp * 2, Math.Min(x + period, x1), cy);
            canvas.DrawPath(path, _line);
        }
        if ((flags & HlFlags.Strikethrough) != 0)
        {
            _line.Color = Color(fg);
            canvas.DrawLine(x0, Fonts.StrikePosition, x1, Fonts.StrikePosition, _line);
        }
    }
}
