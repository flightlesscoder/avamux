using System.Text;
using System.Text.RegularExpressions;

namespace Avamux.Core.Text;

/// <summary>What a markdown formatting button does.</summary>
public enum MarkdownStyle
{
    Bold, Italic, Strikethrough, Underline, Highlight, Code, Link,
    Heading1, Heading2, Heading3, Bullet, Numbered, Task, Quote, CodeBlock,
}

/// <summary>
/// One change to the text: replace <see cref="Length"/> characters at <see cref="Start"/> with
/// <see cref="Text"/>, then select <see cref="SelectionLength"/> characters from <see cref="SelectionStart"/>.
/// </summary>
public sealed record MarkdownEdit(int Start, int Length, string Text, int SelectionStart, int SelectionLength);

/// <summary>
/// The formatting toolbar's work, on plain text: wrapping a selection (or the word at the caret) in markers, or
/// putting a prefix in front of the lines it touches. Each style undoes itself when applied again.
/// </summary>
public static partial class MarkdownFormat
{
    private static (string Open, string Close)? Markers(MarkdownStyle style) => style switch
    {
        MarkdownStyle.Bold => ("**", "**"),
        MarkdownStyle.Italic => ("*", "*"),
        MarkdownStyle.Strikethrough => ("~~", "~~"),
        MarkdownStyle.Underline => ("<u>", "</u>"),
        MarkdownStyle.Highlight => ("==", "=="),
        MarkdownStyle.Code => ("`", "`"),
        _ => null,
    };

    public static bool IsLineStyle(MarkdownStyle style) => style >= MarkdownStyle.Heading1;

    /// <summary>The change applying <paramref name="style"/> to the selection makes; null when there is nothing to do.</summary>
    public static MarkdownEdit? Apply(string text, int selectionStart, int selectionLength, MarkdownStyle style)
    {
        selectionStart = Math.Clamp(selectionStart, 0, text.Length);
        selectionLength = Math.Clamp(selectionLength, 0, text.Length - selectionStart);
        if (style == MarkdownStyle.Link) return Link(text, selectionStart, selectionLength);
        if (style == MarkdownStyle.CodeBlock) return CodeBlock(text, selectionStart, selectionLength);
        if (Markers(style) is { } m) return Wrap(text, selectionStart, selectionLength, m.Open, m.Close, style);
        return Lines(text, selectionStart, selectionLength, style);
    }

    // ---- inline ----

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '\'' or '-';

    /// <summary>The word the caret is in or touches, or an empty range at the caret.</summary>
    private static (int Start, int End) WordAt(string text, int caret)
    {
        int s = caret, e = caret;
        while (s > 0 && IsWordChar(text[s - 1])) s--;
        while (e < text.Length && IsWordChar(text[e])) e++;
        // Hyphens and apostrophes join words but do not start or end them.
        while (s < e && text[s] is '-' or '\'') s++;
        while (e > s && text[e - 1] is '-' or '\'') e--;
        return s <= caret && caret <= e ? (s, e) : (caret, caret);
    }

    /// <summary>How many times <paramref name="c"/> repeats ending just before <paramref name="at"/> (going left) or starting at it (going right).</summary>
    private static int Run(string text, int at, char c, bool left)
    {
        var n = 0;
        if (left) while (at - n - 1 >= 0 && text[at - n - 1] == c) n++;
        else while (at + n < text.Length && text[at + n] == c) n++;
        return n;
    }

    /// <summary>Whether markers sit right outside [start, end): for * and ** the runs of stars must say which.</summary>
    private static bool WrappedBy(string text, int start, int end, string open, string close, MarkdownStyle style)
    {
        if (style is MarkdownStyle.Bold or MarkdownStyle.Italic)
        {
            int before = Run(text, start, '*', true), after = Run(text, end, '*', false);
            var want = style == MarkdownStyle.Bold ? 2 : 1;
            // *** is both bold and italic.
            return Math.Min(before, after) == want || Math.Min(before, after) == 3;
        }
        return start >= open.Length && end + close.Length <= text.Length
               && string.CompareOrdinal(text, start - open.Length, open, 0, open.Length) == 0
               && string.CompareOrdinal(text, end, close, 0, close.Length) == 0;
    }

    private static MarkdownEdit Wrap(string text, int start, int length, string open, string close, MarkdownStyle style)
    {
        var end = start + length;
        var caretOnly = length == 0;
        var caret = start;
        if (caretOnly) (start, end) = WordAt(text, caret);
        // Leading and trailing spaces stay outside: "** bold **" is not bold.
        while (start < end && char.IsWhiteSpace(text[start])) start++;
        while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
        var inner = text[start..end];

        // Already wrapped just outside: take the markers away.
        if (WrappedBy(text, start, end, open, close, style))
        {
            var s = start - open.Length;
            var replaced = inner;
            return new MarkdownEdit(s, end + close.Length - s, replaced, caretOnly ? caret - open.Length : s, caretOnly ? 0 : replaced.Length);
        }
        // The selection holds the markers itself.
        if (inner.Length >= open.Length + close.Length && inner.StartsWith(open, StringComparison.Ordinal) && inner.EndsWith(close, StringComparison.Ordinal)
            && (style != MarkdownStyle.Italic || !inner.StartsWith("**", StringComparison.Ordinal) || inner.StartsWith("***", StringComparison.Ordinal)))
        {
            var replaced = inner[open.Length..^close.Length];
            return new MarkdownEdit(start, inner.Length, replaced, start, replaced.Length);
        }
        var wrapped = open + inner + close;
        if (caretOnly)
            return new MarkdownEdit(start, inner.Length, wrapped, caret + open.Length, 0);
        return new MarkdownEdit(start, inner.Length, wrapped, start + open.Length, inner.Length);
    }

