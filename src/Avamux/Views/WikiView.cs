using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avamux.Core;
using Avamux.Core.Logging;
using Avamux.Core.Text;
using Avamux.Core.Theming;
using Avamux.Core.Wiki;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using Avamux.Plugins;

namespace Avamux.Views;

/// <summary>
/// The text of a wiki file open in one or more tabs. Every tab showing the same file edits this one document, so
/// a split of a page shows the typing in both halves, and a tab moved to another window keeps its unsaved edits and
/// its undo history.
/// </summary>
internal sealed class WikiDocument
{
    // One set per wiki (the app has one; tests make many).
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<WikiService, Dictionary<string, WikiDocument>> Tables = new();
    private static Dictionary<string, WikiDocument> Shared => Tables.GetValue(App.Services.Wiki, _ => new(StringComparer.Ordinal));
    private readonly Dictionary<string, WikiDocument> _table;

    private WikiDocument(string path, Dictionary<string, WikiDocument> table) { Path = path; _table = table; }

    public string Path { get; private set; }
    public TextDocument Doc { get; } = new();
    /// <summary>The text as it is on disk (as last read or written).</summary>
    public string Saved { get; set; } = "";
    private int _refs;

    public bool Dirty => Doc.Text != Saved;

    /// <summary>Raised when a document was saved or taken over from disk: every tab showing it updates its title.</summary>
    public static event Action<WikiDocument>? StateChanged;
    /// <summary>A page or folder was renamed or moved (from, to, folder): tabs showing it follow.</summary>
    public static event Action<string, string, bool>? Moved;

    public void NotifyState() => StateChanged?.Invoke(this);

    /// <summary>The document of a file, read from disk by <paramref name="load"/> when no tab has it open yet.</summary>
    public static WikiDocument Acquire(string path, Func<string> load)
    {
        var shared = Shared;
        if (!shared.TryGetValue(path, out var d))
        {
            var text = load();
            d = new WikiDocument(path, shared) { Saved = text };
            d.Doc.Text = text;
            d.Doc.UndoStack.ClearAll();
            shared[path] = d;
        }
        else if (!d.Dirty && load() is var disk && disk != d.Saved) d.TakeFromDisk(disk); // changed while no tab was looking
        d._refs++;
        return d;
    }

    public void Release()
    {
        if (--_refs > 0) return;
        if (_table.TryGetValue(Path, out var d) && ReferenceEquals(d, this)) _table.Remove(Path);
    }

    /// <summary>The file changed on disk and there were no edits here: every tab shows the new text.</summary>
    public void TakeFromDisk(string text)
    {
        Saved = text;
        Doc.Text = text;
        Doc.UndoStack.ClearAll();
        NotifyState();
    }

    private static bool Under(string path, string folder) => path.StartsWith(folder + "/", StringComparison.Ordinal);

    /// <summary>Follows a rename or move of a page or folder: open documents keep their text under the new path, and tabs are told.</summary>
    public static void Move(string from, string to, bool folder)
    {
        foreach (var d in Shared.Values.ToList())
        {
            string? now = d.Path == from ? to : folder && Under(d.Path, from) ? to + d.Path[from.Length..] : null;
            if (now is null) continue;
            Shared.Remove(d.Path);
            d.Path = now;
            Shared[now] = d;
        }
        Moved?.Invoke(from, to, folder);
    }

    /// <summary>Writes out unsaved edits of a page, or of every page in a folder (before it is renamed or moved).</summary>
    public static void SaveDirty(string path, bool folder)
    {
        foreach (var d in Shared.Values)
        {
            if (!(d.Path == path || folder && Under(d.Path, path)) || !d.Dirty) continue;
            d.Saved = d.Doc.Text;
            App.Services.Wiki.Write(d.Path, d.Saved);
            d.NotifyState();
        }
    }

    /// <summary>A page or folder is about to be deleted: its open documents are not saved back (which would bring it back).</summary>
    public static void Deleting(string path, bool folder)
    {
        foreach (var d in Shared.Values)
            if (d.Path == path || folder && Under(d.Path, path)) d.Saved = d.Doc.Text;
    }
}

