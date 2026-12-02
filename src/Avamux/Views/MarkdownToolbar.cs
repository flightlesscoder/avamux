using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avamux.Core.Text;
using AvaloniaEdit;

namespace Avamux.Views;

/// <summary>
/// Bold, italic, headings, lists, tasks and the rest for a markdown editor: each button applies to the selection,
/// or with none to the word at the caret (inline styles) or the caret's line (headings, lists, quotes). Pressed
/// again, a button takes its formatting away. Ctrl+B, Ctrl+I, Ctrl+U and Ctrl+K do the same from the keyboard.
/// </summary>
public sealed class MarkdownToolbar : Border
{
    private readonly TextEditor _editor;

    private static readonly StreamGeometry LinkIcon = StreamGeometry.Parse("M3.9,12C3.9,10.29 5.29,8.9 7,8.9H11V7H7A5,5 0 0,0 2,12A5,5 0 0,0 7,17H11V15.1H7C5.29,15.1 3.9,13.71 3.9,12M8,13H16V11H8V13M17,7H13V8.9H17C18.71,8.9 20.1,10.29 20.1,12C20.1,13.71 18.71,15.1 17,15.1H13V17H17A5,5 0 0,0 22,12A5,5 0 0,0 17,7Z");

    public MarkdownToolbar(TextEditor editor)
    {
        _editor = editor;
        Padding = new Thickness(8, 3);
        BorderBrush = Ui.Line;
        BorderThickness = new Thickness(0, 0, 0, 1);
        Background = Ui.Tk("bgSide");

        Button Glyph(string glyph, MarkdownStyle style, string tip, Action<TextBlock>? look = null)
        {
            var text = new TextBlock { Text = glyph, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            look?.Invoke(text);
            Control content = glyph.Length > 0 ? text : new PathIcon { Data = LinkIcon, Width = 14, Height = 14 };
            var b = new Button { Content = content, Classes = { "flat" }, Padding = new Thickness(5, 2), MinWidth = 24, Focusable = false };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => Apply(style);
            return b;
        }
        Control Gap() => new Border { Width = 1, Height = 16, Background = Ui.Line, Margin = new Thickness(3, 0), VerticalAlignment = VerticalAlignment.Center };

        Child = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                Glyph("B", MarkdownStyle.Bold, "Bold (Ctrl+B)", t => t.FontWeight = FontWeight.Bold),
                Glyph("I", MarkdownStyle.Italic, "Italic (Ctrl+I)", t => { t.FontStyle = FontStyle.Italic; t.FontFamily = new FontFamily("serif"); }),
                Glyph("U", MarkdownStyle.Underline, "Underline (Ctrl+U), written as <u>…</u>", t => t.TextDecorations = TextDecorations.Underline),
                Glyph("S", MarkdownStyle.Strikethrough, "Strikethrough (~~…~~)", t => t.TextDecorations = TextDecorations.Strikethrough),
                Glyph("H", MarkdownStyle.Highlight, "Highlight (==…==)", t => { t.Background = new SolidColorBrush(Ui.Color("warn"), 0.45); t.Padding = new Thickness(3, 0); }),
                Glyph("`c`", MarkdownStyle.Code, "Inline code", t => t.FontFamily = Ui.Mono),
                Glyph("", MarkdownStyle.Link, "Link (Ctrl+K): the selection becomes its words, or a selected address its target"),
                Gap(),
                Glyph("H1", MarkdownStyle.Heading1, "Heading 1", t => t.FontWeight = FontWeight.SemiBold),
                Glyph("H2", MarkdownStyle.Heading2, "Heading 2", t => t.FontWeight = FontWeight.SemiBold),
                Glyph("H3", MarkdownStyle.Heading3, "Heading 3", t => t.FontWeight = FontWeight.SemiBold),
                Gap(),
                Glyph("•≡", MarkdownStyle.Bullet, "Bulleted list"),
                Glyph("1.", MarkdownStyle.Numbered, "Numbered list"),
                Glyph("☐", MarkdownStyle.Task, "Checkbox (task list): tick it in the preview", t => t.FontSize = 15),
                Glyph("❝", MarkdownStyle.Quote, "Quote", t => t.FontSize = 15),
                Glyph("{ }", MarkdownStyle.CodeBlock, "Code block", t => t.FontFamily = Ui.Mono),
            },
        };

        // The shortcuts, ahead of the editor's own key handling.
        editor.TextArea.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!Active || editor.IsReadOnly) return;
            if (e.KeyModifiers is not (KeyModifiers.Control or KeyModifiers.Meta)) return;
            MarkdownStyle? style = e.Key switch
            {
                Key.B => MarkdownStyle.Bold, Key.I => MarkdownStyle.Italic, Key.U => MarkdownStyle.Underline, Key.K => MarkdownStyle.Link, _ => null,
            };
            if (style is not { } s) return;
            e.Handled = true;
            Apply(s);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    /// <summary>Whether the editor holds markdown to format: the shortcuts work then, whether or not the bar is shown.</summary>
    public bool Active { get; set; } = true;

    /// <summary>Applies a style to the editor's selection as one step of undo, and puts the focus back in the editor.</summary>
    public void Apply(MarkdownStyle style)
    {
        if (_editor.IsReadOnly) return;
        var doc = _editor.Document;
        var edit = MarkdownFormat.Apply(doc.Text, _editor.SelectionStart, _editor.SelectionLength, style);
        if (edit is null) return;
        doc.Replace(edit.Start, edit.Length, edit.Text);
        if (edit.SelectionLength > 0) _editor.Select(edit.SelectionStart, edit.SelectionLength);
        else { _editor.SelectionLength = 0; _editor.CaretOffset = edit.SelectionStart; }
        _editor.TextArea.Caret.BringCaretToView();
        _editor.Focus();
    }
}
