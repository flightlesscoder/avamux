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

    /// <summary>The page last made, for the palette's and which-key's actions.</summary>
    internal static DockPage? Last { get; private set; }

    internal Task Reload() => LoadAsync();
    internal Task Apply() => ApplyAsync();
    internal void Discard() { _work = _read.Select(a => a.Clone()).ToList(); BuildAreas(); }
    internal Task PinApp() => _work.FirstOrDefault(a => a.AllowsApps) is { } area ? PickAppAsync(area) : Task.CompletedTask;

    public DockPage(Look look, DockService service)
    {
        Last = this;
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
        a.Id + ":" + string.Join("|", a.Items.Select(i => $"{i.Kind}>{i.Target}>{i.Label}>{string.Join(",", i.Options.OrderBy(o => o.Key).Select(o => $"{o.Key}={o.Value}"))}")) +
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
        text.VerticalAlignment = VerticalAlignment.Center;
        var up = _look.Icon(PathIcons.ArrowUp, "Earlier", () => Change(() => { (area.Items[index - 1], area.Items[index]) = (area.Items[index], area.Items[index - 1]); }));
        if (index == 0) { up.IsHitTestVisible = false; up.Opacity = 0.3; }
        var down = _look.Icon(PathIcons.ArrowDown, "Later", () => Change(() => { (area.Items[index + 1], area.Items[index]) = (area.Items[index], area.Items[index + 1]); }));
        if (index == area.Items.Count - 1) { down.IsHitTestVisible = false; down.Opacity = 0.3; }
        var buttons = _look.Row(0);
        if (CanEdit(item)) buttons.Children.Add(_look.Icon(PathIcons.Pencil, EditTip(item), () => _ = EditItemAsync(area, index), "Edit…"));
        if (item.Kind == DockItemKind.App) buttons.Children.Add(_look.Icon(PathIcons.Swap, "Pin a different app in its place", () => _ = ReplaceAppAsync(area, index)));
        buttons.Children.Add(up);
        buttons.Children.Add(down);
        buttons.Children.Add(_look.Icon(PathIcons.Delete, "Unpin", () => Change(() => area.Items.RemoveAt(index))));
        buttons.VerticalAlignment = VerticalAlignment.Center;
        var number = _look.Text((index + 1).ToString(), 12, "faint");
        number.VerticalAlignment = VerticalAlignment.Center;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("26,44,*,Auto") };
        grid.Children.Add(number);
        if (!spacer)
        {
            var icon = ItemIcon(item, _apps, 32);
            Grid.SetColumn(icon, 1); grid.Children.Add(icon);
        }
        Grid.SetColumn(text, 2); grid.Children.Add(text);
        Grid.SetColumn(buttons, 3); grid.Children.Add(buttons);
        return _look.Box(grid);
    }

    // ---- pictures ----

    /// <summary>Pixels for an icon shown at a size: twice it, for screens that scale.</summary>
    private static int IconPx(double size) => (int)Math.Ceiling(size * 2);

    /// <summary>An icon that fills in once its picture is loaded (in the background; nothing shows when there is none).</summary>
    private static Image IconImage(Func<Task<Avalonia.Media.Imaging.Bitmap?>> picture, double size)
    {
        var image = new Image { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        _ = Task.Run(async () =>
        {
            try
            {
                if (await picture() is { } bitmap) Dispatcher.UIThread.Post(() => image.Source = bitmap);
            }
            catch { /* no picture */ }
        });
        return image;
    }

    private static Image ItemIcon(DockItem item, IReadOnlyList<AppInfo>? apps, double size) =>
        IconImage(() => AppIcons.PictureForAsync(item, apps, IconPx(size)), size);

    private static Image AppIcon(AppInfo app, double size) =>
        ItemIcon(new DockItem { Kind = DockItemKind.App, Target = OperatingSystem.IsMacOS() ? app.Path : app.Id }, [app], size);

    private static Image LauncherIcon(Launcher l, double size) => ItemIcon(new DockItem { Kind = DockItemKind.App, Target = l.Path }, null, size);

    // ---- editing a pinned item ----

    private bool CanEdit(DockItem item) => item.Kind switch
    {
        // On macOS only the launchers avamux made are its to change; other apps can be replaced.
        DockItemKind.App => OperatingSystem.IsMacOS()
            ? item.Target.StartsWith(_service.Launchers.Folder + "/", StringComparison.Ordinal)
            : !item.Target.StartsWith("preferred://", StringComparison.Ordinal),
        DockItemKind.Folder or DockItemKind.File or DockItemKind.Url => true,
        _ => false,
    };

    private static string EditTip(DockItem item) => item.Kind switch
    {
        DockItemKind.App => OperatingSystem.IsMacOS() ? "Edit it (its launcher, for one avamux made)" : "Edit its launcher: name, command, icon (saved as your own copy)",
        DockItemKind.Url => "Change the address",
        _ => OperatingSystem.IsMacOS() ? "Change what it points at, its name and how it shows" : "Change what it points at",
    };

    private async Task EditItemAsync(DockArea area, int index)
    {
        var item = area.Items[index];
        if (item.Kind == DockItemKind.App) { await EditAppAsync(item); return; }
        await EditPlaceAsync(area, index);
    }

    /// <summary>
    /// A pinned app's launcher, in the launcher form. On Linux an app's own launcher is copied to the user's folder the
    /// first time it is saved (the copy replaces it for them, and keeps its desktop file id, so the pin still points at it).
    /// </summary>
    private async Task EditAppAsync(DockItem item)
    {
        _apps ??= await Task.Run(() => _service.Require().AppsAsync());
        var (own, app) = _service.LauncherOf(item, _apps);
        if (OperatingSystem.IsMacOS())
        {
            if (own is null)
            {
                await _look.Context.ConfirmAsync("Edit an app", $"{item.Label} is an app of its own, which avamux does not change on macOS. Use ⇄ to pin a different app in its place, " +
                    "or make a launcher under Launchers for a command of your own.", "OK");
                return;
            }
            await EditLauncherAsync(own, item.Label);
            return;
        }
        if (own is not null) { await EditLauncherAsync(own, item.Label); return; }
        if (app is null)
        {
            await _look.Context.ConfirmAsync("Edit an app", $"The launcher of {item.Label} ({item.Target}) was not found, so there is nothing to edit. Use ⇄ to pin a different app in its place.", "OK");
            return;
        }
        LauncherSpec spec;
        try { spec = LinuxLaunchers.SpecOf(DesktopEntry.Load(app.Path), app.Path); }
        catch (Exception ex) { _look.Context.Toast("Could not read its launcher", ex.Message); return; }
        await EditLauncherAsync(null, item.Label, spec, () => _service.Launchers.Customize(app),
            $"Saving keeps your changes in your own copy of its launcher ({Path.Combine(_service.Launchers.Folder, app.Id)}), which then replaces the app's for you. " +
            "Removing it under Launchers brings the app's own back.");
    }

    private async Task ReplaceAppAsync(DockArea area, int index)
    {
        var old = area.Items[index];
        if (await ChooseAppAsync($"Pin instead of {old.Label}", "Replace") is { } app)
        {
            Change(() => area.Items[index] = _service.Require().ItemFor(app));
            _status.Text = $"{old.Label} is replaced by {app.Name}: Apply puts it on the dock.";
        }
    }

    /// <summary>A folder, file or address: what it points at, and on macOS its name and how a folder shows.</summary>
    private async Task EditPlaceAsync(DockArea area, int index)
    {
        var item = area.Items[index];
        var mac = OperatingSystem.IsMacOS();
        var url = item.Kind == DockItemKind.Url;
        var target = _look.Box(item.Target, url ? "https://example.com" : "/path/to/it", mono: true);
        var label = _look.Box(item.Label, "Its name in the Dock");
        var body = _look.Column(14);
        var targetRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { target } };
        if (!url)
        {
            var browse = _look.Button("Browse…", () => _ = BrowseAsync(), flat: true);
            browse.Margin = new Thickness(6, 0, 0, 0);
            Grid.SetColumn(browse, 1);
            targetRow.Children.Add(browse);
            async Task BrowseAsync()
            {
                if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
                var path = item.Kind == DockItemKind.Folder
                    ? (await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Pick a folder" })).FirstOrDefault()?.TryGetLocalPath()
                    : (await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Pick a file" })).FirstOrDefault()?.TryGetLocalPath();
                if (path is null) return;
                target.Text = path.TrimEnd('/');
                if (mac && (label.Text ?? "") == item.Label) label.Text = Path.GetFileNameWithoutExtension(path.TrimEnd('/'));
            }
        }
        body.Children.Add(_look.Field(url ? "Address" : item.Kind == DockItemKind.Folder ? "Folder" : "File", targetRow));
        if (mac || url) body.Children.Add(_look.Field("Name", label, mac ? null : "Plasma shows the address itself; the name is kept for macOS."));
        if (!mac && url) label.IsEnabled = false;
        var options = new Dictionary<string, ComboBox>();
        if (mac && item.Kind == DockItemKind.Folder)
        {
            void Option(string key, string title, string[] choices, long first, long current)
            {
                var combo = new ComboBox { MinWidth = 200 };
                foreach (var c in choices) combo.Items.Add(c);
                combo.SelectedIndex = (int)Math.Clamp(current - first, 0, choices.Length - 1);
                combo.Tag = first;
                options[key] = combo;
                body.Children.Add(_look.Field(title, combo));
            }
            Option("displayas", "Display as", ["Stack", "Folder"], 0, item.Options.GetValueOrDefault("displayas", 0));
            Option("showas", "View content as", ["Automatic", "Fan", "Grid", "List"], 0, item.Options.GetValueOrDefault("showas", 0));
            Option("arrangement", "Sort by", ["Name", "Date Added", "Date Modified", "Date Created", "Kind"], 1, item.Options.GetValueOrDefault("arrangement", 1));
        }
        await _look.FormAsync($"Edit {item.Label}", body, () =>
        {
            var t = (target.Text ?? "").Trim();
            if (url)
            {
                if (!Uri.TryCreate(t, UriKind.Absolute, out _)) return Task.FromResult<string?>("Give a whole address, with https:// or the like.");
            }
            else
            {
                t = t.Length > 1 ? t.TrimEnd('/') : t;
                if (t.StartsWith('~')) t = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + t[1..];
                if (item.Kind == DockItemKind.Folder ? !Directory.Exists(t) : !File.Exists(t) && !Directory.Exists(t))
                    return Task.FromResult<string?>($"{t} is not there.");
            }
            var name = (label.Text ?? "").Trim();
            Change(() =>
            {
                DockItem edited;
                if (url) { edited = item.Clone(); edited.Target = t; if (name.Length > 0) edited.Label = name; }
                else if (mac && (item.Kind == DockItemKind.Folder) == Directory.Exists(t))
                {
                    // Kept as the same tile (the Dock's own keys stay), pointing elsewhere.
                    edited = item.Clone();
                    edited.Target = t;
                    edited.Label = name.Length > 0 ? name : Path.GetFileNameWithoutExtension(t);
                }
                else
                {
                    edited = _service.Require().ItemForPath(t);
                    if (mac && name.Length > 0) edited.Label = name;
                }
                foreach (var (key, combo) in options) edited.Options[key] = combo.SelectedIndex + (long)combo.Tag!;
                area.Items[index] = edited;
            });
            return Task.FromResult<string?>(null);
        }, "Change", height: mac && item.Kind == DockItemKind.Folder ? 520 : 340);
    }

    private async Task<AppInfo?> ChooseAppAsync(string title, string action = "Pin")
    {
        _apps ??= await Task.Run(() => _service.Require().AppsAsync());
        var search = _look.Box("", "Search apps…");
        var list = new ListBox { Height = 360 };
        void Fill()
        {
            var q = (search.Text ?? "").Trim();
            list.ItemsSource = _apps!.Where(a => q.Length == 0 || a.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || a.Id.Contains(q, StringComparison.OrdinalIgnoreCase))
                .Select(a => new ListBoxItem
                {
                    Tag = a,
                    Content = _look.Row(10, AppIcon(a, 28),
                        _look.Column(0, _look.Text(a.Name, 13, wrap: false), _look.Text(OperatingSystem.IsMacOS() ? a.Path : a.Id, 11, "dim", wrap: false, mono: true))),
                }).ToList();
        }
        search.TextChanged += (_, _) => Fill();
        Fill();
        AppInfo? chosen = null;
        var ok = await _look.FormAsync(title, _look.Column(8, search, list), () =>
        {
            chosen = (list.SelectedItem as ListBoxItem)?.Tag as AppInfo;
            return Task.FromResult(chosen is null ? "Pick an app." : null);
        }, action, width: 520, height: 540);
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
            var launcherIcon = LauncherIcon(l, 28);
            launcherIcon.Margin = new Thickness(0, 0, 10, 0);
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
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Children = { launcherIcon } };
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);
            Grid.SetColumn(buttons, 2);
            grid.Children.Add(buttons);
            _launchers.Children.Add(_look.Box(grid));
        }
    }

    private async Task CustomizeAsync()
    {
        if (await ChooseAppAsync("Customize an app's launcher", "Customize") is not { } app) return;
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

    /// <param name="pinnedAs">The pinned item's name, when edited from the Pinned tab (its label follows the new name).</param>
    /// <param name="spec">What to fill the form with when there is no launcher of the user's yet.</param>
    /// <param name="make">Makes the user's launcher on saving (a copy of an app's), to save the form into.</param>
    /// <param name="note">A line at the top of the form.</param>
    private async Task EditLauncherAsync(Launcher? existing, string? pinnedAs = null, LauncherSpec? spec = null, Func<Launcher>? make = null, string? note = null)
    {
        var s = existing?.Spec ?? spec ?? new LauncherSpec("", "");
        var name = _look.Box(s.Name, "Notes");
        var command = _look.Box(s.Command, "code ~/notes     firefox --new-window https://example.com", mono: true);
        var icon = _look.Box(s.Icon, OperatingSystem.IsMacOS() ? "/path/to/icon.icns" : "An icon name (utilities-terminal) or a picture file");
        var comment = _look.Box(s.Comment, "A line shown in menus");
        var cwd = _look.Box(s.Cwd, "Home folder");
        var terminal = new CheckBox { Content = "Run it in a terminal", IsChecked = s.Terminal, IsVisible = !OperatingSystem.IsMacOS() };
        var categories = _look.Box(s.Categories, "Utility;Development");
        categories.IsVisible = !OperatingSystem.IsMacOS();
        // The icon as it will look, following what is typed.
        var preview = new Image { Width = 40, Height = 40, VerticalAlignment = VerticalAlignment.Center };
        var previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        var previewRun = 0;
        void ShowPreview()
        {
            previewTimer.Stop();
            var text = (icon.Text ?? "").Trim();
            var run = ++previewRun;
            _ = Task.Run(async () =>
            {
                var file = OperatingSystem.IsMacOS() ? (File.Exists(text) ? text : null) : await AppIcons.FileForNameAsync(text, IconPx(40));
                var bitmap = await AppIcons.LoadAsync(file, IconPx(40));
                Dispatcher.UIThread.Post(() => { if (run == previewRun) preview.Source = bitmap; });
            });
        }
        previewTimer.Tick += (_, _) => ShowPreview();
        icon.TextChanged += (_, _) => { previewTimer.Stop(); previewTimer.Start(); };
        ShowPreview();
        var pickIcon = _look.Button("Picture…", () => _ = PickIconAsync(), flat: true, tip: "Use a picture file");
        async Task PickIconAsync()
        {
            if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
            var picked = (await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Pick an icon",
                FileTypeFilter = [new FilePickerFileType("Pictures") { Patterns = OperatingSystem.IsMacOS() ? ["*.icns"] : ["*.svg", "*.svgz", "*.png", "*.jpg", "*.xpm"] }],
            })).FirstOrDefault()?.TryGetLocalPath();
            if (picked is not null) icon.Text = picked;
        }
        var iconRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Children = { preview } };
        icon.Margin = new Thickness(10, 0, 6, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 1); iconRow.Children.Add(icon);
        Grid.SetColumn(pickIcon, 2); iconRow.Children.Add(pickIcon);
        var body = _look.Column(14);
        if (note is not null) body.Children.Add(_look.Text(note, 12, "dim"));
        foreach (var c in new Control[]
                 {
                     _look.Field("Name", name),
                     _look.Field("Command", command, "Plain words run as they are; anything with quotes, pipes or variables runs through sh."),
                     _look.Field("Icon", iconRow, OperatingSystem.IsMacOS() ? null : "An icon name from your icon theme, or a picture file."),
                     _look.Field("Comment", comment),
                     _look.Field("Start in", cwd),
                     terminal,
                     _look.Field("Categories", categories, "Where menus file it, separated by ;"),
                 })
            body.Children.Add(c);
        var editing = existing is not null || make is not null;
        await _look.FormAsync(editing ? $"Edit {pinnedAs ?? s.Name}" : "New launcher", body, () =>
        {
            var newSpec = new LauncherSpec(name.Text ?? "", command.Text ?? "", icon.Text ?? "", comment.Text ?? "", cwd.Text ?? "", terminal.IsChecked == true, categories.Text ?? "");
            if (newSpec.Name.Trim().Length == 0) return Task.FromResult<string?>("Give it a name.");
            if (newSpec.Command.Trim().Length == 0) return Task.FromResult<string?>("Give a command to run.");
            var target = existing ?? make?.Invoke();
            var saved = _service.Launchers.Save(newSpec, target);
            _apps = null; // a new or renamed launcher is a new app to pick
            Dispatcher.UIThread.Post(() =>
            {
                BuildLaunchers();
                if (pinnedAs is not null) Renamed(saved);
            });
            return Task.FromResult<string?>(null);
        }, editing ? "Save" : "Make", height: note is null ? 660 : 700);
        previewTimer.Stop();
    }

    /// <summary>
    /// After a pinned app's launcher was saved: its rows show the new name and icon. (The name is the launcher's, not
    /// the dock's, so it changes on both sides: nothing to apply.)
    /// </summary>
    private void Renamed(Launcher saved)
    {
        foreach (var item in _read.Concat(_work).SelectMany(a => a.Items))
            if (item.Kind == DockItemKind.App && (item.Target == saved.Id || item.Target == saved.Path || item.Target.TrimEnd('/') == saved.Path.TrimEnd('/')))
                item.Label = OperatingSystem.IsMacOS() ? item.Label : saved.Spec.Name;
        AppIcons.Forget();
        BuildAreas();
        _status.Text = $"Saved {saved.Spec.Name}'s launcher. The dock shows the change once the desktop has read it again.";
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
