using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avamux.Neovim;
using Avamux.Neovim.Input;
using Avamux.Neovim.Rpc;
using Avamux.Neovim.Text;
using SkiaSharp;

namespace Avamux.UiTests;

/// <summary>avim's control: keys and mouse in nvim's terms, and a real nvim drawn in a headless window.</summary>
public sealed class NeovimViewTests
{
    private static readonly NvimInstall? Nvim = NvimLocator.Find(null).Found;

    private static string? K(Key key, KeyModifiers mods = KeyModifiers.None, string? symbol = null, bool linux = false) =>
        KeyTranslator.Translate(key, mods, symbol, linux).Keys;

    [Fact]
    public void Keys_in_nvim_notation()
    {
        // Text comes by TextInput: plain and shifted keys are left alone.
        Assert.Null(K(Key.A, symbol: "a"));
        Assert.Null(K(Key.A, KeyModifiers.Shift, "A"));
        Assert.Null(K(Key.D1, KeyModifiers.Shift, "!"));
        Assert.Null(K(Key.Space, symbol: " "));
        Assert.Null(K(Key.NumPad3, symbol: "3"));
        Assert.Null(K(Key.LeftCtrl, KeyModifiers.Control));
        Assert.Null(K(Key.CapsLock));
        // Specials
        Assert.Equal("<Esc>", K(Key.Escape));
        Assert.Equal("<CR>", K(Key.Return));
        Assert.Equal("<C-CR>", K(Key.Return, KeyModifiers.Control));
        Assert.Equal("<S-Tab>", K(Key.Tab, KeyModifiers.Shift));
        Assert.Equal("<BS>", K(Key.Back));
        Assert.Equal("<F5>", K(Key.F5));
        Assert.Equal("<S-F12>", K(Key.F12, KeyModifiers.Shift));
        Assert.Equal("<C-PageDown>", K(Key.PageDown, KeyModifiers.Control));
        Assert.Equal("<xCSI>", K(Key.Escape, KeyModifiers.Alt));
        Assert.Equal("<C-Space>", K(Key.Space, KeyModifiers.Control, " "));
        Assert.Equal("<kEnter>", K(Key.Separator));
        Assert.Equal("<C-k5>", K(Key.NumPad5, KeyModifiers.Control));
        // Chords
        Assert.Equal("<C-x>", K(Key.X, KeyModifiers.Control, "x"));
        Assert.Equal("<C-S-X>", K(Key.X, KeyModifiers.Control | KeyModifiers.Shift, "X"));
        Assert.Equal("<M-j>", K(Key.J, KeyModifiers.Alt, "j"));
        Assert.Equal("<D-s>", K(Key.S, KeyModifiers.Meta, "s"));
        Assert.Equal("<C-M-a>", K(Key.A, KeyModifiers.Control | KeyModifiers.Alt, "a"));
        Assert.Equal("<C-lt>", K(Key.OemComma, KeyModifiers.Control | KeyModifiers.Shift, "<"));
        Assert.Equal("<C-Bslash>", K(Key.OemPipe, KeyModifiers.Control, "\\"));
        Assert.Equal("<M-Bar>", K(Key.OemPipe, KeyModifiers.Alt | KeyModifiers.Shift, "|"));
        Assert.Equal("<C-]>", K(Key.OemCloseBrackets, KeyModifiers.Control, null));
        Assert.Equal("<C-6>", K(Key.D6, KeyModifiers.Control, "\u001e")); // a control character from the platform: the key's own
        Assert.Equal("<C-!>", K(Key.D1, KeyModifiers.Control | KeyModifiers.Shift, "!"));
        // Alt+key on X11 types too: that text must be dropped.
        Assert.True(KeyTranslator.Translate(Key.J, KeyModifiers.Alt, "j", linux: true).SwallowText);
        Assert.False(KeyTranslator.Translate(Key.J, KeyModifiers.Control, "j", linux: true).SwallowText);
        Assert.Equal("a<lt>b", KeyTranslator.Text("a<b"));
    }

