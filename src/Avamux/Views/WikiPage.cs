using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avamux.Core;
using Avamux.Core.Wiki;
using AvaloniaEdit;

namespace Avamux.Views;

/// <summary>Where a page opens: in the tab in front, a new tab, a group to the right or below, or a window of its own.</summary>
public enum WikiPlace { Here, NewTab, Side, Below, Window }

/// <summary>Wiki tabs in a window of their own (a tab moved out of the Wiki page, or an entry opened in a window).</summary>
public sealed class WikiWindow : AppWindow
{
    private static readonly List<WikiWindow> Shown = [];

    public WikiWindow(string path) : this(path, null) { }

    internal WikiWindow(string path, (List<string> Back, List<string> Forward)? history)
    {
        Icon = AppIcon.Window;
        Width = 1040; Height = 720; MinWidth = 420; MinHeight = 300;
        Page = new WikiPage(path, history);
        Body = Page;
        Title = PageTitle.Compose(WikiPage.DisplayName(path), "Wiki");
        Page.Opened += p => Title = PageTitle.Compose(p is null ? null : WikiPage.DisplayName(p), "Wiki");
        Page.Emptied += Close;
        Opened += (_, _) => Shown.Add(this);
        Closing += (_, e) =>
        {
            // Closed by hand (not avamux quitting): with no tab open in the main window's wiki, its tabs go there.
            if (!e.Cancel && e.CloseReason == WindowCloseReason.WindowClosing) Page.HandBackToMain();
            Page.Leave();
        };
        Closed += (_, _) => Shown.Remove(this);
    }

    public WikiPage Page { get; }

    /// <summary>The wiki windows open now, for "Move to …" menus.</summary>
    public static IReadOnlyList<WikiWindow> All => Shown;

    public static WikiWindow Show(string path, Control? near = null) => Show(path, near, null);

    internal static WikiWindow Show(string path, Control? near, (List<string> Back, List<string> Forward)? history, PixelPoint? at = null)
    {
        var window = new WikiWindow(path, history);
        if (near is not null && TopLevel.GetTopLevel(near) is Window w) { window.Width = Math.Max(640, w.Width * 0.75); window.Height = Math.Max(420, w.Height * 0.8); }
        if (at is { } p) { window.WindowStartupLocation = WindowStartupLocation.Manual; window.Position = new PixelPoint(Math.Max(0, p.X - 120), Math.Max(0, p.Y - 16)); }
        window.Show();
        return window;
    }
}

/// <summary>
/// The wiki: a sidebar (folders and tags) beside any number of tabs, each one file (<see cref="WikiView"/>). Tabs
/// sit in groups, and groups split side by side or one above the other. A tab can be moved to another group, to a
/// window of its own (dragged out, or from its menu), and back.
/// </summary>
public sealed class WikiPage : UserControl, IPage
{
    private readonly TreeView _tree = new() { Background = Brushes.Transparent };
    /// <summary>The tree's selection is moving by arrow keys: the page isn't opened until Enter.</summary>
    private long _keyMoveAt = long.MinValue / 2;
    private readonly Grid _layout = new() { ColumnDefinitions = new ColumnDefinitions("250,Auto,*") };
    private readonly GridSplitter _sidebarSplitter = new() { Classes = { "divider" }, ResizeDirection = GridResizeDirection.Columns };
    private readonly Border _treeHost;
    private readonly WikiTagsPane _tagsPane;
    private readonly DockPanel _explorer;
    private readonly Button _explorerTab, _tagsTab, _recentTab;
    /// <summary>The Recent view (Settings → Open and Recent → Recent view in the wiki's sidebar).</summary>
    private readonly RecentList _recentPane;
    /// <summary>The pane tabs' labels: the tabs not chosen drop theirs when the sidebar is too narrow for all three.</summary>
    private readonly Dictionary<Button, TextBlock> _tabLabels = [];
    private StackPanel _tabRow = null!;
    /// <summary>A window's tabs (rather than the Wiki page in the main window): its layout is not remembered, and its sidebar starts folded away.</summary>
    private readonly bool _window;
    private bool _windowSidebar;
    private string? _selectedFolder;  // folder new pages go into
    private bool _buildingTree;
    /// <summary>An entry's right-click menu is open: the tree is not built again under it (it would close), only once it closes.</summary>
    private ContextMenu? _treeMenu;
    private ContextMenu? _rootMenu;   // the menu of the space below the tree's entries
    private bool _treeStale;

    // ---- tabs and splits ----
    private readonly Border _workspace = new();
    private WikiSplit _root = null!;
    private WikiGroup _active = null!;

    private static WikiService Wiki => App.Services.Wiki;
    private static UiStateStore State => App.Services.Ui;

    /// <summary>The tab in front of the active group, if it has any.</summary>
    internal WikiView? ActiveView => _active.Selected?.View;

    /// <summary>The wiki path of the file open in the active tab, if any.</summary>
    public string? CurrentPath => ActiveView?.CurrentPath;

    /// <summary>Raised with the wiki path whenever the active tab shows another file (or another tab becomes active).</summary>
    public event Action<string?>? Opened;
    /// <summary>Raised when a window's last tab has gone (the window then closes).</summary>
    public event Action? Emptied;

    /// <param name="standalone">When given, the page is a window's: it starts with this file in one tab, the sidebar folded away.</param>
    public WikiPage(string? standalone = null) : this(standalone, null) { }

