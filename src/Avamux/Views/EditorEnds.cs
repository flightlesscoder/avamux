using Avalonia.Input;
using AvaloniaEdit;
using AvaloniaEdit.Editing;

namespace Avamux.Views;

/// <summary>
/// Down on the last row of an editor goes to the end of the text, and Up on the first row to its start, as in most
/// editors (AvaloniaEdit leaves the caret where it is). Shift extends the selection the same way.
/// </summary>
public static class EditorEnds
{
    /// <remarks>
    /// Key bindings run in order, before the key is routed, so these go first. They only take the key on the first or
    /// last line, where the pictures' bindings have nothing to do (they only step over pictures to another line);
    /// each lets the editor's own move happen and steps in only when the caret did not move.
    /// </remarks>
    public static void Attach(TextEditor editor)
    {
        var area = editor.TextArea;
        foreach (var (key, up, extend) in new[] { (Key.Down, false, false), (Key.Down, false, true), (Key.Up, true, false), (Key.Up, true, true) })
            area.KeyBindings.Insert(0, new KeyBinding
            {
                Gesture = new KeyGesture(key, extend ? KeyModifiers.Shift : KeyModifiers.None),
                Command = new EditorPictures.Act(() => OnEdgeLine(editor, up), () => Move(editor, up, extend)),
            });
    }

    /// <summary>Whether the caret is on the document's first (for Up) or last (for Down) line.</summary>
    private static bool OnEdgeLine(TextEditor editor, bool up)
    {
        var line = editor.TextArea.Caret.Line;
        return up ? line == 1 : line == editor.Document.LineCount;
    }

    private static void Move(TextEditor editor, bool up, bool extend)
    {
        var area = editor.TextArea;
        var caret = area.Caret;
        var from = caret.Position;
        var before = caret.Offset;
        // The editor's own move first: a long line wraps, and Down on its first row goes to its next row.
        (up ? (extend ? EditingCommands.SelectUpByLine : EditingCommands.MoveUpByLine) : (extend ? EditingCommands.SelectDownByLine : EditingCommands.MoveDownByLine)).Execute(null, area);
        if (caret.Offset != before) return;
        var target = up ? 0 : editor.Document.TextLength;
        if (target == before) return;
        var to = new TextViewPosition(editor.Document.GetLocation(target));
        if (extend) area.Selection = area.Selection.StartSelectionOrSetEndpoint(from, to);
        else area.ClearSelection();
        caret.Position = to;
        caret.DesiredXPos = double.NaN;
        caret.BringCaretToView();
    }
}