/// <summary>
/// One file of the wiki in one tab: the editor and the live preview side by side, with its own toolbar and
/// back / forward history. Also previews pictures, PDFs, media and text files. <see cref="WikiPage"/> holds any
/// number of them in tabs and splits.
/// </summary>
public sealed class WikiView : UserControl
{
    private readonly TextEditor _editor = new()
    {
        WordWrap = true, FontFamily = Ui.Mono, FontSize = 13, BorderThickness = new Thickness(0),
        Padding = new Thickness(14, 10), HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
    };
    private readonly MarkdownColorizer _colorizer = new();
    /// <summary>Colours a file of code (HTML, JSON, a script …) as its language; markdown and plain text get <see cref="_colorizer"/>.</summary>
    private readonly SyntaxColorizer _code = new() { Enabled = false };
    private readonly EditorPictures _pictures;
    private readonly DispatcherTimer _autoSave = new();
    private readonly NativeWebView _preview = new();
    private readonly TextBlock _title = new() { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Grid _split = new() { ColumnDefinitions = new ColumnDefinitions("*,*") };
    private readonly Border _editorHost, _previewHost;
    private readonly Panel _editorLayers;
    /// <summary>The picture of the editor zoomed in on, while it is open.</summary>
    private PictureViewer? _viewer;
    private readonly MarkdownToolbar _format;
    /// <summary>Where the editor sits: the built-in one, or the one Settings → Editors chooses for the wiki (avim) in its stead.</summary>
    private readonly EditorSlot _slot;
    private readonly Action _renderSoon;
    private readonly Button[] _modeButtons;
    private readonly WikiGitMenu _git;
    private readonly Button _saveButton, _imageButton, _undoButton, _redoButton, _backButton, _forwardButton;
    private const int MaxHistory = 50;
    private readonly List<string> _back = [], _forward = [];   // wiki paths, most recent last
    private bool _navigating;
    private string? _path;            // wiki-relative path of the open file
    /// <summary>The open file's text, shared with every other tab showing it; null for a file that is only previewed.</summary>
    private WikiDocument? _doc;
    /// <summary>What the editor shows when no editable file is open.</summary>
    private readonly TextDocument _blank = new();
    private bool _loading, _previewReady, _editable;
    private int _mode = 1;            // 0 edit, 1 split, 2 preview — the user's choice for editable files (remembered)
    private int? _modeHere;           // for the file open now, not remembered: Edit for code, whose preview adds nothing
    private static readonly string[] ModeNames = ["edit", "split", "preview"];
    private double? _pendingPreviewScroll;
    private DateTime _lastOwnWrite;

    /// <summary>
    /// The wiki this view belongs to, kept from when it was made: a save that comes late (an autosave due as the
    /// window closes) still goes to this wiki's file, whatever <see cref="App.Services"/> is by then (tests make many).
    /// </summary>
    private readonly WikiService Wiki = App.Services.Wiki;
    private readonly UiStateStore State = App.Services.Ui;
    private string _saved => _doc?.Saved ?? "";
    private bool Dirty => _path is not null && _editable && _doc is { Dirty: true };

    /// <summary>The wiki page (or window) holding this tab.</summary>
    internal WikiPage Host { get; set; }

    /// <summary>The wiki path of the file open, if any.</summary>
    public string? CurrentPath => _path;
    /// <summary>Whether the open file can only be previewed (a picture, a PDF …), or nothing is open.</summary>
    internal bool IsReadOnlyFile => !_editable;
    /// <summary>Whether the open file has edits not saved yet.</summary>
    public bool IsDirty => Dirty;

    /// <summary>Raised with the wiki path whenever another file is opened.</summary>
    public event Action<string?>? Opened;
    /// <summary>Raised when the title (the file, or its unsaved mark) changes.</summary>
    public event Action? TitleChanged;
    /// <summary>Raised when the editor shown changes (avim chosen, or it stopped).</summary>
    public event Action? EditorChanged;
    /// <summary>Raised when the editor inside asked to close the tab (Neovim's :q, :wq …).</summary>
    public event Action? CloseAsked;
    /// <summary>Raised when the user works in this tab (clicks or types in it): it becomes the active one.</summary>
    public event Action? Used;

    /// <summary>The back and forward history, for a tab moved to another window.</summary>
    internal (List<string> Back, List<string> Forward) History => (_back.ToList(), _forward.ToList());

    internal WikiView(WikiPage host, (List<string> Back, List<string> Forward)? history = null)
    {
        Host = host;
        if (history is { } h) { _back.AddRange(h.Back); _forward.AddRange(h.Forward); }
        _editor.Document = _blank;
        _editor.Background = Ui.Tk("bgEditor");
        _editor.Foreground = Ui.Tk("textCode");
        WikiPage.TintSelection(_editor);
        _editor.Options.EnableHyperlinks = false;
        _editor.Options.EnableEmailHyperlinks = false;
        _editor.Options.HighlightCurrentLine = false;
        _editor.Options.ConvertTabsToSpaces = true;
        _editor.TextArea.TextView.LineTransformers.Add(_colorizer);
        _editor.TextArea.TextView.LineTransformers.Add(_code);
        _editor.TextArea.TextView.BackgroundRenderers.Add(_colorizer.Tables);
        _editor.TextArea.TextView.BackgroundRenderers.Add(_colorizer.Rules);
        _colorizer.Caret = () => _editor.CaretOffset;
        // The caret's cell and column are shaded: moving it draws them again.
        _editor.TextArea.Caret.PositionChanged += (_, _) =>
        {
            if (_colorizer.Enabled && _colorizer.TableStyling && _colorizer.FoundTables(_editor.Document).Count > 0) _editor.TextArea.TextView.InvalidateLayer(AvaloniaEdit.Rendering.KnownLayer.Background);
        };
        _pictures = new EditorPictures(_editor,
            folder: () => _path is { } open && WikiService.IsMarkdown(open) ? FolderOf(open) : null,
            fullPath: p => { try { return Wiki.Resolve(p); } catch { return null; } },
            options: () =>
            {
                var w = App.Services.Config.Settings.Wiki;
                return new EditorPictureOptions(w.EditorPictures, Math.Clamp(w.EditorPictureHeight, 40, 2000), (long)(Math.Max(0, w.ClickToPreviewMegabytes) * 1024 * 1024));
            });
        EditorEnds.Attach(_editor);
        EditorCursor.Attach(_editor);
        _format = new MarkdownToolbar(_editor);
        _slot = new EditorSlot(_editor, Avamux.Plugins.EditorPlaces.Wiki, DescribeForEditor);
        _slot.SaveRequested += _ => Save();
        _slot.CloseRequested += OnEditorClosed;
        _slot.EditorChanged += () => { UpdateUndoButtons(); UpdateTitle(); EditorChanged?.Invoke(); };
        _slot.ActionHandler = OnEditorAction;
        _slot.ViewMoved += (top, _) => { if (!_loading && DateTime.UtcNow > _editorQuietUntil) QueueSyncPreview(top); };
        // The bar's buttons work on the other editor's selection too.
        _format.Around = WithOtherSelectionAsync;
        // A panel over the editor, so a picture zoomed in on covers the editor's pane as the preview's covers its own.
        _editorLayers = new Panel { Children = { new DockPanel { Children = { _format.Dock(Dock.Top), _slot } } } };
        _editorHost = new Border { Child = _editorLayers, BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 0, 1, 0) };
        _pictures.Clicked += ZoomPicture;
        _previewHost = new Border { Child = _preview };
        _split.Children.Add(_editorHost);
        _split.Children.Add(_previewHost.At(0, 1));

        _renderSoon = Ui.Debounced(() => _ = RenderAsync(), 200);
        _editor.TextChanged += (_, _) =>
        {
            _colorizer.Invalidate();
            _code.Invalidate();
            if (_loading) return;
            UpdateTitle(); UpdateUndoButtons(); _renderSoon();
            // Typing in another tab of the same file changes this one's text too; only the tab typed in saves it.
            if (_editor.TextArea.IsKeyboardFocusWithin || IsKeyboardFocusWithin) RestartAutoSave();
        };
        Focusable = true;
        _editor.DocumentChanged += (_, _) => { _colorizer.Invalidate(); _code.Invalidate(); };
        _editor.KeyDown += (_, e) =>
        {
            if (e.Key == Key.S && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))) { e.Handled = true; Save(); }
        };
        // Paste goes through here first: a picture or a copied file becomes a file next to the page plus a link to it.
        _editor.TextArea.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Tab && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift && TabInTable(e.KeyModifiers == KeyModifiers.Shift)) { e.Handled = true; return; }
            var paste = e.Key == Key.V && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)) || e.Key == Key.Insert && e.KeyModifiers == KeyModifiers.Shift;
            if (!paste || _editor.IsReadOnly) return;
            e.Handled = true;
            _ = PasteAsync();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        // Right-click: the usual editing commands, enabled for what the selection and the page allow.
        var editMenu = new ContextMenu();
        MenuItem cut = Ui.Item("Cut", () => _editor.Cut()), copy = Ui.Item("Copy", () => _editor.Copy()),
            paste = Ui.Item("Paste", () => _ = PasteAsync()), delete = Ui.Item("Delete", () => _editor.Delete()),
            undo = Ui.Item("Undo", () => _editor.Undo()), redo = Ui.Item("Redo", () => _editor.Redo()),
            selectAll = Ui.Item("Select All", () => _editor.SelectAll());
        foreach (var (item, keys) in new[] { (cut, "Ctrl+X"), (copy, "Ctrl+C"), (paste, "Ctrl+V"), (undo, "Ctrl+Z"), (redo, "Ctrl+Y"), (selectAll, "Ctrl+A") })
            item.InputGesture = KeyGesture.Parse(keys);
        foreach (var o in new object[] { undo, redo, new Separator(), cut, copy, paste, delete, new Separator(), selectAll }) editMenu.Items.Add(o);
        // A link under the pointer (or the caret, for the menu key) puts its own items at the top, as in the preview.
        var linkItems = new List<Control>();
        EditorPictures.PictureHit? shownFor = null; // the picture the menu on screen was made for
        void MenuItems()
        {
            foreach (var old in linkItems) editMenu.Items.Remove(old);
            linkItems.Clear();
            // A picture right-clicked: the preview's items for it (Show in Folder, Copy, Zoom…), above the editing ones.
            var picture = shownFor = _pictures.MenuPicture;
            var link = picture is not null ? null : _menuPoint is { } at ? LinkAtPoint(at) : LinkAtOffset(_editor.CaretOffset);
            // A table under the pointer (or the caret) adds its rows' and columns' items after the link's.
            var tableAt = picture is not null ? null : _menuPoint is { } p ? OffsetAtPoint(p) : _editor.CaretOffset;
            _menuPoint = null;
            if (picture is not null)
            {
                linkItems.AddRange(PictureMenuItems(picture, inViewer: false).OfType<Control>());
                linkItems.Add(new Separator());
            }
            else if (link is not null)
            {
                linkItems.AddRange(LinkMenuItems(link));
                linkItems.Add(new Separator());
            }
            if (tableAt is { } offset && TableMenuItems(offset) is { Count: > 0 } tableItems)
            {
                linkItems.AddRange(tableItems);
                linkItems.Add(new Separator());
            }
            for (var i = 0; i < linkItems.Count; i++) editMenu.Items.Insert(i, linkItems[i]);
        }
        editMenu.Opening += (_, _) => MenuItems();
        // The picture is forgotten with the menu that was made for it, but not with an older menu: a right-click while a
        // menu is open reaches the picture first, and the open menu closes after.
        editMenu.Closed += (_, _) =>
        {
            if (shownFor is not null && ReferenceEquals(_pictures.MenuPicture, shownFor)) _pictures.MenuPicture = null;
            shownFor = null;
        };
        _editor.TextArea.AddHandler(PointerPressedEvent, (_, e) =>
        {
            _pictures.MenuPicture = null; // a picture's own handler, after this one, says when the press is on one
            var point = e.GetCurrentPoint(_editor);
            if (point.Properties.IsRightButtonPressed) _menuPoint = point.Position;
            // Ctrl+click follows a link (a plain click places the caret, as in any editor); a middle click opens it in a new tab.
            else if (point.Properties.IsLeftButtonPressed && e.KeyModifiers.HasFlag(KeyModifiers.Control) && LinkAtPoint(point.Position) is { } link)
            {
                e.Handled = true;
                FollowLink(link, newTab: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            }
            else if (point.Properties.IsMiddleButtonPressed && LinkAtPoint(point.Position) is { Kind: LinkKind.Wiki } wiki)
            {
                e.Handled = true;
                FollowLink(wiki, newTab: true);
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        void EnableEditItems()
        {
            var selected = _editor.SelectionLength > 0;
            var writable = !_editor.IsReadOnly;
            cut.IsEnabled = delete.IsEnabled = selected && writable;
            copy.IsEnabled = selected;
            paste.IsEnabled = writable;
            undo.IsEnabled = writable && _editor.CanUndo;
            redo.IsEnabled = writable && _editor.CanRedo;
        }
        editMenu.Opening += (_, _) => EnableEditItems();
        _editor.TextArea.ContextMenu = editMenu;
        // Plugins (AI Actions …) add their items at the end, asked afresh each time the menu opens.
        PluginMenus.Attach(editMenu, () => _path is null ? null : new Avamux.Plugins.MenuContext
        {
            Menu = Avamux.Plugins.Menus.WikiEditor, WikiPath = _path, SelectedText = _editor.SelectedText, Editor = _editable ? EditorAccess : null,
        });
        _editor.TextArea.TextView.ScrollOffsetChanged += (_, _) =>
        {
            if (!_loading && _path is not null && _editable) State.RememberWiki(_path, editor: _editor.VerticalOffset, caret: _editor.CaretOffset);
            // The preview follows, unless this scroll is the editor following the preview.
            if (!_loading && DateTime.UtcNow > _editorQuietUntil) QueueSyncPreview();
        };
        _autoSave.Tick += (_, _) => AutoSaveDue();
        // The window it is in: when that closes, the countdown stops (a closed window keeps its views, timers and all).
        // A view that goes on in another window (its tab moved out as the window closed) picks the countdown up again.
        AttachedToVisualTree += (_, _) =>
        {
            var window = TopLevel.GetTopLevel(this) as Window;
            if (ReferenceEquals(window, _window)) return;
            if (_window is not null) _window.Closed -= WindowClosed;
            _window = window;
            _windowClosed = false;
            if (window is not null) window.Closed += WindowClosed;
            if (_resumeSave) { _resumeSave = false; _autoSave.Start(); }
        };
        // Alt+Left / Alt+Right and the mouse's back and forward buttons walk the history.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.Alt) return;
            if (e.Key == Key.Left) { e.Handled = true; GoBack(); }
            else if (e.Key == Key.Right) { e.Handled = true; GoForward(); }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, (_, e) =>
        {
            var kind = e.InitialPressMouseButton;
            if (kind == MouseButton.XButton1) { e.Handled = true; GoBack(); }
            else if (kind == MouseButton.XButton2) { e.Handled = true; GoForward(); }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        // Working in a tab makes it the active one: the sidebar opens pages in it.
        AddHandler(PointerPressedEvent, (_, _) => Used?.Invoke(), Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(GotFocusEvent, (_, _) => Used?.Invoke(), Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        // Files dropped anywhere on the tab are copied next to it and linked, like a paste.
        DragDrop.SetAllowDrop(this, true);
        // Drag and drop events only bubble (a tunnel handler never runs), and the editor under the pointer may have
        // handled them already as a text drop: listen to handled ones too.
        AddHandler(DragDrop.DragOverEvent, OnDragOver, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DropEvent, OnDrop, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);

        WebViews.FocusOnClick(_preview);

        _preview.EnvironmentRequested += (_, e) => WebViews.Configure(e);
        _preview.WebMessageReceived += OnPreviewMessage;
        _preview.NavigationCompleted += (_, e) => { if (e.IsSuccess) _ = PreviewStartedAsync(); };
        _preview.Source = new Uri(App.Services.Web.WikiPreviewUrl);

        _mode = Array.IndexOf(ModeNames, State.Data.WikiMode) is var remembered and >= 0 ? remembered : 1;
        _modeButtons = new[] { "Edit", "Split", "Preview" }.Select((label, i) => Ui.TextButton(label, () => SetMode(i))).ToArray();
        _backButton = Ui.IconButton(Icons.ArrowLeft, "Back (Alt+Left)", GoBack);
        _forwardButton = Ui.IconButton(Icons.ArrowRight, "Forward (Alt+Right)", GoForward);
        _undoButton = Ui.IconButton(Icons.Undo, "Undo (Ctrl+Z)", () => { _editor.Undo(); _editor.TextArea.Focus(); }, "Undo");
        _redoButton = Ui.IconButton(Icons.Redo, "Redo (Ctrl+Y)", () => { _editor.Redo(); _editor.TextArea.Focus(); }, "Redo");
        _saveButton = Ui.IconButton(Icons.ContentSave, "Save (Ctrl+S)", Save, "Save");
        _git = new WikiGitMenu(this, () => _path, () => { if (Dirty) Save(); });
        _imageButton = Ui.IconButton(Icons.Image, "Copy a picture or file into the wiki and link it here. Pictures can also be pasted straight into the page.", () => _ = InsertFileAsync(), "Insert");
        var editBar = new Border
        {
            Padding = new Thickness(12, 5), BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new DockPanel
            {
                Children =
                {
                    // Wraps onto a second row in a tab too narrow for it (a split).
                    new WrapPanel
                    {
                        Orientation = Orientation.Horizontal, ItemSpacing = 4, LineSpacing = 4, HorizontalAlignment = HorizontalAlignment.Right,
                        Children = { _backButton, _forwardButton, Ui.Row(0, _modeButtons), _undoButton, _redoButton, _imageButton, _saveButton, _git.Button },
                    }.Dock(Dock.Right),
                    _title,
                },
            },
        };
        Content = new DockPanel { Children = { editBar.Dock(Dock.Top), _split } };
        Regions.Mark(editBar, "Toolbar");
        Regions.Mark(_editorHost, "Editor", () => { if (!_editorHost.IsVisible) return false; FocusEditor(); return true; });
        Regions.Mark(_previewHost, "Preview", () => { if (!_previewHost.IsVisible) return false; WebViews.FocusNative(_preview); return true; });
        // A narrow tab (in a split) keeps its toolbar on one line: the buttons lose their words, then Git its branch.
        SizeChanged += (_, e) => Compact(e.NewSize.Width);

        // The services are listened to only while the tab is on screen somewhere (a closed tab lets go of them).
        var changed = Ui.Debounced(() => { OnWikiChanged(); _pictures.Refresh(); _ = _git.RefreshAsync(); }, 150);
        // Git moved files underneath the wiki (a branch switch, a revert, a restored version): show what is there now.
        var gitChanged = Ui.Debounced(() => { OnWikiChanged(fromGit: true); _pictures.Refresh(); _ = _git.RefreshAsync(); }, 150);
        Action theme = () => { _editor.Background = Ui.Tk("bgEditor"); _editor.Foreground = Ui.Tk("textCode"); WikiPage.TintSelection(_editor); _pictures.Refresh(); _ = PushThemeAsync(); };
        // Settings → Wiki → Pictures in the editor (and their height), the formatting bar and table styling apply at once.
        var settingsChanged = Ui.Debounced(() => { _pictures.Refresh(); ApplyMode(); }, 100);
        Action config = settingsChanged;
        Action<WikiDocument> docState = d => { if (ReferenceEquals(d, _doc)) UpdateTitle(); };
        Action<string, string, bool> moved = OnMoved;
        AttachedToVisualTree += (_, _) =>
        {
            Wiki.Changed += changed; App.Services.Repos.Changed += gitChanged; Ui.ThemeChanged += theme; App.Services.Config.Changed += config;
            WikiDocument.StateChanged += docState; WikiDocument.Moved += moved;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            Wiki.Changed -= changed; App.Services.Repos.Changed -= gitChanged; Ui.ThemeChanged -= theme; App.Services.Config.Changed -= config;
            WikiDocument.StateChanged -= docState; WikiDocument.Moved -= moved;
        };
        _ = _git.RefreshAsync();

        ApplyMode();
        UpdateNavButtons();
        UpdateTitle();
    }

    private bool? _compact, _tiny;

    private void Compact(double width)
    {
        bool compact = width < 860, tiny = width < 640;
        if (_compact == compact && _tiny == tiny) return;
        _compact = compact; _tiny = tiny;
        foreach (var b in new[] { _undoButton, _redoButton, _imageButton, _saveButton }) Label(b, !compact);
        // The tab already names the file; squeezed down to a few letters here it only takes room.
        _title.IsVisible = !compact;
        Label(_git.Button, !tiny);
    }

    private static void Label(Button b, bool show)
    {
        if (b.Content is not Panel p) return;
        foreach (var t in p.Children.OfType<TextBlock>()) t.IsVisible = show;
        if (show) b.Padding = new Thickness(10, 6); else b.ClearValue(PaddingProperty);
    }

    /// <summary>Gives the editor the keyboard (or the preview's window, when only the preview shows).</summary>
    public void FocusEditor()
    {
        if (_editable && EffectiveMode != 2) _slot.FocusEditor();
        else Focus(); // the page's keys (tabs, sidebar) still reach it
    }

    public void OnShown() { _ = _git.RefreshAsync(); FocusEditor(); }

    /// <summary>The editor, or the preview when only the preview shows.</summary>
    public bool FocusDefault()
    {
        if (_editorHost.IsVisible && _editable) return _slot.FocusEditor();
        if (_previewHost.IsVisible) { WebViews.FocusNative(_preview); return true; }
        return Focus();
    }

    /// <summary>
    /// Saves unsaved edits and the current position; called when the tab closes or the window holding it does. The
    /// file's document is let go of, unless <paramref name="keepOpen"/> (the tab is only moving).
    /// </summary>
    public void Leave(bool keepOpen = false)
    {
        if (Dirty && !keepOpen) Save();
        RememberPosition();
        State.Save();
        if (keepOpen) return;
        _autoSave.Stop();
        _doc?.Release();
        _doc = null;
        _slot.Dispose();
    }

    /// <summary>Lets go of the file's document without saving (its edits live on in the tab it moved to).</summary>
    internal void Abandon() { _autoSave.Stop(); RememberPosition(); _doc?.Release(); _doc = null; }

    /// <summary>The native preview, for keeping it alive while the tab moves within its window.</summary>
    internal NativeWebView Preview => _preview;

    private static string FolderOf(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : "";

    /// <summary>A rename or move of a page or folder: this tab, its history and its title follow.</summary>
    private void OnMoved(string from, string to, bool folder)
    {
        string Map(string p) => p == from ? to : folder && p.StartsWith(from + "/", StringComparison.Ordinal) ? to + p[from.Length..] : p;
        foreach (var list in new[] { _back, _forward })
            for (var i = 0; i < list.Count; i++) list[i] = Map(list[i]);
        if (_path is null || Map(_path) == _path) return;
        _path = Map(_path);
        UpdateTitle();
        Opened?.Invoke(_path);
    }

    /// <summary>Edit (0), Split (1) or Preview (2) for files that can be edited; remembered for next time and for other wiki windows.</summary>
    public void SetMode(int mode)
    {
        // A file that opened in Edit because its preview adds nothing: the choice is for it alone.
        if (_modeHere is not null) { _modeHere = Math.Clamp(mode, 0, 2); ApplyMode(); return; }
        _mode = Math.Clamp(mode, 0, 2);
        if (State.Data.WikiMode != ModeNames[_mode]) { State.Data.WikiMode = ModeNames[_mode]; State.SaveSoon(); }
        ApplyMode();
    }


    /// <summary>Files that cannot be edited are always shown as preview only, whatever mode is chosen; code opens in Edit.</summary>
    private int EffectiveMode => _editable ? _modeHere ?? _mode : 2;

    /// <summary>Edit (0), Split (1) or Preview (2), as the file open now shows.</summary>
    public int Mode => EffectiveMode;

    private void ApplyMode()
    {
        var mode = EffectiveMode;
        _split.ColumnDefinitions = new ColumnDefinitions(mode switch { 0 => "*,0", 2 => "0,*", _ => "*,*" });
        _editorHost.IsVisible = mode != 2;
        _previewHost.IsVisible = mode != 0;
        for (var i = 0; i < _modeButtons.Length; i++) { _modeButtons[i].Opacity = i == mode ? 1 : 0.55; _modeButtons[i].Classes.Set("glow", i == mode); _modeButtons[i].IsEnabled = _editable || i == 2; }
        _saveButton.IsEnabled = _editable;
        UpdateUndoButtons();
        _imageButton.IsEnabled = _path is not null && WikiService.IsMarkdown(_path);
        _format.Active = _editable && _path is not null && WikiService.IsMarkdown(_path);
        _format.IsVisible = _format.Active && App.Services.Config.Settings.Wiki.FormattingBar;
        if (_colorizer.TableStyling != App.Services.Config.Settings.Wiki.TableStyling)
        {
            _colorizer.TableStyling = App.Services.Config.Settings.Wiki.TableStyling;
            _editor.TextArea.TextView.Redraw();
        }
        // A file outside the wiki is not in the wiki's git.
        _git.Button.IsVisible = !WikiService.IsExternal(_path);
        if (mode != 0) _ = RenderAsync();
    }

    private void UpdateUndoButtons()
    {
        var undo = _editor.Document.UndoStack;
        // Another editor (avim) has its own undo: u and Ctrl+R there.
        var own = _slot?.Other is null;
        _undoButton.IsEnabled = own && _editable && undo.CanUndo;
        _redoButton.IsEnabled = own && _editable && undo.CanRedo;
    }

    /// <summary>
    /// The autosave countdown ran out: saves, unless the window the view was in has closed. That window saved (or gave
    /// its edits to another tab) on the way out, and a timer left over must not write afterwards.
    /// </summary>
    internal void AutoSaveDue()
    {
        _autoSave.Stop();
        if (Dirty && !_windowClosed) Save();
    }

    private Window? _window;
    private bool _windowClosed, _resumeSave;

    private void WindowClosed(object? sender, EventArgs e)
    {
        _windowClosed = true;
        _resumeSave = _autoSave.IsEnabled;
        _autoSave.Stop();
        if (sender is Window w) w.Closed -= WindowClosed;
    }

    /// <summary>(Re)starts the countdown to saving: it runs out only after the configured time without any change.</summary>
    private void RestartAutoSave()
    {
        _autoSave.Stop();
        var settings = App.Services.Config.Settings.Wiki;
        if (!settings.AutoSave || !_editable) return;
        _autoSave.Interval = TimeSpan.FromSeconds(Math.Clamp(settings.AutoSaveSeconds, 0.2, 3600));
        _autoSave.Start();
    }

    private void UpdateTitle()
    {
        var text = _path is null ? "No page open" : DisplayName(_path) + (Dirty ? "  ●" : "");
        if (_title.Text == text) return;
        _title.Text = text;
        TitleChanged?.Invoke();
    }

    /// <summary>How a file is named on screen: its wiki path, or for a file outside the wiki the full path to it.</summary>
    public static string DisplayName(string path) => WikiPage.DisplayName(path);

    /// <summary>Shows nothing: the file was deleted, or the tab was emptied.</summary>
    private void Clear()
    {
        _path = null; _editable = false;
        _doc?.Release(); _doc = null;
        _loading = true;
        try { _editor.Document = _blank; } finally { _loading = false; }
        UpdateTitle(); ApplyMode();
        Opened?.Invoke(null);
    }

    private void OnWikiChanged() => OnWikiChanged(false);

    /// <param name="fromGit">The files were changed by git, which this page asked for: nothing of its own to wait out.</param>
    private void OnWikiChanged(bool fromGit)
    {
        if (_path is null) return;
        string full;
        try { full = Wiki.Resolve(_path); } catch { return; }
        if (!File.Exists(full)) { Clear(); return; }
        if (!_editable) { _ = RenderAsync(); return; }
        // Changed from outside (CLI, another editor, another window): pick it up unless there are unsaved edits here.
        if (Dirty || (!fromGit && DateTime.Now - _lastOwnWrite < TimeSpan.FromSeconds(1))) return;
        string disk;
        try { disk = File.ReadAllText(full); } catch { return; }
        if (disk == _saved || _doc is null) return;
        // Every tab of this file takes it (once: the others then find the disk and the document alike).
        _loading = true;
        try { _doc.TakeFromDisk(disk); } finally { _loading = false; }
        _ = RenderAsync();
    }

    // ---- open / save ----

    private void RememberPosition()
    {
        if (_path is null || !_editable) return;
        State.RememberWiki(_path, editor: _editor.VerticalOffset, caret: _editor.CaretOffset);
    }

    /// <summary>Opens a wiki file. <paramref name="line"/> (1-based) moves the editor and preview to that line.</summary>
    public void Open(string? path, int line = 0)
    {
        if (path is null) { UpdateTitle(); return; }
        var found = Wiki.FindPage(path);
        if (found is null) { Ui.Toast(this, "Page not found", path); return; }
        if (found == _path && line == 0) return;
        if (found != _path) _viewer?.Close();
        if (Dirty) Save();
        RememberPosition();
        if (!_navigating && _path is not null && found != _path)
        {
            // Following a link, picking a page or opening a file starts a new branch: what was ahead is gone.
            Remember(_back, _path);
            _forward.Clear();
        }
        var remembered = State.WikiPosition(found);
        var text = "";
        _loading = true;
        try
        {
            var editable = Wiki.IsEditable(found);
            // Taken before the old one is let go of: a tab reopening its own file keeps the document as it is.
            var doc = editable ? WikiDocument.Acquire(found, () => File.ReadAllText(Wiki.Resolve(found))) : null;
            if (!ReferenceEquals(doc, _doc)) _doc?.Release(); else doc?.Release();
            _doc = doc;
            if (found != _path) _modeHere = editable && WikiService.PreviewAddsNothing(found) ? 0 : null;
            _path = found;
            _editable = editable;
            ColourAs(found);
            _editor.Document = doc?.Doc ?? _blank;
            text = _editor.Text;
            _editor.IsReadOnly = !_editable;
            var caret = line > 0 ? OffsetOfLine(text, line) : Math.Clamp(remembered?.Caret ?? 0, 0, text.Length);
            _editor.CaretOffset = caret;
            _pendingPreviewScroll = remembered?.Preview ?? 0;
            var editorOffset = remembered?.Editor ?? 0;
            // The text box lays out after this call; scroll once it has.
            Dispatcher.UIThread.Post(() =>
            {
                if (_path != found) return;
                _loading = true;
                try
                {
                    var now = _editor.Text;
                    caret = Math.Min(caret, now.Length);
                    if (line > 0) { _editor.CaretOffset = caret; _editor.Select(caret, Math.Min(now.Length, EndOfLine(now, caret)) - caret); _editor.ScrollToLine(line); }
                    else _editor.ScrollEditorTo(editorOffset);
                }
                finally { _loading = false; }
            }, DispatcherPriority.Background);
        }
        catch (Exception ex) { Ui.Toast(this, "Could not open the page", ex.Message); }
        finally { _loading = false; }
        if (_path != found) return; // it could not be read
        State.RememberWiki(found);
        App.Services.Recent.NoteWiki(found);
        Avamux.Core.Diagnostics.Timeline.Note("wiki page opened", found);
        UpdateTitle();
        ApplyMode();
        if (EffectiveMode == 0) _ = RenderAsync();
        if (line > 0 && text.Length > 0) _ = ScrollPreviewToAsync(OffsetOfLine(text, line) / (double)text.Length);
        UpdateNavButtons();
        Opened?.Invoke(_path);
    }

    /// <summary>
    /// Markdown (and plain text, whose #tags count) is coloured as markdown; a file in a language the highlighter
    /// knows (HTML, JSON, Python …) as that language, with the colours the preview gives it.
    /// </summary>
    private void ColourAs(string path)
    {
        var language = WikiService.IsMarkdown(path) ? null : Syntax.LanguageOf(path);
        if (language is "markdown") language = null;
        _code.Language = language;
        _code.Enabled = language is not null;
        _colorizer.Enabled = language is null;
        _code.Invalidate();
        _colorizer.Invalidate();
    }

    /// <summary>The language the editor colours the open file as; null for markdown and plain text.</summary>
    internal string? EditorLanguage => _code.Enabled ? _code.Language : null;

    // ---- history ----

    private static void Remember(List<string> list, string path)
    {
        if (list.Count > 0 && list[^1] == path) return;
        list.Add(path);
        if (list.Count > MaxHistory) list.RemoveAt(0);
    }

    private void UpdateNavButtons()
    {
        _backButton.IsEnabled = _back.Count > 0;
        _forwardButton.IsEnabled = _forward.Count > 0;
    }

    /// <summary>The formatting bar's buttons, for commands: the selection or the word at the caret.</summary>
    public void Format(Avamux.Core.Text.MarkdownStyle style) { _ = WithOtherSelectionAsync(() => _format.Apply(style)); FocusEditor(); }
    /// <summary>The Insert button: a picture or file copied into the wiki and linked.</summary>
    public Task InsertFile() => InsertFileAsync();
    /// <summary>Follows the link at the caret; false when there is none.</summary>
    public bool FollowLinkAtCaret(bool newTab)
    {
        if (_slot.Extras is { } other)
        {
            _ = Task.Run(async () =>
            {
                if (await other.SelectionAsync() is { } at)
                    Dispatcher.UIThread.Post(() => { if (LinkAtOffset(at.Start) is { } l) FollowLink(l, newTab); });
            });
            return true;
        }
        if (LinkAtOffset(_editor.CaretOffset) is not { } link) return false;
        FollowLink(link, newTab);
        return true;
    }

    public void GoBack() => Walk(_back, _forward);
    public void GoForward() => Walk(_forward, _back);
    internal WikiGitMenu Git => _git;
    /// <summary>Saves unsaved edits (nothing happens when there are none, or the file can't be edited).</summary>
    public void SaveNow() { if (IsDirty) Save(); }

    /// <summary>Moves to the newest entry of <paramref name="from"/> that still exists, leaving the current page on <paramref name="to"/>.</summary>
    private void Walk(List<string> from, List<string> to)
    {
        while (from.Count > 0)
        {
            var target = from[^1];
            from.RemoveAt(from.Count - 1);
            if (Wiki.FindPage(target) is not { } found) continue; // deleted or moved since
            var here = _path;
            _navigating = true;
            try { Open(found); }
            finally { _navigating = false; }
            if (here is not null && here != _path) Remember(to, here);
            break;
        }
        UpdateNavButtons();
    }

    private static int OffsetOfLine(string text, int line)
    {
        var at = 0;
        for (var i = 1; i < line; i++)
        {
            var next = text.IndexOf('\n', at);
            if (next < 0) break;
            at = next + 1;
        }
        return at;
    }

    private static int EndOfLine(string text, int offset) => text.IndexOf('\n', offset) is >= 0 and var e ? e : text.Length;

    private void Save()
    {
        if (_path is null || !_editable || _doc is null) return;
        try
        {
            var text = _editor.Text;
            _lastOwnWrite = DateTime.Now;
            _doc.Saved = text;
            Wiki.Write(_path, text);
            _doc.NotifyState();
            UpdateTitle();
        }
        catch (Exception ex) { Ui.Toast(this, "Could not save the page", ex.Message); }
    }

    // ---- preview ----

    private async Task PreviewStartedAsync()
    {
        if (_previewReady) return;
        if (!await WebViews.WaitForAsync(_preview, "typeof window.setContent === 'function'")) { Log.Warn("wiki", "The preview page did not start."); return; }
        _previewReady = true;
        Avamux.Core.Diagnostics.Timeline.Note("wiki preview ready");
        await PushThemeAsync();
        await RenderAsync();
    }

    private async Task PushThemeAsync()
    {
        if (!_previewReady) return;
        try { await _preview.InvokeScript($"(function(){{ setTheme({JsonSerializer.Serialize(Themes.CssVariables(Ui.Theme))}); return 'ok'; }})()"); }
        catch (Exception ex) { Log.Warn("wiki", "Preview theme update failed: " + ex.Message); }
    }

    private async Task RenderAsync()
    {
        if (!_previewReady || EffectiveMode == 0) return;
        string html;
        var path = _path;
        try
        {
            if (path is null) html = "<p class=\"dim\">Select or create a page.</p>";
            else if (WikiService.IsMarkdown(path)) html = WikiService.Render(_editor.Text, sourceLines: true);
            else
            {
                var text = _editable ? _editor.Text : null; // read on this thread; rendering happens on another
                html = await Task.Run(() => Wiki.RenderFile(path, text));
            }
        }
        catch (Exception ex) { html = $"<p class=\"dim\">{System.Net.WebUtility.HtmlEncode(ex.Message)}</p>"; }
        if (path != _path) return;
        var folder = path is null ? "" : FolderOf(path);
        var scroll = _pendingPreviewScroll ?? 0;
        try
        {
            var tasks = _editable && path is not null && WikiService.IsMarkdown(path);
            await _preview.InvokeScript($"(function(){{ syncEnabled = {(SyncActive ? "true" : "false")}; tasksEditable = {(tasks ? "true" : "false")}; setContent({JsonSerializer.Serialize(html)}, {JsonSerializer.Serialize(folder)}, {JsonSerializer.Serialize(path ?? "")}, {scroll.ToString(System.Globalization.CultureInfo.InvariantCulture)}); return 'ok'; }})()");
            // Side by side, the new text is shown where the editor is.
            QueueSyncPreview();
            Avamux.Core.Diagnostics.Timeline.Note("wiki rendered", path);
        }
        catch (Exception ex) { Log.Warn("wiki", "Preview update failed: " + ex.Message); }
    }

    private readonly PluginMenus.WebMenu _previewMenu = new();

    private async Task AddPreviewMenuItemsAsync(string selection)
    {
        var items = _previewMenu.Items(new Avamux.Plugins.MenuContext
        {
            Menu = Avamux.Plugins.Menus.WikiPreview, WikiPath = _path, SelectedText = selection, Editor = _editable ? EditorAccess : null,
        });
        if (items.Count == 0) return;
        try { await _preview.InvokeScript($"(function(){{ addMenuItems({items.ToJsonString()}); return 'ok'; }})()"); }
        catch (Exception ex) { Log.Warn("wiki", "Could not add plugin items to the preview's menu: " + ex.Message); }
    }

    // ---- another editor in the built-in one's place (Settings → Editors → Wiki pages: avim) ----

    /// <summary>This tab's own choice of editor (a provider id), over Settings → Editors; null follows the setting.</summary>
    internal string? EditorChoice { get => _slot.Choice; set => _slot.Choice = value; }
    /// <summary>The editor this tab shows: "built-in", or another's id (avim).</summary>
    internal string EditorShown => _slot.ProviderId;
    /// <summary>For tests and commands: the editor shown in the built-in one's place, if any.</summary>
    internal IEmbeddedEditor? OtherEditor => _slot.Other;

    private EditorRequest DescribeForEditor()
    {
        var markdown = _path is not null && WikiService.IsMarkdown(_path);
        string? file = null;
        try { if (_path is not null && _editable) file = Wiki.Resolve(_path); } catch { }
        return new EditorRequest
        {
            Place = Avamux.Plugins.EditorPlaces.Wiki, FilePath = file, Title = _path ?? "",
            FileType = markdown ? "markdown" : _path is null ? "" : System.IO.Path.GetExtension(_path).TrimStart('.'),
            ReadOnly = !_editable, Modified = Dirty, Line = _editor.Document.GetLineByOffset(Math.Min(_editor.CaretOffset, _editor.Document.TextLength)).LineNumber,
            Actions = markdown
                ? [Avamux.Plugins.EditorActions.Follow, Avamux.Plugins.EditorActions.Format, Avamux.Plugins.EditorActions.Menu]
                : [Avamux.Plugins.EditorActions.Menu],
        };
    }

    /// <summary>Neovim was quit: :wq and :q close the tab; :q! and :cq first put the page back as last saved.</summary>
    private void OnEditorClosed(EditorClose how)
    {
        if (how is EditorClose.Discarded or EditorClose.Cancelled && _doc is { Dirty: true } doc)
        {
            _loading = true;
            try { doc.TakeFromDisk(doc.Saved); } finally { _loading = false; }
        }
        else if (Dirty) Save();
        CloseAsked?.Invoke();
    }

    /// <summary>The keys avim maps in a page's buffer: follow a link, format, the menu.</summary>
    private bool OnEditorAction(EditorAction action)
    {
        switch (action.Name)
        {
            case Avamux.Plugins.EditorActions.Follow:
                if (LinkAtOffset(action.Start) is not { } link) return false;
                // After the answer: following loads another page into the same nvim.
                Dispatcher.UIThread.Post(() => FollowLink(link));
                return true;
            case Avamux.Plugins.EditorActions.Format:
                if (!Enum.TryParse<Avamux.Core.Text.MarkdownStyle>(action.Argument, true, out var style) || !_editable) return false;
                Dispatcher.UIThread.Post(() => FormatRange(style, action.Start, action.Length));
                return true;
            case Avamux.Plugins.EditorActions.Menu:
                Dispatcher.UIThread.Post(() => ShowOtherMenu(action));
                return true;
        }
        return false;
    }

    private void FormatRange(Avamux.Core.Text.MarkdownStyle style, int start, int length)
    {
        if (_slot.Extras is not { } other) return;
        var doc = _editor.Document;
        var edit = Avamux.Core.Text.MarkdownFormat.Apply(doc.Text, Math.Min(start, doc.TextLength), Math.Min(length, doc.TextLength - Math.Min(start, doc.TextLength)), style);
        if (edit is null) return;
        doc.Replace(edit.Start, edit.Length, edit.Text);
        other.Select(edit.SelectionStart, edit.SelectionLength);
    }

    /// <summary>
    /// Runs something that works on the built-in editor's selection (the formatting bar) with the other editor's
    /// selection, then gives the other editor the selection it left. The text reaches it through the document.
    /// </summary>
    private async Task WithOtherSelectionAsync(Action act)
    {
        if (_slot.Extras is not { } other) { act(); return; }
        if (await other.SelectionAsync() is not { } sel) return;
        var length = _editor.Document.TextLength;
        var start = Math.Min(sel.Start, length);
        _editor.Select(start, Math.Min(sel.Length, length - start));
        act();
        other.Select(_editor.SelectionStart, _editor.SelectionLength);
        _slot.FocusEditor();
    }

    /// <summary>Plugins' items for the page (AI Actions …) in a menu over the other editor, for its selection.</summary>
    private void ShowOtherMenu(EditorAction at)
    {
        if (_path is null || _slot.Other?.Control is not Control control) return;
        var text = _editor.Document.Text;
        var start = Math.Min(at.Start, text.Length);
        var selected = text.Substring(start, Math.Min(at.Length, text.Length - start));
        _menuSelection = (start, selected.Length);
        var menu = new ContextMenu { Placement = PlacementMode.Pointer };
        PluginMenus.Attach(menu, () => new Avamux.Plugins.MenuContext
        {
            Menu = Avamux.Plugins.Menus.WikiEditor, WikiPath = _path, SelectedText = selected, Editor = _editable ? EditorAccess : null,
        });
        menu.Closed += (_, _) => _slot.FocusEditor();
        menu.Open(control);
        if (menu.Items.Count == 0)
        {
            menu.Close();
            Ui.Toast(this, "Nothing in the menu", "No plugin adds items for wiki pages (AI Actions does, when it is on).");
        }
    }

    /// <summary>The other editor's selection when its menu opened: what plugins' edits replace.</summary>
    private (int Start, int Length)? _menuSelection;

    private EditorBridge? _editorAccess;
    /// <summary>The open page as plugins see it (<see cref="Avamux.Plugins.IWikiEditor"/>).</summary>
    internal Avamux.Plugins.IWikiEditor EditorAccess => _editorAccess ??= new EditorBridge(this);

    private sealed class EditorBridge(WikiView page) : Avamux.Plugins.IWikiEditor
    {
        private TextEditor Editor => page._editor;
        public string Path => page._path ?? "";
        public string Text => Editor.Text;
        public string SelectedText => page._slot.Other is { } o ? Selection() is { } sel ? Editor.Document.GetText(sel.Start, sel.Length) : o.SelectedText : Editor.SelectedText;
        public bool IsReadOnly => !page._editable || Editor.IsReadOnly;

        /// <summary>With another editor (avim): the selection its menu was opened with, inside the text as it is now.</summary>
        private (int Start, int Length)? Selection() =>
            page._menuSelection is { } m && m.Start + m.Length <= Editor.Document.TextLength ? m : null;

        private void Check()
        {
            if (IsReadOnly) throw new InvalidOperationException("This page cannot be edited here.");
        }

        public void ReplaceSelection(string text)
        {
            Check();
            if (page._slot.Other is { } other)
            {
                if (Selection() is { } sel) { Editor.Document.Replace(sel.Start, sel.Length, text); page._menuSelection = (sel.Start, text.Length); }
                else other.ReplaceSelection(text);
                page._slot.FocusEditor();
                return;
            }
            Editor.TextArea.Selection.ReplaceSelectionWithText(text);
            Editor.Focus();
        }

        public void ReplaceText(string text)
        {
            Check();
            var offset = Editor.VerticalOffset;
            var caret = Math.Min(Editor.CaretOffset, text.Length);
            var doc = Editor.Document;
            doc.BeginUpdate();
            try { doc.Replace(0, doc.TextLength, text); }
            finally { doc.EndUpdate(); }
            Editor.CaretOffset = caret;
            Editor.ScrollEditorTo(offset);
        }

        public void InsertAfterSelection(string text)
        {
            Check();
            var doc = Editor.Document;
            var end = page._slot.Other is not null && Selection() is { } sel ? sel.Start + sel.Length
                : Editor.SelectionLength > 0 ? Editor.SelectionStart + Editor.SelectionLength : Editor.CaretOffset;
            var line = doc.GetLineByOffset(Math.Min(end, doc.TextLength));
            var insert = "\n" + text.TrimEnd('\n') + (line.NextLine is null ? "\n" : "");
            doc.Insert(line.EndOffset, insert);
            if (page._slot.Extras is { } other) { other.Select(line.EndOffset + 1, text.TrimEnd('\n').Length); return; }
            Editor.Select(line.EndOffset + 1, text.TrimEnd('\n').Length);
            Editor.ScrollToLine(line.LineNumber + 1);
        }

        public void Save() => page.Save();
    }

    // ---- scrolling the editor and the preview together (Settings → Wiki → Scroll editor and preview together) ----

    /// <summary>Both are shown, side by side, on a markdown page, and the setting is on.</summary>
    private bool SyncActive => App.Services.Config.Settings.Wiki.SyncScroll && EffectiveMode == 1 && _previewReady && _path is not null && WikiService.IsMarkdown(_path);
    /// <summary>Until then, editor scrolls are the editor following the preview, and are not sent back to it.</summary>
    private DateTime _editorQuietUntil;
    private bool _syncQueued, _syncSending, _syncAgain;
    /// <summary>The first line the other editor (avim) shows, as it last said.</summary>
    private double _otherTop = 1;

    /// <summary>The line at the top of the editor, counted from 1, with how far into it the top is as a fraction.</summary>
    internal double EditorTopLine()
    {
        var view = _editor.TextArea.TextView;
        var doc = _editor.Document;
        if (doc is null || doc.LineCount == 0) return 1;
        var top = view.VerticalOffset;
        // The height tree knows every line's top, laid out or not; find the last line that starts at or above the top.
        int lo = 1, hi = doc.LineCount;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (view.GetVisualTopByDocumentLine(mid) <= top + 0.5) lo = mid; else hi = mid - 1;
        }
        var y0 = view.GetVisualTopByDocumentLine(lo);
        var y1 = lo < doc.LineCount ? view.GetVisualTopByDocumentLine(lo + 1) : view.DocumentHeight;
        return lo + (y1 > y0 ? Math.Clamp((top - y0) / (y1 - y0), 0, 1) : 0);
    }

    /// <summary>Puts the given line (fractional, from 1) at the top of the editor.</summary>
    internal void ScrollEditorToLine(double line)
    {
        if (_slot.Extras is { } other)
        {
            _editorQuietUntil = DateTime.UtcNow.AddMilliseconds(200);
            other.ScrollTo((int)Math.Round(line));
            return;
        }
        var view = _editor.TextArea.TextView;
        var doc = _editor.Document;
        if (doc is null || doc.LineCount == 0) return;
        var n = Math.Clamp((int)Math.Floor(line), 1, doc.LineCount);
        var y0 = view.GetVisualTopByDocumentLine(n);
        var y1 = n < doc.LineCount ? view.GetVisualTopByDocumentLine(n + 1) : view.DocumentHeight;
        _editorQuietUntil = DateTime.UtcNow.AddMilliseconds(200);
        _editor.ScrollEditorTo(y0 + (y1 - y0) * Math.Clamp(line - n, 0, 1));
    }

    /// <summary>Scrolls the preview to where the editor is, once layout has settled, one call at a time.</summary>
    private void QueueSyncPreview(int? otherTop = null)
    {
        if (otherTop is { } t) _otherTop = t;
        if (_syncQueued || !SyncActive) return;
        if (_syncSending) { _syncAgain = true; return; }
        _syncQueued = true;
        Dispatcher.UIThread.Post(async () =>
        {
            _syncQueued = false;
            if (!SyncActive) return;
            _syncSending = true;
            try
            {
                var top = _slot.Other is not null ? _otherTop : EditorTopLine();
                var line = top.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
                await _preview.InvokeScript($"(function(){{ syncEnabled = true; syncTo({line}, {_editor.Document.LineCount}); return 'ok'; }})()");
            }
            catch { /* the preview is reloading */ }
            finally { _syncSending = false; }
            if (_syncAgain) { _syncAgain = false; QueueSyncPreview(); }
        }, DispatcherPriority.Background);
    }

    private async Task ScrollPreviewToAsync(double fraction)
    {
        await Task.Delay(350); // after the render that Open started
        if (!_previewReady) return;
        try { await _preview.InvokeScript($"(function(){{ scrollToLine({fraction.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}); return 'ok'; }})()"); } catch { }
    }

    private void OnPreviewMessage(object? sender, WebMessageReceivedEventArgs e)
    {
        try
        {
            if (e.Body is not { Length: > 0 } body || JsonNode.Parse(body) is not JsonObject m) return;
            string? S(string key) => m[key]?.GetValue<string>();
            switch (S("t"))
            {
                case "ready": _ = PreviewStartedAsync(); break;
                case "open":
                    if (S("url") is not { } url) break;
                    if (url.StartsWith("http://") || url.StartsWith("https://") || url.StartsWith("mailto:") || url.StartsWith("ftp://")) Shell.Open(url);
                    else if (url.StartsWith("file:") && LocalFile(url) is { } local) _ = MarkdownFiles.OpenAsync(this, local);
                    break;
                case "copyText": _ = App.Services.Host.SetClipboardAsync(S("text") ?? ""); break;
                case "scroll":
                    if (S("path") is { } p && p == _path && m["y"] is { } y) { _pendingPreviewScroll = y.GetValue<double>(); State.RememberWiki(p, preview: _pendingPreviewScroll); }
                    break;
                case "sync":
                    // The reader scrolled the preview: the editor follows.
                    if (SyncActive && S("path") == _path && m["line"] is { } at) ScrollEditorToLine(at.GetValue<double>());
                    break;
                case "file": _ = FileActionAsync(S("a") ?? "", S("path") ?? ""); break;
                case "menu":
                    // Right-click in the preview (not on a picture): plugins add their items to its menu.
                    if (_path is not null) _ = AddPreviewMenuItemsAsync(S("sel") ?? "");
                    break;
                case "menuItem": _previewMenu.Pick(S("k")); break;
                case "tag":
                    if (S("tag") is { Length: > 0 } tag)
                    {
                        Host.ShowTag(tag);
                    }
                    break;
                case "page": FollowWikiPath(S("path") ?? "", S("tab")); break;
                case "task":
                    if (S("path") == _path && m["line"] is { } taskLine) ToggleTask(taskLine.GetValue<int>(), m["checked"]?.GetValue<bool>());
                    break;
            }
        }
        catch (Exception ex) { Log.Warn("wiki", "Bad message from the preview: " + ex.Message); }
    }

    /// <summary>
    /// A checkbox ticked in the preview: the "[ ]" of the task on that line of the page becomes "[x]" (or back), as
    /// an edit that can be undone. A line the preview got wrong (the text changed meanwhile) is put right by rendering again.
    /// </summary>
    private void ToggleTask(int line, bool? check)
    {
        if (!_editable || _path is null || !WikiService.IsMarkdown(_path)) return;
        var doc = _editor.Document;
        // The block that reported it starts on its line; a list item's own line is the one holding the box.
        for (var n = line; n >= 1 && n <= doc.LineCount && n < line + 2; n++)
        {
            var at = doc.GetLineByNumber(n);
            var text = doc.GetText(at);
            if (Core.Wiki.MarkdownTasks.Find(text) is not { } box) continue;
            if (check is { } on && on == box.Checked) return;
            doc.Replace(at.Offset + box.Column, 1, box.Checked ? " " : "x");
            return;
        }
        _ = RenderAsync();
    }

    /// <summary>Right-click actions on a picture and the buttons of a file view.</summary>
    private async Task FileActionAsync(string action, string path)
    {
        string full;
        try { full = Wiki.Resolve(path); } catch { return; }
        if (!File.Exists(full)) { Ui.Toast(this, "File not found", path); return; }
        switch (action)
        {
            case "show": Shell.ShowInFolder(full); break;
            case "open": Shell.Open(full); break;
            case "copyPath":
                await App.Services.Host.SetClipboardAsync(full);
                Ui.Toast(this, "Path copied", full);
                break;
            case "copy":
                var ok = TopLevel.GetTopLevel(this) is { } top && await ClipboardFiles.CopyImageAsync(top, full);
                Ui.Toast(this, ok ? "Picture copied" : "Could not copy the picture", ok ? Path.GetFileName(full) : "The clipboard did not accept it.");
                break;
        }
    }

    // ---- pictures in the editor ----

    /// <summary>Zooms in on a picture of the editor, over the editor's pane, as a click on one in the preview does.</summary>
    private void ZoomPicture(EditorPictures.PictureHit hit)
    {
        _viewer?.Close();
        var shown = hit.Shown;
        var viewer = new PictureViewer(shown?.Bitmap, shown?.Pixels ?? default, _pictures.FullPicture(hit), hit.Picture.Alt.Length > 0 ? hit.Picture.Alt : null)
        {
            MenuItems = () => PictureMenuItems(hit, inViewer: true),
        };
        viewer.Closed += () =>
        {
            if (_viewer == viewer) _viewer = null;
            if (_editorHost.IsVisible) _slot.FocusEditor();
        };
        _viewer = viewer;
        _editorLayers.Children.Add(viewer);
    }

    /// <summary>For tests: the picture zoomed in on in the editor's pane, if one is.</summary>
    internal PictureViewer? Viewer => _viewer;

    /// <summary>What a right-click on a picture offers, as in the preview: the file's actions, or the address's for one on the web.</summary>
    private List<object> PictureMenuItems(EditorPictures.PictureHit hit, bool inViewer)
    {
        var items = new List<object>();
        if (hit.Source.WikiPath is { } path)
        {
            items.Add(Ui.Item("Show in Folder", () => _ = FileActionAsync("show", path), icon: Icons.FolderOpen));
            items.Add(Ui.Item("Copy", () => _ = FileActionAsync("copy", path), icon: Icons.ContentCopy));
            items.Add(Ui.Item("Copy Path", () => _ = FileActionAsync("copyPath", path)));
            items.Add(new Separator());
            items.Add(Ui.Item("Open in Default App", () => _ = FileActionAsync("open", path), icon: Icons.OpenInNew));
            if (path != _path) items.Add(Ui.Item("Open in Wiki", () => FollowWikiPath(path)));
        }
        else if (hit.Source.Remote is { } url)
        {
            items.Add(Ui.Item("Copy Address", () => _ = App.Services.Host.SetClipboardAsync(url), icon: Icons.ContentCopy));
            items.Add(Ui.Item("Open in Browser", () => Shell.Open(url), icon: Icons.OpenInNew));
        }
        if (!inViewer && hit.Shown is { Bitmap: not null })
        {
            if (items.Count > 0) items.Add(new Separator());
            items.Add(Ui.Item("Zoom…", () => ZoomPicture(hit)));
        }
        return items;
    }

    // ---- links in the editor ----

    private Point? _menuPoint;

    private MarkdownLink? LinkAtPoint(Point point)
    {
        if (_path is null || !WikiService.IsMarkdown(_path) || _editor.GetPositionFromPoint(point) is not { } pos) return null;
        var line = _editor.Document.GetLineByNumber(pos.Line);
        // Past the end of a line the column is one after its last character, which no link covers.
        return MarkdownLinks.At(_editor.Document.GetText(line), pos.Column - 1);
    }

    /// <summary>The offset of the character at a point of the editor (or just past a line's end), if it is over text.</summary>
    private int? OffsetAtPoint(Point point) =>
        _editor.GetPositionFromPoint(point) is { } pos ? _editor.Document.GetOffset(pos.Line, Math.Min(pos.Column, _editor.Document.GetLineByNumber(pos.Line).Length + 1)) : null;

    private MarkdownLink? LinkAtOffset(int offset)
    {
        if (_path is null || !WikiService.IsMarkdown(_path)) return null;
        var line = _editor.Document.GetLineByOffset(Math.Clamp(offset, 0, _editor.Document.TextLength));
        return MarkdownLinks.At(_editor.Document.GetText(line), offset - line.Offset);
    }

    /// <summary>A wiki link's page, as a path in the wiki: [[name]] found by name, a relative link from this page's folder.</summary>
    private string WikiTarget(MarkdownLink link)
    {
        if (link.IsWikiLink) return Wiki.FindPage(link.Target) ?? link.Target;
        var target = link.Target;
        var hash = target.IndexOf('#');
        if (hash >= 0) target = target[..hash];
        try { target = Uri.UnescapeDataString(target); } catch { }
        var parts = new List<string>();
        foreach (var part in ((target.StartsWith('/') ? "" : FolderOf(_path ?? "") + "/") + target.TrimStart('/')).Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
            else parts.Add(part);
        }
        return string.Join('/', parts);
    }

    private static string? LocalFile(string url)
    {
        try { return new Uri(url).LocalPath; } catch { return null; }
    }

    // ---- tables ----

    /// <summary>
    /// The items for the table at an offset (none when there is no table there): rows and columns added, inserted
    /// and deleted, a column aligned, rows sorted, things moved, the table lined up, copied or deleted.
    /// </summary>
    private List<Control> TableMenuItems(int offset)
    {
        var items = new List<Control>();
        if (_path is null || !_editable || !WikiService.IsMarkdown(_path)) return items;
        var text = _editor.Document.Text;
        if (MarkdownTables.At(text, offset) is not { } table || table.CellAt(offset) is not var (row, column)) return items;
        var writable = !_editor.IsReadOnly;
        MenuItem Do(string header, TableAction action, string? tip = null, Geometry? icon = null)
        {
            var item = Ui.Item(header, () => ApplyTable(offset, action), writable && MarkdownTables.CanApply(table, row, column, action), icon);
            if (tip is not null) ToolTip.SetTip(item, tip);
            return item;
        }
        MenuItem Sub(string header, params Control[] children)
        {
            var sub = new MenuItem { Header = header };
            foreach (var child in children) sub.Items.Add(child);
            return sub;
        }
        items.Add(Do("Add Row Before", TableAction.AddRowBefore, row < 2 ? "Rows go under the header: this one is the first of them" : "A new row above this one", Icons.Table));
        items.Add(Do("Add Row After", TableAction.AddRowAfter, "A new row below this one"));
        items.Add(Do("Duplicate Row", TableAction.DuplicateRow));
        items.Add(Do("Delete Row", TableAction.DeleteRow, row < 2 ? "The header row stays: delete the table instead" : null));
        items.Add(new Separator());
        items.Add(Do("Add Column Before", TableAction.AddColumnBefore, "A new column to the left of this one"));
        items.Add(Do("Add Column After", TableAction.AddColumnAfter, "A new column to the right of this one"));
        items.Add(Do("Delete Column", TableAction.DeleteColumn));
        var align = table.Lines[1].Cells is var d && column < d.Count ? text[d[column].ContentStart..d[column].ContentEnd] : "";
        MenuItem Align(string header, TableAction action, bool current)
        {
            var item = Do(header, action);
            if (current) { item.ToggleType = MenuItemToggleType.Radio; item.IsChecked = true; }
            return item;
        }
        var (leftColon, rightColon) = (align.StartsWith(':'), align.Length > 1 && align.EndsWith(':'));
        items.Add(Sub("Align Column",
            Align("Left", TableAction.AlignLeft, leftColon && !rightColon),
            Align("Center", TableAction.AlignCenter, leftColon && rightColon),
            Align("Right", TableAction.AlignRight, !leftColon && rightColon),
            Align("Default", TableAction.AlignNone, !leftColon && !rightColon)));
        items.Add(new Separator());
        items.Add(Sub("Sort by Column",
            Do("Ascending (A → Z, 1 → 9)", TableAction.SortAscending),
            Do("Descending (Z → A, 9 → 1)", TableAction.SortDescending)));
        items.Add(Sub("Move",
            Do("Row Up", TableAction.MoveRowUp), Do("Row Down", TableAction.MoveRowDown),
            new Separator(),
            Do("Column Left", TableAction.MoveColumnLeft), Do("Column Right", TableAction.MoveColumnRight)));
        items.Add(Do("Reformat Table", TableAction.Reformat, "Pad the cells so the pipes line up"));
        items.Add(Ui.Item("Select Table", () =>
        {
            if (MarkdownTables.At(_editor.Document.Text, offset) is not { } t) return;
            _editor.Select(t.Start, t.End - t.Start);
            _editor.TextArea.Focus();
        }));
        void CopyAs(char separator)
        {
            var now = _editor.Document.Text;
            if (MarkdownTables.At(now, offset) is { } t) _ = App.Services.Host.SetClipboardAsync(MarkdownTables.ToDelimited(t, now, separator));
        }
        items.Add(Sub("Copy Table As",
            Ui.Item("Markdown", () =>
            {
                var now = _editor.Document.Text;
                if (MarkdownTables.At(now, offset) is { } t) _ = App.Services.Host.SetClipboardAsync(now[t.Start..t.End] + "\n");
            }),
            Ui.Item("CSV", () => CopyAs(',')),
            Ui.Item("Tab-Separated (for spreadsheets)", () => CopyAs('\t'))));
        items.Add(Do("Delete Table", TableAction.Delete));
        return items;
    }

    /// <summary>Changes the table at an offset as one step of undo, and leaves the caret where the change happened.</summary>
    private void ApplyTable(int offset, TableAction action) => ApplyTableEdit(MarkdownTables.Apply(_editor.Document.Text, offset, action));

    private void ApplyTableEdit(MarkdownEdit? edit)
    {
        if (edit is null || _editor.IsReadOnly) return;
        var doc = _editor.Document;
        if (doc.GetText(edit.Start, edit.Length) != edit.Text) doc.Replace(edit.Start, edit.Length, edit.Text);
        if (edit.SelectionLength > 0) _editor.Select(edit.SelectionStart, edit.SelectionLength);
        else { _editor.SelectionLength = 0; _editor.CaretOffset = edit.SelectionStart; }
        _editor.TextArea.Caret.BringCaretToView();
        _editor.TextArea.Focus();
    }

    /// <summary>Tab and Shift+Tab in a table go from cell to cell (lining the table up); true when the key was used so.</summary>
    private bool TabInTable(bool back)
    {
        if (_path is null || !_editable || _editor.IsReadOnly || !WikiService.IsMarkdown(_path)) return false;
        var doc = _editor.Document;
        // A selection over several lines is indented as usual.
        if (_editor.SelectionLength > 0 && doc.GetLineByOffset(_editor.SelectionStart).LineNumber != doc.GetLineByOffset(_editor.SelectionStart + _editor.SelectionLength).LineNumber) return false;
        var edit = MarkdownTables.NextCell(doc.Text, _editor.CaretOffset, back);
        if (edit is null) return false;
        ApplyTableEdit(edit);
        return true;
    }

    private List<Control> LinkMenuItems(MarkdownLink link)
    {
        var items = new List<Control>();
        var copy = link.Kind switch { LinkKind.Wiki => WikiTarget(link), _ => link.Target };
        switch (link.Kind)
        {
            case LinkKind.Web: items.Add(Ui.Item("Open in Browser", () => FollowLink(link), icon: Icons.OpenInNew)); break;
            case LinkKind.File:
                var file = LocalFile(link.Target);
                if (file is not null && MarkdownFiles.Handles(file) && File.Exists(file))
                {
                    // Both ways, whatever Settings → Wiki says a click does.
                    items.Add(Ui.Item("Open in avamux", () => MarkdownFiles.OpenInAvamux(file, this), icon: Icons.OpenInNew));
                    items.Add(Ui.Item("Open in Default App", () => Shell.Open(file)));
                }
                else items.Add(Ui.Item("Open", () => FollowLink(link), file is not null && (File.Exists(file) || Directory.Exists(file)), Icons.OpenInNew));
                items.Add(Ui.Item("Show in Folder", () => Shell.ShowInFolder(file!), file is not null && (File.Exists(file) || Directory.Exists(file)), Icons.FolderOpen));
                break;
            case LinkKind.Wiki:
                items.Add(Ui.Item("Open", () => FollowLink(link), icon: Icons.OpenInNew));
                items.Add(Ui.Item("Open in New Tab", () => FollowLink(link, newTab: true)));
                items.Add(Ui.Item("Open to the Side", () => FollowWikiPath(WikiTarget(link), "side"), icon: Icons.SplitRight));
                break;
        }
        items.Add(Ui.Item("Copy Link", () => { _ = App.Services.Host.SetClipboardAsync(copy); }, icon: Icons.ContentCopy));
        if (link.Label.Length > 0 && link.Label != link.Target)
            items.Add(Ui.Item("Copy Link Text", () => { _ = App.Services.Host.SetClipboardAsync(link.Label); }));
        return items;
    }

    private void FollowLink(MarkdownLink link, bool newTab = false)
    {
        switch (link.Kind)
        {
            case LinkKind.Web:
                if (Regex.IsMatch(link.Target, "^(https?|ftp|mailto):", RegexOptions.IgnoreCase)) Shell.Open(link.Target);
                break;
            case LinkKind.File:
                if (LocalFile(link.Target) is { } file) _ = MarkdownFiles.OpenAsync(this, file);
                else Ui.Toast(this, "File not found", link.Target);
                break;
            case LinkKind.Wiki: FollowWikiPath(WikiTarget(link), newTab ? "new" : null); break;
        }
    }

    /// <summary>Opens a page of the wiki, or offers to create it.</summary>
    /// <param name="tab">Where: null in this tab, "new" in a new tab beside it, "side" in the group to the right (made if there is none).</param>
    private void FollowWikiPath(string target, string? tab = null)
    {
        if (Wiki.FindPage(target) is { } page)
        {
            if (tab is null || page == _path && tab == "new") Open(page);
            else Host.OpenFrom(this, page, tab == "side" ? WikiPlace.Side : WikiPlace.NewTab);
        }
        else _ = OfferCreateAsync(target);
    }

    private async Task OfferCreateAsync(string target)
    {
        if (target.Length == 0) return;
        // Beside a file outside the wiki, a missing file is just missing: pages are only made in the wiki.
        if (WikiService.IsExternal(target) || WikiService.IsExternal(_path)) { Ui.Toast(this, "File not found", target); return; }
        if (!await Ui.ConfirmAsync(Ui.Owner(this), "Create page", $"\"{target}\" does not exist yet. Create it?", "Create")) return;
        Ui.Try(this, () => Open(Wiki.Write(target, $"# {Path.GetFileNameWithoutExtension(target)}\n\n")));
    }

    // ---- inserting ----

    private void InsertText(string text)
    {
        // Through the selection so the insert is one undo step and keeps the scroll position.
        _editor.TextArea.Selection.ReplaceSelectionWithText(text);
        _editor.TextArea.Focus();
    }

    /// <summary>
    /// Paste into the editor. Copied files and pictures are stored next to the page and linked (pictures show
    /// inline in the preview); anything else is pasted as text.
    /// </summary>
    private async Task PasteAsync()
    {
        if (_path is null || !_editable || TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            if (WikiService.IsMarkdown(_path))
            {
                var folder = FolderOf(_path);
                var files = await ClipboardFiles.FilesAsync(top);
                if (files.Count > 0)
                {
                    InsertText(string.Join("\n", files.Select(f => WikiService.LinkMarkdown(Path.GetFileName(Wiki.Import(f, folder))))));
                    return;
                }
                // Text wins when both are offered: programs that copy rich text often add a rendered picture of it.
                var text = top.Clipboard is { } c ? await c.TryGetTextAsync() : null;
                if (string.IsNullOrEmpty(text) && await ClipboardFiles.PngAsync(top) is { } png)
                {
                    var name = Path.GetFileName(Wiki.ImportBytes(png, folder, $"Pasted image {DateTime.Now:yyyyMMdd-HHmmss}.png"));
                    InsertText(WikiService.LinkMarkdown(name));
                    Ui.Toast(this, "Picture pasted", $"Saved as {name} next to this page.");
                    return;
                }
                if (!string.IsNullOrEmpty(text)) InsertText(text);
                return;
            }
            if (top.Clipboard is { } clip && await clip.TryGetTextAsync() is { Length: > 0 } plain) InsertText(plain);
        }
        catch (Exception ex) { Ui.Toast(this, "Could not paste", ex.GetBaseException().Message); }
    }

    private bool CanTakeFiles => _path is not null && _editable && WikiService.IsMarkdown(_path);

    private static IReadOnlyList<string> DroppedFiles(DragEventArgs e) =>
        e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).Where(p => p is not null && File.Exists(p)).Select(p => p!).ToList() ?? [];

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (!CanTakeFiles || DroppedFiles(e).Count == 0) return;
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (!CanTakeFiles) return;
        var files = DroppedFiles(e);
        if (files.Count == 0) return;
        e.Handled = true;
        // Drop where the pointer is when it is over the text; otherwise at the caret.
        if (_editorHost.IsVisible && _editor.GetPositionFromPoint(e.GetPosition(_editor)) is { } at)
            _editor.CaretOffset = _editor.Document.GetOffset(at.Line, at.Column);
        var added = new List<string>();
        foreach (var file in files)
        {
            try { added.Add(WikiService.LinkMarkdown(Path.GetFileName(Wiki.Import(file, FolderOf(_path!))))); }
            catch (Exception ex) { Ui.Toast(this, "Could not add " + Path.GetFileName(file), ex.GetBaseException().Message); }
        }
        if (added.Count == 0) return;
        InsertText(string.Join("\n", added));
        Ui.Toast(this, added.Count == 1 ? "File added" : $"{added.Count} files added", "Copied next to this page and linked.");
    }

    private async Task InsertFileAsync()
    {
        if (_path is null || !WikiService.IsMarkdown(_path)) { Ui.Toast(this, "Open a page first"); return; }
        var files = await Ui.Owner(this).StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Insert a picture or file", AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("Pictures") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp", "*.svg", "*.bmp", "*.avif"] }, FilePickerFileTypes.All],
        });
        foreach (var file in files)
        {
            if (file.TryGetLocalPath() is not { } local) continue;
            Ui.Try(this, () => InsertText(WikiService.LinkMarkdown(Path.GetFileName(Wiki.Import(local, FolderOf(_path))))), "Could not import the file");
        }
    }

}