    [GeneratedRegex(@"^[a-z][a-z0-9+.-]*://\S+$|^www\.\S+$|^mailto:\S+$", RegexOptions.IgnoreCase)]
    private static partial Regex UrlLike();

    private static MarkdownEdit Link(string text, int start, int length)
    {
        var caretOnly = length == 0;
        var (s, e) = caretOnly ? WordAt(text, start) : (start, start + length);
        var inner = text[s..e];
        if (UrlLike().IsMatch(inner.Trim()))
        {
            // An address: it goes in the brackets' place, and the words to show are selected to be typed.
            var label = "link";
            var made = $"[{label}]({inner.Trim()})";
            return new MarkdownEdit(s, e - s, made, s + 1, label.Length);
        }
        if (inner.Length == 0)
        {
            const string label = "text", url = "https://";
            return new MarkdownEdit(s, 0, $"[{label}]({url})", s + 1, label.Length);
        }
        var link = $"[{inner}](https://)";
        // The address is selected, ready for one to be pasted over it.
        return new MarkdownEdit(s, e - s, link, s + inner.Length + 3, "https://".Length);
    }

    // ---- lines ----

    [GeneratedRegex(@"^(?<indent>\s*)(?<quote>(?:>\s?)*)(?<marker>(?:[-+*]|\d{1,9}[.)])\s+(?:\[[ xX]\]\s+)?|#{1,6}\s+)?")]
    private static partial Regex LineStart();

    private static (int First, int End) LineRange(string text, int start, int length)
    {
        var first = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
        var last = start + length;
        // A selection that ends at the start of a line does not take that line in.
        if (length > 0 && last > first && text[last - 1] == '\n') last--;
        var end = text.IndexOf('\n', last);
        return (first, end < 0 ? text.Length : end);
    }

    private static string Kind(string marker)
    {
        if (marker.Length == 0) return "";
        if (marker[0] == '#') return "h" + marker.TrimEnd().Length;
        if (marker.Contains('[')) return "task";
        return char.IsDigit(marker[0]) ? "numbered" : "bullet";
    }

    private static MarkdownEdit Lines(string text, int start, int length, MarkdownStyle style)
    {
        var (first, end) = LineRange(text, start, length);
        var lines = text[first..end].Split('\n');
        var parsed = lines.Select(l => LineStart().Match(l)).ToList();
        var nonBlank = Enumerable.Range(0, lines.Length).Where(i => lines[i].Trim().Length > 0 || lines.Length == 1).ToList();
        var want = style switch
        {
            MarkdownStyle.Heading1 => "h1", MarkdownStyle.Heading2 => "h2", MarkdownStyle.Heading3 => "h3",
            MarkdownStyle.Bullet => "bullet", MarkdownStyle.Numbered => "numbered", MarkdownStyle.Task => "task", _ => "quote",
        };
        bool Has(int i) => want == "quote" ? parsed[i].Groups["quote"].Length > 0 : Kind(parsed[i].Groups["marker"].Value) == want;
        // Every line already has it: take it away. Otherwise every line gets it.
        var remove = nonBlank.Count > 0 && nonBlank.All(Has);
        var sb = new StringBuilder();
        var number = 1;
        var caretShift = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var m = parsed[i];
            string indent = m.Groups["indent"].Value, quote = m.Groups["quote"].Value, marker = m.Groups["marker"].Value;
            var body = line[m.Length..];
            string result;
            if (!nonBlank.Contains(i)) result = line;
            else if (want == "quote")
                result = remove ? indent + StripOneQuote(quote) + marker + body : indent + "> " + quote + marker + body;
            else if (remove) result = indent + quote + body;
            else
            {
                var made = want switch
                {
                    "h1" => "# ", "h2" => "## ", "h3" => "### ", "bullet" => "- ", "task" => "- [ ] ",
                    _ => $"{number++}. ",
                };
                // Headings start the line; list markers keep the indent that nests them.
                result = (want[0] == 'h' ? "" : indent) + quote + made + body;
            }
            if (i == 0) caretShift = result.Length - line.Length;
            sb.Append(result);
            if (i < lines.Length - 1) sb.Append('\n');
        }
        var replaced = sb.ToString();
        if (length == 0)
        {
            // The caret stays with the words it was in, at the end of the prefix if it was inside the old one.
            var firstPrefix = parsed[0].Length;
            var col = start - first;
            var newPrefix = Math.Max(0, firstPrefix + caretShift);
            var caret = first + (col <= firstPrefix ? newPrefix : col + caretShift);
            return new MarkdownEdit(first, end - first, replaced, Math.Clamp(caret, first, first + replaced.Length), 0);
        }
        return new MarkdownEdit(first, end - first, replaced, first, replaced.Length);
    }

    private static string StripOneQuote(string quote)
    {
        if (quote.Length == 0) return quote;
        var rest = quote[1..];
        return rest.StartsWith(' ') ? rest[1..] : rest;
    }

    private static MarkdownEdit CodeBlock(string text, int start, int length)
    {
        var (first, end) = LineRange(text, start, length);
        var block = text[first..end];
        var lines = block.Split('\n');
        // Already fenced: take the fences away.
        if (lines.Length >= 2 && lines[0].TrimStart().StartsWith("```", StringComparison.Ordinal) && lines[^1].Trim() == "```")
        {
            var inner = string.Join('\n', lines[1..^1]);
            return new MarkdownEdit(first, end - first, inner, first, inner.Length);
        }
        var fenced = "```\n" + block + "\n```";
        return length == 0 && block.Length == 0
            ? new MarkdownEdit(first, 0, "```\n\n```", first + 4, 0)
            : new MarkdownEdit(first, end - first, fenced, first + 4, block.Length);
    }
}
