using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;

namespace Avamux.Views;

/// <summary>
/// The terminal's heartbeat cursor in a text editor (the wiki, the merge tool, C# Interactive, the theme editor),
/// when <c>terminal.cursorPulseEditors</c> is on: same shape, colour, rate, double beat and glow as the terminal's
/// (Settings → Terminals). It is drawn on a layer under the text, so a block does not hide the letter it is on, and
/// it beats in 14 steps per beat, as in the terminal, only while the editor has the focus.
/// </summary>
public sealed class EditorCursor : Control
{
    private readonly TextEditor _editor;
    private readonly DispatcherTimer _timer = new();
    private readonly long _started = Environment.TickCount64;
    private bool _on;
    private IBrush? _caretBrush;

    private EditorCursor(TextEditor editor)
    {
        _editor = editor;
        IsHitTestVisible = false;
        _timer.Tick += (_, _) => InvalidateVisual();
        editor.TextArea.Caret.PositionChanged += (_, _) => InvalidateVisual();
        editor.TextArea.TextView.ScrollOffsetChanged += (_, _) => InvalidateVisual();
        editor.TextArea.TextView.VisualLinesChanged += (_, _) => InvalidateVisual();
        editor.TextArea.GotFocus += (_, _) => Update();
        editor.TextArea.LostFocus += (_, _) => Update();
        editor.TextArea.SelectionChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>Gives an editor the heartbeat cursor; it follows the settings as they change.</summary>
    public static void Attach(TextEditor editor)
    {
        var layer = new EditorCursor(editor);
        editor.TextArea.TextView.InsertLayer(layer, KnownLayer.Text, LayerInsertionPosition.Below);
        // Settings and theme are followed while the editor is on screen (editors of windows come and go).
        Action changed = () => Dispatcher.UIThread.Post(layer.Update);
        void Follow() { App.Services.Config.Changed += changed; Ui.ThemeChanged += changed; }
        void Unfollow() { App.Services.Config.Changed -= changed; Ui.ThemeChanged -= changed; }
        editor.AttachedToVisualTree += (_, _) => { Unfollow(); Follow(); layer.Update(); };
        editor.DetachedFromVisualTree += (_, _) => { Unfollow(); layer._timer.Stop(); };
        if (editor.IsAttachedToVisualTree()) Follow();
        layer.Update();
    }

    private static Avamux.Core.Config.TerminalSettings Settings => App.Services.Config.Settings.Terminal;

    private void Update()
    {
        var on = Settings.CursorPulseEditors;
        var caret = _editor.TextArea;
        if (on != _on)
        {
            _on = on;
            // The editor's own blinking caret gives way to this one, and comes back when it is switched off.
            if (on) { _caretBrush = caret.CaretBrush; caret.CaretBrush = Brushes.Transparent; }
            else caret.CaretBrush = _caretBrush;
        }
        var beating = on && caret.IsKeyboardFocusWithin && _editor.IsEffectivelyVisible;
        if (beating)
        {
            _timer.Interval = TimeSpan.FromSeconds(Math.Max(0.03, Period / 14));
            if (!_timer.IsEnabled) _timer.Start();
        }
        else _timer.Stop();
        InvalidateVisual();
    }

    private static double Period => 60.0 / Math.Clamp(Settings.CursorPulseRate, 20, 240);

    /// <summary>The opacity of the cursor and of its glow at a point of the beat (0 to 1), as the terminal's keyframes have them.</summary>
    internal static (double Core, double Glow) Beat(double t, bool twice)
    {
        // Each rise or fall is taken in steps, as the terminal's CSS animation does.
        t = Math.Floor(t * 14) / 14;
        if (!twice)
        {
            var k = t <= 0.35 ? t / 0.35 : (1 - t) / 0.65;
            return (0.55 + 0.45 * k, k);
        }
        // 0% .62/0, 9% 1/1, 19% .7/.08, 28% .92/.55, 42%–100% .62/0
        (double At, double Core, double Glow)[] keys = [(0, .62, 0), (.09, 1, 1), (.19, .7, .08), (.28, .92, .55), (.42, .62, 0), (1, .62, 0)];
        for (var i = 1; i < keys.Length; i++)
            if (t <= keys[i].At)
            {
                var (a, b) = (keys[i - 1], keys[i]);
                var f = (t - a.At) / (b.At - a.At);
                return (a.Core + (b.Core - a.Core) * f, a.Glow + (b.Glow - a.Glow) * f);
            }
        return (.62, 0);
    }

    public override void Render(DrawingContext ctx)
    {
        if (!_on || !_editor.TextArea.IsKeyboardFocusWithin) return;
        var view = _editor.TextArea.TextView;
        if (!view.VisualLinesValid) return;
        var position = _editor.TextArea.Caret.Position;
        var top = view.GetVisualPosition(position, VisualYPosition.LineTop);
        var bottom = view.GetVisualPosition(position, VisualYPosition.LineBottom);
        if (double.IsNaN(top.X) || double.IsNaN(top.Y)) return;
        var x = top.X - view.ScrollOffset.X;
        var y = top.Y - view.ScrollOffset.Y;
        var height = Math.Max(1, bottom.Y - top.Y);
        if (y + height < 0 || y > Bounds.Height) return;

        var shape = Settings.CursorPulseShape is "outline" or "bar" ? Settings.CursorPulseShape : "block";
        var width = shape == "bar" ? 2 : Math.Max(2, view.WideSpaceWidth);
        var rect = new Rect(x, y, width, height);
        var color = Core.Theming.Rgb.TryParse(Settings.CursorPulseColor, out var custom) ? Color.Parse(custom.Hex) : Ui.Color("accent");
        var glow = Math.Clamp(Settings.CursorPulseGlow, 0, 100) / 100.0;
        var t = (Environment.TickCount64 - _started) / 1000.0 / Period % 1;
        var (core, halo) = Beat(t, Settings.CursorPulseDouble);
        // A filled block sits under the letter it is on: kept lighter, so the letter stays easy to read.
        var fill = shape == "block" ? core * 0.6 : core;

        if (glow > 0 && halo > 0)
        {
            var shadow = new BoxShadow { Blur = glow * 18, Spread = glow * 3, Color = Color.FromArgb((byte)(255 * halo * 0.8), color.R, color.G, color.B) };
            ctx.DrawRectangle(Brushes.Transparent, null, new RoundedRect(rect), new BoxShadows(shadow));
        }
        var brush = new SolidColorBrush(color, fill);
        if (shape == "outline") ctx.DrawRectangle(null, new Pen(brush, 1), new RoundedRect(rect.Deflate(0.5), 1));
        else ctx.DrawRectangle(brush, null, new RoundedRect(rect, 1));
    }
}
