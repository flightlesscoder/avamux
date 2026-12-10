using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Avamux.Core.Text;

namespace Avamux.Views;

/// <summary>
/// Colours markdown in the wiki editor with the same tokenizer and theme colours as code blocks elsewhere in
/// the app. The whole text is tokenized once per change (fenced blocks need state across lines) and each line
/// is then coloured from that result.
/// </summary>
public sealed partial class MarkdownColorizer : DocumentColorizingTransformer
{
    private List<List<Avamux.Core.Text.Span>>? _lines;
    /// <summary>Lines (counted from 1) that are dividers (---, ***, ___), found with the tokens.</summary>
    private HashSet<int> _dividers = [];

    /// <summary>The pipe tables, found with the tokens, and each table line's table and row (by line number, counted from 1).</summary>
    private List<MarkdownTable> _tables = [];
    private Dictionary<int, (MarkdownTable Table, int Row)> _tableRows = [];

    public MarkdownColorizer()
    {
        Rules = new RuleRenderer(this);
        Tables = new TableRenderer(this);
    }

    /// <summary>Shades tables behind their text: a frame, the header, every other row, and the caret's cell and column.</summary>
    public IBackgroundRenderer Tables { get; }

    /// <summary>Whether tables are drawn as tables (Settings → Wiki → Table styling); off, they are coloured as any text.</summary>
    public bool TableStyling { get; set; } = true;

    /// <summary>Where the caret is, for <see cref="Tables"/> to mark its cell.</summary>
    public Func<int>? Caret { get; set; }

    /// <summary>The tables of the text as last coloured.</summary>
    public IReadOnlyList<MarkdownTable> FoundTables(TextDocument document)
    {
        Tokenize(document);
        return _tables;
    }

    /// <summary>Draws the dividers as a line across the editor: add it to the text view's background renderers.</summary>
    public IBackgroundRenderer Rules { get; }

    /// <summary>Theme colours of heading levels 1 to 6, picked to stay apart from each other in every theme.</summary>
    private static readonly string[] HeadingTokens = ["accent", "cyan", "purple", "orange", "warn", "ok"];

    private static int HeadingLevel(string text)
    {
        var t = text.TrimStart();
        var n = 0;
        while (n < t.Length && t[n] == '#') n++;
        return Math.Clamp(n, 1, 6);
    }

    /// <summary>Forget the tokens; the next paint tokenizes again.</summary>
    public void Invalidate() => _lines = null;

    private void Tokenize(TextDocument document)
    {
        if (_lines is not null) return;
        var text = document.Text;
        _lines = Syntax.Highlight(text, "markdown");
        _dividers = Dividers(text, _lines);
        _tables = MarkdownTables.Find(text);
        _tableRows = [];
        foreach (var table in _tables)
            for (var r = 0; r < table.Lines.Count; r++) _tableRows[table.FirstLine + r + 1] = (table, r);
    }

    /// <summary>
    /// Lines that are a thematic break, as the preview draws them: three or more of one of - * _ alone on a line. Not
    /// in code, not the front matter's fences, and not a --- under a line of text (that makes the text a heading).
    /// </summary>
    internal static HashSet<int> Dividers(string text, List<List<Avamux.Core.Text.Span>> tokens)
    {
        var found = new HashSet<int>();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var first = 0;
        // Front matter: from a first line of --- to the next --- (or ...).
        if (lines.Length > 0 && lines[0].TrimEnd() == "---")
        {
            var end = Array.FindIndex(lines, 1, l => l.TrimEnd() is "---" or "...");
            if (end > 0) first = end + 1;
        }
        for (var i = first; i < lines.Length; i++)
        {
            if (!DividerLine().IsMatch(lines[i])) continue;
            if (i < tokens.Count && tokens[i].Count == 1 && tokens[i][0].Kind is Tok.String or Tok.Meta) continue; // in a code block
            if (lines[i].TrimStart().StartsWith('-') && i > first && lines[i - 1].Trim().Length > 0 && !DividerLine().IsMatch(lines[i - 1])) continue; // a heading's underline
            found.Add(i + 1);
        }
        return found;
    }

    [GeneratedRegex(@"^ {0,3}(?:(?:-[ \t]*){3,}|(?:\*[ \t]*){3,}|(?:_[ \t]*){3,})$")]
    private static partial Regex DividerLine();

    /// <summary>==highlighted== text: two equals signs each side, with no space just inside them.</summary>
    [GeneratedRegex(@"(?<![=\\])==(?=[^\s=])(.+?)(?<=[^\s=\\])==(?!=)")]
    internal static partial Regex HighlightMark();

    /// <summary>Off while the editor holds code, which another colorizer colours.</summary>
    public bool Enabled { get; set; } = true;

