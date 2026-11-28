using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avamux.Core.Media;
using Avamux.Core.Workloads;
using Avamux.Plugins;
using SkiaSharp;
using Path = System.IO.Path;

namespace Avamux.Views;

/// <summary>
/// The picture editor: a picture with a mask painted over it (brush, eraser, box, lasso, or found by words), what to
/// change, and the Edit preset to change it with; each edit is a new version (undo and redo go between them), with
/// the candidates of the last one to choose from. Pictures can also be made larger, cropped, turned and flipped. All of
/// it runs on the user's own models (the media engine's Edit mode).
/// </summary>
public sealed class ImageEditor : AppWindow
{
    private enum Tool { Brush, Eraser, Box, Lasso, Pan, Crop }

    /// <summary>A picture sent to a chat: the chat's id, the picture's path (the chat's page attaches it).</summary>
    public static event Action<string, string>? SentToChat;
    /// <summary>For tests: told of each editor as it opens.</summary>
    internal static event Action<ImageEditor>? Opening;

    private readonly string? _chatId;
    private readonly string _session;
    private readonly string? _openedFrom;
    private readonly List<string> _versions = [];
    private int _at = -1;
    private List<string> _candidates = [];
    private Mask _mask = new(1, 1);
    private readonly List<byte[]> _maskUndo = [], _maskRedo = [];
    private (int L, int T, int R, int B) _expand;
    private SKRectI? _crop;
    private readonly List<string> _references = [];
    private MediaPreset _preset;
    private string _operation = EditOperations.Auto;
    private CancellationTokenSource? _running;
    private Tool _tool = Tool.Brush;
    private double _brush = 40;

    // The view: the picture and its mask, scaled and moved about inside the viewport.
    private readonly Canvas _viewport = new() { ClipToBounds = true, Background = Brushes.Transparent, Focusable = true };
    private readonly Canvas _stage = new();
    private readonly Image _picture = new() { Stretch = Stretch.None };
    private readonly Image _overlay = new() { Stretch = Stretch.None, IsHitTestVisible = false };
    private readonly Rectangle _frame = new() { Stroke = Brushes.White, StrokeThickness = 1.5, StrokeDashArray = [4, 3], IsHitTestVisible = false, IsVisible = false };
    private readonly Rectangle _marquee = new() { Stroke = Brushes.White, StrokeThickness = 1.5, StrokeDashArray = [3, 3], IsHitTestVisible = false, IsVisible = false };
    private readonly Polyline _lasso = new() { Stroke = Brushes.White, StrokeThickness = 1.5, IsHitTestVisible = false };
    private readonly Canvas _found = new() { IsHitTestVisible = false };
    private readonly Ellipse _cursor = new() { Stroke = Brushes.White, StrokeThickness = 1, IsHitTestVisible = false, IsVisible = false };
    private WriteableBitmap? _overlayBitmap;
    private double _scale = 1, _ox, _oy;
    private bool _fitted = true;
    private Point? _dragFrom;
    private Point _panFrom;
    private (double X, double Y)? _lastPaint;
    private readonly List<Point> _lassoPoints = [];
    private bool _spaceHeld, _panning, _showingBefore;

