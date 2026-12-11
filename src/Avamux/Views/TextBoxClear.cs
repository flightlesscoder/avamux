using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Avamux.Views;

/// <summary>
/// An × at the right end of every one-line text box that has text in it (a search box, a name field), which empties
/// it and leaves the keyboard there. A box that already has something at its right end, or is read-only, multi-line,
/// a password, part of another control (a number spinner), or marked with the <c>noclear</c> class, is left alone.
/// </summary>
public static class TextBoxClear
{
    private static bool _installed;

    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        Control.LoadedEvent.AddClassHandler<TextBox>((box, _) => Attach(box));
    }

    /// <summary>Gives <paramref name="box"/> its × now, if it should have one.</summary>
    public static void Attach(TextBox box)
    {
        if (!Wants(box)) return;
        var button = new Button
        {
            Classes = { "flat", "textClear" },
            Content = new PathIcon { Data = Icons.Close, Width = 10, Height = 10 },
            Padding = new Thickness(5),
            Margin = new Thickness(0, 0, 3, 0),
            MinHeight = 0,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            Focusable = false,
            IsTabStop = false,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Arrow),
            IsVisible = !string.IsNullOrEmpty(box.Text),
        };
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) button.IsVisible = !string.IsNullOrEmpty(box.Text);
        };
        ToolTip.SetTip(button, "Clear");
        button.Click += (_, e) =>
        {
            e.Handled = true;
            box.Clear();
            box.Focus();
        };
        box.InnerRightContent = button;
    }

    private static bool Wants(TextBox box)
    {
        if (box.InnerRightContent is not null || box.AcceptsReturn || box.IsReadOnly) return false;
        if (box.PasswordChar != default || box.Classes.Contains("noclear") || box.Classes.Contains("revealPasswordButton")) return false;
        // Part of another control's template: the spinner of a NumericUpDown, a ComboBox's or DatePicker's text.
        if (box.TemplatedParent is not null and not AutoCompleteBox) return false;
        return true;
    }
}
