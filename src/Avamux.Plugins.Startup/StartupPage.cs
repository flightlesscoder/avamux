using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Startup;

/// <summary>The Startup page: every startup entry by where it is kept, each switched on and off in place.</summary>
internal sealed class StartupPage : UserControl, IPageVisibility
{
    private readonly Look _look;
    private readonly StartupCatalog _catalog;
    private readonly StackPanel _list = new() { Spacing = 14, Margin = new Thickness(20, 4, 20, 24) };
    private readonly TextBlock _status;
    private readonly TextBox _filter = new() { PlaceholderText = "Filter…", Width = 220 };
    private readonly CheckBox _everything = new() { Content = "Show everything", VerticalAlignment = VerticalAlignment.Center };
    private readonly ToggleSwitch _avamux;
    private List<StartupItem> _items = [];
    private bool _loading;

    /// <summary>The page last made, for the palette's and which-key's actions.</summary>
    internal static StartupPage? Last { get; private set; }

    internal Task Add() => EditAsync(null);
    internal Task Reload() => LoadAsync();

    public StartupPage(Look look, StartupCatalog catalog, SnapshotStore snapshots, DailyCheck? daily = null)
    {
        Last = this;
        _look = look;
        _catalog = catalog;
        _status = look.Text("", 12, "dim");
        ToolTip.SetTip(_everything, catalog.Env.Mac ? "Also launch daemons (run as root)" : "Also services that are not switched on, and the system's services (read-only)");
        _avamux = look.Toggle(catalog.Avamux.IsOn, "Start avamux when you log in", on => look.Try("Could not change it", () => catalog.Avamux.Set(on)));
        var header = look.Header("Startup",
            catalog.Env.Mac ? "Launch agents and login items: what runs when you log in." : "Autostart entries, services and scripts: what runs when you log in.",
            look.Icon(PathIcons.Plus, "Run a command when you log in", () => _ = EditAsync(null), "Add…"),
            look.Icon(PathIcons.Refresh, "Read them again", () => _ = LoadAsync()));
        DockPanel.SetDock(header, Avalonia.Controls.Dock.Top);
        var tools = look.Row(14, look.Row(8, _avamux, look.Text("Start avamux when I log in", 13, wrap: false)), _everything, _filter);
        tools.Margin = new Thickness(20, 0, 20, 6);
        DockPanel.SetDock(tools, Avalonia.Controls.Dock.Top);
        _status.Margin = new Thickness(20, 0, 20, 6);
        DockPanel.SetDock(_status, Avalonia.Controls.Dock.Top);
        var entries = new DockPanel { Children = { tools, _status, new ScrollViewer { Content = _list } } };
        Content = new DockPanel
        {
            Children =
            {
                header,
                new TabControl
                {
                    Margin = new Thickness(12, 0, 12, 0),
                    Items =
                    {
                        new TabItem { Header = "Entries", Content = entries },
                        new TabItem { Header = "Snapshots", Content = new SnapshotsView(look, catalog, snapshots, daily) },
                    },
                },
            },
        };
        _everything.IsCheckedChanged += (_, _) => _ = LoadAsync();
        _filter.TextChanged += (_, _) => Build();
        _ = LoadAsync();
    }

    public void OnShown() => _ = LoadAsync();
    public void OnHidden() { }

    private async Task LoadAsync()
    {
        if (_loading) return;
        _loading = true;
        _status.Text = "Reading…";
        try
        {
            var everything = _everything.IsChecked == true;
            var (items, problems) = await Task.Run(() => _catalog.ListAsync(everything));
            _items = items;
            _avamux.IsChecked = _catalog.Avamux.IsOn;
            var on = items.Count(i => i.Enabled);
            _status.Text = $"{on} on, {items.Count - on} off" + (problems.Count > 0 ? " · " + string.Join(" · ", problems) : "");
            Build();
        }
        catch (Exception ex) { _status.Text = "Could not read them: " + ex.GetBaseException().Message; }
        finally { _loading = false; }
    }