    // The panel.
    private readonly TextBox _prompt = new()
    {
        AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 86, FontSize = 13,
        PlaceholderText = "What to change: “give him a red jacket”, “remove the horse”, “make it night” …",
    };
    private readonly ComboBox _op = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _model = new() { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _modelText = new() { FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _modelStyle = new() { FontSize = 11, Foreground = Ui.Dim, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _hint = new() { FontSize = 11.5, Foreground = Ui.Dim, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _left = Side(), _top = Side(), _right = Side(), _bottom = Side();
    private readonly Slider _strength = new() { Minimum = 0, Maximum = 1, Value = 0.92, SmallChange = 0.05, LargeChange = 0.1, TickFrequency = 0.05, IsSnapToTickEnabled = true };
    private readonly TextBlock _strengthText = new() { FontSize = 12, Width = 36, VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _strengthOwn = new() { Content = "Set it", FontSize = 12 };
    private readonly ComboBox _count = Choices("1", "2", "3", "4");
    private readonly ComboBox _focus = Choices("auto", "masked", "whole");
    private readonly TextBox _seed = Small("-1"), _steps = Small(""), _cfg = Small(""), _grow = Small("8"), _feather = Small("");
    private readonly TextBox _negative = new() { FontSize = 12, PlaceholderText = "What it should not have" };
    private readonly TextBox _loras = new() { FontSize = 12, PlaceholderText = "name:0.8, other:1" };
    private readonly ComboBox _finder = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly WrapPanel _refs = new();
    private readonly Button _run = new() { Content = "Change it  (Ctrl+Enter)", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, MinHeight = 32 };
    private readonly TextBlock _status = new() { FontSize = 12, Foreground = Ui.Dim, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _zoomText = new() { FontSize = 12, Width = 46, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Slider _brushSize = new() { Minimum = 4, Maximum = 300, Value = 40, Width = 90, VerticalAlignment = VerticalAlignment.Center };
    private readonly Dictionary<Tool, ToggleButton> _toolButtons = [];
    private readonly StackPanel _versionStrip = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly StackPanel _candidateStrip = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly Border _candidateRow;
    private readonly TextBlock _sizeText = new() { FontSize = 11.5, Foreground = Ui.Dim, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _applyCrop;
    private readonly Button _sendToChat;

    private static TextBox Side() => new() { Text = "0", FontSize = 12, Width = 80 };
    private static int Px(TextBox box) => int.TryParse(box.Text, out var v) ? Math.Clamp(v, 0, 8192) : 0;
    private static TextBox Small(string text) => new() { Text = text, FontSize = 12, Width = 70 };
    private static ComboBox Choices(params string[] items)
    {
        var c = new ComboBox { MinWidth = 90 };
        foreach (var i in items) c.Items.Add(i);
        c.SelectedIndex = 0;
        return c;
    }

    /// <summary>Opens a picture in a new editor; <paramref name="chatId"/>: the chat it came from (Send to the chat).</summary>
    public static ImageEditor Open(string path, string? chatId = null, Window? owner = null)
    {
        var editor = new ImageEditor(path, chatId);
        Opening?.Invoke(editor);
        if (owner is not null) editor.Show(owner); else editor.Show();
        return editor;
    }

    private ImageEditor(string path, string? chatId)
    {
        _chatId = chatId;
        _openedFrom = path;
        _session = Path.Combine(App.Services.Paths.DataDir, "ai", "edits", $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}");
        Directory.CreateDirectory(_session);
        _preset = App.Services.Media.GetPreset(MediaModes.Edit);
        Title = "Edit: " + Path.GetFileName(path);
        Icon = AppIcon.Window;
        Width = 1280;
        Height = 860;
        MinWidth = 900;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        // ---- the view ----
        RenderOptions.SetBitmapInterpolationMode(_picture, BitmapInterpolationMode.HighQuality);
        _stage.Children.Add(_picture);
        _stage.Children.Add(_overlay);
        _stage.Children.Add(_found);
        _stage.Children.Add(_frame);
        _stage.Children.Add(_marquee);
        _stage.Children.Add(_lasso);
        _stage.RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Absolute);
        _viewport.Children.Add(_stage);
        _viewport.Children.Add(_cursor);
        _viewport.SizeChanged += (_, _) => { if (_fitted) Fit(); else ApplyView(); };
        _viewport.PointerPressed += OnPressed;
        _viewport.PointerMoved += OnMoved;
        _viewport.PointerReleased += OnReleased;
        _viewport.PointerExited += (_, _) => _cursor.IsVisible = false;
        _viewport.PointerWheelChanged += OnWheel;
        var checker = new Border { Background = Ui.Tk("bgDeep"), Child = _viewport };

        // ---- the toolbar ----
        Control ToolButton(Tool tool, string text, string tip)
        {
            var b = new ToggleButton { Content = text, FontSize = 12, Padding = new Thickness(10, 4), Margin = new Thickness(0, 0, 2, 0) };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => SetTool(tool);
            _toolButtons[tool] = b;
            return b;
        }
        _brushSize.ValueChanged += (_, _) => _brush = _brushSize.Value;
        _applyCrop = Ui.TextButton("Crop to it", ApplyCrop, "Crop the picture to the box drawn (Enter)");
        _applyCrop.IsVisible = false;
        var undo = Ui.IconButton(Icons.Undo, "Undo (Ctrl+Z): the last stroke of the mask, else the last version", Undo);
        var redo = Ui.IconButton(Icons.Redo, "Redo (Ctrl+Shift+Z)", Redo);
        var before = new Button { Content = "Before", FontSize = 12, Padding = new Thickness(10, 4) };
        ToolTip.SetTip(before, "Hold to see the version before this one (or hold \\)");
        before.AddHandler(PointerPressedEvent, (_, _) => ShowBefore(true), Avalonia.Interactivity.RoutingStrategies.Tunnel);
        before.AddHandler(PointerReleasedEvent, (_, _) => ShowBefore(false), Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _sendToChat = Ui.TextButton("Send to the chat", SendToChat, "Attach this version to the chat it came from");
        _sendToChat.IsVisible = chatId is not null;
        var toolbar = new Border
        {
            BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(10, 6), Background = Ui.Tk("bgSide"),
            Child = new DockPanel
            {
                Children =
                {
                    Ui.Row(4,
                        _sendToChat,
                        Ui.IconButton(Icons.ContentCopy, "Copy the picture", () => _ = CopyAsync()),
                        Ui.IconButton(Icons.FolderOpen, "Show the edits' folder", () => Avamux.Core.Shell.ShowInFolder(Current ?? _session)),
                        Ui.TextButton("Save as…", () => _ = SaveAsAsync(), "Save this version somewhere (Ctrl+S)")).Dock(Dock.Right),
                    new WrapPanel { Children = {
                        Ui.TextButton("Open…", () => _ = OpenAsync(), "Edit another picture"),
                        Ui.TextButton("Paste", () => _ = PasteAsync(), "Edit the picture on the clipboard (Ctrl+V)"),
                        Gap(),
                        undo, redo, before,
                        Gap(),
                        ToolButton(Tool.Brush, "Brush", "Paint what to change (B); right button or Alt erases; [ and ] change the size"),
                        ToolButton(Tool.Eraser, "Eraser", "Take paint away (E)"),
                        ToolButton(Tool.Box, "Box", "Drag a box to mark (R); with Alt, to unmark"),
                        ToolButton(Tool.Lasso, "Lasso", "Draw round what to mark (L); with Alt, to unmark"),
                        ToolButton(Tool.Pan, "Move", "Drag the picture about (H, or hold Space)"),
                        ToolButton(Tool.Crop, "Crop", "Drag a box to crop to (C), then Crop to it"),
                        _applyCrop,
                        TurnButton(),
                        new TextBlock { Text = "Size", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 4, 0) }, _brushSize,
                        Gap(),
                        Ui.IconButton(Icons.MinusCircle, "Zoom out (-)", () => ZoomBy(1 / 1.25)), _zoomText, Ui.IconButton(Icons.PlusCircle, "Zoom in (+)", () => ZoomBy(1.25)),
                        Ui.TextButton("Fit", Fit, "Fit the picture in the window (F)"), Ui.TextButton("1:1", () => ZoomTo(1), "Pixel for pixel (0)") } },
                },
            },
        };

        // ---- the mask ----
        var findBox = new TextBox { PlaceholderText = "the horse, his shirt …", FontSize = 12.5, Width = 220 };
        var findFlyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        var findGo = Ui.TextButton("Find", () => { findFlyout.Hide(); _ = FindAsync(findBox.Text ?? ""); });
        findBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; findFlyout.Hide(); _ = FindAsync(findBox.Text ?? ""); } };
        findFlyout.Content = Ui.Column(6, new TextBlock { Text = "Mark what a vision model finds:", FontSize = 12 }, Ui.Row(6, findBox, findGo));
        var find = Ui.TextButton("Find…", () => { }, "Mark something by its name: a vision model finds it (Finds with, below)");
        find.Flyout = findFlyout;
        findFlyout.Opened += (_, _) => findBox.Focus();
        var maskRow = new WrapPanel
        {
            Children =
            {
                find,
                Ui.TextButton("Invert", () => MaskChange(m => m.Invert()), "Mark what is not marked, and not what is (I)"),
                Ui.TextButton("Grow", () => MaskChange(m => m.Grow(Math.Max(2, Math.Min(_mask.Width, _mask.Height) / 100))), "Grow the mask a little"),
                Ui.TextButton("Shrink", () => MaskChange(m => m.Grow(-Math.Max(2, Math.Min(_mask.Width, _mask.Height) / 100))), "Shrink the mask a little"),
                Ui.TextButton("Clear", () => MaskChange(m => new Mask(m.Width, m.Height)), "Unmark everything (Delete)"),
                Ui.TextButton("All", () => MaskChange(m => new Mask(m.Width, m.Height, Enumerable.Repeat((byte)255, m.Width * m.Height).ToArray())), "Mark the whole picture"),
            },
        };

        // ---- larger ----
        foreach (var n in new[] { _left, _top, _right, _bottom }) n.TextChanged += (_, _) => { if (!_syncing) SetExpand((Px(_left), Px(_top), Px(_right), Px(_bottom)), fromBoxes: true); };
        var shapes = new WrapPanel();
        foreach (var shape in new[] { "1:1", "4:3", "3:2", "16:9", "9:16", "1.5x", "2x" })
            shapes.Children.Add(Ui.TextButton(shape, () => ExpandTo(shape), shape.EndsWith('x') ? $"{shape} the size, grown out from the middle" : $"Grow out to {shape}"));
        shapes.Children.Add(Ui.TextButton("+256", () => SetExpand((_expand.L + 256, _expand.T + 256, _expand.R + 256, _expand.B + 256)), "256 px more all round"));
        shapes.Children.Add(Ui.TextButton("None", () => SetExpand((0, 0, 0, 0)), "Not larger"));
        var sides = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto"), Margin = new Thickness(0, 4, 0, 0) };
        void SideAt(string label, TextBox box, int row, int col)
        {
            sides.Children.Add(new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 6, 2) }.At(row, col));
            sides.Children.Add(Ui.Apply(box, b => b.Margin = new Thickness(0, 2, 10, 2)).At(row, col + 1));
        }
        SideAt("Left", _left, 0, 0); SideAt("Right", _right, 0, 2); SideAt("Top", _top, 1, 0); SideAt("Bottom", _bottom, 1, 2);

        // ---- what to change, and with what ----
        foreach (var op in EditOperations.All) _op.Items.Add(new ComboBoxItem { Content = EditOperations.Label(op), Tag = op });
        _op.SelectedIndex = 0;
        _op.SelectionChanged += (_, _) => { _operation = (_op.SelectedItem as ComboBoxItem)?.Tag as string ?? EditOperations.Auto; RefreshHint(); };
        _model.Content = new StackPanel { Children = { _modelText, _modelStyle } };
        _model.Click += (_, _) => _ = ChooseModelAsync();
        _strength.ValueChanged += (_, _) => { _strengthText.Text = $"{_strength.Value:0.00}"; _strengthOwn.IsChecked = true; };
        _strengthText.Text = $"{_strength.Value:0.00}";
        _strengthOwn.IsChecked = false;
        _finder.Items.Add(new ComboBoxItem { Content = "The best one", Tag = "" });
        foreach (var p in App.Services.Workloads.ProfilesFor(WorkloadCapabilities.Vision)) _finder.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p.Id });
        _finder.SelectedIndex = 0;
        _prompt.TextChanged += (_, _) => RefreshHint();
        _run.Classes.Add("accent");
        _run.Click += (_, _) => { if (_running is null) _ = RunAsync(); else _running.Cancel(); };
        _prompt.KeyDown += (_, e) => { if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control)) { e.Handled = true; if (_running is null) _ = RunAsync(); } };

