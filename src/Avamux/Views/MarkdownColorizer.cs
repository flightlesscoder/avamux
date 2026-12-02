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
public sealed class MarkdownColorizer : DocumentColorizingTransformer
{
    private List<List<Avamux.Core.Text.Span>>? _lines;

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

    /// <summary>Off while the editor holds code, which another colorizer colours.</summary>
    public bool Enabled { get; set; } = true;

    protected override void ColorizeLine(DocumentLine line)
    {
        if (!Enabled || line.Length == 0) return;
        _lines ??= Syntax.Highlight(CurrentContext.Document.Text, "markdown");
        var index = line.LineNumber - 1;
        if (index >= _lines.Count) return;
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

    private const int MaxLinkLine = 20_000;
    private static readonly char[] LinkChars = ['[', ':', '<'];
}