    protected override void ColorizeLine(DocumentLine line)
    {
        if (!Enabled || line.Length == 0) return;
        Tokenize(CurrentContext.Document);
        var index = line.LineNumber - 1;
        if (index >= _lines!.Count) return;
        // A divider's characters stay faint: the line drawn across (Rules) is what shows.
        if (_dividers.Contains(line.LineNumber))
        {
            var faint = Ui.Tk("faint");
            ChangeLinePart(line.Offset, line.EndOffset, element => element.TextRunProperties.SetForegroundBrush(faint));
            return;
        }
        var at = line.Offset;
        foreach (var span in _lines[index])
        {
            var length = span.Text.Length;
            if (span.Kind != Tok.Text && at + length <= line.EndOffset)
            {
                var kind = span.Kind;
                var brush = Ui.Tk(kind == Tok.Heading ? HeadingTokens[HeadingLevel(span.Text) - 1] : Syntax.ThemeToken(kind));
                ChangeLinePart(at, at + length, element =>
                {
                    element.TextRunProperties.SetForegroundBrush(brush);
                    if (kind == Tok.Heading) element.TextRunProperties.SetTypeface(new Typeface(element.TextRunProperties.Typeface.FontFamily, FontStyle.Normal, FontWeight.Bold));
                    else if (kind == Tok.Comment) element.TextRunProperties.SetTypeface(new Typeface(element.TextRunProperties.Typeface.FontFamily, FontStyle.Italic, FontWeight.Normal));
                });
            }
            at += length;
        }
        if (TableStyling && _tableRows.TryGetValue(line.LineNumber, out var row)) TableLine(row.Table, row.Row);
        // #tags and links: only on the lines drawn, and not in code (the highlighter marks fenced lines as one span).
        var lineSpans = _lines[index];
        if (lineSpans.Count == 1 && lineSpans[0].Kind is Tok.String or Tok.Meta) return;
        var text = CurrentContext.Document.GetText(line);
        if (text.Contains("==", StringComparison.Ordinal) && text.Length <= MaxLinkLine) Highlights(line, text, lineSpans);
        if (text.IndexOf('#') >= 0)
        {
            var accent = Ui.Tk("accent");
            foreach (var (offset, length) in Avamux.Core.Wiki.WikiTags.Spans(text))
                ChangeLinePart(line.Offset + offset, line.Offset + offset + length, element => element.TextRunProperties.SetForegroundBrush(accent));
        }
        // Links look as they do in the preview: the link colour, with the words that are shown underlined.
        // A giant line (a pasted blob) is left alone, to keep typing in it quick.
        if (text.Length > MaxLinkLine || text.IndexOfAny(LinkChars) < 0) return;
        var link = Ui.Tk("link");
        foreach (var l in Avamux.Core.Wiki.MarkdownLinks.Find(text))
        {
            ChangeLinePart(line.Offset + l.Start, line.Offset + l.End, element => element.TextRunProperties.SetForegroundBrush(link));
            if (l.Label.Length > 0)
                ChangeLinePart(line.Offset + l.LabelStart, line.Offset + l.LabelStart + l.Label.Length, element => element.TextRunProperties.SetTextDecorations(TextDecorations.Underline));
        }
    }

    /// <summary>
    /// A table's line: its pipes in a muted accent, the header's cells bold, the delimiter's dashes faint with its
    /// colons (which say how a column is aligned) in the accent.
    /// </summary>
    private void TableLine(MarkdownTable table, int row)
    {
        var line = table.Lines[row];
        var doc = CurrentContext.Document;
        if (row == 1)
        {
            var faint = Ui.Tk("faint");
            var accent = Ui.Tk("accent");
            ChangeLinePart(line.Start, line.End, element => element.TextRunProperties.SetForegroundBrush(faint));
            for (var i = line.Start; i < line.End; i++)
                if (doc.GetCharAt(i) == ':') ChangeLinePart(i, i + 1, element => element.TextRunProperties.SetForegroundBrush(accent));
        }
        else if (row == 0)
        {
            foreach (var cell in line.Cells)
                if (cell.ContentEnd > cell.ContentStart)
                    ChangeLinePart(cell.ContentStart, cell.ContentEnd, element =>
                        element.TextRunProperties.SetTypeface(new Typeface(element.TextRunProperties.Typeface.FontFamily, element.TextRunProperties.Typeface.Style, FontWeight.Bold)));
        }
        var pipe = new SolidColorBrush(Ui.Color("accent"), 0.7);
        foreach (var at in line.Pipes)
            ChangeLinePart(at, at + 1, element => element.TextRunProperties.SetForegroundBrush(pipe));
    }

