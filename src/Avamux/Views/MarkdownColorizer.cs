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

    public MarkdownColorizer() => Rules = new RuleRenderer(this);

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

    private const int MaxLinkLine = 20_000;
    private static readonly char[] LinkChars = ['[', ':', '<'];
}