        var more = new Expander
        {
            Header = new TextBlock { Text = "More settings", FontSize = 12.5 }, HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8),
            Content = Ui.Column(8,
                Labelled("Change", Ui.Row(6, Ui.Apply(_strength, s => s.Width = 150), _strengthText, _strengthOwn), "How much to change when repainting or redrawing (0 to 1); unset, avamux picks for the operation. Inpainting models always repaint fully."),
                Ui.Row(12, Labelled("Pictures", _count, "How many to choose from"), Labelled("Work on", _focus, "masked: only the marked area, at the model's own size; whole: all of it")),
                Ui.Row(12, Labelled("Steps", _steps), Labelled("Guidance", _cfg), Labelled("Seed", _seed)),
                Ui.Row(12, Labelled("Grow mask", _grow, "Pixels"), Labelled("Soft edge", _feather, "Pixels; empty: by the picture's size")),
                Labelled("Leave out", _negative),
                Labelled("LoRAs", _loras, "LoRAs the server has, with weights"),
                Labelled("Finds with", _finder, "The vision model Find asks")),
        };
        var references = Ui.Column(4,
            Ui.Row(6, new TextBlock { Text = "More pictures", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center },
                Ui.TextButton("Add…", () => _ = AddReferenceAsync(), "Pictures for models that take several (Qwen-Image-Edit 2509/2511, FLUX.2): “the jacket from picture 2”")),
            _refs);

        var panel = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Margin = new Thickness(14, 12, 18, 12), Spacing = 12,
                Children =
                {
                    Section("What to change", _prompt, _hint),
                    Section("How", _op),
                    Section("With", _model),
                    Section("Mask", maskRow, new TextBlock { Text = "Paint over what to change, or Find it by name. Nothing marked: the whole picture is the model's.", FontSize = 11.5, Foreground = Ui.Dim, TextWrapping = TextWrapping.Wrap }),
                    Section("Make it larger", shapes, sides),
                    references,
                    more,
                },
            },
        };
        var panelFooter = new Border
        {
            BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(14, 10, 14, 12),
            Child = new StackPanel { Spacing = 8, Children = { _run, new ScrollViewer { MaxHeight = 120, Content = _status } } },
        };

        // ---- versions and candidates ----
        _candidateRow = new Border
        {
            IsVisible = false, Padding = new Thickness(10, 6), BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 1, 0, 0),
            Child = new DockPanel { Children = { new TextBlock { Text = "Choose", FontSize = 12, Foreground = Ui.Dim, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) }.Dock(Dock.Left), _candidateStrip } },
        };
        var versions = new Border
        {
            Padding = new Thickness(10, 6), BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 1, 0, 0), Background = Ui.Tk("bgSide"),
            Child = new DockPanel
            {
                Children =
                {
                    _sizeText.Dock(Dock.Right),
                    new TextBlock { Text = "Versions", FontSize = 12, Foreground = Ui.Dim, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) }.Dock(Dock.Left),
                    new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _versionStrip },
                },
            },
        };

        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,360") };
        columns.Children.Add(new DockPanel { Children = { versions.Dock(Dock.Bottom), _candidateRow.Dock(Dock.Bottom), checker } }.At(0, 0));
        columns.Children.Add(new Border
        {
            BorderBrush = Ui.Line, BorderThickness = new Thickness(1, 0, 0, 0), Background = Ui.Tk("panel"),
            Child = new DockPanel { Children = { panelFooter.Dock(Dock.Bottom), panel } },
        }.At(0, 1));
        Body = new DockPanel { Children = { toolbar.Dock(Dock.Top), columns } };

        KeyDown += OnKey;
        KeyUp += (_, e) =>
        {
            if (e.Key == Key.Space && _spaceHeld) { _spaceHeld = false; e.Handled = true; }
            if (e.Key == Key.OemBackslash || e.Key == Key.Oem5) ShowBefore(false);
        };
        Closed += (_, _) => _running?.Cancel();

        SetTool(Tool.Brush);
        RefreshModel();
        Start(path);
    }

    private Control TurnButton()
    {
        var b = new Button { Content = "Turn ▾", FontSize = 12, Padding = new Thickness(10, 4) };
        ToolTip.SetTip(b, "Turn or flip the picture (a new version)");
        var menu = new MenuFlyout();
        menu.Items.Add(Ui.Item("Turn Left", () => Turn(false)));
        menu.Items.Add(Ui.Item("Turn Right", () => Turn(true)));
        menu.Items.Add(Ui.Item("Flip Left to Right", Flip));
        menu.Items.Add(Ui.Item("Flip Upside Down", () => LocalChange("flipped upside down", x => ImageOps.Orient(x, SKEncodedOrigin.BottomLeft))));
        b.Flyout = menu;
        return b;
    }

    private static Control Gap() => new Border { Width = 1, Height = 20, Background = Ui.Line, Margin = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center };

    private static Control Section(string title, params Control[] children)
    {
        var s = new StackPanel { Spacing = 6 };
        s.Children.Add(new TextBlock { Text = title, FontSize = 12.5, FontWeight = FontWeight.SemiBold });
        foreach (var c in children) s.Children.Add(c);
        return s;
    }

    private static Control Labelled(string label, Control control, string? tip = null)
    {
        var t = new TextBlock { Text = label, FontSize = 11.5, Foreground = Ui.Dim };
        if (tip is not null) { ToolTip.SetTip(t, tip); ToolTip.SetTip(control, tip); }
        return new StackPanel { Spacing = 2, Children = { t, control } };
    }

    // ---- versions ----

    /// <summary>The version shown (a file in the edits' folder).</summary>
    internal string? Current => _at >= 0 && _at < _versions.Count ? _versions[_at] : null;
    internal IReadOnlyList<string> Versions => _versions;
    internal IReadOnlyList<string> Candidates => _candidates;
    internal Mask MaskNow => _mask;
    internal string Status => _status.Text ?? "";
    internal bool Running => _running is not null;

    /// <summary>A new picture to edit: copied upright into the edits' folder as the first version.</summary>
    private void Start(string path)
    {
        try
        {
            using var b = ImageOps.Load(path);
            var first = Path.Combine(_session, "v0.png");
            ImageOps.SavePng(b, first);
            _versions.Clear();
            _versions.Add(first);
            _at = 0;
            _candidates = [];
            ShowVersion(first, newSize: true);
        }
        catch (Exception ex) { _status.Text = "Could not open the picture: " + ex.Message; }
    }

    private void AddVersion(string path, bool keepMask = false)
    {
        if (_at < _versions.Count - 1) _versions.RemoveRange(_at + 1, _versions.Count - _at - 1);
        _versions.Add(path);
        _at = _versions.Count - 1;
        ShowVersion(path, newSize: !keepMask);
    }

    private void ShowVersion(string path, bool newSize)
    {
        Bitmap bitmap;
        try { bitmap = new Bitmap(path); }
        catch (Exception ex) { _status.Text = "Could not show the picture: " + ex.Message; return; }
        var old = _picture.Source as Bitmap;
        _picture.Source = bitmap;
        old?.Dispose();
        var (w, h) = (bitmap.PixelSize.Width, bitmap.PixelSize.Height);
        _picture.Width = w; _picture.Height = h;
        _overlay.Width = w; _overlay.Height = h;
        if (newSize || _mask.Width != w || _mask.Height != h)
        {
            _mask = new Mask(w, h);
            _maskUndo.Clear(); _maskRedo.Clear();
            _overlayBitmap = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Premul);
            _overlay.Source = _overlayBitmap;
            _expand = (0, 0, 0, 0);
            SyncSides();
            _crop = null;
            _marquee.IsVisible = false;
            _applyCrop.IsVisible = false;
            _found.Children.Clear();
            Fit();
        }
        Paint(null);
        RefreshExpandFrame();
        RefreshStrips();
        _sizeText.Text = $"{w} × {h}";
    }

    private void Undo()
    {
        if (_maskUndo.Count > 0) { _maskRedo.Add((byte[])_mask.Data.Clone()); _mask = new Mask(_mask.Width, _mask.Height, Pop(_maskUndo)); Paint(null); return; }
        if (_at > 0) { _at--; _candidates = []; ShowVersion(_versions[_at], newSize: true); }
    }

    private void Redo()
    {
        if (_maskRedo.Count > 0) { _maskUndo.Add((byte[])_mask.Data.Clone()); _mask = new Mask(_mask.Width, _mask.Height, Pop(_maskRedo)); Paint(null); return; }
        if (_at < _versions.Count - 1) { _at++; _candidates = []; ShowVersion(_versions[_at], newSize: true); }
    }

    private static byte[] Pop(List<byte[]> stack) { var x = stack[^1]; stack.RemoveAt(stack.Count - 1); return x; }

    private void ShowBefore(bool on)
    {
        if (on == _showingBefore || _at <= 0) return;
        _showingBefore = on;
        try { _picture.Source = new Bitmap(_versions[on ? _at - 1 : _at]); } catch (Exception) { }
        _overlay.IsVisible = !on;
    }

    private void RefreshStrips()
    {
        _versionStrip.Children.Clear();
        for (var i = 0; i < _versions.Count; i++)
        {
            var at = i;
            _versionStrip.Children.Add(Thumb(_versions[i], i == 0 ? "Original" : $"{i}", i == _at, () => { _at = at; _candidates = []; ShowVersion(_versions[at], newSize: true); }));
        }
        _candidateStrip.Children.Clear();
        _candidateRow.IsVisible = _candidates.Count > 1;
        foreach (var c in _candidates)
        {
            var path = c;
            _candidateStrip.Children.Add(Thumb(path, "", Current == path, () =>
            {
                // Another of the last edit's pictures, in place of the one kept.
                if (Current is null || Current == path) return;
                _versions[_at] = path;
                ShowVersion(path, newSize: false);
            }));
        }
    }

    private static Control Thumb(string path, string label, bool selected, Action pick)
    {
        Bitmap? b = null;
        try { using var s = File.OpenRead(path); b = Bitmap.DecodeToHeight(s, 112); } catch (Exception) { }
        var button = new Button
        {
            Padding = new Thickness(2), Background = Brushes.Transparent, BorderThickness = new Thickness(2),
            BorderBrush = selected ? Ui.Tk("accent") : Brushes.Transparent,
            Content = new StackPanel { Children = { new Image { Source = b, Height = 56, Stretch = Stretch.Uniform }, new TextBlock { Text = label, FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Center, Foreground = Ui.Dim, IsVisible = label.Length > 0 } } },
        };
        ToolTip.SetTip(button, Path.GetFileName(path));
        button.Click += (_, _) => pick();
        return button;
    }

    // ---- the view: zoom and pan ----

    private (double W, double H) Extent => (_mask.Width + _expand.L + _expand.R, _mask.Height + _expand.T + _expand.B);

    private void Fit()
    {
        _fitted = true;
        var (w, h) = Extent;
        var vw = Math.Max(50, _viewport.Bounds.Width - 30);
        var vh = Math.Max(50, _viewport.Bounds.Height - 30);
        if (_viewport.Bounds.Width <= 0) { vw = 860; vh = 620; }
        _scale = Math.Min(vw / w, vh / h);
        _ox = (Math.Max(_viewport.Bounds.Width, vw + 30) - w * _scale) / 2 + _expand.L * _scale;
        _oy = (Math.Max(_viewport.Bounds.Height, vh + 30) - h * _scale) / 2 + _expand.T * _scale;
        ApplyView();
    }

    private void ZoomTo(double scale, Point? around = null)
    {
        var p = around ?? new Point(_viewport.Bounds.Width / 2, _viewport.Bounds.Height / 2);
        var (ix, iy) = ToImage(p);
        _scale = Math.Clamp(scale, 0.02, 32);
        _ox = p.X - ix * _scale;
        _oy = p.Y - iy * _scale;
        _fitted = false;
        ApplyView();
    }

    private void ZoomBy(double factor, Point? around = null) => ZoomTo(_scale * factor, around);

    private void ApplyView()
    {
        _stage.RenderTransform = new MatrixTransform(new Matrix(_scale, 0, 0, _scale, _ox, _oy));
        _zoomText.Text = $"{_scale * 100:0}%";
        RenderOptions.SetBitmapInterpolationMode(_picture, _scale >= 2 ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality);
        var thin = 1.5 / _scale;
        _frame.StrokeThickness = thin; _marquee.StrokeThickness = thin; _lasso.StrokeThickness = thin;
        foreach (var r in _found.Children.OfType<Rectangle>()) r.StrokeThickness = 2 / _scale;
    }

    private (double X, double Y) ToImage(Point p) => ((p.X - _ox) / _scale, (p.Y - _oy) / _scale);

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        e.Handled = true;
        ZoomBy(e.Delta.Y > 0 ? 1.15 : 1 / 1.15, e.GetPosition(_viewport));
    }

    // ---- tools ----

    private void SetTool(Tool tool)
    {
        _tool = tool;
        foreach (var (t, b) in _toolButtons) b.IsChecked = t == tool;
        _viewport.Cursor = new Cursor(tool switch { Tool.Pan => StandardCursorType.Hand, Tool.Box or Tool.Crop or Tool.Lasso => StandardCursorType.Cross, _ => StandardCursorType.None });
        _cursor.IsVisible = false;
        if (tool != Tool.Crop) { _crop = null; _marquee.IsVisible = false; _applyCrop.IsVisible = false; }
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        _viewport.Focus();
        var point = e.GetCurrentPoint(_viewport);
        var pos = point.Position;
        if (point.Properties.IsMiddleButtonPressed || _spaceHeld || _tool == Tool.Pan)
        {
            _panning = true; _panFrom = pos; e.Pointer.Capture(_viewport); e.Handled = true; return;
        }
        if (_showingBefore) return;
        var erase = point.Properties.IsRightButtonPressed || e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        e.Pointer.Capture(_viewport);
        e.Handled = true;
        switch (_tool)
        {
            case Tool.Brush or Tool.Eraser:
                BeginStroke();
                _lastPaint = ToImage(pos);
                Stamp(_lastPaint.Value, _tool == Tool.Eraser || erase);
                break;
            case Tool.Box or Tool.Crop:
                _dragFrom = pos;
                break;
            case Tool.Lasso:
                _lassoPoints.Clear();
                var (x, y) = ToImage(pos);
                _lassoPoints.Add(new Point(x, y));
                _lasso.Points = [.. _lassoPoints];
                break;
        }
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        var point = e.GetCurrentPoint(_viewport);
        var pos = point.Position;
        if (_panning)
        {
            _ox += pos.X - _panFrom.X; _oy += pos.Y - _panFrom.Y; _panFrom = pos; _fitted = false;
            ApplyView();
            return;
        }
        var brushing = _tool is Tool.Brush or Tool.Eraser && !_spaceHeld;
        _cursor.IsVisible = brushing;
        if (brushing)
        {
            _cursor.Width = _cursor.Height = _brush;
            Canvas.SetLeft(_cursor, pos.X - _brush / 2);
            Canvas.SetTop(_cursor, pos.Y - _brush / 2);
        }
        if (!point.Properties.IsLeftButtonPressed && !point.Properties.IsRightButtonPressed) return;
        var erase = point.Properties.IsRightButtonPressed || e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        switch (_tool)
        {
            case Tool.Brush or Tool.Eraser when _lastPaint is { } last:
                var to = ToImage(pos);
                var r = _brush / 2 / _scale;
                var dist = Math.Sqrt(Math.Pow(to.X - last.X, 2) + Math.Pow(to.Y - last.Y, 2));
                var steps = Math.Max(1, (int)(dist / Math.Max(1, r / 3)));
                for (var i = 1; i <= steps; i++) Stamp((last.X + (to.X - last.X) * i / steps, last.Y + (to.Y - last.Y) * i / steps), _tool == Tool.Eraser || erase);
                _lastPaint = to;
                break;
            case Tool.Box or Tool.Crop when _dragFrom is { } from:
                var a = ToImage(from); var b = ToImage(pos);
                _marquee.IsVisible = true;
                Canvas.SetLeft(_marquee, Math.Min(a.X, b.X)); Canvas.SetTop(_marquee, Math.Min(a.Y, b.Y));
                _marquee.Width = Math.Abs(b.X - a.X); _marquee.Height = Math.Abs(b.Y - a.Y);
                break;
            case Tool.Lasso when _lassoPoints.Count > 0:
                var (x, y) = ToImage(pos);
                _lassoPoints.Add(new Point(x, y));
                _lasso.Points = [.. _lassoPoints];
                break;
        }
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        e.Pointer.Capture(null);
        if (_panning) { _panning = false; return; }
        Dispatcher.UIThread.Post(RefreshHint);
        var erase = e.InitialPressMouseButton == MouseButton.Right || e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        switch (_tool)
        {
            case Tool.Brush or Tool.Eraser:
                _lastPaint = null;
                break;
            case Tool.Box when _dragFrom is { } from:
                _dragFrom = null;
                _marquee.IsVisible = false;
                var rect = ImageRect(from, e.GetPosition(_viewport));
                if (rect.Width > 1 && rect.Height > 1) { BeginStroke(); FillBox(rect, erase); }
                break;
            case Tool.Crop when _dragFrom is { } from:
                _dragFrom = null;
                var crop = ImageRect(from, e.GetPosition(_viewport));
                _crop = crop.Width > 4 && crop.Height > 4 ? crop : null;
                _marquee.IsVisible = _applyCrop.IsVisible = _crop is not null;
                break;
            case Tool.Lasso when _lassoPoints.Count > 2:
                BeginStroke();
                FillPolygon(_lassoPoints, erase);
                _lassoPoints.Clear();
                _lasso.Points = [];
                break;
        }
    }

    private SKRectI ImageRect(Point a, Point b)
    {
        var (ax, ay) = ToImage(a); var (bx, by) = ToImage(b);
        var r = new SKRectI((int)Math.Floor(Math.Min(ax, bx)), (int)Math.Floor(Math.Min(ay, by)), (int)Math.Ceiling(Math.Max(ax, bx)), (int)Math.Ceiling(Math.Max(ay, by)));
        return SKRectI.Intersect(r, new SKRectI(0, 0, _mask.Width, _mask.Height));
    }

    // ---- the mask ----

    private void BeginStroke()
    {
        _maskUndo.Add((byte[])_mask.Data.Clone());
        if (_maskUndo.Count > 30) _maskUndo.RemoveAt(0);
        _maskRedo.Clear();
        _found.Children.Clear();
    }

    private void Stamp((double X, double Y) at, bool erase)
    {
        var r = _brush / 2 / _scale;
        int x0 = (int)Math.Floor(at.X - r), x1 = (int)Math.Ceiling(at.X + r), y0 = (int)Math.Floor(at.Y - r), y1 = (int)Math.Ceiling(at.Y + r);
        var dirty = SKRectI.Intersect(new SKRectI(x0, y0, x1 + 1, y1 + 1), new SKRectI(0, 0, _mask.Width, _mask.Height));
        if (dirty.IsEmpty) return;
        var value = erase ? (byte)0 : (byte)255;
        for (var y = dirty.Top; y < dirty.Bottom; y++)
            for (var x = dirty.Left; x < dirty.Right; x++)
            {
                double dx = x + 0.5 - at.X, dy = y + 0.5 - at.Y;
                if (dx * dx + dy * dy <= r * r) _mask.Data[y * _mask.Width + x] = value;
            }
        Paint(dirty);
    }

    internal void FillBox(SKRectI rect, bool erase = false)
    {
        var r = SKRectI.Intersect(rect, new SKRectI(0, 0, _mask.Width, _mask.Height));
        for (var y = r.Top; y < r.Bottom; y++) Array.Fill(_mask.Data, erase ? (byte)0 : (byte)255, y * _mask.Width + r.Left, r.Width);
        Paint(r);
    }

    /// <summary>Fills the inside of a drawn outline (even-odd, row by row).</summary>
    private void FillPolygon(IReadOnlyList<Point> points, bool erase)
    {
        var minY = Math.Max(0, (int)Math.Floor(points.Min(p => p.Y)));
        var maxY = Math.Min(_mask.Height - 1, (int)Math.Ceiling(points.Max(p => p.Y)));
        var xs = new List<double>();
        for (var y = minY; y <= maxY; y++)
        {
            var sy = y + 0.5;
            xs.Clear();
            for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
            {
                var (a, b) = (points[i], points[j]);
                if (a.Y <= sy && b.Y > sy || b.Y <= sy && a.Y > sy) xs.Add(a.X + (sy - a.Y) / (b.Y - a.Y) * (b.X - a.X));
            }
            xs.Sort();
            for (var k = 0; k + 1 < xs.Count; k += 2)
            {
                int from = Math.Max(0, (int)Math.Ceiling(xs[k] - 0.5)), to = Math.Min(_mask.Width - 1, (int)Math.Floor(xs[k + 1] - 0.5));
                if (to >= from) Array.Fill(_mask.Data, erase ? (byte)0 : (byte)255, y * _mask.Width + from, to - from + 1);
            }
        }
        Paint(null);
    }

    private void MaskChange(Func<Mask, Mask> change)
    {
        BeginStroke();
        _mask = change(_mask);
        Paint(null);
        RefreshHint();
    }

    /// <summary>The mask drawn over the picture, tinted (all of it, or the part that changed).</summary>
    private void Paint(SKRectI? dirty)
    {
        if (_overlayBitmap is null || _overlayBitmap.PixelSize.Width != _mask.Width || _overlayBitmap.PixelSize.Height != _mask.Height) return;
        var r = dirty ?? new SKRectI(0, 0, _mask.Width, _mask.Height);
        // A pink that shows on most pictures (the theme's accent is often blue, as skies are).
        var tint = Color.FromRgb(255, 32, 144);
        const double Alpha = 0.5;
        byte pa = (byte)(255 * Alpha), pr = (byte)(tint.R * Alpha), pg = (byte)(tint.G * Alpha), pb = (byte)(tint.B * Alpha);
        using var fb = _overlayBitmap.Lock();
        var row = new byte[r.Width * 4];
        for (var y = r.Top; y < r.Bottom; y++)
        {
            for (var x = 0; x < r.Width; x++)
            {
                var on = _mask.Data[y * _mask.Width + r.Left + x] >= 128;
                row[x * 4] = on ? pb : (byte)0; row[x * 4 + 1] = on ? pg : (byte)0; row[x * 4 + 2] = on ? pr : (byte)0; row[x * 4 + 3] = on ? pa : (byte)0;
            }
            Marshal.Copy(row, 0, fb.Address + y * fb.RowBytes + r.Left * 4, row.Length);
        }
        _overlay.InvalidateVisual();
    }

    private async Task FindAsync(string words)
    {
        if (Current is not { } path || words.Trim().Length == 0 || _running is not null) return;
        _running = new CancellationTokenSource();
        SetBusy(true, $"Finding {words.Trim()}…");
        try
        {
            var settings = new Dictionary<string, string>(_preset.Settings);
            if ((_finder.SelectedItem as ComboBoxItem)?.Tag is string { Length: > 0 } finder) settings["finder"] = finder;
            var found = await Task.Run(() => App.Services.Media.FindAsync(path, words, settings, p => Dispatcher.UIThread.Post(() => _status.Text = p.Text), _running.Token));
            BeginStroke();
            _mask = _mask.Union(found.Mask);
            Paint(null);
            foreach (var (label, box) in found.Boxes)
            {
                var rect = new Rectangle { Stroke = Brushes.Yellow, StrokeThickness = 2 / _scale, Width = box.Width, Height = box.Height };
                Canvas.SetLeft(rect, box.Left); Canvas.SetTop(rect, box.Top);
                _found.Children.Add(rect);
            }
            _status.Text = $"{found.RanOn} found {string.Join(", ", found.Boxes.Select(b => b.Label).Where(l => l.Length > 0).DefaultIfEmpty(words.Trim()))}: marked.";
        }
        catch (OperationCanceledException) { _status.Text = "Stopped."; }
        catch (Exception ex) { _status.Text = ex.Message; }
        finally { _running = null; SetBusy(false); }
    }

    // ---- larger, cropped, turned ----

    private void SetExpand((int L, int T, int R, int B) e, bool fromBoxes = false)
    {
        _expand = (Math.Max(0, e.L), Math.Max(0, e.T), Math.Max(0, e.R), Math.Max(0, e.B));
        if (!fromBoxes) SyncSides();
        RefreshExpandFrame();
        if (_fitted) Fit();
        RefreshHint();
    }

    private bool _syncing;
    private void SyncSides()
    {
        if (_syncing) return;
        _syncing = true;
        _left.Text = $"{_expand.L}"; _top.Text = $"{_expand.T}"; _right.Text = $"{_expand.R}"; _bottom.Text = $"{_expand.B}";
        _syncing = false;
    }

    internal void ExpandTo(string shape)
    {
        try { SetExpand(EditJob.Expansion(shape, _mask.Width, _mask.Height)); }
        catch (ArgumentException ex) { _status.Text = ex.Message; }
    }

    private void RefreshExpandFrame()
    {
        var any = _expand != (0, 0, 0, 0);
        _frame.IsVisible = any;
        if (!any) return;
        Canvas.SetLeft(_frame, -_expand.L); Canvas.SetTop(_frame, -_expand.T);
        _frame.Width = _mask.Width + _expand.L + _expand.R;
        _frame.Height = _mask.Height + _expand.T + _expand.B;
    }

    private void ApplyCrop()
    {
        if (_crop is not { } c || Current is not { } path) return;
        LocalChange("cropped", b => ImageOps.Crop(b, c));
        SetTool(Tool.Brush);
    }

    /// <summary>A change made here rather than by a model (crop, turn, flip): a new version.</summary>
    private void LocalChange(string what, Func<SKBitmap, SKBitmap> change)
    {
        if (Current is not { } path) return;
        try
        {
            using var b = ImageOps.Load(path);
            using var changed = change(b);
            var file = Path.Combine(_session, $"v{_versions.Count}-{what}.png");
            ImageOps.SavePng(changed, file);
            _candidates = [];
            AddVersion(file);
            _status.Text = $"{char.ToUpperInvariant(what[0])}{what[1..]}: {changed.Width} × {changed.Height}.";
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    internal void Turn(bool right) => LocalChange(right ? "turned right" : "turned left", b => ImageOps.Orient(b, right ? SKEncodedOrigin.RightTop : SKEncodedOrigin.LeftBottom));

    internal void Flip() => LocalChange("flipped", b => ImageOps.Orient(b, SKEncodedOrigin.TopRight));

    // ---- what to change it with ----

    private async Task ChooseModelAsync()
    {
        var chosen = await ModelPicker.ShowAsync(_model, new ModelPicker.Choice(true, MediaModes.Edit, _preset.Id, null), kindFixed: true);
        if (chosen is not { Media: true } || App.Services.Media.Preset(chosen.Model) is not { } preset) return;
        UsePreset(preset);
    }

    /// <summary>
    /// Edits with a preset: an Edit one as it is; another mode's (an Image preset of Pony, say) for its workload and
    /// what it adds to every prompt.
    /// </summary>
    internal void UsePreset(MediaPreset preset)
    {
        if (preset.Mode != MediaModes.Edit)
        {
            var edit = preset.Clone();
            edit.Mode = MediaModes.Edit;
            foreach (var key in edit.Settings.Keys.Where(k => k is "size" or "strength").ToList()) edit.Settings.Remove(key);
            preset = edit;
        }
        _preset = preset;
        RefreshModel();
    }

    private void RefreshModel()
    {
        _modelText.Text = _preset.Name;
        var profile = _preset.Profile.Length > 0 && !_preset.Profile.StartsWith(MediaService.RemotePrefix, StringComparison.Ordinal) ? App.Services.Workloads.Profile(_preset.Profile) : null;
        _modelStyle.Text = profile is not null ? $"{profile.Name}: {EditModels.Label(EditModels.StyleOf(profile))}"
            : "The best model for each edit: an edit model for instructions, an inpainting one for marked areas";
        if (_preset.Settings.GetValueOrDefault("negative") is { Length: > 0 } n && string.IsNullOrEmpty(_negative.Text)) _negative.PlaceholderText = "The preset's: " + n;
        RefreshHint();
    }

    private void RefreshHint()
    {
        var marked = !_mask.IsEmpty;
        var intent = _operation != EditOperations.Auto ? _operation : _expand != (0, 0, 0, 0) ? EditOperations.Outpaint : marked ? (EditOperations.SaysRemove(_prompt.Text ?? "") ? EditOperations.Remove : EditOperations.Inpaint) : EditOperations.Instruct;
        _hint.Text = intent switch
        {
            EditOperations.Instruct => "An instruction for an edit model. With other models, mark the area first and describe what goes there.",
            EditOperations.Inpaint => "Describe what goes in the marked area (an edit model also takes an instruction).",
            EditOperations.Remove => "The marked area is filled in to match what is around it; say what goes there instead if you like.",
            EditOperations.Outpaint => "Describe the whole scene as it should look, larger.",
            _ => "Describe the picture as it should be; Change sets how much it may differ.",
        };
    }

    private async Task AddReferenceAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "More pictures for the edit", AllowMultiple = true, FileTypeFilter = [FilePickerFileTypes.ImageAll] });
        foreach (var f in files) if (f.TryGetLocalPath() is { } p) AddReference(p);
    }

    internal void AddReference(string path)
    {
        _references.Add(path);
        RefreshReferences();
    }

    private void RefreshReferences()
    {
        _refs.Children.Clear();
        for (var i = 0; i < _references.Count; i++)
        {
            var path = _references[i];
            var thumb = Thumb(path, $"picture {i + 2}", false, () => { _references.Remove(path); RefreshReferences(); });
            ToolTip.SetTip(thumb, $"{Path.GetFileName(path)}: click to take it away");
            _refs.Children.Add(thumb);
        }
    }

    // ---- running an edit ----

    internal string Prompt { get => _prompt.Text ?? ""; set => _prompt.Text = value; }
    internal void SetOperation(string op) => _op.SelectedIndex = Array.IndexOf(EditOperations.All, op);
    internal void SetCount(int n) => _count.SelectedIndex = Math.Clamp(n, 1, 4) - 1;

    /// <summary>The settings for this edit: the preset's, then the panel's.</summary>
    private Dictionary<string, string> JobSettings(string? maskFile)
    {
        var s = new Dictionary<string, string>(_preset.Settings) { ["operation"] = _operation };
        if (_strengthOwn.IsChecked == true) s["strength"] = _strength.Value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        s["count"] = (_count.SelectedItem as string) ?? "1";
        s["focus"] = (_focus.SelectedItem as string) ?? "auto";
        void Put(string key, TextBox box) { if (box.Text?.Trim() is { Length: > 0 } v) s[key] = v; }
        Put("seed", _seed); Put("steps", _steps); Put("cfg", _cfg); Put("grow", _grow); Put("feather", _feather); Put("negative", _negative); Put("loras", _loras);
        if ((_finder.SelectedItem as ComboBoxItem)?.Tag is string { Length: > 0 } finder) s["finder"] = finder;
        if (maskFile is not null) s["mask"] = maskFile; else s.Remove("mask");
        if (_expand != (0, 0, 0, 0)) s["expand"] = $"{_expand.L},{_expand.T},{_expand.R},{_expand.B}"; else s.Remove("expand");
        if (_chatId is not null && App.Services.Ai.Chats.Find(_chatId) is { Private: true }) s["private"] = "yes";
        return s;
    }

    internal async Task RunAsync()
    {
        if (Current is not { } path || _running is not null) return;
        string? maskFile = null;
        if (!_mask.IsEmpty)
        {
            maskFile = Path.Combine(_session, $"mask-{_versions.Count}.png");
            _mask.Save(maskFile);
        }
        var settings = JobSettings(maskFile);
        var files = new List<AiAttachment> { new(path, "image/png", Path.GetFileName(path)) };
        files.AddRange(_references.Select(r => new AiAttachment(r, Avamux.Core.Web.WebServer.MimeOf(r), Path.GetFileName(r))));
        _running = new CancellationTokenSource();
        SetBusy(true, "Starting…");
        try
        {
            var request = new MediaRequest(_preset, _prompt.Text ?? "", files, settings, _session);
            var token = _running.Token;
            var result = await Task.Run(() => App.Services.Media.RunAsync(request, p => Dispatcher.UIThread.Post(() => { if (p.Text.Length > 0) _status.Text = p.Text; }), token));
            var made = result.Files.Where(f => f.IsImage).Select(f => f.Path).ToList();
            if (made.Count == 0) { _status.Text = result.Text.Length > 0 ? result.Text : "Nothing came back."; return; }
            _candidates = made;
            AddVersion(made[0]);
            _status.Text = result.Text + (made.Count > 1 ? "\n\nChoose another below the picture." : "");
        }
        catch (OperationCanceledException) { _status.Text = "Stopped."; }
        catch (Exception ex) { _status.Text = ex.Message; }
        finally { _running = null; SetBusy(false); }
    }

    private void SetBusy(bool busy, string? text = null)
    {
        _run.Content = busy ? "Stop" : "Change it  (Ctrl+Enter)";
        if (text is not null) _status.Text = text;
        _model.IsEnabled = !busy;
    }

    // ---- files ----

    private async Task OpenAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Edit a picture", FileTypeFilter = [FilePickerFileTypes.ImageAll] });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } p) { Title = "Edit: " + Path.GetFileName(p); Start(p); }
    }

    private async Task PasteAsync()
    {
        try
        {
            var files = await ClipboardFiles.FilesAsync(this);
            if (files.FirstOrDefault(f => Avamux.Core.Web.WebServer.MimeOf(f).StartsWith("image/", StringComparison.Ordinal)) is { } file) { Start(file); return; }
            if (await ClipboardFiles.PngAsync(this) is { } png)
            {
                var path = Path.Combine(_session, $"pasted-{DateTime.Now:HHmmss}.png");
                await File.WriteAllBytesAsync(path, png);
                Title = "Edit: pasted picture";
                Start(path);
            }
            else _status.Text = "There is no picture on the clipboard.";
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private async Task SaveAsAsync()
    {
        if (Current is not { } path) return;
        var name = (_openedFrom is { } o ? Path.GetFileNameWithoutExtension(o) : "picture") + $"-edited-{_at}.png";
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save the picture", SuggestedFileName = name, DefaultExtension = "png",
            FileTypeChoices = [new FilePickerFileType("PNG") { Patterns = ["*.png"] }, new FilePickerFileType("JPEG") { Patterns = ["*.jpg", "*.jpeg"] }, new FilePickerFileType("WebP") { Patterns = ["*.webp"] }],
        });
        if (file?.TryGetLocalPath() is not { } target) return;
        try
        {
            using var b = ImageOps.Load(path);
            var format = Path.GetExtension(target).ToLowerInvariant() switch { ".jpg" or ".jpeg" => SKEncodedImageFormat.Jpeg, ".webp" => SKEncodedImageFormat.Webp, _ => SKEncodedImageFormat.Png };
            using var flat = format == SKEncodedImageFormat.Png ? b.Copy() : ImageOps.Flatten(b);
            using var data = flat.Encode(format, 95);
            await File.WriteAllBytesAsync(target, data.ToArray());
            _status.Text = "Saved: " + target;
        }
        catch (Exception ex) { _status.Text = "Could not save it: " + ex.Message; }
    }

    private async Task CopyAsync()
    {
        if (Current is { } path && await ClipboardFiles.CopyImageAsync(this, path)) _status.Text = "Copied.";
    }

    private void SendToChat()
    {
        if (_chatId is not { } chat || Current is not { } path) return;
        SentToChat?.Invoke(chat, path);
        _status.Text = "Attached to the chat's message box.";
    }

    // ---- keys ----

    private void OnKey(object? sender, KeyEventArgs e)
    {
        var typing = e.Source is TextBox || FocusManager?.GetFocusedElement() is TextBox;
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (ctrl && e.Key == Key.Z && !typing) { e.Handled = true; if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) Redo(); else Undo(); return; }
        if (ctrl && e.Key == Key.Y && !typing) { e.Handled = true; Redo(); return; }
        if (ctrl && e.Key == Key.S) { e.Handled = true; _ = SaveAsAsync(); return; }
        if (ctrl && e.Key == Key.V && !typing) { e.Handled = true; _ = PasteAsync(); return; }
        if (ctrl && e.Key == Key.C && !typing) { e.Handled = true; _ = CopyAsync(); return; }
        if (ctrl && e.Key == Key.Enter) { e.Handled = true; if (_running is null) _ = RunAsync(); return; }
        if (e.Key == Key.Escape) { if (_running is not null) { _running.Cancel(); e.Handled = true; } return; }
        if (typing || ctrl) return;
        switch (e.Key)
        {
            case Key.B: SetTool(Tool.Brush); break;
            case Key.E: SetTool(Tool.Eraser); break;
            case Key.R: SetTool(Tool.Box); break;
            case Key.L: SetTool(Tool.Lasso); break;
            case Key.H: SetTool(Tool.Pan); break;
            case Key.C: SetTool(Tool.Crop); break;
            case Key.F: Fit(); break;
            case Key.D0 or Key.NumPad0: ZoomTo(1); break;
            case Key.OemPlus or Key.Add: ZoomBy(1.25); break;
            case Key.OemMinus or Key.Subtract: ZoomBy(1 / 1.25); break;
            case Key.OemOpenBrackets: _brushSize.Value = Math.Max(_brushSize.Minimum, _brush / 1.2); break;
            case Key.OemCloseBrackets: _brushSize.Value = Math.Min(_brushSize.Maximum, _brush * 1.2); break;
            case Key.I: MaskChange(m => m.Invert()); break;
            case Key.Delete or Key.Back: MaskChange(m => new Mask(m.Width, m.Height)); break;
            case Key.Enter when _crop is not null: ApplyCrop(); break;
            case Key.Space: _spaceHeld = true; _cursor.IsVisible = false; break;
            case Key.OemBackslash or Key.Oem5: ShowBefore(true); break;
            default: return;
        }
        e.Handled = true;
    }
}
