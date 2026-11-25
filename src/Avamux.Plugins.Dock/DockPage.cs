using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Dock;

/// <summary>
/// The Dock page: what is pinned (changed here, then applied at once, after a backup), the settings of each panel or
/// dock, the user's launchers, and the backups.
/// </summary>
internal sealed class DockPage : UserControl, IPageVisibility
{
    private readonly Look _look;
    private readonly DockService _service;
    private readonly StackPanel _areas = new() { Spacing = 14, Margin = new Thickness(20, 4, 20, 24) };
    private readonly StackPanel _launchers = new() { Spacing = 6, Margin = new Thickness(20, 4, 20, 24) };
    private readonly StackPanel _backups = new() { Spacing = 6, Margin = new Thickness(20, 4, 20, 24) };
    private readonly TextBlock _status;
    private readonly Button _apply, _discard;
    private List<DockArea> _read = [], _work = [];
    private List<AppInfo>? _apps;

    public DockPage(Look look, DockService service)
    {
        _look = look;
        _service = service;
        _status = look.Text("", 12, "dim");
        _apply = look.Button("Apply", () => _ = ApplyAsync(), accent: true, tip: "Change the dock as shown (a backup is taken first)");
        _discard = look.Button("Discard", () => { _work = _read.Select(a => a.Clone()).ToList(); BuildAreas(); }, tip: "Forget the changes not applied yet");
        var backend = service.Backend;
        var header = look.Header("Dock",
            backend is null ? "Pinned apps, folders and the dock's settings." : $"{backend.Name}: what is pinned, where the dock is, how big, whether it hides.",
            look.Icon(PathIcons.Refresh, "Read the dock again", () => _ = LoadAsync()), _discard, _apply);
        DockPanel.SetDock(header, Avalonia.Controls.Dock.Top);
        _status.Margin = new Thickness(20, 0, 20, 4);
        DockPanel.SetDock(_status, Avalonia.Controls.Dock.Top);
        var tabs = new TabControl
        {
            Margin = new Thickness(12, 0, 12, 0),
            Items =
            {
                new TabItem { Header = "Pinned", Content = new ScrollViewer { Content = _areas } },
                new TabItem { Header = "Launchers", Content = new ScrollViewer { Content = _launchers } },
                new TabItem { Header = "Backups", Content = new ScrollViewer { Content = _backups } },
            },
        };
        Content = new DockPanel { Children = { header, _status, tabs } };
        _ = LoadAsync();
        BuildLaunchers();
        BuildBackups();
    }

    public void OnShown() { if (!Dirty) _ = LoadAsync(); BuildLaunchers(); BuildBackups(); }
    public void OnHidden() { }

    private bool Dirty => Signature(_work) != Signature(_read);

    private static string Signature(IEnumerable<DockArea> areas) => string.Join("\n", areas.Select(a =>
        a.Id + ":" + string.Join("|", a.Items.Select(i => $"{i.Kind}>{i.Target}")) +
        (a.Settings is { } s ? $"#{s.Position}#{s.Size}#{s.AutoHide}" : "")));

    private void UpdateButtons()
    {
        _apply.IsEnabled = _discard.IsEnabled = Dirty;
        if (Dirty) _status.Text = "Changed: Apply puts it on the dock" + (_service.Backend?.RestartsOnApply == true ? " (the Dock restarts)." : ".");
    }

    private async Task LoadAsync()
    {
        if (_service.Backend is not { } backend)
        {
            _status.Text = DockBackends.Unsupported();
            _apply.IsVisible = _discard.IsVisible = false;
            return;
        }
        _status.Text = "Reading…";
        try
        {
            _read = await Task.Run(backend.ReadAsync);
            _work = _read.Select(a => a.Clone()).ToList();
            _status.Text = _read.Count == 0 ? "No task manager or dock was found." : "";
            BuildAreas();
        }
        catch (Exception ex) { _status.Text = "Could not read the dock: " + ex.GetBaseException().Message; }
    }

    // ---- pinned ----