    internal WikiPage(string? standalone, (List<string> Back, List<string> Forward)? history)
    {
        _window = standalone is not null;
        if (!_window) _primary = new WeakReference<WikiPage>(this);
        Focusable = true;
        // Which wiki was used last (this page or a wiki window's): a click or the keyboard anywhere in it.
        AddHandler(GotFocusEvent, (_, _) => MarkUsed(), Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerPressedEvent, (_, _) => { _focusQuietUntil = 0; MarkUsed(); }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, (_, _) => _focusQuietUntil = 0, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        // A right-click opens an entry's menu without picking the entry: picking a page opens it, which builds the
        // tree again and takes away the entry the menu was for.
        _tree.AddHandler(PointerPressedEvent, (_, e) =>
        {
            var p = e.GetCurrentPoint(_tree).Properties;
            if (p.IsRightButtonPressed) e.Handled = true;
            // A middle click opens a page in a new tab.
            else if (p.IsMiddleButtonPressed && (e.Source as Visual)?.FindAncestorOfType<TreeViewItem>(true)?.Tag is WikiNode { IsFolder: false } node)
            {
                e.Handled = true;
                OpenIn(node.Path, WikiPlace.NewTab);
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        // A right-click below the entries (or with every folder closed) opens the menu of the wiki's root, for a new
        // page or folder at the top. An entry's own menu has handled the request before it gets here.
        _tree.ContextRequested += (_, e) =>
        {
            if (e.Handled) return;
            e.Handled = true;
            _rootMenu ??= NodeMenu(new WikiNode("Wiki", "", true, []));
            _rootMenu.Open(_tree);
        };
        _tree.SelectionChanged += (_, _) =>
        {
            if (_buildingTree || (_tree.SelectedItem as TreeViewItem)?.Tag is not WikiNode node) return;
            _selectedFolder = node.IsFolder ? node.Path : FolderOf(node.Path);
            if (!node.IsFolder && node.Path != CurrentPath && Environment.TickCount64 - _keyMoveAt > 400) Open(node.Path);
        };
        // Ctrl+Shift+E folds the sidebar; Ctrl+T, Ctrl+W, Ctrl+PageUp / PageDown and Ctrl+\ work the tabs.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
            if (!ctrl || e.KeyModifiers.HasFlag(KeyModifiers.Alt)) return;
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            switch (e.Key)
            {
                case Key.E when shift: ToggleSidebar(null); break;
                case Key.T when !shift: NewTab(_active); break;
                case Key.W when !shift: if (_active.Selected is { } tab) CloseTab(_active, tab); break;
                case Key.PageUp when !shift: _active.Step(-1); break;
                case Key.PageDown when !shift: _active.Step(1); break;
                case Key.OemPipe or Key.OemBackslash: Split(_active, down: shift); break;
                default: return;
            }
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        var treeBar = new Border
        {
            Padding = new Thickness(8, 5), BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 0, 0, 1),
            Child = Ui.Row(0,
                Ui.IconButton(Icons.Plus, "New page in the selected folder", () => _ = NewPageAsync(), "Page"),
                Ui.IconButton(Icons.FolderOpen, "New folder", () => _ = NewFolderAsync(), "Folder"),
                Ui.IconButton(Icons.Pencil, "Rename or move the selected page or folder", () => _ = RenameAsync(SelectedNode)),
                Ui.IconButton(Icons.Delete, "Delete the selected page or folder", () => _ = DeleteAsync(SelectedNode))),
        };
        _explorer = new DockPanel { Children = { treeBar.Dock(Dock.Top), _tree } };
        _tagsPane = new WikiTagsPane((page, line) => Open(page, line));
        _explorerTab = PaneTab(Icons.FileTree, "Explorer", "The wiki's folders and files", "explorer");
        _tagsTab = PaneTab(Icons.Tag, "Tags", "Every #tag in the wiki, and the pages carrying each", "tags");
        _recentTab = PaneTab(Icons.History, "Recent", "Files, folders and wiki pages opened recently", "recent");
        _recentPane = new RecentList(this);
        var paneSwitch = new Border
        {
            Padding = new Thickness(6, 4, 6, 0), BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new DockPanel
            {
                Children =
                {
                    Ui.Apply(Ui.IconButton(Icons.ChevronLeft, "Hide the sidebar (Ctrl+Shift+E)", () => ToggleSidebar(false)), b => b.VerticalAlignment = VerticalAlignment.Top).Dock(Dock.Right),
                    (_tabRow = Ui.Apply(Ui.Row(1, _explorerTab, _tagsTab, _recentTab), r => r.ClipToBounds = true)),
                },
            },
        };
        _treeHost = new Border
        {
            Background = Ui.Tk("bgSide"),
            Child = new DockPanel { Children = { paneSwitch.Dock(Dock.Top), new Panel { Children = { _explorer, _tagsPane, _recentPane } } } },
        };
        Regions.Mark(_treeHost, "Sidebar", () =>
        {
            if (_tagsPane.IsVisible) return Regions.FocusFirst(_tagsPane);
            if (_recentPane.IsVisible) return _recentPane.FocusFirst() || Regions.FocusFirst(_recentPane);
            var item = _tree.GetVisualDescendants().OfType<TreeViewItem>().FirstOrDefault(i => i.IsSelected) ?? _tree.GetVisualDescendants().OfType<TreeViewItem>().FirstOrDefault();
            return item?.Focus(NavigationMethod.Directional) ?? _tree.Focus(NavigationMethod.Tab);
        });
        // Arrows move through the tree without opening each page on the way; Enter opens.
        _tree.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is not (Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)) return;
            _keyMoveAt = Environment.TickCount64;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        ListKeys.Attach(_tree, new ListActions
        {
            Selected = () => (_tree.SelectedItem as TreeViewItem)?.Tag,
            // Enter on a page opens it and moves on to its editor, ready to type (the tree is built again, so the
            // entry that had the keyboard is gone anyway).
            Open = o => { if (o is WikiNode n) { if (n.IsFolder) { if (_tree.SelectedItem is TreeViewItem ti) ti.IsExpanded = !ti.IsExpanded; } else { Open(n.Path); FocusActiveSoon(); } } },
            OpenLabel = "Open",
            Delete = o => { if (o is WikiNode n) _ = DeleteAsync(n); },
            Rename = o => { if (o is WikiNode n) _ = RenameAsync(n); }, RenameLabel = "Rename or move",
            Toggle = o => { if (o is WikiNode { IsFolder: false } n) OpenIn(n.Path, WikiPlace.NewTab); }, ToggleLabel = "Open in a new tab",
            Applies = (o, key) => key != "Space" || o is WikiNode { IsFolder: false },
            Name = o => (o as WikiNode)?.Path,
        });
        ShowPane(State.Data.WikiPane);
        _tabRow.SizeChanged += (_, _) => FitPaneTabs();
        // The Recent view comes and goes with its setting.
        var recentSetting = Ui.Debounced(() =>
        {
            var on = App.Services.Config.Settings.Recent.WikiSidebar;
            if (_recentTab.IsVisible == on) return;
            _recentTab.IsVisible = on;
            if (!on && _recentPane.IsVisible) ShowPane("explorer");
            else FitPaneTabs();
        });
        AttachedToVisualTree += (_, _) => { App.Services.Config.Changed += recentSetting; recentSetting(); };
        DetachedFromVisualTree += (_, _) => App.Services.Config.Changed -= recentSetting;
        _layout.Children.Add(_treeHost);
        _layout.Children.Add(_sidebarSplitter.At(0, 1));
        _layout.Children.Add(_workspace.At(0, 2));
        // Dragging the divider sets the sidebar's width; it is remembered when let go.
        _sidebarSplitter.DragCompleted += (_, _) =>
        {
            State.Data.WikiSidebarWidth = Math.Round(_layout.ColumnDefinitions[0].ActualWidth);
            State.SaveSoon();
        };
        Content = _layout;

        // The tabs: one window's file in one tab, or the Wiki page's tabs and splits as last left.
        if (standalone is not null)
        {
            _active = new WikiGroup(this);
            _root = new WikiSplit { Group = _active };
            _active.Add(new WikiTab { Path = standalone, History = history }, select: false);
        }
        else
        {
            WikiGroup? active = null;
            _root = Restore(State.Data.WikiLayout, ref active) ?? new WikiSplit { Group = new WikiGroup(this) };
            _active = active ?? FirstGroup(_root);
            if (Groups().All(g => g.Tabs.Count == 0) && (Wiki.FindPage("Home") ?? Wiki.Pages().FirstOrDefault(WikiService.IsMarkdown)) is { } start)
                _active.Add(new WikiTab { Path = start }, select: false);
        }
        BuildWorkspace();
        foreach (var g in Groups()) g.Select(g.Selected ?? g.Tabs.FirstOrDefault());
        ApplySidebar();

        // The tree follows the wiki's files; tabs follow pages that are renamed or moved.
        var changed = Ui.Debounced(BuildTree, 150);
        Action<string, string, bool> moved = OnMoved;
        AttachedToVisualTree += (_, _) => { Wiki.Changed += changed; App.Services.Repos.Changed += changed; WikiDocument.Moved += moved; };
        DetachedFromVisualTree += (_, _) => { Wiki.Changed -= changed; App.Services.Repos.Changed -= changed; WikiDocument.Moved -= moved; };
        BuildTree();
        ViewChanged();
    }

    // ---- the sidebar ----

    private Button PaneTab(Geometry icon, string label, string tip, string pane)
    {
        var text = new TextBlock { Text = label, FontSize = 12.5 };
        var b = new Button { Classes = { "tab" }, Padding = new Thickness(7, 4), Content = Ui.Row(4, new PathIcon { Data = icon, Width = 12, Height = 12 }, text) };
        _tabLabels[b] = text;
        ToolTip.SetTip(b, tip);
        b.Click += (_, _) => ShowPane(pane);
        return b;
    }

    /// <summary>Shows the folder tree ("explorer"), the Tags view or the Recent view in the left pane, and remembers the choice.</summary>
    public void ShowPane(string pane)
    {
        // The Recent view only while its setting is on.
        if (pane == "recent" && !App.Services.Config.Settings.Recent.WikiSidebar) pane = "explorer";
        if (pane is not ("tags" or "recent")) pane = "explorer";
        _explorer.IsVisible = pane == "explorer";
        _tagsPane.IsVisible = pane == "tags";
        _recentPane.IsVisible = pane == "recent";
        _recentTab.IsVisible = App.Services.Config.Settings.Recent.WikiSidebar;
        _explorerTab.Classes.Set("on", pane == "explorer");
        _tagsTab.Classes.Set("on", pane == "tags");
        _recentTab.Classes.Set("on", pane == "recent");
        if (State.Data.WikiPane != pane) { State.Data.WikiPane = pane; State.SaveSoon(); }
        FitPaneTabs();
    }

    /// <summary>
    /// The pane tabs with their labels when they fit beside the chevron; else the tabs not chosen show only their
    /// icon (their tooltips still say what they are).
    /// </summary>
    private void FitPaneTabs()
    {
        if (_tabRow is null || _tabRow.Bounds.Width <= 0) return;
        foreach (var label in _tabLabels.Values) label.IsVisible = true;
        var needed = 0.0;
        foreach (var tab in _tabLabels.Keys.Where(t => t.IsVisible))
        {
            tab.Measure(Size.Infinity);
            needed += tab.DesiredSize.Width + _tabRow.Spacing;
        }
        if (needed <= _tabRow.Bounds.Width) return;
        foreach (var (tab, label) in _tabLabels) label.IsVisible = tab.Classes.Contains("on");
    }

    /// <summary>Gives the keyboard to the Recent view's first entry.</summary>
    public void FocusRecent() => Avalonia.Threading.Dispatcher.UIThread.Post(() => _recentPane.FocusFirst());

    /// <summary>Switches the left pane to Tags and lists the pages carrying <paramref name="tag"/>.</summary>
    public void ShowTag(string tag)
    {
        if (!SidebarShown) ToggleSidebar(true);
        ShowPane("tags");
        _tagsPane.Show(tag);
    }

    internal WikiTagsPane TagsPane => _tagsPane;
    /// <summary>Whether the left pane shows the tags (rather than the folders).</summary>
    public bool IsShowingTags => _tagsPane.IsVisible;
    /// <summary>Whether the left pane shows the folder tree (rather than Tags or Recent).</summary>
    public bool IsShowingExplorer => _explorer.IsVisible;
    internal RecentList RecentPane => _recentPane;
    internal Button RecentTab => _recentTab;

    /// <summary>
    /// A see-through selection in the accent colour: the markdown's own colours stay readable under it (links are
    /// drawn in the accent colour, and vanished under the default solid one).
    /// </summary>
    internal static void TintSelection(TextEditor editor)
    {
        editor.TextArea.SelectionBrush = new SolidColorBrush(Ui.Color("accent"), 0.32);
        editor.TextArea.SelectionForeground = null;
        editor.TextArea.SelectionBorder = null;
    }

    /// <summary>Whether the left pane (folders and tags) is showing. A window's starts folded away and is not remembered.</summary>
    public bool SidebarShown => _window ? _windowSidebar : !State.Data.WikiSidebarHidden;

    /// <summary>Shows (true), hides (false) or toggles (null) the left pane, and remembers it.</summary>
    public void ToggleSidebar(bool? show)
    {
        var hidden = !(show ?? !SidebarShown);
        if (hidden == !SidebarShown) { ApplySidebar(); return; }
        // Its width as dragged, kept for when it comes back.
        if (hidden && _layout.ColumnDefinitions[0].ActualWidth > 0) State.Data.WikiSidebarWidth = Math.Round(_layout.ColumnDefinitions[0].ActualWidth);
        if (_window) _windowSidebar = !hidden;
        else State.Data.WikiSidebarHidden = hidden;
        State.SaveSoon();
        ApplySidebar();
        if (hidden) ActiveView?.FocusEditor();
    }

    private void ApplySidebar()
    {
        var shown = SidebarShown;
        var width = Math.Clamp(State.Data.WikiSidebarWidth, 140, 900);
        _layout.ColumnDefinitions[0] = new ColumnDefinition(shown ? new GridLength(width) : new GridLength(0)) { MinWidth = shown ? 140 : 0, MaxWidth = shown ? 900 : 0 };
        _treeHost.IsVisible = shown;
        _sidebarSplitter.IsVisible = shown;
        // The button bringing it back sits at the start of the top-left group's tabs.
        var first = FirstGroup(_root);
        foreach (var g in Groups()) g.SidebarButton.IsVisible = !shown && ReferenceEquals(g, first);
        if (shown) BuildTree();
    }

    public void OnShown() { BuildTree(); ActiveView?.OnShown(); }

    /// <summary>The open document; the sidebar when none is open.</summary>
    public bool FocusDefault() => ActiveView?.FocusDefault() ?? Regions.Enter(_treeHost);

    /// <summary>Saves unsaved edits and the current position of every tab; called when the window holding the page closes.</summary>
    public void Leave()
    {
        foreach (var t in Groups().SelectMany(g => g.Tabs)) t.View?.Leave();
        State.Save();
    }

    private static string FolderOf(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : "";

    /// <summary>How a file is named on screen: its wiki path, or for a file outside the wiki the full path to it.</summary>
    public static string DisplayName(string path)
    {
        if (!WikiService.IsExternal(path)) return path;
        try { return Wiki.Resolve(path); } catch { return Path.GetFileName(path); }
    }

    // ---- what the active tab shows ----

    /// <summary>Opens a wiki file in the active tab (a new one if there is none). <paramref name="line"/> (1-based) moves the editor and preview to that line.</summary>
    public void Open(string? path, int line = 0)
    {
        if (path is null) return;
        if (_active.Selected?.View is not { } view)
        {
            if (Wiki.FindPage(path) is not { } found) { Ui.Toast(this, "Page not found", path); return; }
            _active.Add(new WikiTab { Path = found }, select: true);
            if (line > 0) _active.Selected?.View?.Open(found, line);
            RevealCurrent();
            return;
        }
        view.Open(path, line);
        RevealCurrent();
    }

    /// <summary>Gives the active tab's editor the keyboard once the page has settled (after the tree is built again).</summary>
    private void FocusActiveSoon() => Dispatcher.UIThread.Post(() => ActiveView?.FocusEditor(), DispatcherPriority.Background);

    /// <summary>
    /// Shows the open page in the explorer, wherever it was opened from (Search, a link, a command): the folders
    /// holding it open (and stay open), and the tree scrolls to it.
    /// </summary>
    private void RevealCurrent()
    {
        if (CurrentPath is not { } path || WikiService.IsExternal(path)) return;
        var opened = false;
        for (var folder = FolderOf(path); folder.Length > 0; folder = FolderOf(folder))
        {
            // Only a folder the user closed is closed here: a big one opens by itself while it holds the open page.
            if (!State.WikiFolderMarked(folder, big: false)) continue;
            State.WikiFolderOpen(folder, open: true);
            opened = true;
        }
        if (opened) BuildTree();
        Dispatcher.UIThread.Post(() =>
        {
            if (!SidebarShown) return;
            _tree.GetVisualDescendants().OfType<TreeViewItem>().FirstOrDefault(i => i.IsSelected)?.BringIntoView();
        }, DispatcherPriority.Background);
    }

    /// <summary>Opens a wiki file in a new tab, beside the active group, below it or in a window of its own.</summary>
    public void OpenIn(string path, WikiPlace place, int line = 0)
    {
        if (place == WikiPlace.Here) { Open(path, line); return; }
        if (Wiki.FindPage(path) is not { } found) { Ui.Toast(this, "Page not found", path); return; }
        switch (place)
        {
            case WikiPlace.Window: WikiWindow.Show(found, this); return;
            case WikiPlace.NewTab: _active.Add(new WikiTab { Path = found }, select: true, after: _active.Selected); break;
            default: Split(_active, place == WikiPlace.Below, found); break;
        }
        if (line > 0) ActiveView?.Open(found, line);
        RevealCurrent();
    }

    /// <summary>A tab asks for a page somewhere else (a link opened in a new tab, or to the side).</summary>
    internal void OpenFrom(WikiView view, string path, WikiPlace place)
    {
        if (GroupOf(view) is { } g) Activate(g);
        OpenIn(path, place);
    }

    // ---- for commands (which-key, the palette): the active group and tab ----

    public void NewTab() => NewTab(_active);
    public void CloseTab() { if (_active.Selected is { } tab) CloseTab(_active, tab); }
    public void StepTab(int by) => _active.Step(by);
    public void SplitActive(bool down) => Split(_active, down);
    public void EvenOutSplits() => EvenOut();
    public void MoveTabToWindow() { if (_active.Selected is { } tab) MoveTabOut(_active, tab, null); }
    public Task NewPage() => NewPageAsync(CurrentPath is { } open ? FolderOf(open) : null);
    public Task DeleteCurrent() => CurrentPath is { } open ? DeleteAsync(new WikiNode(Path.GetFileName(open), open, false, [])) : Task.CompletedTask;
    public Task RenameCurrent() => CurrentPath is { } open ? RenameAsync(new WikiNode(Path.GetFileName(open), open, false, [])) : Task.CompletedTask;
    /// <summary>Gives the keyboard to the active tab's editor (or the page, in preview).</summary>
    public void FocusActive() => ActiveView?.FocusEditor();

    /// <summary>Edit (0), Split (1) or Preview (2) for the active tab; remembered for next time and for new tabs.</summary>
    public void SetMode(int mode) => ActiveView?.SetMode(mode);

    /// <summary>The language the active tab's editor colours its file as; null for markdown and plain text.</summary>
    internal string? EditorLanguage => ActiveView?.EditorLanguage;
    internal double EditorTopLine() => ActiveView?.EditorTopLine() ?? 1;
    internal void ScrollEditorToLine(double line) => ActiveView?.ScrollEditorToLine(line);
    /// <summary>The active tab's file as plugins see it.</summary>
    internal Avamux.Plugins.IWikiEditor? EditorAccess => ActiveView?.EditorAccess;

    /// <summary>The active tab, or its file, changed: the tree, the title and the window follow.</summary>
    private void ViewChanged()
    {
        var path = CurrentPath;
        if (path is not null) _selectedFolder = FolderOf(path);
        PageTitle.SetDetail(this, path is null ? null : DisplayName(path));
        BuildTree();
        foreach (var g in Groups()) g.Refresh();
        if (!_window) SaveLayout();
        Opened?.Invoke(path);
    }

    private static WeakReference<WikiPage>? _lastUsed;
    /// <summary>
    /// Until then the keyboard moving within this page is not the user using it: a tab just left it for another wiki,
    /// and the tab in front here takes the keyboard back by itself. A click or a key in the page ends it.
    /// </summary>
    private long _focusQuietUntil;
    /// <summary>The last wiki made that is not a wiki window's: the main window's.</summary>
    private static WeakReference<WikiPage>? _primary;

    private void MarkUsed()
    {
        if (Environment.TickCount64 < _focusQuietUntil) return;
        if (_lastUsed is null || !_lastUsed.TryGetTarget(out var last) || !ReferenceEquals(last, this)) _lastUsed = new WeakReference<WikiPage>(this);
    }

    /// <summary>
    /// The wiki the user last worked in, the main window's or a wiki window's, while it is still open: where "Today's
    /// note" opens. Null when it was never used or its window has closed.
    /// </summary>
    public static WikiPage? LastUsed => _lastUsed is not null && _lastUsed.TryGetTarget(out var page) && TopLevel.GetTopLevel(page) is Window { IsVisible: true } ? page : null;

    internal void Activate(WikiGroup group)
    {
        MarkUsed();
        if (ReferenceEquals(_active, group)) return;
        _active = group;
        ViewChanged();
    }

    internal bool IsActive(WikiGroup group) => ReferenceEquals(_active, group);

    /// <summary>Every group of tabs (split) of every wiki open: the main window's first, then each wiki window's, in the order they opened.</summary>
    internal List<(WikiPage Page, WikiGroup Group)> AllGroups()
    {
        var pages = new List<WikiPage>();
        if ((Ui.Main?.MadePage<WikiPage>("wiki") ?? (_primary?.TryGetTarget(out var p) == true ? p : null)) is { } main && TopLevel.GetTopLevel(main) is { }) pages.Add(main);
        if (!_window && !pages.Contains(this)) pages.Insert(0, this);
        pages.AddRange(WikiWindow.All.Where(w => w.IsVisible).Select(w => w.Page));
        return pages.SelectMany(p => p.Groups().Select(g => (p, g))).ToList();
    }

    /// <summary>
    /// Moves the keyboard to the next (1) or previous (-1) split, round the end, across windows: the main window's wiki
    /// and every wiki window. False when there is only the one.
    /// </summary>
    public bool CycleSplit(int by)
    {
        var all = AllGroups();
        if (all.Count < 2) return false;
        var at = all.FindIndex(x => ReferenceEquals(x.Page, this) && ReferenceEquals(x.Group, _active));
        var next = at < 0 ? 0 : ((at + by) % all.Count + all.Count) % all.Count;
        all[next].Page.FocusGroup(all[next].Group);
        return true;
    }

    /// <summary>Makes <paramref name="group"/> the active one and gives its page the keyboard, bringing its window to the front.</summary>
    internal void FocusGroup(WikiGroup group)
    {
        Activate(group);
        if (TopLevel.GetTopLevel(this) is not Window window) return;
        if (window is MainWindow main && main.CurrentPage != "wiki") main.Navigate("wiki");
        void Focus()
        {
            if (!ReferenceEquals(_active, group)) return;
            if (group.Selected?.View is { } view) view.FocusDefault();
            else group.Focus();
        }
        if (window.IsActive) Dispatcher.UIThread.Post(Focus, DispatcherPriority.Background);
        else CommandCatalog.WhenActive(window, () => { }, Focus);
    }

    /// <summary>A view was made for a tab: the page hears what it opens and when it is used.</summary>
    internal WikiView MakeView(WikiGroup group, WikiTab tab)
    {
        var view = new WikiView(this, tab.History);
        tab.History = null;
        view.Opened += path =>
        {
            if (path is null && GroupOf(view) is { } g && g.Find(view) is { } gone)
            {
                // Its file was deleted: the tab goes, unless it is the Wiki page's last one.
                if (_window || Groups().Sum(x => x.Tabs.Count) > 1) { Dispatcher.UIThread.Post(() => CloseTab(g, gone)); return; }
            }
            tab.Path = path ?? tab.Path;
            if (GroupOf(view) is { } owner && IsActive(owner) && ReferenceEquals(owner.Selected, tab)) ViewChanged();
            else { group.Refresh(); if (!_window) SaveLayout(); }
        };
        view.TitleChanged += () => GroupOf(view)?.Refresh();
        // Neovim quit in the tab (:q, :wq): the tab closes, as a window of nvim would.
        view.CloseAsked += () => Dispatcher.UIThread.Post(() => { if (GroupOf(view) is { } g && g.Find(view) is { } t) CloseTab(g, t); });
        view.Used += () => { if (GroupOf(view) is { } g) Activate(g); };
        return view;
    }

    private WikiGroup? GroupOf(WikiView view) => Groups().FirstOrDefault(g => g.Find(view) is not null);

    /// <summary>A rename or move: tabs not opened yet follow too (open ones follow by themselves).</summary>
    private void OnMoved(string from, string to, bool folder)
    {
        foreach (var t in Groups().SelectMany(g => g.Tabs))
            if (t.Path is { } p && (p == from || folder && p.StartsWith(from + "/", StringComparison.Ordinal))) t.Path = to + p[from.Length..];
        foreach (var g in Groups()) g.Refresh();
        if (!_window) SaveLayout();
    }

    // ---- tabs ----

    /// <summary>A new tab showing the wiki's start page (or the page in front, when there is no start page).</summary>
    internal void NewTab(WikiGroup group)
    {
        var start = Wiki.FindPage("Home") ?? group.Selected?.Path ?? Wiki.Pages().FirstOrDefault(WikiService.IsMarkdown);
        if (start is null) { Ui.Toast(this, "The wiki has no pages yet"); return; }
        Activate(group);
        group.Add(new WikiTab { Path = start }, select: true, after: group.Selected);
    }

    internal void CloseTab(WikiGroup group, WikiTab tab)
    {
        if (!group.Tabs.Contains(tab)) return;
        tab.View?.Leave();
        group.Remove(tab);
        AfterRemove(group);
    }

    /// <summary>A group left without tabs goes, unless it is the last: a window then closes, the Wiki page shows an empty group.</summary>
    private void AfterRemove(WikiGroup group)
    {
        if (group.Tabs.Count > 0) { if (IsActive(group)) ViewChanged(); else if (!_window) SaveLayout(); return; }
        if (Groups().Count() > 1)
        {
            Restructure(() => RemoveGroup(group));
            if (IsActive(group)) _active = FirstGroup(_root);
            ApplySidebar();
            ViewChanged();
            Dispatcher.UIThread.Post(() => ActiveView?.FocusEditor(), DispatcherPriority.Background);
            return;
        }
        if (_window) { Emptied?.Invoke(); return; }
        ViewChanged();
        Focus();
    }

    /// <summary>Splits a group: a new group to its right (or below it) shows <paramref name="path"/>, or the same page as the group's tab in front.</summary>
    internal void Split(WikiGroup group, bool down, string? path = null)
    {
        path ??= group.Selected?.Path ?? CurrentPath;
        if (path is null) { Ui.Toast(this, "Open a page first"); return; }
        // Both halves must still fit (see MinSize); a group not laid out yet has no size to go by.
        var room = group.Bounds.Size;
        if (room.Width > 0 && (down ? room.Height < 2 * GroupMinHeight + DividerSize : room.Width < 2 * GroupMinWidth + DividerSize))
        {
            Ui.Toast(this, down ? "Not enough room to split this group down" : "Not enough room to split this group again");
            return;
        }
        var added = new WikiGroup(this);
        Restructure(() =>
        {
            var node = NodeOf(_root, group)!;
            node.A = new WikiSplit { Group = group };
            node.B = new WikiSplit { Group = added };
            node.Group = null;
            node.Down = down;
            node.Ratio = 0.5;
        });
        _active = added;
        added.Add(new WikiTab { Path = path }, select: true);
        ApplySidebar();
        ViewChanged();
    }

    /// <summary>Moves a tab to another group of this page, keeping its view (and its unsaved edits and undo history).</summary>
    internal void MoveTab(WikiGroup from, WikiTab tab, WikiGroup to, int index = -1)
    {
        if (ReferenceEquals(from, to))
        {
            from.Reorder(tab, index);
            if (!_window) SaveLayout();
            return;
        }
        Restructure(() =>
        {
            from.Remove(tab, keepView: true);
            to.Add(tab, select: true, index: index);
        });
        _active = to;
        AfterRemove(from);
        ViewChanged();
    }

    /// <summary>
    /// Moves a tab to another wiki window (or the Wiki page), or to a new window when <paramref name="target"/> is
    /// null. Its view is made anew there, from the same open document, so its unsaved edits and undo history go with it.
    /// </summary>
    internal void MoveTabOut(WikiGroup from, WikiTab tab, WikiPage? target, PixelPoint? at = null)
    {
        if (tab.Path is not { } path) return;
        var history = tab.View?.History ?? tab.History;
        WikiPage dest;
        if (target is null) dest = WikiWindow.Show(path, this, history, at).Page;
        else
        {
            dest = target;
            dest._active.Add(new WikiTab { Path = path, History = history }, select: true, after: dest._active.Selected);
            dest.ViewChanged();
            // Where the tab went is the wiki worked in now ("Today's note" opens there).
            dest.MarkUsed();
            if (TopLevel.GetTopLevel(dest) is Window w) { if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal; w.Activate(); }
        }
        // The new tab has taken the document; this one lets go of it without saving.
        tab.View?.Abandon();
        _focusQuietUntil = Environment.TickCount64 + 1000;
        from.Remove(tab);
        AfterRemove(from);
    }

    /// <summary>
    /// A wiki window closing while the main window's wiki has no tab open: its tabs open there instead, the one in front
    /// staying in front. That tab's view there takes the open document before this window lets go of it, so unsaved
    /// edits and undo go along; the others are saved as the window closes and read again when shown.
    /// </summary>
    internal void HandBackToMain()
    {
        if (!_window) return;
        var tabs = Groups().SelectMany(g => g.Tabs).Where(t => t.Path is not null).ToList();
        if (tabs.Count == 0) return;
        var front = _active.Selected is { Path: not null } selected ? selected : tabs[0];
        if (Ui.Main is { IsClosing: true }) return;
        var main = Ui.Main?.MadePage<WikiPage>("wiki") ?? (Ui.Main is null && _primary?.TryGetTarget(out var p) == true ? p : null);
        if (main is null)
        {
            // Not made yet this run: it starts from the layout remembered, so when that holds no tab, they go there.
            if (Ui.Main is null || State.Data.WikiLayout is not { } saved || HasTabs(saved)) return;
            var kept = tabs.Select(t => t.Path!).Where(x => !WikiService.IsExternal(x)).ToList();
            if (kept.Count == 0) return;
            State.Data.WikiLayout = new WikiLayoutNode { Tabs = kept, Selected = Math.Max(0, kept.IndexOf(front.Path!)), Active = true };
            State.SaveSoon();
            return;
        }
        if (main._window || TopLevel.GetTopLevel(main) is null || main.Groups().Any(g => g.Tabs.Count > 0)) return;
        var group = main._active;
        WikiTab? shown = null;
        foreach (var t in tabs)
        {
            var copy = new WikiTab { Path = t.Path, History = t.View?.History ?? t.History };
            group.Add(copy, select: false);
            if (ReferenceEquals(t, front)) shown = copy;
        }
        group.Select(shown);
        main.MarkUsed();
        main.ViewChanged();
        static bool HasTabs(WikiLayoutNode n) => n.Tabs.Count > 0 || n.A is { } a && HasTabs(a) || n.B is { } b && HasTabs(b);
    }

    /// <summary>The Wiki page in the main window, and every wiki window, other than this one.</summary>
    internal IEnumerable<(string Name, WikiPage Page)> OtherPages()
    {
        if (_window && Ui.Main?.Page<WikiPage>("wiki") is { } main) yield return ("Main Window", main);
        foreach (var w in WikiWindow.All)
            if (!ReferenceEquals(w.Page, this)) yield return ($"\"{w.Title}\"", w.Page);
    }

    internal bool IsWindow => _window;

    /// <summary>Where a dragged tab was let go: a group's tabs (and before which), a group's page, or outside every group.</summary>
    internal void DropTab(WikiGroup from, WikiTab tab, PointerEventArgs e)
    {
        foreach (var g in Groups())
        {
            var p = e.GetPosition(g);
            if (p.X < 0 || p.Y < 0 || p.X > g.Bounds.Width || p.Y > g.Bounds.Height) continue;
            MoveTab(from, tab, g, g.IndexAt(e));
            return;
        }
        // Let go outside the page: out of the window altogether becomes a window of its own (unless it is a window's only tab).
        if (TopLevel.GetTopLevel(this) is not Window w) return;
        var inWindow = e.GetPosition(w);
        if (inWindow.X >= 0 && inWindow.Y >= 0 && inWindow.X <= w.Bounds.Width && inWindow.Y <= w.Bounds.Height) return;
        if (_window && Groups().Sum(g => g.Tabs.Count) == 1) { w.Position = w.PointToScreen(inWindow) - new PixelPoint(120, 16); return; }
        MoveTabOut(from, tab, null, w.PointToScreen(inWindow));
    }

    // ---- the layout of the groups ----

    internal IEnumerable<WikiGroup> Groups() => _root is null ? [] : Leaves(_root).Select(n => n.Group!);

    private static IEnumerable<WikiSplit> Leaves(WikiSplit n) => n.Group is not null ? [n] : Leaves(n.A!).Concat(Leaves(n.B!));

    private static WikiGroup FirstGroup(WikiSplit n) => n.Group ?? FirstGroup(n.A!);

    private static WikiSplit? NodeOf(WikiSplit n, WikiGroup g) => n.Group is not null ? (ReferenceEquals(n.Group, g) ? n : null) : NodeOf(n.A!, g) ?? NodeOf(n.B!, g);

    private static WikiSplit? ParentOf(WikiSplit n, WikiSplit child) =>
        n.Group is not null ? null : ReferenceEquals(n.A, child) || ReferenceEquals(n.B, child) ? n : ParentOf(n.A!, child) ?? ParentOf(n.B!, child);

    private void RemoveGroup(WikiGroup group)
    {
        var node = NodeOf(_root, group);
        if (node is null || ParentOf(_root, node) is not { } parent) return;
        var other = ReferenceEquals(parent.A, node) ? parent.B! : parent.A!;
        parent.Group = other.Group; parent.A = other.A; parent.B = other.B; parent.Down = other.Down; parent.Ratio = other.Ratio;
    }

    /// <summary>
    /// Changes the layout of the groups and builds it again. Tabs' previews are native web views, which would be
    /// thrown away (and their pages loaded again) when taken out of the window, so they are kept alive meanwhile.
    /// </summary>
    private void Restructure(Action change)
    {
        var scopes = new List<IDisposable>();
        foreach (var v in Groups().SelectMany(g => g.Tabs).Select(t => t.View).OfType<WikiView>())
        {
            try { scopes.Add(v.Preview.BeginReparenting(false)); } catch { /* no native view (yet) */ }
        }
        try
        {
            change();
            BuildWorkspace();
        }
        finally
        {
            foreach (var s in scopes) { try { s.Dispose(); } catch (Exception ex) { Avamux.Core.Logging.Log.Warn("wiki", "Could not keep a preview while moving tabs: " + ex.Message); } }
        }
    }

    private readonly List<Grid> _grids = [];
    private readonly Dictionary<WikiSplit, Grid> _gridOf = new();

    /// <summary>Gives the tab group in front more (or less) of the room it shares with its neighbour. False when it isn't split.</summary>
    public bool ResizeActive(double by)
    {
        if (NodeOf(_root, _active) is not { } node || ParentOf(_root, node) is not { } parent) return false;
        parent.Ratio = Math.Clamp(parent.Ratio + (ReferenceEquals(parent.A, node) ? by : -by), 0.1, 0.9);
        if (_gridOf.TryGetValue(parent, out var grid))
        {
            if (parent.Down) { grid.RowDefinitions[0].Height = new GridLength(parent.Ratio, GridUnitType.Star); grid.RowDefinitions[2].Height = new GridLength(1 - parent.Ratio, GridUnitType.Star); }
            else { grid.ColumnDefinitions[0].Width = new GridLength(parent.Ratio, GridUnitType.Star); grid.ColumnDefinitions[2].Width = new GridLength(1 - parent.Ratio, GridUnitType.Star); }
        }
        if (!_window) SaveLayout();
        return true;
    }

    /// <summary>Makes the sidebar wider (or narrower), showing it first.</summary>
    public void ResizeSidebar(double by)
    {
        if (!SidebarShown) ToggleSidebar(true);
        State.Data.WikiSidebarWidth = Math.Clamp((_layout.ColumnDefinitions[0].ActualWidth > 0 ? _layout.ColumnDefinitions[0].ActualWidth : State.Data.WikiSidebarWidth) + by, 140, 900);
        State.SaveSoon();
        ApplySidebar();
    }

    /// <summary>Closes the other tabs of the group in front, or those to the right of its tab.</summary>
    public void CloseOthers(bool onlyRight)
    {
        if (_active.Selected is not { } tab) return;
        var at = _active.Tabs.IndexOf(tab);
        foreach (var t in _active.Tabs.Where((t, i) => !ReferenceEquals(t, tab) && (!onlyRight || i > at)).ToList()) CloseTab(_active, t);
    }

    /// <summary>Moves the tab in front one place left (-1) or right (1) in its strip.</summary>
    public void ShiftTab(int by)
    {
        if (_active.Selected is not { } tab) return;
        var at = _active.Tabs.IndexOf(tab);
        var to = Math.Clamp(at + by, 0, _active.Tabs.Count - 1);
        if (to != at) _active.Reorder(tab, to);
    }

    /// <summary>The other tab groups of this page (to move a tab to), by a short name.</summary>
    public IReadOnlyList<(string Name, object Group)> OtherGroups() =>
        Groups().Where(g => !ReferenceEquals(g, _active)).Select((g, i) => ((g.Selected?.Path is { } p ? TabName(p) : "an empty group") + $" (group {i + 1})", (object)g)).ToList();

    /// <summary>Moves the tab in front to another group of the page.</summary>
    public void MoveTabTo(object group)
    {
        if (group is WikiGroup to && _active.Selected is { } tab) MoveTab(_active, tab, to);
    }

    private static string TabName(string path) => Path.GetFileNameWithoutExtension(path);

    private void BuildWorkspace()
    {
        foreach (var g in _grids) g.Children.Clear();
        _grids.Clear();
        _gridOf.Clear();
        _workspace.Child = null;
        _workspace.Child = Build(_root);
    }

    /// <summary>The narrowest a tab group may get, and the lowest.</summary>
    private const double GroupMinWidth = 160, GroupMinHeight = 90;
    /// <summary>How wide (or tall) a divider between groups is: GridSplitter.divider in App.axaml.</summary>
    private const double DividerSize = 7;

    /// <summary>The least room a part of the layout needs: side by side the groups' widths add up, one above the other the widest counts.</summary>
    private static Size MinSize(WikiSplit n)
    {
        if (n.Group is not null) return new Size(GroupMinWidth, GroupMinHeight);
        var (a, b) = (MinSize(n.A!), MinSize(n.B!));
        return n.Down
            ? new Size(Math.Max(a.Width, b.Width), a.Height + DividerSize + b.Height)
            : new Size(a.Width + DividerSize + b.Width, Math.Max(a.Height, b.Height));
    }

    private Control Build(WikiSplit node)
    {
        if (node.Group is { } group) return group;
        var grid = new Grid();
        _grids.Add(grid);
        _gridOf[node] = grid;
        // Every child is placed afresh: a group keeps the row and column it had in the grid it was in before, so
        // one split again would otherwise sit in its old cell of the new grid and leave its own cell empty.
        var a = Build(node.A!).At(0, 0);
        var b = Build(node.B!);
        var splitter = new GridSplitter { Classes = { "divider" }, ResizeDirection = node.Down ? GridResizeDirection.Rows : GridResizeDirection.Columns };
        var ratio = Math.Clamp(node.Ratio, 0.05, 0.95);
        // A half holding further splits needs room for all of them, or the groups at its far edge are cut off.
        var (minA, minB) = (MinSize(node.A!), MinSize(node.B!));
        if (node.Down)
        {
            splitter.Classes.Add("rows");
            grid.RowDefinitions = new RowDefinitions { new(ratio, GridUnitType.Star) { MinHeight = minA.Height }, new(GridLength.Auto), new(1 - ratio, GridUnitType.Star) { MinHeight = minB.Height } };
            grid.Children.Add(a);
            grid.Children.Add(splitter.At(1, 0));
            grid.Children.Add(b.At(2, 0));
        }
        else
        {
            grid.ColumnDefinitions = new ColumnDefinitions { new(ratio, GridUnitType.Star) { MinWidth = minA.Width }, new(GridLength.Auto), new(1 - ratio, GridUnitType.Star) { MinWidth = minB.Width } };
            grid.Children.Add(a);
            grid.Children.Add(splitter.At(0, 1));
            grid.Children.Add(b.At(0, 2));
        }
        // Where the divider was let go is kept as a fraction, so it stays put when the window is resized.
        splitter.DragCompleted += (_, _) =>
        {
            double first = node.Down ? grid.RowDefinitions[0].ActualHeight : grid.ColumnDefinitions[0].ActualWidth;
            double second = node.Down ? grid.RowDefinitions[2].ActualHeight : grid.ColumnDefinitions[2].ActualWidth;
            if (first + second > 0) node.Ratio = first / (first + second);
            if (!_window) SaveLayout();
        };
        return grid;
    }

    /// <summary>Evens out every divider.</summary>
    internal void EvenOut()
    {
        void Even(WikiSplit n) { if (n.Group is not null) return; n.Ratio = 0.5; Even(n.A!); Even(n.B!); }
        Even(_root);
        Restructure(() => { });
        if (!_window) SaveLayout();
    }

    internal int GroupCount => Groups().Count();

    /// <summary>Where the groups are laid out (for tests).</summary>
    internal Control Workspace => _workspace;

    // ---- remembered between runs (the Wiki page's own, not a window's) ----

    private void SaveLayout()
    {
        if (_root is null) return; // still being built
        WikiLayoutNode Save(WikiSplit n) => n.Group is { } g
            ? new WikiLayoutNode
            {
                // Files outside the wiki are only reachable this run.
                Tabs = g.Tabs.Select(t => t.Path).OfType<string>().Where(p => !WikiService.IsExternal(p)).ToList(),
                Selected = Math.Max(0, g.Tabs.Where(t => t.Path is { } p && !WikiService.IsExternal(p)).ToList().IndexOf(g.Selected!)),
                Active = IsActive(g),
            }
            : new WikiLayoutNode { Down = n.Down, Ratio = Math.Round(n.Ratio, 4), A = Save(n.A!), B = Save(n.B!) };
        State.Data.WikiLayout = Save(_root);
        State.SaveSoon();
    }

    /// <summary>The groups as remembered, less pages gone since; null when nothing of it is left.</summary>
    private WikiSplit? Restore(WikiLayoutNode? saved, ref WikiGroup? active)
    {
        if (saved is null) return null;
        if (saved.A is not null && saved.B is not null)
        {
            var a = Restore(saved.A, ref active);
            var b = Restore(saved.B, ref active);
            if (a is null || b is null) return a ?? b;
            return new WikiSplit { A = a, B = b, Down = saved.Down, Ratio = saved.Ratio };
        }
        var group = new WikiGroup(this);
        var selected = saved.Tabs.ElementAtOrDefault(saved.Selected);
        foreach (var path in saved.Tabs)
        {
            if (Wiki.FindPage(path) is not { } found) continue;
            group.Add(new WikiTab { Path = found }, select: false);
            if (path == selected) group.Selected = group.Tabs[^1];
        }
        if (group.Tabs.Count == 0) return null;
        if (saved.Active) active = group;
        return new WikiSplit { Group = group };
    }

    // ---- tree ----

    private void BuildTree()
    {
        if (!SidebarShown) return;
        if (_treeMenu is not null) { _treeStale = true; return; }
        _buildingTree = true;
        try
        {
            _tree.Items.Clear();
            foreach (var child in Wiki.Tree().Children) _tree.Items.Add(BuildNode(child));
        }
        finally { _buildingTree = false; }
    }

    private static Geometry IconFor(WikiNode node) => node.IsFolder ? Icons.FolderOpen : WikiService.KindOf(node.Name) switch
    {
        WikiKind.Markdown => Icons.TextBoxOutline, WikiKind.Image => Icons.Image, WikiKind.Audio => Icons.MusicNote, WikiKind.Video => Icons.Video, _ => Icons.File,
    };

    /// <summary>Folders with more entries than this start closed (until opened once) and list their entries in batches.</summary>
    private const int BigFolder = 300;
    /// <summary>How many entries of a folder the tree lists at a time; "Show more" adds the next batch.</summary>
    private const int TreeBatch = 500;

    /// <summary>
    /// Whether a folder is open in the tree: as the user last left it (kept in ui-state.json, so across runs); a big
    /// folder starts closed, unless it holds the open page.
    /// </summary>
    private bool IsOpen(WikiNode node) =>
        node.Children.Count > BigFolder
            ? State.WikiFolderMarked(node.Path, big: true) || CurrentPath is { } open && open.StartsWith(node.Path + "/", StringComparison.Ordinal)
            : !State.WikiFolderMarked(node.Path, big: false);

    /// <remarks>
    /// The tree holds a control for every entry it lists, so a wiki of tens of thousands of files must not list them
    /// all: a closed folder lists its entries only once opened, a big one in batches, and an entry's right-click menu
    /// is made when it is asked for.
    /// </remarks>
    private TreeViewItem BuildNode(WikiNode node)
    {
        var name = node.IsFolder || !WikiService.IsMarkdown(node.Name) ? node.Name : Path.GetFileNameWithoutExtension(node.Name);
        var item = new TreeViewItem
        {
            Tag = node, IsExpanded = node.IsFolder && IsOpen(node), IsSelected = !node.IsFolder && node.Path == CurrentPath,
            Header = Ui.Row(6,
                new PathIcon { Data = IconFor(node), Width = 13, Height = 13, Foreground = node.IsFolder ? Ui.Tk("warn") : Ui.Dim },
                new TextBlock { Text = name, FontSize = 13 }),
        };
        item.ContextRequested += (_, e) =>
        {
            if (e.Handled) return;
            e.Handled = true;
            item.ContextMenu ??= NodeMenu(node);
            item.ContextMenu.Open(item);
        };
        if (node.IsFolder)
        {
            var listed = false;
            void List()
            {
                if (listed) return;
                listed = true;
                item.Items.Clear();
                AddEntries(item, node, 0);
            }
            if (item.IsExpanded) List();
            else if (node.Children.Count > 0) item.Items.Add(new TreeViewItem { Header = "…", IsEnabled = false }); // shows the expander
            item.PropertyChanged += (_, e) =>
            {
                if (e.Property != TreeViewItem.IsExpandedProperty) return;
                if (item.IsExpanded) List();
                if (_buildingTree) return;
                State.WikiFolderOpen(node.Path, item.IsExpanded);
            };
        }
        return item;
    }

    /// <summary>Lists a batch of a folder's entries in its tree item, starting at <paramref name="from"/>, then "Show more" if there are more.</summary>
    private void AddEntries(TreeViewItem item, WikiNode folder, int from)
    {
        var end = Math.Min(folder.Children.Count, from + TreeBatch);
        for (var i = from; i < end; i++) item.Items.Add(BuildNode(folder.Children[i]));
        if (end >= folder.Children.Count) return;
        var more = new TreeViewItem();
        more.Header = Ui.TextButton($"Show {Math.Min(TreeBatch, folder.Children.Count - end):N0} more of {folder.Children.Count - end:N0}…", () =>
        {
            item.Items.Remove(more);
            AddEntries(item, folder, end);
        });
        item.Items.Add(more);
    }

    private ContextMenu NodeMenu(WikiNode node)
    {
        var menu = new ContextMenu();
        if (!node.IsFolder)
        {
            menu.Items.Add(Ui.Item("Open", () => Open(node.Path)));
            menu.Items.Add(Ui.Item("Open in New Tab", () => OpenIn(node.Path, WikiPlace.NewTab)));
            menu.Items.Add(Ui.Item("Open to the Side", () => OpenIn(node.Path, WikiPlace.Side), icon: Icons.SplitRight));
            menu.Items.Add(Ui.Item("Open Below", () => OpenIn(node.Path, WikiPlace.Below), icon: Icons.SplitDown));
            menu.Items.Add(Ui.Item("Open in New Window", () => WikiWindow.Show(node.Path, this), icon: Icons.OpenInNew));
            menu.Items.Add(Ui.Item("Open in Default App", () => Shell.Open(Wiki.Resolve(node.Path))));
            menu.Items.Add(new Separator());
            menu.Items.Add(Ui.Item("New Folder…", () => _ = NewFolderAsync(FolderOf(node.Path)))); // beside the page
            menu.Items.Add(new Separator());
        }
        else if (node.Path.Length == 0)
        {
            menu.Items.Add(Ui.Item("New Page…", () => _ = NewPageAsync("")));
            menu.Items.Add(Ui.Item("New Folder…", () => _ = NewFolderAsync("")));
            menu.Items.Add(new Separator());
        }
        else
        {
            menu.Items.Add(Ui.Item("New Page Here…", () => _ = NewPageAsync(node.Path)));
            menu.Items.Add(Ui.Item("New Folder Here…", () => _ = NewFolderAsync(node.Path)));
            menu.Items.Add(new Separator());
        }
        menu.Items.Add(Ui.Item("Show in Folder", () => Shell.ShowInFolder(Wiki.Resolve(node.Path))));
        menu.Items.Add(Ui.Item("Copy Path", () => { _ = App.Services.Host.SetClipboardAsync(Wiki.Resolve(node.Path)); }));
        if (node.Path.Length > 0) // the wiki itself is not renamed or deleted from here
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Ui.Item("Rename or Move…", () => { _ = RenameAsync(node); }));
            menu.Items.Add(Ui.Item("Delete…", () => { _ = DeleteAsync(node); }));
        }
        PluginMenus.Attach(menu, () => new Avamux.Plugins.MenuContext
        {
            Menu = Avamux.Plugins.Menus.WikiTree, WikiPath = node.Path, IsFolder = node.IsFolder,
            Editor = !node.IsFolder && node.Path == CurrentPath && ActiveView is { IsReadOnlyFile: false } v ? v.EditorAccess : null,
        });
        menu.Opened += (_, _) => _treeMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (_treeMenu != menu) return;
            _treeMenu = null;
            if (!_treeStale) return;
            _treeStale = false;
            Dispatcher.UIThread.Post(() => { if (VisualRoot is not null) BuildTree(); }); // shown again later builds it anyway
        };
        return menu;
    }