    [Fact]
    public void On_macOS_Option_types_unless_it_is_set_to_be_Meta()
    {
        static KeyTranslator.Result M(Key key, KeyModifiers mods, string? symbol, KeyTranslator.MacOption option) =>
            KeyTranslator.Translate(key, mods, symbol, linux: false, macOption: option);
        // The Mac's way: Option+a is å, typed by TextInput; Option+e starts é (a dead key, nothing typed yet).
        Assert.Null(M(Key.A, KeyModifiers.Alt, "å", KeyTranslator.MacOption.Types).Keys);
        Assert.Null(M(Key.E, KeyModifiers.Alt, "", KeyTranslator.MacOption.Types).Keys);
        // Option with keys that type nothing is still <M-…>, and Cmd and Ctrl are unchanged.
        Assert.Equal("<M-Left>", M(Key.Left, KeyModifiers.Alt, null, KeyTranslator.MacOption.Types).Keys);
        Assert.Equal("<M-CR>", M(Key.Return, KeyModifiers.Alt, null, KeyTranslator.MacOption.Types).Keys);
        Assert.Equal("<D-v>", M(Key.V, KeyModifiers.Meta, "v", KeyTranslator.MacOption.Types).Keys);
        Assert.Equal("<C-M-a>", M(Key.A, KeyModifiers.Control | KeyModifiers.Alt, "å", KeyTranslator.MacOption.Types).Keys);
        // Option as Meta: <M-j>, and the "∆" the Mac types for it is dropped.
        var meta = M(Key.J, KeyModifiers.Alt, "∆", KeyTranslator.MacOption.Meta);
        Assert.Equal("<M-j>", meta.Keys);
        Assert.True(meta.SwallowText);
        Assert.Equal("<M-S-K>", M(Key.K, KeyModifiers.Alt | KeyModifiers.Shift, "", KeyTranslator.MacOption.Meta).Keys); // as <C-S-X>
    }

    [Fact]
    public void Mouse_cells_modifiers_and_the_wheel()
    {
        Assert.Equal((2, 3), MouseTranslator.Cell(3 * 8 + 1, 2 * 16 + 15, 8, 16, 80, 24));
        Assert.Equal((23, 79), MouseTranslator.Cell(10_000, 10_000, 8, 16, 80, 24));
        Assert.Equal((0, 0), MouseTranslator.Cell(-5, -5, 8, 16, 80, 24));
        Assert.Equal("CS", MouseTranslator.Modifiers(KeyModifiers.Control | KeyModifiers.Shift));
        var m = new MouseTranslator();
        Assert.Equal(("up", 1), m.Wheel(0, 1));
        Assert.Equal(("", 0), m.Wheel(0, -0.4));
        Assert.Equal(("down", 1), m.Wheel(0, -0.7)); // -1.1 in all
        Assert.Equal(("down", 3), m.Wheel(0, -3));
        Assert.Equal(("left", 2), m.Wheel(2.2, 0));
        Assert.Equal(("up", 10), m.Wheel(0, 50)); // a trackpad's flick: at most 10 steps at a time
        Assert.True(m.DragMoved(1, 1));
        Assert.False(m.DragMoved(1, 1));
    }

    [Fact]
    public void GuiFont_is_read_as_nvim_writes_it()
    {
        var f = FontSpec.ParseGuiFont(@"JetBrainsMono\ Nerd\ Font,Noto Color Emoji:h14:b", 13)!;
        Assert.Equal(["JetBrainsMono Nerd Font", "Noto Color Emoji"], f.Families);
        Assert.Equal(14, f.Size);
        Assert.Equal(11, FontSpec.ParseGuiFont("Iosevka_Term:h11", 13)!.Size);
        Assert.Equal("Iosevka Term", FontSpec.ParseGuiFont("Iosevka_Term:h11", 13)!.Families[0]);
        Assert.Null(FontSpec.ParseGuiFont("", 13));
        Assert.Equal(13, FontSpec.ParseGuiFont("Hack", 13)!.Size);
        var withTail = FontSpec.ParseGuiFont("Hack:h12", 13)!.WithFallbacks(FontSpec.FromList("JetBrainsMono Nerd Font, Hack, monospace", 13));
        Assert.Equal(["Hack", "JetBrainsMono Nerd Font", "monospace"], withTail.Families);
    }

    // ---- a real nvim in a headless window ----

