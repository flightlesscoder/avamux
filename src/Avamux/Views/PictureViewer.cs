using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Avamux.Views;

/// <summary>
/// A picture to zoom and pan, laid over a pane: what a click on a picture in the wiki editor opens, as a click on
/// one does in the preview. It works like the preview's: the wheel zooms at the pointer, a drag pans, a double click
/// goes between fitting the pane and actual size, and the bar at the bottom (or + - 0 1 and the arrow keys) does
/// the same; Escape or ✕ closes it. A right-click opens <see cref="MenuItems"/>.
/// </summary>
public sealed class PictureViewer : Panel
{
    private readonly Panel _stage = new() { ClipToBounds = true, Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand) };
    private readonly Image _image = new() { Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, RenderTransformOrigin = RelativePoint.TopLeft };
    private readonly TextBlock _pct = new() { MinWidth = 48, TextAlignment = TextAlignment.Center, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _problem = new() { Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
    private double _scale = 1, _x, _y, _fitScale = 1;
    private Size _pixels;
    private Point? _drag;
    private bool _fitted = true;

    /// <summary>The right-click menu's items, asked for each time it opens.</summary>
    public Func<IEnumerable<object>>? MenuItems { get; set; }

    /// <summary>Raised once it has closed (and taken itself out of its panel).</summary>
    public event Action? Closed;

    /// <summary>For tests: the right-click menu opened last.</summary>
    internal ContextMenu? Menu { get; private set; }

    /// <summary>For tests: the zoom (1 is actual size).</summary>
    public double Scale => _scale;
    public bool IsOpen => Parent is not null;

    /// <param name="shown">A picture to show at once (the editor's smaller copy), or null.</param>
    /// <param name="pixels">Its full size, for the zoom figures while the full picture loads.</param>
    /// <param name="full">Loads the full picture, or null when <paramref name="shown"/> is all there is.</param>
    public PictureViewer(Bitmap? shown, PixelSize pixels, Func<Task<Bitmap?>>? full, string? tip = null)
    {
        Focusable = true;
        Background = new SolidColorBrush(Color.FromArgb(238, 8, 9, 14));
        _stage.Children.Add(_image);
        Children.Add(_stage);
        Children.Add(_problem);
        var bar = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 14),
            Background = Ui.Panel, BorderBrush = Ui.Tk("lineStrong"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 4),
            BoxShadow = BoxShadows.Parse("0 6 24 0 #73000000"),
            Child = Ui.Row(4,
                Bar("−", "Zoom out (-)", () => Zoom(0.8)), _pct, Bar("+", "Zoom in (+)", () => Zoom(1.25)),
                Bar("Fit", "Fit to the view (0)", Fit), Bar("1:1", "Actual size (1)", Actual), Bar("✕", "Close (Esc)", Close)),
        };
        bar.PointerPressed += (_, e) => e.Handled = true;
        Children.Add(bar);
        if (tip is { Length: > 0 }) ToolTip.SetTip(_stage, tip);
        _pixels = new Size(pixels.Width, pixels.Height);
        Show(shown);
        if (full is not null)
            _ = full().ContinueWith(t => Dispatcher.UIThread.Post(() =>
            {
                if (t.IsCompletedSuccessfully && t.Result is { } b) Show(b);
                else if (shown is null) { _problem.Text = "Cannot show this picture"; _problem.IsVisible = true; }
            }), TaskScheduler.Default);

        _stage.PointerWheelChanged += (_, e) =>
        {
            e.Handled = true;
            var at = e.GetPosition(_stage);
            ZoomAt(Math.Exp(e.Delta.Y * 0.16), at.X, at.Y);
        };
        _stage.PointerPressed += (_, e) =>
        {
            var point = e.GetCurrentPoint(_stage);
            Focus();
            if (point.Properties.IsRightButtonPressed) { e.Handled = true; return; } // the menu opens when it is let go
            if (!point.Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            if (e.ClickCount == 2) { DoubleClick(point.Position); return; }
            _drag = new Point(point.Position.X - _x, point.Position.Y - _y);
            _stage.Cursor = new Cursor(StandardCursorType.SizeAll);
            e.Pointer.Capture(_stage);
        };
        _stage.PointerMoved += (_, e) =>
        {
            if (_drag is not { } d) return;
            var p = e.GetPosition(_stage);
            _x = p.X - d.X; _y = p.Y - d.Y;
            _fitted = false;
            Apply();
        };
        _stage.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Right) { e.Handled = true; OpenMenu(); return; }
            _drag = null; _stage.Cursor = new Cursor(StandardCursorType.Hand); e.Pointer.Capture(null);
        };
        _stage.PropertyChanged += (_, e) => { if (e.Property == BoundsProperty && _fitted) Fit(); };
        KeyDown += OnKey;
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() => { Fit(); Focus(); }, DispatcherPriority.Loaded);
    }

    private static Button Bar(string text, string tip, Action click)
    {
        var b = new Button { Content = text, MinWidth = 28, Padding = new Thickness(8, 3), FontSize = 12, HorizontalContentAlignment = HorizontalAlignment.Center };
        ToolTip.SetTip(b, tip);
        b.Click += (_, _) => click();
        return b;
    }

    private void Show(Bitmap? bitmap)
    {
        if (bitmap is null) return;
        _image.Source = bitmap;
        if (_pixels.Width <= 0 || _pixels.Height <= 0) _pixels = new Size(bitmap.PixelSize.Width, bitmap.PixelSize.Height);
        // A smaller copy is stretched to the picture's own size, so the zoom reads the same before and after the full one arrives.
        _image.Width = _pixels.Width;
        _image.Height = _pixels.Height;
        _image.Stretch = Stretch.Fill;
        if (_fitted) Fit(); else Apply();
    }

    private void Apply()
    {
        _image.RenderTransform = new MatrixTransform(new Matrix(_scale, 0, 0, _scale, _x, _y));
        RenderOptions.SetBitmapInterpolationMode(_image, _scale >= 4 ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality);
        _pct.Text = $"{Math.Round(_scale * 100)}%";
    }

    public void Fit()
    {
        var r = _stage.Bounds;
        if (r.Width <= 0 || r.Height <= 0 || _pixels.Width <= 0) { Apply(); return; }
        _fitScale = Math.Min(1, Math.Min((r.Width - 24) / _pixels.Width, (r.Height - 24) / _pixels.Height));
        _scale = _fitScale > 0 ? _fitScale : 1;
        _x = (r.Width - _pixels.Width * _scale) / 2;
        _y = (r.Height - _pixels.Height * _scale) / 2;
        _fitted = true;
        Apply();
    }

    /// <summary>Multiplies the zoom by <paramref name="f"/>, keeping the point (cx, cy) of the stage where it is.</summary>
    public void ZoomAt(double f, double cx, double cy)
    {
        var next = Math.Clamp(_scale * f, 0.02, 64);
        var k = next / _scale;
        _x = cx - (cx - _x) * k;
        _y = cy - (cy - _y) * k;
        _scale = next;
        _fitted = false;
        Apply();
    }

    public void Zoom(double f) => ZoomAt(f, _stage.Bounds.Width / 2, _stage.Bounds.Height / 2);
    private void Actual() => Zoom(1 / _scale);
    private void Pan(double dx, double dy) { _x += dx; _y += dy; _fitted = false; Apply(); }

    private void DoubleClick(Point at)
    {
        if (Math.Abs(_scale - _fitScale) < 0.001 && _fitScale < 1) ZoomAt(1 / _scale, at.X, at.Y);
        else Fit();
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift)) return;
        const double step = 60;
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.OemPlus or Key.Add: Zoom(1.25); break;
            case Key.OemMinus or Key.Subtract: Zoom(0.8); break;
            case Key.D0 or Key.NumPad0: Fit(); break;
            case Key.D1 or Key.NumPad1: Actual(); break;
            case Key.Left: Pan(step, 0); break;
            case Key.Right: Pan(-step, 0); break;
            case Key.Up: Pan(0, step); break;
            case Key.Down: Pan(0, -step); break;
            default: return;
        }
        e.Handled = true;
    }

    private void OpenMenu()
    {
        if (MenuItems?.Invoke() is not { } items) return;
        var menu = new ContextMenu();
        foreach (var item in items) menu.Items.Add(item);
        if (menu.Items.Count == 0) return;
        Menu = menu;
        menu.Open(_stage);
    }

    public void Close()
    {
        if (Parent is not Panel panel) return;
        panel.Children.Remove(this);
        Closed?.Invoke();
    }
}
