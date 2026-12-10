using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Avamux.Core.Text;

/// <summary>How a table's column lines its cells up: none given, or the colons of its delimiter cell.</summary>
public enum TableAlign { None, Left, Center, Right }

/// <summary>What the wiki editor can do to the table the caret (or the pointer) is in.</summary>
public enum TableAction
{
    /// <summary>A new empty row below this one (the first body row, from the header).</summary>
    AddRowAfter,
    /// <summary>A new empty row above this one (the first body row, from the header).</summary>
    AddRowBefore,
    DuplicateRow, DeleteRow, MoveRowUp, MoveRowDown,
    /// <summary>A new empty column to the right of this one.</summary>
    AddColumnAfter,
    /// <summary>A new empty column to the left of this one.</summary>
    AddColumnBefore,
    DeleteColumn, MoveColumnLeft, MoveColumnRight,
    AlignNone, AlignLeft, AlignCenter, AlignRight,
    SortAscending, SortDescending,
    /// <summary>Pads every cell so the pipes line up (and gives every row the same number of cells).</summary>
    Reformat,
    /// <summary>Takes the whole table away.</summary>
    Delete,
}

/// <summary>One cell of a table line: <see cref="Start"/>..<see cref="End"/> between its pipes, the content without the spaces around it.</summary>
public sealed record TableCell(int Start, int End, int ContentStart, int ContentEnd);

/// <summary>One line of a table (the header, the delimiter or a body row): where it is and its cells, all as offsets in the text.</summary>
public sealed record TableLine(int Start, int End, IReadOnlyList<TableCell> Cells, IReadOnlyList<int> Pipes);

/// <summary>
/// A pipe table in markdown text. <see cref="Lines"/>[0] is the header, [1] the delimiter (---|:-:), the rest
/// the body rows. Offsets are into the text it was found in.
/// </summary>
public sealed class MarkdownTable
{
    internal MarkdownTable(int firstLine, List<TableLine> lines, string indent)
    {
        FirstLine = firstLine;
        Lines = lines;
        Indent = indent;
        Columns = Math.Max(1, lines.Max(l => l.Cells.Count));
    }

    /// <summary>The header's line in the text, counted from 0.</summary>
    public int FirstLine { get; }
    public IReadOnlyList<TableLine> Lines { get; }
    /// <summary>The spaces before the header's first character, kept when the table is written again.</summary>
    public string Indent { get; }
    /// <summary>The most cells any line has.</summary>
    public int Columns { get; }
    public int Start => Lines[0].Start;
    /// <summary>The end of the last row (before its line break).</summary>
    public int End => Lines[^1].End;
    public int LastLine => FirstLine + Lines.Count - 1;

    /// <summary>Whether an offset is on one of the table's lines (its ends included).</summary>
    public bool Contains(int offset) => offset >= Start && offset <= End;

    /// <summary>The line (index into <see cref="Lines"/>) and cell an offset is in: before the first cell is the first, past the last the last.</summary>
    public (int Row, int Column)? CellAt(int offset)
    {
        for (var r = 0; r < Lines.Count; r++)
        {
            var line = Lines[r];
            if (offset < line.Start || offset > line.End) continue;
            if (line.Cells.Count == 0) return (r, 0);
            for (var c = 0; c < line.Cells.Count; c++)
                if (offset <= line.Cells[c].End) return (r, c);
            return (r, line.Cells.Count - 1);
        }
        return null;
    }
}

/// <summary>
/// Finds pipe tables in markdown as the preview (Markdig) does, and rewrites them: rows and columns added,
/// removed, moved and sorted, columns aligned, the whole table padded so its pipes line up. Each change comes
/// back as a <see cref="MarkdownEdit"/> over the table's text, to be applied as one step of undo.
/// </summary>
public static partial class MarkdownTables
{
    // ---- finding ----

