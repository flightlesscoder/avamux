using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Avamux.Neovim.Grid;
using Avamux.Neovim.Input;
using Avamux.Neovim.Text;
using SkiaSharp;

namespace Avamux.Neovim;

/// <summary>
/// The Avalonia control that shows one <see cref="NeovimSession"/> (FVim's Grid and Cursor views, rewritten). Rows
/// that changed are recorded as SKPictures on the UI thread; each frame plays them back through Skia, with the cursor
/// on top. Keys, text and the mouse go to nvim; the grid follows the control's size.
/// </summary>
public sealed class NeovimView : Control
{
    private readonly MouseTranslator _mouse = new();
    private long _resizeDue;
    private bool _resizeQueued;
    private readonly DispatcherTimer _blinkTimer;
    private NeovimSession? _session;
    private FontSpec _baseFont = FontSpec.Default;
    private FontSet? _fonts;
    private RowPainter? _painter;
    private SKPicture?[] _rows = [];
    private SKPicture? _cursor;
    private SKPicture? _overlay;
    private long _overlayVersion = -1;
    private bool _cursorOn = true;
    private int _blinkPhase; // 0 wait, 1 on, 2 off
    private (int Cols, int Rows) _sentSize;
    private bool _startPending;
    private bool _swallowText;
    private long _swallowUntil;
    private long _drawStamp;
    private string _activeGuiFont = "";
    private string? _pressedButton;