    private WikiNode? SelectedNode => (_tree.SelectedItem as TreeViewItem)?.Tag as WikiNode
        ?? (CurrentPath is not { } open ? null : new WikiNode(Path.GetFileName(open), open, false, []));

    // ---- actions ----

    /// <summary>A new page in <paramref name="inFolder"/> (a menu's), else the selected folder. The selection stays as it was.</summary>
    private async Task NewPageAsync(string? inFolder = null)
    {
        var folder = inFolder ?? _selectedFolder ?? "";
        var name = await Ui.PromptAsync(Ui.Owner(this), "New page", folder.Length > 0 ? $"Page name (in {folder}/). Use / to create folders." : "Page name. Use / to create folders.");
        if (string.IsNullOrWhiteSpace(name)) return;
        Ui.Try(this, () =>
        {
            var path = (folder.Length > 0 ? folder + "/" : "") + name.Trim().TrimStart('/');
            if (Wiki.FindPage(path) is { } existing && File.Exists(Wiki.Resolve(existing)) && existing.StartsWith(path, StringComparison.OrdinalIgnoreCase)) { Open(existing); return; }
            Open(Wiki.Write(path, $"# {Path.GetFileNameWithoutExtension(path)}\n\n"));
        }, "Could not create the page");
    }

    /// <summary>A new folder in <paramref name="inFolder"/> (a menu's), else the selected folder. The selection stays as it was.</summary>
    private async Task NewFolderAsync(string? inFolder = null)
    {
        var folder = inFolder ?? _selectedFolder ?? "";
        var name = await Ui.PromptAsync(Ui.Owner(this), "New folder", folder.Length > 0 ? $"Folder name (in {folder}/)" : "Folder name");
        if (string.IsNullOrWhiteSpace(name)) return;
        Ui.Try(this, () => Wiki.CreateFolder((folder.Length > 0 ? folder + "/" : "") + name.Trim().Trim('/')), "Could not create the folder");
    }

