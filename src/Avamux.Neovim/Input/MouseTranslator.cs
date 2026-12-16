using Avalonia.Input;

namespace Avamux.Neovim.Input;

/// <summary>Mouse events in nvim_input_mouse's terms (FVim's input.fs): buttons, modifiers, cells and the wheel.</summary>
public sealed class MouseTranslator
{
    private double _wheelX, _wheelY;
    private (int Row, int Col) _lastDrag = (-1, -1);

    public static string? Button(MouseButton b) => b switch
    {
        MouseButton.Left => "left",
        MouseButton.Right => "right",
        MouseButton.Middle => "middle",
        MouseButton.XButton1 => "x1",
        MouseButton.XButton2 => "x2",
        _ => null,
    };

    /// <summary>The pressed button of a move, for drags.</summary>
    public static string? Held(PointerPointProperties p) =>
        p.IsLeftButtonPressed ? "left" : p.IsRightButtonPressed ? "right" : p.IsMiddleButtonPressed ? "middle" : null;

    public static string Modifiers(KeyModifiers m) =>
        ((m & KeyModifiers.Control) != 0 ? "C" : "") + ((m & KeyModifiers.Alt) != 0 ? "A" : "") +
        ((m & KeyModifiers.Meta) != 0 ? "D" : "") + ((m & KeyModifiers.Shift) != 0 ? "S" : "");

    /// <summary>The cell under a point (in device-independent pixels), kept inside the grid.</summary>
    public static (int Row, int Col) Cell(double x, double y, double cellWidth, double cellHeight, int cols, int rows) =>
        (Math.Clamp((int)Math.Floor(y / cellHeight), 0, Math.Max(0, rows - 1)), Math.Clamp((int)Math.Floor(x / cellWidth), 0, Math.Max(0, cols - 1)));

    /// <summary>A drag is sent only when it reaches another cell.</summary>
    public bool DragMoved(int row, int col)
    {
        if (_lastDrag == (row, col)) return false;
        _lastDrag = (row, col);
        return true;
    }

    public void Pressed(int row, int col) => _lastDrag = (row, col);

    /// <summary>
    /// Adds a wheel delta (lines; touchpads give fractions) and returns the whole steps to send: the direction ("up",
    /// "down", "left", "right") and how many. Bogus huge deltas are dropped, as FVim does.
    /// </summary>
    public (string Direction, int Count) Wheel(double dx, double dy)
    {
        // A trackpad's flick (macOS momentum scrolling) can be many steps at once: at most 10 a time.
        dx = Math.Clamp(dx, -10, 10);
        dy = Math.Clamp(dy, -10, 10);
        _wheelX += dx;
        _wheelY += dy;
        if (Math.Abs(_wheelY) >= 1 && Math.Abs(_wheelY) >= Math.Abs(_wheelX))
        {
            var n = (int)Math.Truncate(_wheelY);
            _wheelY -= n;
            _wheelX = 0;
            return (n > 0 ? "up" : "down", Math.Abs(n));
        }
        if (Math.Abs(_wheelX) >= 1)
        {
            var n = (int)Math.Truncate(_wheelX);
            _wheelX -= n;
            _wheelY = 0;
            return (n > 0 ? "left" : "right", Math.Abs(n));
        }
        return ("", 0);
    }
}