    public NeovimView()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);
        _blinkTimer = new DispatcherTimer(DispatcherPriority.Background);
        _blinkTimer.Tick += (_, _) => BlinkTick();
        _ime = new ImeClient(this);
        InputMethod.SetIsInputMethodEnabled(this, true);
        TextInputMethodClientRequested += (_, e) => e.Client = _ime;
    }

    // ---- input method (preedit) ----

    private readonly ImeClient _ime;
    private string _preedit = "";
    private SKPicture? _preeditPicture;
    private int _preeditCells;

    /// <summary>The input method's text being composed (empty when none): drawn at the cursor, not sent to nvim until committed (TextInput).</summary>
    public string Preedit => _preedit;

    private void SetPreedit(string? text)
    {
        text ??= "";
        if (text == _preedit) return;
        _preedit = text;
        _preeditPicture = null;
        _preeditCells = 0;
        if (text.Length > 0 && _painter is not null && _session?.Model is { } m)
            (_preeditPicture, _preeditCells) = _painter.PaintPreedit(m, text);
        InvalidateVisual();
    }

    /// <summary>Where the cursor is, in the view's coordinates: the input method places its candidate window by it.</summary>
    private Rect CursorRect()
    {
        if (_fonts is null || _session?.Model is not { } m) return default;
        var s = _fonts.Scale;
        return new Rect((m.CursorCol + _preeditCells) * _fonts.CellWidth / s, m.CursorRow * _fonts.CellHeight / s, _fonts.CellWidth / s, _fonts.CellHeight / s);
    }

    private void CursorMoved() => _ime.Moved();

    /// <summary>What the input method talks to (for tests; the platform asks for it with TextInputMethodClientRequested).</summary>
    internal TextInputMethodClient InputMethodClient => _ime;

    private sealed class ImeClient(NeovimView view) : TextInputMethodClient
    {
        public override Visual TextViewVisual => view;
        public override bool SupportsPreedit => true;
        public override bool SupportsSurroundingText => false;
        public override string SurroundingText => "";
        public override Rect CursorRectangle => view.CursorRect();
        public override TextSelection Selection { get; set; }
        public override void SetPreeditText(string? preeditText) => view.SetPreedit(preeditText);
        public override void SetPreeditText(string? preeditText, int? cursorPos) => view.SetPreedit(preeditText);
        public void Moved() => RaiseCursorRectangleChanged();
    }

    /// <summary>The session shown. Set before <see cref="Start"/>.</summary>
    public NeovimSession? Session => _session;

    /// <summary>The font when nvim sets no 'guifont' (or <see cref="UseGuiFont"/> is off): avamux's terminal font.</summary>
    public FontSpec BaseFont
    {
        get => _baseFont;
        set { _baseFont = value; RebuildFonts(); }
    }

    /// <summary>Whether nvim's 'guifont' is honoured.</summary>
    public bool UseGuiFont
    {
        get => _useGuiFont;
        set
        {
            if (_useGuiFont == value) return;
            _useGuiFont = value;
            if (_fonts is not null) RebuildFonts();
        }
    }
    private bool _useGuiFont = true;

    /// <summary>macOS: Option + a key is Alt (&lt;M-a&gt;) rather than the character the Mac types for it (å).</summary>
    public bool MacOptionIsMeta { get; set; }

    /// <summary>Whether the mouse goes to nvim (when nvim's 'mouse' option wants it too). Off: a click only gives the keyboard.</summary>
    public bool MouseEnabled
    {
        get => _mouseEnabled;
        set
        {
            if (_mouseEnabled == value) return;
            _mouseEnabled = value;
            UpdatePointerCursor();
        }
    }
    private bool _mouseEnabled = true;

    /// <summary>
    /// Ctrl+Shift+V and Shift+Insert paste the clipboard into nvim (in any mode, the command line included), as in a
    /// terminal. Not on macOS, where Cmd+V is mapped in nvim (<see cref="MacKeys"/>).
    /// </summary>
    public bool PasteKeys { get; set; } = true;

    /// <summary>Whether the key is one of the paste keys (<see cref="PasteKeys"/>).</summary>
    public static bool IsPasteKey(Key key, KeyModifiers mods, bool macOS) =>
        !macOS && ((key == Key.V && mods == (KeyModifiers.Control | KeyModifiers.Shift)) || (key == Key.Insert && mods == KeyModifiers.Shift));

    private async Task PasteClipboardAsync()
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            var text = await clipboard.TryGetTextAsync();
            if (!string.IsNullOrEmpty(text)) _session?.Paste(text);
        }
        catch (Exception ex)
        {
            Trace.WriteLine("avim: paste failed: " + ex.Message);
        }
    }

    /// <summary>Keys that stay with the host: return true and the key is neither sent nor marked handled.</summary>
    public Func<KeyEventArgs, bool>? HostKeyFilter { get; set; }

    /// <summary>The font set in use (after the first layout).</summary>
    public FontSet? Fonts => _fonts;

    /// <summary>The grid that fits the control now.</summary>
    public (int Cols, int Rows) GridSize
    {
        get
        {
            EnsureFonts();
            if (_fonts is null || Bounds.Width <= 0) return (80, 24);
            var (cw, ch) = _fonts.CellSizeDip;
            return (Math.Max(2, (int)Math.Floor(Bounds.Width / cw)), Math.Max(2, (int)Math.Floor(Bounds.Height / ch)));
        }
    }

    /// <summary>Shows a session and starts it once the control has a size.</summary>
    public void Start(NeovimSession session)
    {
        Attach(session);
        if (Bounds.Width > 0 && Bounds.Height > 0) _ = StartNow();
        else _startPending = true;
    }

    /// <summary>Shows a session that is (or will be) started elsewhere.</summary>
    public void Attach(NeovimSession session)
    {
        if (_session is not null)
        {
            _session.Redrawn -= OnRedrawn;
            _session.Model.Images.ImageReady -= OnImageReady;
        }
        _session = session;
        session.Redrawn += OnRedrawn;
        session.Model.Images.ImageReady += OnImageReady;
        _rows = [];
        _overlay = null;
        _overlayVersion = -1;
        _cursor = null;
        _sentSize = default;
        _activeGuiFont = "";
        RebuildFonts();
    }

    private async Task StartNow()
    {
        _startPending = false;
        if (_session is null) return;
        var size = GridSize;
        _sentSize = size;
        await _session.StartAsync(size.Cols, size.Rows);
        if (IsFocused) _session.Api?.UiSetFocus(true);
    }

    // ---- model → pictures ----

    private void OnRedrawn(ModelChanges changes)
    {
        var model = _session?.Model;
        if (model is null) return;
        if ((changes & ModelChanges.Font) != 0) ApplyGuiFont(model);
        EnsureFonts();
        if (_fonts is null || _painter is null) return;
        var grid = model.Grid;
        var width = (float)Math.Ceiling(Math.Max(Bounds.Width, 1) * _fonts.Scale);
        if (_rows.Length != grid.Height)
        {
            Array.Resize(ref _rows, grid.Height);
            grid.MarkAllDirty();
        }
        for (var r = 0; r < grid.Height; r++)
            if (grid.IsDirty(r) || _rows[r] is null) _rows[r] = _painter.Paint(model, r, width);
        grid.ClearDirty();
        if (model.Images.Version != _overlayVersion || (changes & (ModelChanges.Size | ModelChanges.Font)) != 0)
        {
            _overlayVersion = model.Images.Version;
            _overlay = model.Images.Direct.Count == 0 ? null : _painter.PaintOverlay(model, width, grid.Height * _fonts.CellHeight);
        }
        // No grid yet (sized before nvim drew anything): no cursor to draw.
        _cursor = grid.Width > 0 && grid.Height > 0 ? _painter.PaintCursor(model, IsFocused) : null;
        if ((changes & (ModelChanges.Cursor | ModelChanges.Mode | ModelChanges.Cells)) != 0) RestartBlink();
        if ((changes & ModelChanges.Cursor) != 0) CursorMoved();
        if ((changes & ModelChanges.Mouse) != 0) UpdatePointerCursor();
        _drawStamp = _session!.TakeAppliedInputStamp();
        InvalidateVisual();
    }

    /// <summary>An image finished decoding (on the thread pool): repaint what shows it.</summary>
    private void OnImageReady(Images.ImageKey key) => Dispatcher.UIThread.Post(() =>
    {
        if (_session?.Model is not { } m) return;
        m.Images.MarkDecoded();
        m.MarkPlaceholderRows();
        OnRedrawn(ModelChanges.Images);
    }, DispatcherPriority.Render);

    private void ApplyGuiFont(NeovimModel model)
    {
        var gf = UseGuiFont ? model.GuiFontSet : "";
        if (gf == _activeGuiFont && _fonts is not null && _fonts.Spec == CurrentSpec(model)) return;
        _activeGuiFont = gf;
        RebuildFonts();
    }

    private FontSpec CurrentSpec(NeovimModel? model)
    {
        var gf = UseGuiFont ? model?.GuiFontSet ?? "" : "";
        return FontSpec.ParseGuiFont(gf, _baseFont.Size)?.WithFallbacks(_baseFont) ?? _baseFont;
    }

    private double Scale => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    private void EnsureFonts()
    {
        if (_fonts is null || Math.Abs(_fonts.Scale - Scale) > 0.001) RebuildFonts();
    }

    private void RebuildFonts()
    {
        var spec = CurrentSpec(_session?.Model);
        var lineSpace = _session?.Model.LineSpace ?? 0;
        _fonts = new FontSet(spec, Scale, lineSpace);
        if (_session is not null) _session.Facts.CellPixels = (_fonts.CellWidth, _fonts.CellHeight);
        _painter = new RowPainter(_fonts);
        _rows = new SKPicture?[_rows.Length];
        _overlayVersion = -1;
        _session?.Model.Grid.MarkAllDirty();
        if (_session?.State == SessionState.Running)
        {
            QueueResize();
            Dispatcher.UIThread.Post(() => OnRedrawn(ModelChanges.Cells), DispatcherPriority.Render);
        }
        InvalidateVisual();
    }

    // ---- drawing ----

    public override void Render(DrawingContext context)
    {
        var bg = _session?.Model.DefaultBg ?? 0;
        if (_fonts is null || _rows.Length == 0)
        {
            context.FillRectangle(new SolidColorBrush(Color.FromUInt32(0xFF000000u | (uint)bg)), new Rect(Bounds.Size));
            return;
        }
        var model = _session!.Model;
        var showCursor = _cursor is not null && !model.Busy && (_cursorOn || !IsFocused) && _session.State == SessionState.Running;
        var stamp = _drawStamp;
        _drawStamp = 0;
        var preedit = _preeditPicture;
        context.Custom(new GridDrawOp(new Rect(Bounds.Size), (SKPicture?[])_rows.Clone(), _fonts.CellWidth, _fonts.CellHeight, _fonts.Scale,
            RowPainter.Color(bg), _overlay, preedit ?? (showCursor ? _cursor : null), model.CursorRow, model.CursorCol, stamp, _session.Latency));
    }

    private sealed class GridDrawOp(Rect bounds, SKPicture?[] rows, int cellW, int cellH, double scale, SKColor bg, SKPicture? overlay, SKPicture? cursor, int cursorRow, int cursorCol, long stamp, LatencyStats stats) : ICustomDrawOperation
    {
        private int _drawn;
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            var started = Stopwatch.GetTimestamp();
            if (context.TryGetFeature(typeof(ISkiaSharpApiLeaseFeature)) is not ISkiaSharpApiLeaseFeature feature) return;
            using var lease = feature.Lease();
            var canvas = lease.SkCanvas;
            canvas.Save();
            canvas.ClipRect(new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height));
            canvas.Scale((float)(1 / scale));
            using (var paint = new SKPaint { Color = bg })
                canvas.DrawRect(0, 0, (float)Math.Ceiling(bounds.Width * scale), (float)Math.Ceiling(bounds.Height * scale), paint);
            for (var r = 0; r < rows.Length; r++)
                if (rows[r] is { } pic) canvas.DrawPicture(pic, 0, r * cellH);
            if (overlay is not null) canvas.DrawPicture(overlay);
            if (cursor is not null) canvas.DrawPicture(cursor, cursorCol * cellW, cursorRow * cellH);
            canvas.Restore();
            stats.AddRender(Stopwatch.GetElapsedTime(started));
            if (stamp != 0 && Interlocked.Exchange(ref _drawn, 1) == 0) stats.AddDrawn(Stopwatch.GetElapsedTime(stamp));
        }
    }

    // ---- size ----

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_startPending && e.NewSize.Width > 0 && e.NewSize.Height > 0) { _ = StartNow(); return; }
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 0.5 && _session?.Model is { } m)
        {
            // The right margin is part of each row's picture.
            m.Grid.MarkAllDirty();
            Dispatcher.UIThread.Post(() => OnRedrawn(ModelChanges.Cells), DispatcherPriority.Render);
        }
        QueueResize();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this) is { } top) top.ScalingChanged += OnScalingChanged;
        EnsureFonts();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is { } top) top.ScalingChanged -= OnScalingChanged;
        _blinkTimer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnScalingChanged(object? sender, EventArgs e) => RebuildFonts();

    /// <summary>Sends nvim the grid that fits the control now (after attaching to a session started elsewhere, such as a spare).</summary>
    public void SyncSize() => QueueResize();

    /// <summary>Sends the size once it has stayed the same for 50 ms (a dragged window edge sends many).</summary>
    private void QueueResize()
    {
        _resizeDue = Environment.TickCount64 + 50;
        if (_resizeQueued) return;
        _resizeQueued = true;
        _ = ResizeWhenDue();
    }

    private async Task ResizeWhenDue()
    {
        // Task.Delay rather than a DispatcherTimer: it also runs where timers do not (headless tests).
        while (Environment.TickCount64 < _resizeDue)
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(5, _resizeDue - Environment.TickCount64)));
        _resizeQueued = false;
        SendSize();
    }

    private void SendSize()
    {
        if (_session?.State != SessionState.Running || _session.Api is null) return;
        var size = GridSize;
        if (size == _sentSize && _session.Model.Grid.Width == size.Cols && _session.Model.Grid.Height == size.Rows) return;
        _sentSize = size;
        _session.Api.UiTryResize(size.Cols, size.Rows);
    }

    // ---- cursor blink ----

    private void RestartBlink()
    {
        _cursorOn = true;
        _blinkTimer.Stop();
        var mode = _session?.Model.CurrentMode;
        if (mode is null || mode.BlinkWait <= 0 || mode.BlinkOn <= 0 || mode.BlinkOff <= 0 || !IsFocused) return;
        _blinkPhase = 0;
        _blinkTimer.Interval = TimeSpan.FromMilliseconds(mode.BlinkWait);
        _blinkTimer.Start();
    }

    private void BlinkTick()
    {
        var mode = _session?.Model.CurrentMode;
        if (mode is null || mode.BlinkOn <= 0 || mode.BlinkOff <= 0) { _blinkTimer.Stop(); _cursorOn = true; InvalidateVisual(); return; }
        _cursorOn = _blinkPhase != 1;
        _blinkPhase = _blinkPhase == 1 ? 2 : 1;
        _blinkTimer.Interval = TimeSpan.FromMilliseconds(_cursorOn ? mode.BlinkOn : mode.BlinkOff);
        InvalidateVisual();
    }

    // ---- focus ----

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        _session?.Api?.UiSetFocus(true);
        RepaintCursor();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        _session?.Api?.UiSetFocus(false);
        RepaintCursor();
    }

    private void RepaintCursor()
    {
        if (_session?.Model is { } m && _painter is not null && m.Grid.Width > 0 && m.Grid.Height > 0) _cursor = _painter.PaintCursor(m, IsFocused);
        RestartBlink();
        InvalidateVisual();
    }

    // ---- keys ----

    protected override void OnKeyDown(KeyEventArgs e)
    {
        _swallowText = false;
        if (_session?.State != SessionState.Running) { base.OnKeyDown(e); return; }
        if (HostKeyFilter?.Invoke(e) == true) { base.OnKeyDown(e); return; }
        if (PasteKeys && IsPasteKey(e.Key, e.KeyModifiers, OperatingSystem.IsMacOS()))
        {
            e.Handled = true;
            _ = PasteClipboardAsync();
            RestartBlink();
            return;
        }
        var r = KeyTranslator.Translate(e.Key, e.KeyModifiers, e.KeySymbol, OperatingSystem.IsLinux(),
            OperatingSystem.IsMacOS() ? (MacOptionIsMeta ? KeyTranslator.MacOption.Meta : KeyTranslator.MacOption.Types) : null);
        if (r.Keys is null) { base.OnKeyDown(e); return; }
        e.Handled = true;
        if (r.SwallowText)
        {
            _swallowText = true;
            _swallowUntil = Environment.TickCount64 + 100;
        }
        _session.Input(r.Keys);
        RestartBlink();
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        if (_session?.State != SessionState.Running || string.IsNullOrEmpty(e.Text)) { base.OnTextInput(e); return; }
        e.Handled = true;
        if (_swallowText && Environment.TickCount64 <= _swallowUntil) { _swallowText = false; return; }
        _swallowText = false;
        _session.Input(KeyTranslator.Text(e.Text));
        RestartBlink();
    }

    // ---- mouse ----

    private bool MouseToNvim => MouseEnabled && _session?.State == SessionState.Running && _session.Model.MouseEnabled;

    private void UpdatePointerCursor() => Cursor = new Cursor(MouseToNvim ? StandardCursorType.Ibeam : StandardCursorType.Arrow);

    private (int Row, int Col) CellAt(Point p)
    {
        var (cw, ch) = _fonts?.CellSizeDip ?? (8, 16);
        var g = _session!.Model.Grid;
        return MouseTranslator.Cell(p.X, p.Y, cw, ch, g.Width, g.Height);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        e.Handled = true;
        if (!MouseToNvim) return;
        var point = e.GetCurrentPoint(this);
        var button = MouseTranslator.Button(point.Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.LeftButtonPressed => MouseButton.Left,
            PointerUpdateKind.RightButtonPressed => MouseButton.Right,
            PointerUpdateKind.MiddleButtonPressed => MouseButton.Middle,
            PointerUpdateKind.XButton1Pressed => MouseButton.XButton1,
            PointerUpdateKind.XButton2Pressed => MouseButton.XButton2,
            _ => MouseButton.None,
        });
        if (button is null) return;
        var (row, col) = CellAt(point.Position);
        _mouse.Pressed(row, col);
        _pressedButton = button;
        e.Pointer.Capture(this);
        _session!.Api!.InputMouse(button, "press", MouseTranslator.Modifiers(e.KeyModifiers), 0, row, col);
        _session.MarkInput();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!MouseToNvim || _pressedButton is null) return;
        var point = e.GetCurrentPoint(this);
        var (row, col) = CellAt(point.Position);
        if (!_mouse.DragMoved(row, col)) return;
        _session!.Api!.InputMouse(_pressedButton, "drag", MouseTranslator.Modifiers(e.KeyModifiers), 0, row, col);
        _session.MarkInput();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        var button = _pressedButton;
        _pressedButton = null;
        e.Pointer.Capture(null);
        if (!MouseToNvim || button is null) return;
        e.Handled = true;
        var (row, col) = CellAt(e.GetPosition(this));
        _session!.Api!.InputMouse(button, "release", MouseTranslator.Modifiers(e.KeyModifiers), 0, row, col);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!MouseToNvim) return;
        e.Handled = true;
        var (dir, count) = _mouse.Wheel(e.Delta.X, e.Delta.Y);
        if (count == 0) return;
        var (row, col) = CellAt(e.GetPosition(this));
        var mods = MouseTranslator.Modifiers(e.KeyModifiers);
        for (var i = 0; i < Math.Min(count, 20); i++) _session!.Api!.InputMouse("wheel", dir, mods, 0, row, col);
        _session!.MarkInput();
    }

    /// <summary>Draws the view into a bitmap (for tests and checks): the frame as the screen would show it.</summary>
    public SKBitmap Snapshot()
    {
        var scale = _fonts?.Scale ?? 1;
        var w = Math.Max(1, (int)Math.Ceiling(Bounds.Width * scale));
        var h = Math.Max(1, (int)Math.Ceiling(Bounds.Height * scale));
        var bmp = new SKBitmap(w, h);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(RowPainter.Color(_session?.Model.DefaultBg ?? 0));
        if (_fonts is null) return bmp;
        for (var r = 0; r < _rows.Length; r++)
            if (_rows[r] is { } pic) canvas.DrawPicture(pic, 0, r * _fonts.CellHeight);
        if (_overlay is not null) canvas.DrawPicture(_overlay);
        if (_cursor is not null && _session is { } s) canvas.DrawPicture(_cursor, s.Model.CursorCol * _fonts.CellWidth, s.Model.CursorRow * _fonts.CellHeight);
        return bmp;
    }
}