    private static void Pump(Func<bool> until, int ms = 8000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!until())
        {
            if (DateTime.UtcNow > end) throw new TimeoutException();
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static (Window Window, NeovimView View, NeovimSession Session) Open(int width = 640, int height = 360, Control? beside = null)
    {
        var view = new NeovimView { BaseFont = FontSpec.FromList("DejaVu Sans Mono, monospace", 14) };
        var session = new NeovimSession(new NvimStartOptions { Clean = true, Args = ["-n", "-i", "NONE"] }, a => Dispatcher.UIThread.Post(a));
        object content = view;
        if (beside is not null)
        {
            DockPanel.SetDock(beside, Dock.Top);
            content = new DockPanel { Children = { beside, view } };
        }
        var w = new Window { Width = width, Height = height, Content = content };
        w.Show();
        view.Start(session);
        Pump(() => session.State == SessionState.Running && session.Model.Grid.Width > 2 && session.Model.Grid.ToText().Contains('~'));
        view.Focus();
        Dispatcher.UIThread.RunJobs();
        return (w, view, session);
    }

    private static void Close(Window w, NeovimSession s)
    {
        s.DisposeAsync().AsTask().Wait(3000);
        w.Close();
    }

    [AvaloniaFact]
    public void The_grid_fits_the_control_and_follows_its_size()
    {
        if (Nvim is null) return;
        var (w, view, s) = Open();
        try
        {
            var (cw, ch) = view.Fonts!.CellSizeDip;
            Assert.Equal((int)(640 / cw), s.Model.Grid.Width);
            Assert.Equal((int)(360 / ch), s.Model.Grid.Height);
            w.Width = 400;
            w.Height = 200;
            try { Pump(() => s.Model.Grid.Width == (int)(400 / cw) && s.Model.Grid.Height == (int)(200 / ch)); }
            catch (TimeoutException) { throw new Exception($"grid {s.Model.Grid.Width}x{s.Model.Grid.Height}, view {view.Bounds}, wanted {(int)(400 / cw)}x{(int)(200 / ch)}, fits {view.GridSize}"); }
        }
        finally { Close(w, s); }
    }

    [AvaloniaFact]
    public void Typing_reaches_nvim_and_is_drawn()
    {
        if (Nvim is null) return;
        var (w, view, s) = Open();
        try
        {
            w.KeyTextInput("i");
            w.KeyTextInput("Hello <avim>");
            w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Pump(() => s.Model.Grid.RowString(0).StartsWith("Hello <avim>") && s.Model.Mode == "normal");
            // Ctrl+A on the number adds one.
            w.KeyTextInput("o");
            w.KeyTextInput("41");
            w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            w.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
            Pump(() => s.Model.Grid.RowString(1).StartsWith("42"));

            var frame = w.CaptureRenderedFrame();
            Assert.NotNull(frame);
            if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { Length: > 0 } dir) frame!.Save(Path.Combine(dir, "avim-typing.png"));
            using var snap = view.Snapshot();
            // Text pixels differ from the background in the first row.
            var bg = RowPainterColor(s.Model.DefaultBg);
            var ink = 0;
            for (var x = 0; x < view.Fonts!.CellWidth * 5; x++)
                for (var y = 0; y < view.Fonts.CellHeight; y++)
                    if (snap.GetPixel(x, y) != bg) ink++;
            Assert.True(ink > 20, $"only {ink} pixels of text");
        }
        finally { Close(w, s); }
    }

    private static SKColor RowPainterColor(int rgb) => new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    [AvaloniaFact]
    public void A_click_moves_the_cursor_and_the_wheel_scrolls()
    {
        if (Nvim is null) return;
        var (w, view, s) = Open();
        try
        {
            s.Input(":set mouse=a<CR>");
            s.Input(":call setline(1, map(range(1, 200), 'string(v:val) . \" line\"'))<CR>gg");
            Pump(() => s.Model.MouseEnabled && s.Model.Grid.RowString(0).StartsWith("1 line"));
            var (cw, ch) = view.Fonts!.CellSizeDip;
            var p = new Point(4 * cw + cw / 2, 2 * ch + ch / 2);
            w.MouseDown(p, MouseButton.Left);
            w.MouseUp(p, MouseButton.Left);
            Pump(() => s.Model.CursorRow == 2 && s.Model.CursorCol == 4);
            w.MouseWheel(p, new Vector(0, -3));
            Pump(() => !s.Model.Grid.RowString(0).StartsWith("1 line"));
        }
        finally { Close(w, s); }
    }

    [AvaloniaFact]
    public void Focus_goes_to_nvim_and_back()
    {
        if (Nvim is null) return;
        var other = new TextBox();
        var (w, view, s) = Open(beside: other);
        try
        {
            s.Input(":autocmd FocusLost * let g:lost = 1<CR>:autocmd FocusGained * let g:gained = 1<CR>");
            Pump(() => s.Model.Mode == "normal" && s.Model.Grid.RowString(s.Model.Grid.Height - 1).Contains("FocusGained"));
            other.Focus();
            Pump(() => s.Api!.EvalAsync("get(g:, 'lost', 0)").Result is 1L);
            view.Focus();
            Pump(() => s.Api!.EvalAsync("get(g:, 'gained', 0)").Result is 1L);
        }
        finally { Close(w, s); }
    }

    [AvaloniaFact]
    public void The_input_methods_composition_is_drawn_at_the_cursor_until_committed()
    {
        if (Nvim is null) return;
        var (w, view, s) = Open();
        try
        {
            w.KeyTextInput("i");
            Pump(() => s.Model.Mode == "insert");
            var ime = view.InputMethodClient;
            Assert.True(ime.SupportsPreedit);
            var before = ime.CursorRectangle;
            ime.SetPreeditText("日本");
            Assert.Equal("日本", view.Preedit);
            // The candidate window goes after the composition: four cells on.
            Assert.Equal(before.X + 4 * view.Fonts!.CellSizeDip.Width, ime.CursorRectangle.X, 3);
            Assert.NotNull(w.CaptureRenderedFrame());
            // Nothing reaches nvim until the input method commits the text.
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("日本", s.Model.Grid.RowString(0));
            ime.SetPreeditText(null);
            w.KeyTextInput("日本");
            Pump(() => s.Model.Grid.RowString(0).StartsWith("日本"));
            Assert.Equal("", view.Preedit);
        }
        finally { Close(w, s); }
    }
}