    private void BuildAreas()
    {
        _areas.Children.Clear();
        var backend = _service.Backend;
        if (backend is null) return;
        foreach (var area in _work)
        {
            var column = _look.Column(6, _look.Text(area.Title, 15, bold: true));
            if (area.Settings is { } s && !area.SettingsShared) column.Children.Add(SettingsRow(backend, s));
            if (area.Items.Count == 0) column.Children.Add(_look.Text("Nothing pinned.", 12.5, "dim"));
            for (var i = 0; i < area.Items.Count; i++) column.Children.Add(ItemRow(area, i));
            var add = _look.Row(4);
            if (area.AllowsApps) add.Children.Add(_look.Icon(PathIcons.Plus, "Pin an installed app", () => _ = PickAppAsync(area), "App…"));
            if (area.AllowsFolders)
            {
                add.Children.Add(_look.Icon(PathIcons.Folder, "Pin a folder", () => _ = PickPathAsync(area, folder: true), "Folder…"));
                add.Children.Add(_look.Icon(PathIcons.Plus, "Pin a file", () => _ = PickPathAsync(area, folder: false), "File…"));
            }
            if (area.AllowsSpacers)
            {
                add.Children.Add(_look.Icon(PathIcons.Plus, "A space between items", () => Change(() => area.Items.Add(new DockItem { Kind = DockItemKind.Spacer })), "Space"));
                add.Children.Add(_look.Icon(PathIcons.Plus, "A small space", () => Change(() => area.Items.Add(new DockItem { Kind = DockItemKind.SmallSpacer })), "Small space"));
            }
            column.Children.Add(add);
            _areas.Children.Add(column);
        }
        UpdateButtons();
    }

    private void Change(Action change)
    {
        change();
        BuildAreas();
    }

    private Control SettingsRow(IDockBackend backend, DockSettings s)
    {
        var position = new ComboBox { MinWidth = 120 };
        foreach (var p in backend.Positions) position.Items.Add(p);
        position.SelectedItem = backend.Positions.FirstOrDefault(p => string.Equals(p, s.Position, StringComparison.OrdinalIgnoreCase));
        position.SelectionChanged += (_, _) => { if (position.SelectedItem is string p && p != s.Position) { s.Position = p; UpdateButtons(); } };
        var row = _look.Row(10, _look.Text("Position", 12.5, "dim", wrap: false), position);
        if (s.Size is { } size)
        {
            var (min, max) = backend.SizeRange;
            var box = new NumericUpDown { Minimum = min, Maximum = max, Increment = 2, Value = size, FormatString = "0", Width = 130 };
            box.ValueChanged += (_, _) => { if (box.Value is { } v && (int)v != s.Size) { s.Size = (int)v; UpdateButtons(); } };
            row.Children.Add(_look.Text("Size", 12.5, "dim", wrap: false));
            row.Children.Add(box);
        }
        if (s.AutoHide is { } hide)
        {
            row.Children.Add(_look.Toggle(hide, "Hide it until the pointer goes to its edge", on => { s.AutoHide = on; UpdateButtons(); }));
            row.Children.Add(_look.Text("Hide automatically", 12.5, wrap: false));
        }
        foreach (var t in row.Children.OfType<TextBlock>()) t.VerticalAlignment = VerticalAlignment.Center;
        return _look.Box(row, "bgEditor");
    }