    /// <summary>==highlighted== text gets the background the preview gives it (the theme's warning colour); the == marks stay faint.</summary>
    private void Highlights(DocumentLine line, string text, List<Avamux.Core.Text.Span> spans)
    {
        // Not inside `inline code`.
        var code = new List<(int Start, int End)>();
        var at = 0;
        foreach (var span in spans)
        {
            if (span.Kind == Tok.String) code.Add((at, at + span.Text.Length));
            at += span.Text.Length;
        }
        var back = new SolidColorBrush(Ui.Color("warn"), 0.4);
        var faint = Ui.Tk("faint");
        foreach (Match m in HighlightMark().Matches(text))
        {
            if (code.Any(c => m.Index < c.End && m.Index + m.Length > c.Start)) continue;
            var start = line.Offset + m.Index;
            var end = start + m.Length;
            ChangeLinePart(start, end, element => element.BackgroundBrush = back);
            ChangeLinePart(start, start + 2, element => element.TextRunProperties.SetForegroundBrush(faint));
            ChangeLinePart(end - 2, end, element => element.TextRunProperties.SetForegroundBrush(faint));
        }
    }

    /// <summary>Draws each divider line as a rule across the editor, behind its (faint) characters.</summary>
    private sealed class RuleRenderer(MarkdownColorizer owner) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView textView, DrawingContext drawingContext)
        {
            if (!owner.Enabled || textView.Document is not { } doc || !textView.VisualLinesValid) return;
            owner.Tokenize(doc);
            if (owner._dividers.Count == 0) return;
            var pen = new Pen(Ui.Tk("lineStrong"), 2);
            foreach (var visual in textView.VisualLines)
            {
                var number = visual.FirstDocumentLine.LineNumber;
                if (!owner._dividers.Contains(number)) continue;
                var top = visual.GetTextLineVisualYPosition(visual.TextLines[0], VisualYPosition.LineTop) - textView.VerticalOffset;
                var bottom = visual.GetTextLineVisualYPosition(visual.TextLines[0], VisualYPosition.LineBottom) - textView.VerticalOffset;
                var y = Math.Round((top + bottom) / 2) + 0.5;
                drawingContext.DrawLine(pen, new Point(2, y), new Point(Math.Max(2, textView.Bounds.Width - 8), y));
            }
        }
    }

    /// <summary>
    /// Draws each table on screen as a light frame around its lines, the header shaded, every other body row
    /// striped, and (with the caret in it) the caret's column tinted and its cell more so.
    /// </summary>
    private sealed class TableRenderer(MarkdownColorizer owner) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView textView, DrawingContext drawingContext)
        {
            if (!owner.Enabled || !owner.TableStyling || textView.Document is not { } doc || !textView.VisualLinesValid || textView.VisualLines.Count == 0) return;
            owner.Tokenize(doc);
            if (owner._tables.Count == 0) return;
            var firstShown = textView.VisualLines[0].FirstDocumentLine.LineNumber - 1;
            var lastShown = textView.VisualLines[^1].LastDocumentLine.LineNumber - 1;
            var accent = Ui.Color("accent");
            var frameFill = new SolidColorBrush(accent, 0.035);
            var headerFill = new SolidColorBrush(accent, 0.13);
            var stripe = new SolidColorBrush(accent, 0.06);
            var columnFill = new SolidColorBrush(accent, 0.07);
            var cellFill = new SolidColorBrush(accent, 0.16);
            var frame = new Pen(new SolidColorBrush(Ui.Color("accent"), 0.35), 1);
            var caret = owner.Caret?.Invoke() ?? -1;
            foreach (var table in owner._tables)
            {
                if (table.LastLine < firstShown || table.FirstLine > lastShown) continue;
                var lines = table.Lines.Select(l => Bounds(textView, l.Start, l.End)).ToList();
                var shown = lines.Where(r => r is not null).Select(r => r!.Value).ToList();
                if (shown.Count == 0) continue;
                var all = shown.Aggregate((a, b) => a.Union(b)).Inflate(new Thickness(4, 1));
                drawingContext.DrawRectangle(frameFill, frame, all.Deflate(0.5), 3, 3);
                for (var r = 0; r < lines.Count; r++)
                {
                    if (lines[r] is not { } box || r == 1) continue;
                    var band = new Rect(all.X + 1, box.Y, all.Width - 2, box.Height);
                    if (r == 0) drawingContext.DrawRectangle(headerFill, null, band, 2, 2);
                    else if (r % 2 == 1) drawingContext.DrawRectangle(stripe, null, band);
                }
                if (!table.Contains(caret) || table.CellAt(caret) is not var (row, column)) continue;
                for (var r = 0; r < table.Lines.Count; r++)
                {
                    var cells = table.Lines[r].Cells;
                    if (column >= cells.Count) continue;
                    foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, new TextSegment { StartOffset = cells[column].Start, EndOffset = cells[column].End }))
                        drawingContext.DrawRectangle(r == row ? cellFill : columnFill, null, rect);
                }
            }
        }

        /// <summary>The box a stretch of text is drawn in (all its wrapped lines), or null when it is off screen.</summary>
        private static Rect? Bounds(TextView textView, int start, int end)
        {
            Rect? box = null;
            foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, new TextSegment { StartOffset = start, EndOffset = Math.Max(start, end) }))
                box = box is { } b ? b.Union(rect) : rect;
            return box;
        }
    }

    private const int MaxLinkLine = 20_000;
    private static readonly char[] LinkChars = ['[', ':', '<'];
}
