using System.Text;
using Avamux.Neovim.Redraw;

namespace Avamux.Neovim.Grid;

/// <summary>
/// One grid's cells (FVim's GridViewModel, without its drawing): each cell's text (empty for the right half of a wide
/// character) and highlight id, and which rows changed since the view last drew them.
/// </summary>
public sealed class GridModel
{
    private string[] _text = [];
    private int[] _hl = [];
    private bool[] _dirty = [];

    public int Width { get; private set; }
    public int Height { get; private set; }
    /// <summary>Set when every row has to be drawn again (resize, clear, new colours).</summary>
    public bool AllDirty { get; private set; } = true;

    public string Text(int row, int col) => _text[row * Width + col];
    public int Hl(int row, int col) => _hl[row * Width + col];
    public bool IsDirty(int row) => AllDirty || _dirty[row];

    /// <summary>Gives the text and highlights of one row (spans over the grid's own arrays: read them before the next change).</summary>
    public ReadOnlySpan<string> RowText(int row) => _text.AsSpan(row * Width, Width);
    public ReadOnlySpan<int> RowHl(int row) => _hl.AsSpan(row * Width, Width);

    public void Resize(int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (width == Width && height == Height) return;
        var text = new string[width * height];
        var hl = new int[width * height];
        Array.Fill(text, " ");
        for (var r = 0; r < Math.Min(height, Height); r++)
            for (var c = 0; c < Math.Min(width, Width); c++)
            {
                text[r * width + c] = _text[r * Width + c];
                hl[r * width + c] = _hl[r * Width + c];
            }
        _text = text;
        _hl = hl;
        _dirty = new bool[height];
        Width = width;
        Height = height;
        AllDirty = true;
    }

    public void Clear()
    {
        Array.Fill(_text, " ");
        Array.Clear(_hl);
        AllDirty = true;
    }

    public void SetLine(GridLine line)
    {
        if (line.Row < 0 || line.Row >= Height) return;
        var col = line.ColStart;
        var baseIdx = line.Row * Width;
        for (var i = 0; i < line.Count; i++)
        {
            var cell = line.Cells[i];
            for (var k = 0; k < cell.Repeat && col < Width; k++, col++)
            {
                _text[baseIdx + col] = cell.Text;
                _hl[baseIdx + col] = cell.Hl;
            }
        }
        _dirty[line.Row] = true;
    }

    /// <summary>
    /// grid_scroll: rows top..bot-1, columns left..right-1, move up by <paramref name="rows"/> (down when negative). The
    /// rows that come into view keep their old cells; nvim sends grid_line for them.
    /// </summary>
    public void Scroll(int top, int bot, int left, int right, int rows)
    {
        top = Math.Clamp(top, 0, Height);
        bot = Math.Clamp(bot, 0, Height);
        left = Math.Clamp(left, 0, Width);
        right = Math.Clamp(right, 0, Width);
        var len = right - left;
        if (rows == 0 || len <= 0) return;
        if (rows > 0)
        {
            for (var r = top; r < bot - rows; r++) CopyRow(r + rows, r, left, len);
        }
        else
        {
            for (var r = bot - 1; r >= top - rows; r--) CopyRow(r + rows, r, left, len);
        }
        for (var r = top; r < bot; r++) _dirty[r] = true;
    }

    private void CopyRow(int from, int to, int left, int len)
    {
        Array.Copy(_text, from * Width + left, _text, to * Width + left, len);
        Array.Copy(_hl, from * Width + left, _hl, to * Width + left, len);
    }

    public void MarkAllDirty() => AllDirty = true;

    public void MarkDirty(int row)
    {
        if (row >= 0 && row < Height) _dirty[row] = true;
    }

    /// <summary>After the view has drawn the dirty rows.</summary>
    public void ClearDirty()
    {
        Array.Clear(_dirty);
        AllDirty = false;
    }

    /// <summary>The grid as text, one line per row (the right halves of wide characters left out), for tests and `avim screen`.</summary>
    public string ToText(bool trimEnd = true)
    {
        var sb = new StringBuilder(Width * Height + Height);
        var line = new StringBuilder(Width);
        for (var r = 0; r < Height; r++)
        {
            line.Clear();
            for (var c = 0; c < Width; c++) line.Append(_text[r * Width + c]);
            var s = line.ToString();
            sb.Append(trimEnd ? s.TrimEnd() : s);
            if (r < Height - 1) sb.Append('\n');
        }
        return sb.ToString();
    }

    public string RowString(int row)
    {
        var sb = new StringBuilder(Width);
        for (var c = 0; c < Width; c++) sb.Append(_text[row * Width + c]);
        return sb.ToString();
    }
}
