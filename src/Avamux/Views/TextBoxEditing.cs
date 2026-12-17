using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avamux.Core.Editing;
using Avamux.Plugins;

namespace Avamux.Views;

/// <summary>
/// "Edit in avim" for every multi-line box that has no editor of its own (event notes and scripts, a terminal
/// profile's arguments, a custom page's script, prompts): when Settings → Editors → Other boxes (<c>editor.fields</c>)
/// is an editor other than the built-in one, a small button in the box and Ctrl+E open the box's text in it, in a
/// window over the box. :w puts the text in the box and carries on, :wq (or Done) puts it in and closes, :q! leaves the
/// box as :w last left it, and :cq puts back the text it had before.
/// </summary>
/// <remarks>
/// A box is left alone when it is read-only, part of another control, or has the <c>noavim</c> class. A class
/// <c>ft-…</c> names the file type the editor uses (<c>ft-sh</c>, <c>ft-markdown</c>); otherwise it is plain text.
/// </remarks>
public static class TextBoxEditing
{
    private static bool _installed;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TextBox, Button> Buttons = new();

    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        Control.LoadedEvent.AddClassHandler<TextBox>((box, _) => Attach(box));
    }

    /// <summary>Whether boxes are offered another editor: Settings → Editors → Other boxes is not the built-in one.</summary>
    public static bool Offered() =>
        App.Services.Editors.For(EditorPlaces.Fields) is { } p && p.Id != EditorService.BuiltInId;

    /// <summary>Gives <paramref name="box"/> its button and key now (once), and shows the button if another editor is chosen.</summary>
    public static void Attach(TextBox box)
    {
        if (!Wants(box)) return;
        if (Buttons.TryGetValue(box, out var known)) { known.IsVisible = Offered(); return; }
        var button = new Button
        {
            Classes = { "flat", "textEdit" },
            Content = new PathIcon { Data = Icons.OpenInNew, Width = 11, Height = 11 },
            Padding = new Thickness(5),
            Margin = new Thickness(0, 3, 3, 0),
            MinHeight = 0,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Top,
            Background = Brushes.Transparent,
            Focusable = false,
            IsTabStop = false,
            Cursor = new Cursor(StandardCursorType.Arrow),
            IsVisible = Offered(),
        };
        Buttons.Add(box, button);
        button.Click += (_, e) => { e.Handled = true; Open(box); };
        // A box that has something at its right end already keeps it; Ctrl+E still works.
        if (box.InnerRightContent is null) box.InnerRightContent = button;
        box.PointerEntered += (_, _) => { if (Offered() != button.IsVisible) button.IsVisible = Offered(); };
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.E || e.KeyModifiers != KeyModifiers.Control || !Offered()) return;
            e.Handled = true;
            Open(box);
        };
        box.AttachedToVisualTree += (_, _) => button.IsVisible = Offered();
        ToolTip.SetTip(button, $"Edit in {Name()} (Ctrl+E). :wq puts the text back, :cq leaves the box as it was.");
    }

    private static string Name() => App.Services.Editors.For(EditorPlaces.Fields)?.Title ?? "another editor";

    private static bool Wants(TextBox box)
    {
        if (!box.AcceptsReturn || box.IsReadOnly || box.PasswordChar != default || box.Classes.Contains("noavim")) return false;
        if (box.TemplatedParent is not null) return false;
        return true;
    }

    /// <summary>What the box is called: its field's label, else its placeholder's first line.</summary>
    internal static string LabelOf(TextBox box)
    {
        if (box.Parent is Panel { Children: [TextBlock { Text: { Length: > 0 } label }, ..] }) return label;
        if (box.PlaceholderText is { Length: > 0 } hint) return hint.Split('\n')[0].TrimEnd('.', '…');
        return "Text";
    }

    internal static string FileTypeOf(TextBox box) =>
        box.Classes.FirstOrDefault(c => c.StartsWith("ft-", StringComparison.Ordinal))?[3..] is { Length: > 0 } ft ? ft : "text";

    /// <summary>Opens the box's text in the chosen editor, in a window over the box. Returns the window (for tests).</summary>
    public static Window? Open(TextBox box)
    {
        if (box.IsReadOnly || !box.IsEffectivelyEnabled) return null;
        var window = new BoxEditorWindow(box);
        if (TopLevel.GetTopLevel(box) is Window owner) window.Show(owner); else window.Show();
        return window;
    }

    private sealed class BoxEditorWindow : AppWindow
    {
        private readonly TextBox _box;
        private readonly string _before;
        private readonly EditorSurface _surface;

        public BoxEditorWindow(TextBox box)
        {
            _box = box;
            _before = box.Text ?? "";
            var label = LabelOf(box);
            Icon = AppIcon.Window;
            Title = PageTitle.Compose(null, label);
            Width = Math.Clamp(box.Bounds.Width + 80, 640, 1100);
            Height = Math.Clamp(box.Bounds.Height + 200, 380, 800);
            MinWidth = 360; MinHeight = 200;
            WindowStartupLocation = TopLevel.GetTopLevel(box) is Window ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
            _surface = new EditorSurface(new EditorRequest
            {
                Place = EditorPlaces.Fields, Text = _before, FileType = FileTypeOf(box), Title = label,
            });
            // :w puts the text in the box; the editor then counts it as saved.
            _surface.SaveRequested += text => { _box.Text = text; _surface.MarkSaved(); };
            _surface.CloseRequested += how => Dispatcher.UIThread.Post(() =>
            {
                if (how == EditorClose.Cancelled) _box.Text = _before;
                Close();
            });
            _surface.EditorChanged += UpdateEsc;
            UpdateEsc();

            var done = Ui.TextButton("Done", () => { _box.Text = _surface.Text; Close(); }, "Put the text in the box and close (:wq)");
            done.Classes.Add("accent");
            var cancel = Ui.TextButton("Cancel", () => { _box.Text = _before; Close(); }, "Leave the box as it was (:cq)");
            var hint = new TextBlock
            {
                Text = ":w puts the text in the box · :wq puts it in and closes · :cq leaves the box as it was",
                Foreground = Ui.Dim, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var bar = new DockPanel
            {
                Margin = new Thickness(8, 6),
                Children = { Ui.Row(6, cancel, done).Dock(Dock.Right), hint },
            };
            Body = new DockPanel { Children = { bar.Dock(Dock.Bottom), _surface } };
            Opened += (_, _) => Dispatcher.UIThread.Post(() => _surface.FocusEditor(), DispatcherPriority.Input);
            Closed += (_, _) =>
            {
                _surface.Dispose();
                Dispatcher.UIThread.Post(() => _box.Focus(), DispatcherPriority.Input);
            };
        }

        /// <summary>Esc closes the window in the built-in editor; in Neovim it is Neovim's.</summary>
        private void UpdateEsc() => CloseOnEscape = _surface.Editor.ProviderId == EditorService.BuiltInId;

        /// <summary>The surface, for tests.</summary>
        public EditorSurface Surface => _surface;
    }
}
