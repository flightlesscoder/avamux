using Avalonia.Headless.XUnit;
using Avalonia.Input;

namespace Avamux.UiTests;

/// <summary>Down past the last line goes to the end of the text, Up past the first to its start.</summary>
public class EditorEndsTests
{
    [AvaloniaFact]
    public void Down_on_the_last_line_goes_to_its_end_and_up_on_the_first_to_its_start()
    {
        using var h = new EditorHarness("first line\nmiddle\nlast line", waitForPictures: false);
        h.Editor.CaretOffset = h.Text.IndexOf("last") + 2;
        h.Key(Key.Down);
        Assert.Equal(h.Text.Length, h.Caret);
        h.Editor.CaretOffset = 3;
        h.Key(Key.Up);
        Assert.Equal(0, h.Caret);
    }

    [AvaloniaFact]
    public void Down_still_moves_between_lines_and_shift_extends_the_selection()
    {
        using var h = new EditorHarness("one\ntwo\nthree", waitForPictures: false);
        h.Editor.CaretOffset = 1;
        h.Key(Key.Down);
        Assert.Equal(2, h.CaretObject.Line);                           // an ordinary move is the editor's own
        h.Key(Key.Down);
        Assert.Equal(3, h.CaretObject.Line);
        var before = h.Caret;
        h.Key(Key.Down, RawInputModifiers.Shift);
        Assert.Equal(h.Text.Length, h.Caret);
        Assert.Equal(h.Text[before..], h.Editor.SelectedText);
        h.Key(Key.Up, RawInputModifiers.Shift);                        // back up: the selection shrinks again
        h.Editor.CaretOffset = 2;
        h.Key(Key.Up, RawInputModifiers.Shift);
        Assert.Equal(0, h.Caret);
        Assert.Equal("on", h.Editor.SelectedText);
    }

    [AvaloniaFact]
    public void A_wrapped_last_line_goes_row_by_row_before_jumping_to_the_end()
    {
        var longLine = string.Join(' ', Enumerable.Repeat("wrapping words", 60));
        using var h = new EditorHarness("top\n" + longLine, width: 400, waitForPictures: false);
        h.Editor.CaretOffset = 5;                                      // first row of the long last line
        h.Key(Key.Down);
        Assert.InRange(h.Caret, 6, h.Text.Length - 1);                 // to its next row, not to the end
        for (var i = 0; i < 40 && h.Caret < h.Text.Length; i++) h.Key(Key.Down);
        Assert.Equal(h.Text.Length, h.Caret);
    }

    [AvaloniaFact]
    public void A_picture_under_the_last_line_does_not_stop_the_caret_reaching_the_end()
    {
        using var h = new EditorHarness("intro\n![wide](wide.png) caption");
        h.Editor.CaretOffset = 2;
        h.Key(Key.Down);
        h.Key(Key.Down);
        h.Key(Key.Down);
        Assert.Equal(h.Text.Length, h.Caret);
    }
}