    private void Build()
    {
        _list.Children.Clear();
        var filter = (_filter.Text ?? "").Trim();
        foreach (var source in _catalog.Sources.Where(s => s.Available))
        {
            var items = _items.Where(i => i.Source == source.Kind && (filter.Length == 0
                || i.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || i.Command.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToList();
            if (items.Count == 0 && filter.Length > 0) continue;
            var group = _look.Column(4, _look.Text(source.Title, 15, bold: true));
            if (items.Count == 0) group.Children.Add(_look.Text("Nothing here.", 12.5, "dim"));
            foreach (var item in items.OrderBy(i => i.Scope == "system").ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)) group.Children.Add(Row(item));
            _list.Children.Add(group);
        }
    }

    private Control Row(StartupItem item)
    {
        var source = _catalog.SourceOf(item);
        var toggle = _look.Toggle(item.Enabled, item.CanToggle ? (item.Enabled ? "On: switch it off" : "Off: switch it on") : "Cannot be switched on or off here", on =>
            _ = _look.TryAsync($"Could not switch {item.Name} {(on ? "on" : "off")}", async () => { await source.SetEnabledAsync(item, on); await LoadAsync(); }));
        toggle.IsEnabled = item.CanToggle;
        var title = _look.Row(8, _look.Text(item.Name, 13.5, bold: true, wrap: false));
        if (item.Scope == "system") title.Children.Add(_look.Chip("system", "faint"));
        if (item.Running == true) title.Children.Add(_look.Chip("running", "ok"));
        if (item.Note.Length > 0) title.Children.Add(_look.Text(item.Note, 11.5, "faint", wrap: false));
        var detail = item.Command.Length > 0 ? item.Command : item.Description;
        var text = _look.Column(2, title, _look.Text(detail, 11.5, "dim", wrap: false, mono: item.Command.Length > 0));
        if (item.Location is { } file) ToolTip.SetTip(text, file + (item.Description.Length > 0 && item.Description != detail ? "\n" + item.Description : ""));
        text.Opacity = item.Enabled ? 1 : 0.6;
        var buttons = _look.Row(0);
        if (item.CanRun)
            buttons.Children.Add(item.Running == true
                ? _look.Icon(PathIcons.Stop, "Stop it now", () => _ = _look.TryAsync("Could not stop it", async () => { await source.RunAsync(item, false); await LoadAsync(); }))
                : _look.Icon(PathIcons.Play, "Start it now", () => _ = _look.TryAsync("Could not start it", async () => { await source.RunAsync(item, true); await LoadAsync(); })));
        if (item.CanEdit) buttons.Children.Add(_look.Icon(PathIcons.Pencil, "Edit", () => _ = EditAsync(item)));
        if (item.Location is { } location) buttons.Children.Add(_look.Icon(PathIcons.Folder, "Show the file", () => Proc.Reveal(location)));
        if (item.CanRemove) buttons.Children.Add(_look.Icon(PathIcons.Delete, "Remove", () => _ = RemoveAsync(item)));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("52,*,Auto"), Children = { toggle } };
        Grid.SetColumn(text, 1);
        Grid.SetColumn(buttons, 2);
        grid.Children.Add(text);
        grid.Children.Add(buttons);
        return _look.Box(grid);
    }

    private async Task RemoveAsync(StartupItem item)
    {
        if (!await _look.Context.ConfirmAsync("Remove", $"Remove \"{item.Name}\"? It will no longer start when you log in." + (item.Location is { } f ? $"\n\n{f} is deleted." : ""), "Remove")) return;
        await _look.TryAsync("Could not remove it", async () => { await _catalog.SourceOf(item).RemoveAsync(item); await LoadAsync(); });
    }

    private async Task EditAsync(StartupItem? item)
    {
        var name = _look.Box(item?.Name ?? "", "Sync notes");
        var command = _look.Box(item?.EditCommand ?? "", "syncthing --no-browser     ~/bin/mount-drives.sh", mono: true);
        var cwd = _look.Box(item?.Cwd ?? "", "Home folder");
        var delay = new NumericUpDown { Minimum = 0, Maximum = 3600, Increment = 5, Value = item?.Delay ?? 0, FormatString = "0", Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
        var body = _look.Column(14,
            _look.Field("Name", name),
            _look.Field("Command", command, "Run through sh, so it can be any command line: pipes, variables, ~."),
            _look.Field("Start in", cwd),
            _look.Field("Wait first (seconds)", delay, "For things that need the desktop or the network to be ready."));
        await _look.FormAsync(item is null ? "Run at login" : $"Edit {item.Name}", body, async () =>
        {
            if ((name.Text ?? "").Trim().Length == 0) return "Give it a name.";
            if ((command.Text ?? "").Trim().Length == 0) return "Give a command to run.";
            var spec = new StartupSpec(name.Text!, command.Text!, cwd.Text ?? "", (int)(delay.Value ?? 0));
            if (item is null) await _catalog.AddAsync(spec);
            else await _catalog.SourceOf(item).UpdateAsync(item, spec);
            Dispatcher.UIThread.Post(() => _ = LoadAsync());
            return null;
        }, item is null ? "Add" : "Save", height: 470);
    }
}