    /// <summary>Every table in the text, in order. Not in fenced code, nor in the front matter.</summary>
    public static List<MarkdownTable> Find(string text)
    {
        var found = new List<MarkdownTable>();
        if (text.IndexOf('|') < 0) return found;
        var lines = SplitLines(text);
        var first = 0;
        if (lines.Count > 0 && Body(text, lines[0]).TrimEnd() == "---")
        {
            var end = -1;
            for (var i = 1; i < lines.Count && end < 0; i++) if (Body(text, lines[i]).TrimEnd() is "---" or "...") end = i;
            if (end > 0) first = end + 1;
        }
        string? fence = null;
        var previousBlank = true;
        for (var i = first; i < lines.Count; i++)
        {
            var line = Body(text, lines[i]);
            var trimmed = line.TrimStart();
            var indent = line.Length - trimmed.Length;
            if (fence is not null)
            {
                if (indent <= 3 && trimmed.StartsWith(fence, StringComparison.Ordinal) && trimmed.TrimEnd().All(ch => ch == fence[0])) fence = null;
                continue;
            }
            if (indent <= 3 && (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal)))
            {
                var run = trimmed.TakeWhile(ch => ch == trimmed[0]).Count();
                fence = new string(trimmed[0], run);
                previousBlank = false;
                continue;
            }
            // An indented line that starts a block is code, not a table.
            var isCode = indent >= 4 && previousBlank;
            previousBlank = trimmed.Length == 0;
            if (isCode || indent > 3 || i + 1 >= lines.Count || !HasPipe(line)) continue;
            var delimiter = ParseLine(text, lines[i + 1]);
            if (!IsDelimiter(Body(text, lines[i + 1]), delimiter, text)) continue;
            var rows = new List<TableLine> { ParseLine(text, lines[i]), delimiter };
            var j = i + 2;
            while (j < lines.Count)
            {
                var next = Body(text, lines[j]);
                if (next.Trim().Length == 0 || !HasPipe(next) || StartsFence(next)) break;
                rows.Add(ParseLine(text, lines[j]));
                j++;
            }
            // As in the preview: a line of plain text (or a setext underline) straight after the rows makes the whole lot a paragraph.
            if (j < lines.Count && Body(text, lines[j]).Trim().Length > 0 && !StartsBlock(Body(text, lines[j])))
            {
                while (j < lines.Count && Body(text, lines[j]).Trim().Length > 0) j++;
                i = j - 1;
                continue;
            }
            found.Add(new MarkdownTable(i, rows, line[..indent]));
            previousBlank = false;
            i = j - 1;
        }
        return found;
    }

    /// <summary>The table the offset is on, if any.</summary>
    public static MarkdownTable? At(string text, int offset) => Find(text).FirstOrDefault(t => t.Contains(offset));

    private static List<(int Start, int End)> SplitLines(string text)
    {
        var lines = new List<(int, int)>();
        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && text[i] != '\n') continue;
            var end = i > start && text[i - 1] == '\r' ? i - 1 : i;
            lines.Add((start, end));
            start = i + 1;
        }
        return lines;
    }

    private static string Body(string text, (int Start, int End) line) => text[line.Start..line.End];

    private static bool StartsFence(string line)
    {
        var t = line.TrimStart();
        return line.Length - t.Length <= 3 && (t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal));
    }

    /// <summary>Whether a line ends the paragraph above it (a heading, quote, list, fence, rule or HTML): one that does not turns a table into plain text.</summary>
    private static bool StartsBlock(string line)
    {
        var t = line.TrimStart();
        if (line.Length - t.Length > 3) return false;
        if (HeadingStart().IsMatch(t)) return true;
        if (t.StartsWith('>') || t.StartsWith('<') || StartsFence(t)) return true;
        if (StarRule().IsMatch(t)) return true;
        if (t.Length >= 2 && t[0] is '-' or '*' or '+' && t[1] is ' ' or '\t') return true;
        return OrderedStart().IsMatch(t);
    }

    [GeneratedRegex(@"^#{1,6}(?:[ \t]|$)")]
    private static partial Regex HeadingStart();
    [GeneratedRegex(@"^(?:(?:\*[ \t]*){3,}|(?:_[ \t]*){3,})$")]
    private static partial Regex StarRule();
    [GeneratedRegex(@"^1[.)](?:[ \t]|$)")]
    private static partial Regex OrderedStart();
    [GeneratedRegex(@"^:?-+:?$")]
    private static partial Regex DelimiterCell();

    private static bool IsDelimiter(string line, TableLine parsed, string text)
    {
        var t = line.TrimStart();
        if (line.Length - t.Length > 3 || parsed.Pipes.Count == 0 || parsed.Cells.Count == 0) return false;
        return parsed.Cells.All(c => DelimiterCell().IsMatch(text[c.ContentStart..c.ContentEnd]));
    }

    /// <summary>Whether a line has a pipe that splits cells: not escaped, not in `code`.</summary>
    private static bool HasPipe(string line) => Pipes(line).Count > 0;

    /// <summary>Indexes of the pipes in a line that split cells. A pipe can be escaped (\|), and one inside `code` is the code's.</summary>
    internal static List<int> Pipes(string line)
    {
        var pipes = new List<int>();
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '\\') { i++; continue; }
            if (ch == '`')
            {
                var run = 1;
                while (i + run < line.Length && line[i + run] == '`') run++;
                var close = CloseOfCode(line, i + run, run);
                i = close >= 0 ? close + run - 1 : i + run - 1;
                continue;
            }
            if (ch == '|') pipes.Add(i);
        }
        return pipes;
    }

    private static int CloseOfCode(string line, int from, int run)
    {
        for (var i = from; i < line.Length; i++)
        {
            if (line[i] != '`') continue;
            var n = 1;
            while (i + n < line.Length && line[i + n] == '`') n++;
            if (n == run) return i;
            i += n - 1;
        }
        return -1;
    }

    private static TableLine ParseLine(string text, (int Start, int End) span)
    {
        var line = Body(text, span);
        var local = Pipes(line);
        var pipes = local.Select(p => span.Start + p).ToList();
        var cells = new List<TableCell>();
        var content = line.Length - line.TrimStart().Length;
        var bounds = new List<(int, int)>();
        var from = content;
        foreach (var p in local) { bounds.Add((from, p)); from = p + 1; }
        bounds.Add((from, line.Length));
        // A leading pipe leaves nothing before it, a trailing one only spaces after it: neither is a cell.
        if (local.Count > 0 && local[0] == content) bounds.RemoveAt(0);
        if (local.Count > 0 && bounds.Count > 0 && line[(local[^1] + 1)..].Trim().Length == 0 && bounds[^1].Item1 == local[^1] + 1) bounds.RemoveAt(bounds.Count - 1);
        foreach (var (s, e) in bounds)
        {
            var cs = s; var ce = e;
            while (cs < ce && line[cs] is ' ' or '\t') cs++;
            while (ce > cs && line[ce - 1] is ' ' or '\t') ce--;
            cells.Add(new TableCell(span.Start + s, span.Start + e, span.Start + cs, span.Start + ce));
        }
        return new TableLine(span.Start, span.End, cells, pipes);
    }

    // ---- the table as cells ----

    private sealed class Grid
    {
        public required List<string> Header;
        public required List<TableAlign> Aligns;
        public required List<List<string>> Body;
        public required string Indent;
        public int Columns => Math.Max(1, Math.Max(Header.Count, Body.Count == 0 ? 0 : Body.Max(r => r.Count)));

        public List<string> Row(int line) => line == 0 ? Header : Body[line - 2];
    }

    private static Grid Read(MarkdownTable table, string text)
    {
        static List<string> Cells(TableLine l, string text) => l.Cells.Select(c => text[c.ContentStart..c.ContentEnd]).ToList();
        var aligns = table.Lines[1].Cells.Select(c => AlignOf(text[c.ContentStart..c.ContentEnd])).ToList();
        var grid = new Grid
        {
            Header = Cells(table.Lines[0], text), Aligns = aligns, Indent = table.Indent,
            Body = table.Lines.Skip(2).Select(l => Cells(l, text)).ToList(),
        };
        // Every row as wide as the widest: nothing typed in a cell is lost, even past the header's last column.
        var n = grid.Columns;
        foreach (var row in grid.Body.Append(grid.Header)) while (row.Count < n) row.Add("");
        while (grid.Aligns.Count < n) grid.Aligns.Add(TableAlign.None);
        if (grid.Aligns.Count > n) grid.Aligns.RemoveRange(n, grid.Aligns.Count - n);
        return grid;
    }

    private static TableAlign AlignOf(string delimiter) => (delimiter.StartsWith(':'), delimiter.Length > 1 && delimiter.EndsWith(':')) switch
    {
        (true, true) => TableAlign.Center, (true, false) => TableAlign.Left, (false, true) => TableAlign.Right, _ => TableAlign.None,
    };

    /// <summary>The table written out with its pipes lined up, and where each cell's content starts (relative to the table) and how long it is.</summary>
    private static (string Text, List<List<(int Start, int Length)>> Cells) Write(Grid grid)
    {
        var n = grid.Columns;
        var widths = new int[n];
        for (var c = 0; c < n; c++)
        {
            widths[c] = 3;
            foreach (var row in grid.Body.Append(grid.Header))
                if (c < row.Count) widths[c] = Math.Max(widths[c], Width(row[c]));
        }
        var sb = new StringBuilder();
        var cells = new List<List<(int, int)>>();
        void Line(Func<int, (string Text, TableAlign Align)> cell)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(grid.Indent).Append('|');
            var at = new List<(int, int)>();
            for (var c = 0; c < n; c++)
            {
                var (value, align) = cell(c);
                var room = widths[c] - Width(value);
                var left = align switch { TableAlign.Right => room, TableAlign.Center => room / 2, _ => 0 };
                sb.Append(' ').Append(' ', left);
                at.Add((sb.Length, value.Length));
                sb.Append(value).Append(' ', room - left).Append(" |");
            }
            cells.Add(at);
        }
        Line(c => (c < grid.Header.Count ? grid.Header[c] : "", grid.Aligns[c]));
        Line(c => (Delimiter(grid.Aligns[c], widths[c]), TableAlign.None));
        foreach (var row in grid.Body) Line(c => (c < row.Count ? row[c] : "", grid.Aligns[c]));
        return (sb.ToString(), cells);
    }

    private static string Delimiter(TableAlign align, int width) => align switch
    {
        TableAlign.Left => ":" + new string('-', width - 1),
        TableAlign.Right => new string('-', width - 1) + ":",
        TableAlign.Center => ":" + new string('-', width - 2) + ":",
        _ => new string('-', width),
    };

    /// <summary>How many columns of a monospaced font a cell's text takes: CJK and emoji take two, combining marks none.</summary>
    public static int Width(string s)
    {
        var width = 0;
        var e = StringInfo.GetTextElementEnumerator(s);
        while (e.MoveNext())
        {
            var element = (string)e.Current;
            var rune = Rune.GetRuneAt(element, 0);
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format or UnicodeCategory.Control) continue;
            width += IsWide(rune.Value) || element.Contains('️') ? 2 : 1;
        }
        return width;
    }

    private static bool IsWide(int cp) =>
        cp is >= 0x1100 and <= 0x115F or >= 0x2E80 and <= 0x303E or >= 0x3041 and <= 0x33FF or >= 0x3400 and <= 0x4DBF
            or >= 0x4E00 and <= 0x9FFF or >= 0xA000 and <= 0xA4CF or >= 0xAC00 and <= 0xD7A3 or >= 0xF900 and <= 0xFAFF
            or >= 0xFE30 and <= 0xFE4F or >= 0xFF00 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6 or >= 0x1F300 and <= 0x1F64F
            or >= 0x1F680 and <= 0x1F6FF or >= 0x1F900 and <= 0x1FAFF or >= 0x20000 and <= 0x3FFFD;

    // ---- changing ----

    /// <summary>Whether an action makes sense for a cell (row as an index into <see cref="MarkdownTable.Lines"/>).</summary>
    public static bool CanApply(MarkdownTable table, int row, int column, TableAction action)
    {
        var body = row >= 2;
        var bodyRows = table.Lines.Count - 2;
        return action switch
        {
            TableAction.DuplicateRow or TableAction.DeleteRow => body,
            TableAction.MoveRowUp => row > 2,
            TableAction.MoveRowDown => body && row < table.Lines.Count - 1,
            TableAction.DeleteColumn => table.Columns > 1,
            TableAction.MoveColumnLeft => column > 0,
            TableAction.MoveColumnRight => column < table.Columns - 1,
            TableAction.SortAscending or TableAction.SortDescending => bodyRows > 1,
            _ => true,
        };
    }

    /// <summary>
    /// Applies an action to the table at <paramref name="offset"/>, as an edit of the whole table (written out lined
    /// up), with the caret left in the cell the action was about. Null when there is no table there or nothing to do.
    /// </summary>
    public static MarkdownEdit? Apply(string text, int offset, TableAction action)
    {
        if (At(text, offset) is not { } table || table.CellAt(offset) is not var (row, column)) return null;
        if (!CanApply(table, row, column, action)) return null;
        if (action == TableAction.Delete) return DeleteTable(text, table);
        var grid = Read(table, text);
        var n = grid.Columns;
        column = Math.Min(column, n - 1);
        var inner = InnerOffset(table, text, row, column, offset);
        var (toRow, toColumn) = (row, column);
        List<string> Empty() => Enumerable.Repeat("", n).ToList();
        switch (action)
        {
            case TableAction.AddRowAfter:
            {
                var at = row <= 1 ? 0 : row - 1;
                grid.Body.Insert(at, Empty());
                (toRow, inner) = (at + 2, 0);
                break;
            }
            case TableAction.AddRowBefore:
            {
                var at = row <= 1 ? 0 : row - 2;
                grid.Body.Insert(at, Empty());
                (toRow, inner) = (at + 2, 0);
                break;
            }
            case TableAction.DuplicateRow:
                grid.Body.Insert(row - 1, grid.Body[row - 2].ToList());
                toRow = row + 1;
                break;
            case TableAction.DeleteRow:
                grid.Body.RemoveAt(row - 2);
                toRow = Math.Min(row, grid.Body.Count + 1);
                if (toRow < 2) toRow = 0;
                inner = 0;
                break;
            case TableAction.MoveRowUp or TableAction.MoveRowDown:
            {
                var from = row - 2;
                var to = action == TableAction.MoveRowUp ? from - 1 : from + 1;
                (grid.Body[from], grid.Body[to]) = (grid.Body[to], grid.Body[from]);
                toRow = to + 2;
                break;
            }
            case TableAction.AddColumnAfter or TableAction.AddColumnBefore:
            {
                var at = action == TableAction.AddColumnAfter ? column + 1 : column;
                foreach (var r in grid.Body.Append(grid.Header)) r.Insert(at, "");
                grid.Aligns.Insert(at, TableAlign.None);
                (toColumn, inner) = (at, 0);
                if (row == 1) toRow = 0;
                break;
            }
            case TableAction.DeleteColumn:
                foreach (var r in grid.Body.Append(grid.Header)) r.RemoveAt(column);
                grid.Aligns.RemoveAt(column);
                (toColumn, inner) = (Math.Min(column, grid.Columns - 1), 0);
                break;
            case TableAction.MoveColumnLeft or TableAction.MoveColumnRight:
            {
                var to = action == TableAction.MoveColumnLeft ? column - 1 : column + 1;
                foreach (var r in grid.Body.Append(grid.Header)) (r[column], r[to]) = (r[to], r[column]);
                (grid.Aligns[column], grid.Aligns[to]) = (grid.Aligns[to], grid.Aligns[column]);
                toColumn = to;
                break;
            }
            case TableAction.AlignNone or TableAction.AlignLeft or TableAction.AlignCenter or TableAction.AlignRight:
                grid.Aligns[column] = action switch
                {
                    TableAction.AlignLeft => TableAlign.Left, TableAction.AlignCenter => TableAlign.Center,
                    TableAction.AlignRight => TableAlign.Right, _ => TableAlign.None,
                };
                break;
            case TableAction.SortAscending or TableAction.SortDescending:
            {
                var sorted = Sort(grid.Body, column, action == TableAction.SortDescending);
                grid.Body.Clear();
                grid.Body.AddRange(sorted);
                if (row >= 2) (toRow, inner) = (2, 0);
                break;
            }
        }
        if (toRow == 1) toRow = 0; // never in the delimiter's dashes
        return Rewrite(text, table, grid, toRow, toColumn, inner, select: false);
    }

    private static int InnerOffset(MarkdownTable table, string text, int row, int column, int offset)
    {
        var cells = table.Lines[row].Cells;
        if (column >= cells.Count) return 0;
        var cell = cells[column];
        return Math.Clamp(offset - cell.ContentStart, 0, cell.ContentEnd - cell.ContentStart);
    }

    private static MarkdownEdit Rewrite(string text, MarkdownTable table, Grid grid, int row, int column, int inner, bool select)
    {
        var (written, cells) = Write(grid);
        row = Math.Clamp(row, 0, cells.Count - 1);
        column = Math.Clamp(column, 0, cells[row].Count - 1);
        var (start, length) = cells[row][column];
        var caret = table.Start + start + (select ? 0 : Math.Clamp(inner, 0, length));
        return new MarkdownEdit(table.Start, table.End - table.Start, written, caret, select ? length : 0);
    }

    private static MarkdownEdit DeleteTable(string text, MarkdownTable table)
    {
        var start = table.Start;
        var end = table.End;
        // The line break after it goes too, and one blank line around it rather than two.
        if (end < text.Length && text[end] == '\r') end++;
        if (end < text.Length && text[end] == '\n') end++;
        var blankBefore = start == 0 || start >= 2 && text[start - 1] == '\n' && text[start - 2] == '\n';
        if (blankBefore && end < text.Length && text[end] == '\n') end++;
        return new MarkdownEdit(start, end - start, "", start, 0);
    }

    private static List<List<string>> Sort(List<List<string>> rows, int column, bool descending)
    {
        string Key(List<string> r) => column < r.Count ? Plain(r[column]) : "";
        var filled = rows.Where(r => Key(r).Length > 0).ToList();
        var empty = rows.Where(r => Key(r).Length == 0);
        var numbers = filled.All(r => Number(Key(r)) is not null);
        IComparer<List<string>> compare = numbers
            ? Comparer<List<string>>.Create((a, b) => Number(Key(a))!.Value.CompareTo(Number(Key(b))!.Value))
            : Comparer<List<string>>.Create((a, b) => CompareWords(Key(a), Key(b)));
        var ordered = descending ? filled.OrderByDescending(r => r, compare) : filled.OrderBy(r => r, compare);
        return ordered.Concat(empty).ToList(); // empty cells last either way
    }

    /// <summary>Words in the reader's order, numbers in them by value ("item 9" before "item 10"), case ignored.</summary>
    private static int CompareWords(string a, string b)
    {
        try { return string.Compare(a, b, CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering); }
        catch (Exception e) when (e is ArgumentException or PlatformNotSupportedException) { return string.Compare(a, b, StringComparison.CurrentCultureIgnoreCase); }
    }

    /// <summary>A cell's words without the marks of bold, code and the like, for sorting.</summary>
    private static string Plain(string cell) => cell.Replace("\\|", "|").Trim('*', '_', '`', '~', ' ');

    private static decimal? Number(string s)
    {
        var t = s.Replace(",", "").Replace("_", "").Trim().TrimStart('$', '€', '£', '¥').TrimEnd('%').Trim();
        return decimal.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    /// <summary>
    /// Tab in a table: lines the table up and selects the next cell's content (Shift+Tab: the one before),
    /// skipping the delimiter. Past the last cell a new row is added. Null when the offset is not in a table.
    /// </summary>
    public static MarkdownEdit? NextCell(string text, int offset, bool back)
    {
        if (At(text, offset) is not { } table || table.CellAt(offset) is not var (row, column)) return null;
        var grid = Read(table, text);
        var n = grid.Columns;
        if (row == 1) (row, column) = back ? (0, n) : (1, n - 1); // from the delimiter: on to the first body cell, or back to the header's last
        column = Math.Min(column, n);
        if (back)
        {
            if (column > 0) column--;
            else if (row == 0) return Rewrite(text, table, grid, 0, 0, 0, select: true);
            else (row, column) = (row == 2 ? 0 : row - 1, n - 1);
        }
        else
        {
            if (column < n - 1) column++;
            else
            {
                row = row == 0 ? 2 : row + 1;
                column = 0;
                if (row - 2 >= grid.Body.Count) grid.Body.Add(Enumerable.Repeat("", n).ToList());
            }
        }
        return Rewrite(text, table, grid, row, column, 0, select: true);
    }

    // ---- other forms ----

    /// <summary>The table as comma- (or tab-) separated values, \| written as plain pipes.</summary>
    public static string ToDelimited(MarkdownTable table, string text, char separator)
    {
        var grid = Read(table, text);
        string Field(string cell)
        {
            var value = cell.Replace("\\|", "|");
            if (separator == '\t') return value.Replace('\t', ' ');
            return value.IndexOfAny([',', '"', '\n', '\r']) >= 0 || value != value.Trim() ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
        }
        return string.Join("\n", grid.Body.Prepend(grid.Header).Select(r => string.Join(separator, r.Select(Field)))) + "\n";
    }

    /// <summary>
    /// Text the table button turns into a table: JSON or YAML of a table's shape (a list of objects, a list of lists,
    /// an object of objects, an object, a list), else comma- or tab-separated lines. Null when nothing makes a table.
    /// </summary>
    public static string? FromText(string text) => FromJson(text) ?? FromYaml(text) ?? FromDelimited(text);

    /// <summary>JSON as a table (see <see cref="FromData"/>); null when it is not JSON or not of a table's shape.</summary>
    public static string? FromJson(string text)
    {
        var t = text.Trim();
        if (t.Length == 0 || t[0] is not ('{' or '[')) return null;
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(t, documentOptions: new System.Text.Json.JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = System.Text.Json.JsonCommentHandling.Skip });
            return FromData(FromJsonNode(node));
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static object? FromJsonNode(System.Text.Json.Nodes.JsonNode? node) => node switch
    {
        null => null,
        System.Text.Json.Nodes.JsonObject o => o.Select(p => new KeyValuePair<string, object?>(p.Key, FromJsonNode(p.Value))).ToList(),
        System.Text.Json.Nodes.JsonArray a => a.Select(FromJsonNode).ToList(),
        _ => node.ToString(),
    };

    /// <summary>YAML as a table (see <see cref="FromData"/>); null when it is not YAML, or only a line of text.</summary>
    public static string? FromYaml(string text)
    {
        if (text.Trim().Length == 0) return null;
        try
        {
            var stream = new YamlDotNet.RepresentationModel.YamlStream();
            stream.Load(new StringReader(text));
            if (stream.Documents.Count == 0) return null;
            // Several documents (--- between them) are rows of one list.
            var root = stream.Documents.Count == 1 ? FromYamlNode(stream.Documents[0].RootNode) : stream.Documents.Select(d => FromYamlNode(d.RootNode)).ToList();
            return root is string ? null : FromData(root);
        }
        catch (YamlDotNet.Core.YamlException) { return null; }
    }

    private static object? FromYamlNode(YamlDotNet.RepresentationModel.YamlNode node) => node switch
    {
        YamlDotNet.RepresentationModel.YamlMappingNode m => m.Children.Select(p => new KeyValuePair<string, object?>(p.Key is YamlDotNet.RepresentationModel.YamlScalarNode k ? k.Value ?? "" : p.Key.ToString(), FromYamlNode(p.Value))).ToList(),
        YamlDotNet.RepresentationModel.YamlSequenceNode q => q.Children.Select(FromYamlNode).ToList(),
        YamlDotNet.RepresentationModel.YamlScalarNode { Value: "~" or "null" or "Null" or "NULL" or "", Style: YamlDotNet.Core.ScalarStyle.Plain } => null,
        YamlDotNet.RepresentationModel.YamlScalarNode v => v.Value,
        _ => node.ToString(),
    };

    /// <summary>
    /// Data (strings, lists, and objects as lists of key and value) as a table. A list of objects: a column for each
    /// key. A list of lists: the first is the header. A list of values: one column. An object of objects: a row for
    /// each, its key first. Any other object: its keys and values. An object holding just one list: that list.
    /// Values that are lists or objects themselves are written as compact JSON.
    /// </summary>
    private static string? FromData(object? root)
    {
        if (root is List<KeyValuePair<string, object?>> { Count: 1 } only && only[0].Value is List<object?> inner) root = inner;
        List<string> header;
        var body = new List<List<string>>();
        switch (root)
        {
            case List<object?> { Count: 0 }:
                return null;
            case List<object?> list when list.All(i => i is List<KeyValuePair<string, object?>> or null):
            {
                var keys = list.OfType<List<KeyValuePair<string, object?>>>().SelectMany(o => o.Select(p => p.Key)).Distinct().ToList();
                if (keys.Count == 0) return null;
                header = keys;
                foreach (var item in list)
                {
                    var o = item as List<KeyValuePair<string, object?>> ?? [];
                    body.Add(keys.Select(k => Cell(o.FirstOrDefault(p => p.Key == k).Value)).ToList());
                }
                break;
            }
            case List<object?> list when list.All(i => i is List<object?>):
                header = ((List<object?>)list[0]!).Select(Cell).ToList();
                body.AddRange(list.Skip(1).Select(r => ((List<object?>)r!).Select(Cell).ToList()));
                break;
            case List<object?> list:
                header = ["Value"];
                body.AddRange(list.Select(i => new List<string> { Cell(i) }));
                break;
            case List<KeyValuePair<string, object?>> { Count: 0 }:
                return null;
            case List<KeyValuePair<string, object?>> map when map.All(p => p.Value is List<KeyValuePair<string, object?>>):
            {
                var keys = map.SelectMany(p => ((List<KeyValuePair<string, object?>>)p.Value!).Select(q => q.Key)).Distinct().ToList();
                header = ["Key", .. keys];
                foreach (var (key, value) in map)
                {
                    var o = (List<KeyValuePair<string, object?>>)value!;
                    body.Add([Cell(key), .. keys.Select(k => Cell(o.FirstOrDefault(p => p.Key == k).Value))]);
                }
                break;
            }
            case List<KeyValuePair<string, object?>> map:
                header = ["Key", "Value"];
                body.AddRange(map.Select(p => new List<string> { Cell(p.Key), Cell(p.Value) }));
                break;
            default:
                return null;
        }
        var grid = new Grid { Header = header.Select(h => Cell(h)).ToList(), Body = body, Aligns = [], Indent = "" };
        var n = grid.Columns;
        foreach (var row in grid.Body.Append(grid.Header)) while (row.Count < n) row.Add("");
        grid.Aligns.AddRange(Enumerable.Repeat(TableAlign.None, n));
        return Write(grid).Text;
    }

    /// <summary>A value as a cell's text: pipes escaped, line breaks as &lt;br&gt;, a list or object as compact JSON.</summary>
    private static string Cell(object? value)
    {
        var text = value switch
        {
            null => "",
            string s => s,
            _ => Json(value),
        };
        return text.Trim().Replace("\r", "").Replace("\n", "<br>").Replace("|", "\\|");
    }

    private static string Json(object? value) => value switch
    {
        null => "null",
        string s => System.Text.Json.JsonSerializer.Serialize(s),
        List<KeyValuePair<string, object?>> o => "{" + string.Join(", ", o.Select(p => System.Text.Json.JsonSerializer.Serialize(p.Key) + ": " + Json(p.Value))) + "}",
        List<object?> a => "[" + string.Join(", ", a.Select(Json)) + "]",
        _ => value.ToString() ?? "",
    };

    /// <summary>
    /// Comma- or tab-separated text (as copied from a spreadsheet) as a table, its first line the header. Text
    /// without either becomes one column, a line to a row. Null for text with nothing in it.
    /// </summary>
    public static string? FromDelimited(string text)
    {
        text = text.Replace("\r\n", "\n").Trim('\n');
        if (text.Trim().Length == 0) return null;
        var separator = text.Contains('\t') ? '\t' : text.Contains(',') ? ',' : '\0';
        var rows = separator == '\0' ? text.Split('\n').Select(l => new List<string> { l.Trim() }).ToList() : ParseDelimited(text, separator);
        if (rows.Count == 0) return null;
        static string Cell(string s) => s.Trim().Replace("\r", "").Replace("\n", "<br>").Replace("|", "\\|");
        var grid = new Grid
        {
            Header = rows[0].Select(Cell).ToList(), Body = rows.Skip(1).Select(r => r.Select(Cell).ToList()).ToList(),
            Aligns = [], Indent = "",
        };
        var n = grid.Columns;
        foreach (var row in grid.Body.Append(grid.Header)) while (row.Count < n) row.Add("");
        grid.Aligns.AddRange(Enumerable.Repeat(TableAlign.None, n));
        return Write(grid).Text;
    }

    private static List<List<string>> ParseDelimited(string text, char separator)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else field.Append(c);
            }
            else if (c == '"' && field.ToString().Trim().Length == 0) { field.Clear(); quoted = true; }
            else if (c == separator) { row.Add(field.ToString()); field.Clear(); }
            else if (c == '\n') { row.Add(field.ToString()); field.Clear(); rows.Add(row); row = []; }
            else field.Append(c);
        }
        row.Add(field.ToString());
        rows.Add(row);
        return rows.Where(r => r.Any(f => f.Trim().Length > 0)).ToList();
    }

    /// <summary>A new empty table with a header of "Column 1", "Column 2" … and empty body rows.</summary>
    public static string NewTable(int columns = 3, int rows = 2)
    {
        var grid = new Grid
        {
            Header = Enumerable.Range(1, columns).Select(i => $"Column {i}").ToList(),
            Body = Enumerable.Range(0, rows).Select(_ => Enumerable.Repeat("", columns).ToList()).ToList(),
            Aligns = Enumerable.Repeat(TableAlign.None, columns).ToList(), Indent = "",
        };
        return Write(grid).Text;
    }
}