    private async Task RenameAsync(WikiNode? node)
    {
        if (node is null) { Ui.Toast(this, "Select a page or folder first"); return; }
        var to = await Ui.PromptAsync(Ui.Owner(this), "Rename or move", "New path inside the wiki", node.Path);
        if (string.IsNullOrWhiteSpace(to) || to.Trim() == node.Path) return;
        Ui.Try(this, () =>
        {
            WikiDocument.SaveDirty(node.Path, node.IsFolder);
            var moved = Wiki.Move(node.Path, to.Trim().Trim('/'));
            State.RenameWiki(node.Path, moved);
            App.Services.Recent.RenameWiki(node.Path, moved);
            // Every tab showing it (here and in other windows) follows.
            WikiDocument.Move(node.Path, moved, node.IsFolder);
            BuildTree();
        }, "Could not rename");
    }

    private async Task DeleteAsync(WikiNode? node)
    {
        if (node is null) { Ui.Toast(this, "Select a page or folder first"); return; }
        var what = node.IsFolder ? $"the folder \"{node.Path}\" and everything in it" : $"\"{node.Path}\"";
        if (!await Ui.ConfirmAsync(Ui.Owner(this), "Delete", $"Delete {what}?")) return;
        Ui.Try(this, () =>
        {
            WikiDocument.Deleting(node.Path, node.IsFolder);
            Wiki.Delete(node.Path);
            State.ForgetWiki(node.Path);
            App.Services.Recent.ForgetWiki(node.Path);
        }, "Could not delete");
    }
}