    private Control ItemRow(DockArea area, int index)
    {
        var item = area.Items[index];
        var spacer = item.Kind is DockItemKind.Spacer or DockItemKind.SmallSpacer;
        var kind = item.Kind switch
        {
            DockItemKind.App => ("app", "accent"), DockItemKind.Folder => ("folder", "warn"), DockItemKind.File => ("file", "purple"),
            DockItemKind.Url => ("address", "ok"), DockItemKind.SmallSpacer => ("small space", "faint"), _ => ("space", "faint"),
        };
        var text = _look.Column(1, _look.Row(8, _look.Text(spacer ? "Space" : item.Label, 13.5, bold: !spacer, wrap: false), _look.Chip(kind.Item1, kind.Item2)));
        if (!spacer) text.Children.Add(_look.Text(item.Target, 11.5, "dim", wrap: false, mono: true));
        var up = _look.Icon(PathIcons.ArrowUp, "Earlier", () => Change(() => { (area.Items[index - 1], area.Items[index]) = (area.Items[index], area.Items[index - 1]); }));
        if (index == 0) { up.IsHitTestVisible = false; up.Opacity = 0.3; }
        var down = _look.Icon(PathIcons.ArrowDown, "Later", () => Change(() => { (area.Items[index + 1], area.Items[index]) = (area.Items[index], area.Items[index + 1]); }));
        if (index == area.Items.Count - 1) { down.IsHitTestVisible = false; down.Opacity = 0.3; }
        var buttons = _look.Row(0, up, down, _look.Icon(PathIcons.Delete, "Unpin", () => Change(() => area.Items.RemoveAt(index))));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("28,*,Auto") };
        grid.Children.Add(_look.Text((index + 1).ToString(), 12, "faint"));
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        Grid.SetColumn(buttons, 2); grid.Children.Add(buttons);
        return _look.Box(grid);
    }

    private async Task<AppInfo?> ChooseAppAsync(string title)
    {
        _apps ??= await Task.Run(() => _service.Require().AppsAsync());
        var search = _look.Box("", "Search apps…");
        var list = new ListBox { Height = 360 };
        void Fill()
        {
            var q = (search.Text ?? "").Trim();
            list.ItemsSource = _apps!.Where(a => q.Length == 0 || a.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || a.Id.Contains(q, StringComparison.OrdinalIgnoreCase))
                .Select(a => new ListBoxItem { Tag = a, Content = _look.Column(0, _look.Text(a.Name, 13, wrap: false), _look.Text(a.Id, 11, "dim", wrap: false, mono: true)) }).ToList();
        }
        search.TextChanged += (_, _) => Fill();
        Fill();
        AppInfo? chosen = null;
        var ok = await _look.FormAsync(title, _look.Column(8, search, list), () =>
        {
            chosen = (list.SelectedItem as ListBoxItem)?.Tag as AppInfo;
            return Task.FromResult(chosen is null ? "Pick an app." : null);
        }, "Pin", width: 520, height: 540);
        Dispatcher.UIThread.Post(() => search.Focus());
        return ok ? chosen : null;
    }

    private async Task PickAppAsync(DockArea area)
    {
        if (await ChooseAppAsync("Pin an app") is { } app) Change(() => area.Items.Add(_service.Require().ItemFor(app)));
    }

    private async Task PickPathAsync(DockArea area, bool folder)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        string? path;
        if (folder)
            path = (await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Pin a folder" })).FirstOrDefault()?.TryGetLocalPath();
        else
            path = (await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Pin a file" })).FirstOrDefault()?.TryGetLocalPath();
        if (path is null) return;
        await _look.TryAsync("Could not pin it", () => { Change(() => area.Items.Add(_service.Require().ItemForPath(path))); return Task.CompletedTask; });
    }

    private async Task ApplyAsync()
    {
        var backend = _service.Require();
        if (backend.RestartsOnApply && !await _look.Context.ConfirmAsync("Restart the Dock?",
                "The Dock restarts to take the changes: it disappears for a moment and comes back with them. A backup of it as it is now is taken first.", "Restart the Dock"))
            return;
        _status.Text = "Applying…";
        await _look.TryAsync("Could not change the dock", async () =>
        {
            await _service.ApplyAsync(_work, "before changes on the Dock page");
            _status.Text = "Applied. A backup of how it was is under Backups.";
            await Task.Delay(backend.RestartsOnApply ? 1500 : 300);
            await LoadAsync();
            BuildBackups();
        });
    }

    // ---- launchers ----

    private void BuildLaunchers()
    {
        _launchers.Children.Clear();
        var tools = _look.Row(4, _look.Icon(PathIcons.Plus, "A launcher for any command line", () => _ = EditLauncherAsync(null), "New Launcher…"));
        if (!OperatingSystem.IsMacOS() && _service.Backend is not null)
            tools.Children.Add(_look.Icon(PathIcons.Pencil, "Change an installed app's launcher, for you (a copy in your folder replaces it)", () => _ = CustomizeAsync(), "Customize an App…"));
        tools.Children.Add(_look.Icon(PathIcons.Folder, "Open the folder they are kept in", () => { Directory.CreateDirectory(_service.Launchers.Folder); Proc.Open(_service.Launchers.Folder); }, "Folder"));
        _launchers.Children.Add(tools);
        _launchers.Children.Add(_look.Text($"Launchers in {_service.Launchers.Folder} show in menus and app lists, and can be pinned.", 12, "dim"));
        List<Launcher> list;
        try { list = _service.Launchers.List(); }
        catch (Exception ex) { _launchers.Children.Add(_look.Text("Could not read them: " + ex.Message, 12.5, "error")); return; }
        if (list.Count == 0) _launchers.Children.Add(_look.Text("No launchers of your own yet.", 12.5, "dim"));
        foreach (var l in list)
        {
            var title = _look.Row(8, _look.Text(l.Spec.Name, 13.5, bold: true, wrap: false));
            if (l.MadeHere) title.Children.Add(_look.Chip("made here", "accent"));
            if (l.OverridesSystem) title.Children.Add(_look.Chip("replaces an app's", "warn"));
            var text = _look.Column(1, title, _look.Text(l.Spec.Command, 11.5, "dim", wrap: false, mono: true));
            ToolTip.SetTip(text, l.Path);
            var buttons = _look.Row(0);
            if (_service.Backend is not null && _work.FirstOrDefault(a => a.AllowsApps) is { } area)
                buttons.Children.Add(_look.Icon(PathIcons.Plus, $"Pin it to {area.Title} (then Apply)", () =>
                {
                    Change(() => area.Items.Add(OperatingSystem.IsMacOS() ? _service.Require().ItemForPath(l.Path) : new DockItem { Kind = DockItemKind.App, Target = l.Id, Label = l.Spec.Name }));
                    _status.Text = $"{l.Spec.Name} is pinned on the Pinned tab: Apply puts it on the dock.";
                }, "Pin"));
            buttons.Children.Add(_look.Icon(PathIcons.Pencil, "Edit", () => _ = EditLauncherAsync(l)));
            buttons.Children.Add(_look.Icon(PathIcons.Folder, "Show the file", () => Proc.Reveal(l.Path)));
            buttons.Children.Add(_look.Icon(PathIcons.Delete, l.OverridesSystem ? "Remove your copy (the app's own launcher comes back)" : "Remove", () => _ = RemoveLauncherAsync(l)));
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { text } };
            Grid.SetColumn(buttons, 1);
            grid.Children.Add(buttons);
            _launchers.Children.Add(_look.Box(grid));
        }
    }

    private async Task CustomizeAsync()
    {
        if (await ChooseAppAsync("Customize an app's launcher") is not { } app) return;
        Launcher? copy = null;
        _look.Try("Could not copy it", () => copy = _service.Launchers.Customize(app));
        if (copy is not null) { BuildLaunchers(); await EditLauncherAsync(copy); }
    }

    private async Task RemoveLauncherAsync(Launcher l)
    {
        if (!await _look.Context.ConfirmAsync("Remove launcher", $"Remove \"{l.Spec.Name}\"?\n\n{l.Path} is deleted.", "Remove")) return;
        _look.Try("Could not remove it", () => _service.Launchers.Remove(l));
        BuildLaunchers();
    }

    private async Task EditLauncherAsync(Launcher? existing)
    {
        var s = existing?.Spec ?? new LauncherSpec("", "");
        var name = _look.Box(s.Name, "Notes");
        var command = _look.Box(s.Command, "code ~/notes     firefox --new-window https://example.com", mono: true);
        var icon = _look.Box(s.Icon, OperatingSystem.IsMacOS() ? "/path/to/icon.icns" : "An icon name (utilities-terminal) or a picture file");
        var comment = _look.Box(s.Comment, "A line shown in menus");
        var cwd = _look.Box(s.Cwd, "Home folder");
        var terminal = new CheckBox { Content = "Run it in a terminal", IsChecked = s.Terminal, IsVisible = !OperatingSystem.IsMacOS() };
        var categories = _look.Box(s.Categories, "Utility;Development");
        categories.IsVisible = !OperatingSystem.IsMacOS();
        var body = _look.Column(14,
            _look.Field("Name", name),
            _look.Field("Command", command, "Plain words run as they are; anything with quotes, pipes or variables runs through sh."),
            _look.Field("Icon", icon),
            _look.Field("Comment", comment),
            _look.Field("Start in", cwd),
            terminal,
            _look.Field("Categories", categories, "Where menus file it, separated by ;"));
        await _look.FormAsync(existing is null ? "New launcher" : $"Edit {existing.Spec.Name}", body, () =>
        {
            _service.Launchers.Save(new LauncherSpec(name.Text ?? "", command.Text ?? "", icon.Text ?? "", comment.Text ?? "", cwd.Text ?? "", terminal.IsChecked == true, categories.Text ?? ""), existing);
            _apps = null; // a new launcher is a new app to pick
            Dispatcher.UIThread.Post(BuildLaunchers);
            return Task.FromResult<string?>(null);
        }, existing is null ? "Make" : "Save", height: 640);
    }

    // ---- backups ----

    private void BuildBackups()
    {
        _backups.Children.Clear();
        var now = _look.Icon(PathIcons.Save, "Take a backup of the dock as it is now", () => _ = _look.TryAsync("Could not take a backup", async () =>
        {
            await _service.Backups.TakeAsync(_service.Require(), "taken by hand");
            BuildBackups();
        }), "Back Up Now");
        now.IsEnabled = _service.Backend is not null;
        _backups.Children.Add(_look.Row(4, now));
        _backups.Children.Add(_look.Text("A backup is taken before every change made here (the last 50 are kept). Restoring takes one of the dock as it is first.", 12, "dim"));
        var list = _service.Backups.List();
        if (list.Count == 0) _backups.Children.Add(_look.Text("No backups yet.", 12.5, "dim"));
        foreach (var b in list)
        {
            var text = _look.Column(1, _look.Text(b.Taken.ToString("ddd d MMM yyyy, HH:mm:ss"), 13.5, bold: true, wrap: false), _look.Text($"{b.Backend} · {b.Reason}", 11.5, "dim", wrap: false));
            var restore = _look.Icon(PathIcons.Undo, "Put the dock back like this", () => _ = RestoreAsync(b), "Restore");
            restore.IsEnabled = _service.Backend?.Name == b.Backend;
            var buttons = _look.Row(0, restore, _look.Icon(PathIcons.Delete, "Delete this backup", () => { _look.Try("Could not delete it", () => _service.Backups.Delete(b.Id)); BuildBackups(); }));
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { text } };
            Grid.SetColumn(buttons, 1);
            grid.Children.Add(buttons);
            _backups.Children.Add(_look.Box(grid));
        }
    }

    private async Task RestoreAsync(DockBackups.Backup b)
    {
        var backend = _service.Require();
        if (!await _look.Context.ConfirmAsync("Restore the dock?", $"Put the dock back as it was on {b.Taken:ddd d MMM, HH:mm}?" +
                (backend.RestartsOnApply ? " The Dock restarts." : "") + " A backup of it as it is now is taken first.", "Restore")) return;
        await _look.TryAsync("Could not restore it", async () =>
        {
            await _service.Backups.RestoreAsync(backend, b.Id);
            await Task.Delay(backend.RestartsOnApply ? 1500 : 300);
            await LoadAsync();
            BuildBackups();
        });
    }
}