/// <summary>A node of the layout of a wiki page's tab groups: a group, or two halves split right or down.</summary>
internal sealed class WikiSplit
{
    public WikiGroup? Group { get; set; }
    public bool Down { get; set; }
    public double Ratio { get; set; } = 0.5;
    public WikiSplit? A { get; set; }
    public WikiSplit? B { get; set; }
}

/// <summary>A tab: a file, and its view once the tab has been shown (tabs not looked at yet cost nothing).</summary>
internal sealed class WikiTab
{
    public string? Path { get; set; }
    public WikiView? View { get; set; }
    /// <summary>Back and forward history to give the view when it is made (a tab moved in from another window).</summary>
    public (List<string> Back, List<string> Forward)? History { get; set; }
}

/// <summary>A group of tabs: their strip, and the file of the one in front.</summary>
internal sealed class WikiGroup : UserControl
{
    private readonly WikiPage _page;
    private readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly Panel _views = new();
    private readonly TextBlock _empty = new()
    {
        Text = "No page open. Pick one in the sidebar, or open a new tab (Ctrl+T).", Foreground = Ui.Dim,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24),
    };
    private readonly Button _detach;
    private bool _holding, _stale;

    private void LetGo()
    {
        if (!_holding) return;
        _holding = false;
        if (_stale) Refresh();
    }

    public List<WikiTab> Tabs { get; } = [];
    public WikiTab? Selected { get; set; }
    public Button SidebarButton { get; }

    public WikiGroup(WikiPage page)
    {
        _page = page;
        SidebarButton = Ui.IconButton(Icons.Sidebar, "Show the sidebar: folders and tags (Ctrl+Shift+E)", () => _page.ToggleSidebar(true));
        SidebarButton.Margin = new Thickness(0, 0, 4, 2);
        SidebarButton.VerticalAlignment = VerticalAlignment.Center;
        SidebarButton.IsVisible = false;
        _detach = Ui.IconButton(Icons.OpenInNew, "", Detach);
        var bar = new Border
        {
            Background = Ui.Tk("bgDeep"), BorderBrush = Ui.Tk("lineSoft"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(6, 4, 6, 0),
            Child = new DockPanel
            {
                Children =
                {
                    Ui.Row(0,
                        Ui.IconButton(Icons.Plus, "New tab (Ctrl+T)", () => _page.NewTab(this)),
                        Ui.IconButton(Icons.SplitRight, "Split right: the page in front, beside it (Ctrl+\\)", () => _page.Split(this, down: false)),
                        Ui.IconButton(Icons.SplitDown, "Split down: the page in front, below it (Ctrl+Shift+\\)", () => _page.Split(this, down: true)),
                        _detach).Dock(Dock.Right),
                    SidebarButton.Dock(Dock.Left),
                    new ScrollViewer { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Content = _strip },
                },
            },
        };
        bar.PointerPressed += (_, _) => _page.Activate(this);
        Regions.Mark(bar, "Tabs", () => TabKeys.FocusIn(_strip, Selected));
        _views.Children.Add(_empty);
        Content = new DockPanel { Children = { bar.Dock(Dock.Top), _views } };
    }

    public WikiTab? Find(WikiView view) => Tabs.FirstOrDefault(t => ReferenceEquals(t.View, view));

    /// <param name="after">Put the tab right after this one (else <paramref name="index"/>, else at the end).</param>
    public void Add(WikiTab tab, bool select, WikiTab? after = null, int index = -1)
    {
        var at = after is not null && Tabs.IndexOf(after) is >= 0 and var i ? i + 1 : index >= 0 ? Math.Min(index, Tabs.Count) : Tabs.Count;
        Tabs.Insert(at, tab);
        if (tab.View is { } view) { _views.Children.Add(view); view.IsVisible = false; view.Host = _page; }
        if (select) Select(tab);
        else { Selected ??= tab; Refresh(); } // its view is made when it is shown
    }

    /// <param name="keepView">The tab's view moves to another group with it (else it is thrown away).</param>
    public void Remove(WikiTab tab, bool keepView = false)
    {
        var index = Tabs.IndexOf(tab);
        if (index < 0) return;
        Tabs.RemoveAt(index);
        if (tab.View is { } view)
        {
            _views.Children.Remove(view);
            if (!keepView) tab.View = null;
        }
        if (ReferenceEquals(Selected, tab))
        {
            Selected = null;
            // The neighbour on the right comes to the front, as in a browser; the last tab's left one.
            if (Tabs.Count > 0) Select(Tabs[Math.Min(index, Tabs.Count - 1)]);
        }
        Refresh();
    }

    public void Reorder(WikiTab tab, int index)
    {
        var from = Tabs.IndexOf(tab);
        if (from < 0) return;
        if (index < 0 || index > Tabs.Count) index = Tabs.Count;
        Tabs.RemoveAt(from);
        if (index > from) index--;
        Tabs.Insert(index, tab);
        Refresh();
    }

    /// <summary>Brings a tab to the front, making its view the first time.</summary>
    public void Select(WikiTab? tab)
    {
        if (tab is null || !Tabs.Contains(tab)) { Refresh(); return; }
        Selected = tab;
        if (tab.View is null && tab.Path is { } path)
        {
            var view = tab.View = _page.MakeView(this, tab);
            _views.Children.Add(view);
            view.Open(path);
        }
        foreach (var t in Tabs) if (t.View is { } v) v.IsVisible = ReferenceEquals(t, tab);
        Refresh();
        // The tab that had the keyboard may just have been hidden: the one in front takes it (once laid out).
        if (_page.IsActive(this) && IsKeyboardFocusWithinPage()) Dispatcher.UIThread.Post(() => { if (ReferenceEquals(Selected, tab) && _page.IsActive(this)) tab.View?.FocusEditor(); }, DispatcherPriority.Background);
    }

    /// <summary>Whether the keyboard is in this page, or nowhere (a hidden tab had it); not when it is somewhere else in the window.</summary>
    private bool IsKeyboardFocusWithinPage()
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not Visual focused) return true;
        return !focused.IsEffectivelyVisible || focused.FindAncestorOfType<WikiPage>() is { } p && ReferenceEquals(p, _page);
    }

    /// <summary>The next (1) or previous (-1) tab, round the end.</summary>
    public void Step(int by)
    {
        if (Tabs.Count < 2 || Selected is null) return;
        var i = (Tabs.IndexOf(Selected) + by + Tabs.Count) % Tabs.Count;
        Select(Tabs[i]);
        _page.Activate(this);
        Selected?.View?.FocusEditor();
    }

    /// <summary>The tab a dragged one would go before, from where the pointer is over the strip (the end otherwise).</summary>
    public int IndexAt(PointerEventArgs e)
    {
        var x = e.GetPosition(_strip).X;
        for (var i = 0; i < _strip.Children.Count; i++)
        {
            var c = _strip.Children[i];
            if (x < c.Bounds.X + c.Bounds.Width / 2) return i;
        }
        return Tabs.Count;
    }

    private void Detach()
    {
        if (Selected is not { } tab) return;
        // In a window with this one tab, the button takes it back to the Wiki page.
        if (_page.IsWindow && _page.Groups().Sum(g => g.Tabs.Count) == 1)
        {
            if (_page.OtherPages().FirstOrDefault(p => !p.Page.IsWindow) is { Page: { } main }) { Ui.Main?.Navigate("wiki"); _page.MoveTabOut(this, tab, main); }
            return;
        }
        _page.MoveTabOut(this, tab, null);
    }

    private static string TabName(string path)
    {
        var name = System.IO.Path.GetFileName(path);
        return WikiService.IsMarkdown(name) ? System.IO.Path.GetFileNameWithoutExtension(name) : name;
    }

    /// <summary>Draws the tab strip again (titles, unsaved marks, which one is in front).</summary>
    public void Refresh()
    {
        // Not under the pointer while a tab is held: the tab being pressed (or dragged) would go, and the drag with it.
        if (_holding) { _stale = true; return; }
        _stale = false;
        // A tab that had the keyboard keeps it when the strip is drawn again.
        var keyed = _strip.Children.FirstOrDefault(c => c.IsKeyboardFocusWithin) is { } k ? ListKeys.Get(k)?.Selected?.Invoke() : null;
        _strip.Children.Clear();
        var active = _page.IsActive(this);
        foreach (var tab in Tabs) _strip.Children.Add(BuildTab(tab, active));
        // Still here: it keeps the keyboard. Closed: its neighbour gets it. Moved to another group or window: it went with it.
        if (keyed is WikiTab kt)
        {
            if (Tabs.Contains(kt)) TabKeys.FocusIn(_strip, kt);
            else if (!_page.Groups().Any(g => g.Tabs.Contains(kt)) && kt.View?.Parent is null) TabKeys.FocusIn(_strip, Selected);
        }
        _empty.IsVisible = Tabs.Count == 0;
        var alone = _page.IsWindow && _page.Groups().Sum(g => g.Tabs.Count) == 1;
        ToolTip.SetTip(_detach, alone ? "Move this tab back to the Wiki page" : "Move this tab to a new window (or drag the tab out of the window)");
        _detach.IsEnabled = Selected is not null;
    }

    private Control BuildTab(WikiTab tab, bool groupActive)
    {
        var selected = ReferenceEquals(tab, Selected);
        var dirty = tab.View?.IsDirty == true;
        var path = tab.Path ?? "";
        var title = new TextBlock
        {
            Text = tab.Path is null ? "No page" : TabName(path), VerticalAlignment = VerticalAlignment.Center, MaxWidth = 200, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = selected ? Ui.Strong : Ui.Tk("textMute"), FontSize = 12.5,
        };
        var close = new Button
        {
            Content = new PathIcon { Data = Icons.Close, Width = 9, Height = 9 }, Classes = { "flat" }, Padding = new Thickness(4), Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center, Opacity = selected ? 0.9 : 0.5,
        };
        ToolTip.SetTip(close, "Close (Ctrl+W)");
        close.Click += (_, _) => _page.CloseTab(this, tab);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Children = { title } };
        if (dirty) row.Children.Add(new TextBlock { Text = "●", Foreground = Ui.Tk("warn"), FontSize = 10, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(close);
        var border = new Border
        {
            Child = row, Padding = new Thickness(10, 4, 5, 5), CornerRadius = Ui.R(7, 7, 0, 0), Cursor = new Cursor(StandardCursorType.Hand),
            Background = selected ? Ui.Tk("bgEditor") : Brushes.Transparent,
            BorderBrush = selected ? (groupActive ? Ui.Tk("accent") : Ui.Tk("lineStrong")) : Brushes.Transparent,
            BorderThickness = new Thickness(0, 2, 0, 0),
        };
        if (selected && groupActive) border.Classes.Add("glow");
        TabKeys.Make(border, tab, () => { Select(tab); _page.Activate(this); tab.View?.FocusEditor(); }, () => _page.CloseTab(this, tab),
            () => { Select(tab); _page.Activate(this); _ = _page.RenameCurrent(); });
        ToolTip.SetTip(border, (tab.Path is null ? "No page" : WikiPage.DisplayName(path)) + (dirty ? "\nNot saved yet" : "")
            + "\nDrag to another group or out of the window; middle-click to close");

        // A press picks the tab; dragging it (past a few pixels) moves it, and letting go puts it where the pointer is.
        Point? pressed = null;
        var dragging = false;
        border.PointerPressed += (_, e) =>
        {
            var p = e.GetCurrentPoint(border).Properties;
            if (p.IsMiddleButtonPressed) { e.Handled = true; _page.CloseTab(this, tab); return; }
            if (!p.IsLeftButtonPressed) return;
            pressed = e.GetPosition(this);
            _holding = true; // from here: the strip is drawn again once the button is let go
            _page.Activate(this);
            if (!ReferenceEquals(Selected, tab)) { Select(tab); _page.Activate(this); }
            // A click is not the keyboard moving to the strip: the page in the tab keeps it.
            tab.View?.FocusEditor();
            dragging = false;
            e.Pointer.Capture(border);
            e.Handled = true;
        };
        border.PointerMoved += (_, e) =>
        {
            if (pressed is not { } start) return;
            var d = e.GetPosition(this) - start;
            if (!dragging && Math.Abs(d.X) + Math.Abs(d.Y) > 8) { dragging = true; border.Cursor = new Cursor(StandardCursorType.DragMove); border.Opacity = 0.6; }
        };
        border.PointerReleased += (_, e) =>
        {
            if (pressed is null) return;
            pressed = null;
            e.Pointer.Capture(null);
            border.Opacity = 1;
            LetGo();
            if (!dragging) { tab.View?.FocusEditor(); return; }
            dragging = false;
            // After this handler: the drop rebuilds the strip this tab is part of.
            Dispatcher.UIThread.Post(() => _page.DropTab(this, tab, e));
        };
        border.PointerCaptureLost += (_, _) =>
        {
            // Let go of, or taken away (a menu opening): the drag is over either way.
            if (pressed is null) return;
            pressed = null; dragging = false; border.Opacity = 1;
            Dispatcher.UIThread.Post(LetGo);
        };

        var menu = new ContextMenu();
        menu.Items.Add(Ui.Apply(Ui.Item("Close", () => _page.CloseTab(this, tab)), m => m.InputGesture = KeyGesture.Parse("Ctrl+W")));
        menu.Items.Add(Ui.Item("Close Other Tabs", () => { foreach (var t in Tabs.Where(t => !ReferenceEquals(t, tab)).ToList()) _page.CloseTab(this, t); }, Tabs.Count > 1));
        menu.Items.Add(Ui.Item("Close Tabs to the Right", () => { foreach (var t in Tabs.Skip(Tabs.IndexOf(tab) + 1).ToList()) _page.CloseTab(this, t); }, Tabs.IndexOf(tab) < Tabs.Count - 1));
        menu.Items.Add(new Separator());
        menu.Items.Add(Ui.Item("Split Right", () => { Select(tab); _page.Split(this, down: false); }, icon: Icons.SplitRight));
        menu.Items.Add(Ui.Item("Split Down", () => { Select(tab); _page.Split(this, down: true); }, icon: Icons.SplitDown));
        var others = _page.Groups().Where(g => !ReferenceEquals(g, this)).ToList();
        for (var i = 0; i < others.Count; i++)
        {
            var target = others[i];
            var name = target.Selected?.Path is { } p ? $"Move to the Group of \"{TabName(p)}\"" : $"Move to Group {i + 1}";
            menu.Items.Add(Ui.Item(name, () => _page.MoveTab(this, tab, target)));
        }
        if (_page.GroupCount > 1) menu.Items.Add(Ui.Item("Even Out Splits", _page.EvenOut));
        menu.Items.Add(new Separator());
        menu.Items.Add(Ui.Item("Move to New Window", () => _page.MoveTabOut(this, tab, null), !( _page.IsWindow && _page.Groups().Sum(g => g.Tabs.Count) == 1), Icons.OpenInNew));
        foreach (var (label, other) in _page.OtherPages())
            menu.Items.Add(Ui.Item($"Move to {label}", () => { if (!other.IsWindow) Ui.Main?.Navigate("wiki"); _page.MoveTabOut(this, tab, other); }));
        // Which editor this tab uses (Settings → Editors → Wiki pages chooses for every tab): the others, by name.
        const string EditorItem = "editor-choice";
        menu.Opening += (_, _) =>
        {
            foreach (var old in menu.Items.OfType<Control>().Where(c => c.Tag as string == EditorItem).ToList()) menu.Items.Remove(old);
            if (tab.View is not { IsReadOnlyFile: false } view) return;
            var providers = App.Services.Editors.Providers();
            if (providers.Count < 2) return;
            var items = new List<Control>();
            foreach (var p in providers.Where(p => p.Id != view.EditorShown))
            {
                var builtIn = p.Id == Core.Editing.EditorService.BuiltInId;
                items.Add(Ui.Apply(Ui.Item(builtIn ? "Edit in the Built-in Editor" : $"Edit in {p.Title}", () => { view.EditorChoice = p.Id; view.FocusEditor(); }, icon: Icons.Pencil), m => m.Tag = EditorItem));
            }
            if (view.EditorChoice is not null)
            {
                var follow = Ui.Item("Use the Wiki's Editor Setting", () => { view.EditorChoice = null; view.FocusEditor(); });
                follow.Tag = EditorItem;
                ToolTip.SetTip(follow, $"Settings → Editors → Wiki pages: {App.Services.Editors.ChosenFor(Avamux.Plugins.EditorPlaces.Wiki)}");
                items.Add(follow);
            }
            items.Add(new Separator { Tag = EditorItem });
            for (var i = 0; i < items.Count; i++) menu.Items.Insert(i, items[i]);
        };
        if (tab.Path is { } file)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Ui.Item("Copy Path", () => { try { _ = App.Services.Host.SetClipboardAsync(App.Services.Wiki.Resolve(file)); } catch { } }, icon: Icons.ContentCopy));
            menu.Items.Add(Ui.Item("Show in Folder", () => { try { Shell.ShowInFolder(App.Services.Wiki.Resolve(file)); } catch { } }, icon: Icons.FolderOpen));
        }
        border.ContextMenu = menu;
        return border;
    }
}
