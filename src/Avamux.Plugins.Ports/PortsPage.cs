using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Ports;

/// <summary>
/// The Ports page: what listens on which port (and, if asked, the connections), which program it is, who started it,
/// and who can reach it; with the program looked up, killed (alone or with what it started), its service stopped, or
/// asked about in AI Chat.
/// </summary>
internal sealed class PortsPage : UserControl, IPageVisibility
{
    private readonly Look _look;
    private readonly PortsActions _actions;
    private readonly PortCatalog _catalog;
    private readonly StackPanel _rows = new() { Spacing = 4, Margin = new Thickness(20, 4, 20, 24) };
    private readonly TextBlock _summary;
    private readonly TextBox _filter;
    private readonly ComboBox _show = new() { MinWidth = 170 };
    private readonly CheckBox _networkOnly = new() { Content = "Reachable from a network only", VerticalAlignment = VerticalAlignment.Center };
    private readonly ToggleSwitch _live;
    private readonly Button _owners;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private List<PortRow> _all = [];
    private string _shown = "";
    private bool _visible, _loading;

    /// <summary>The page last made, for the palette's and which-key's actions.</summary>
    internal static PortsPage? Last { get; private set; }

    internal Task Reload() => LoadAsync();
    internal Task FindOwners() => OwnersAsync();
    internal void FocusFilter() { _filter.Focus(); _filter.SelectAll(); }

    public PortsPage(Look look, PortCatalog catalog, PortsActions actions)
    {
        Last = this;
        _look = look;
        _catalog = catalog;
        _actions = actions;
        _summary = look.Text("", 12, "dim");
        _summary.Margin = new Thickness(20, 0, 20, 6);
        _owners = look.Icon(PathIcons.Shield, "Ask for an administrator's password to see which program holds the ports of other users (the system's services)", () => _ = OwnersAsync(), "Find Owners…");
        var header = look.Header("Ports", "What is listening on this computer, which program it is, and who can reach it.",
            _owners, look.Icon(PathIcons.Refresh, "Read them again", () => _ = LoadAsync()));
        DockPanel.SetDock(header, Avalonia.Controls.Dock.Top);

        _filter = look.Box("", "Filter: a port, program, address, user or service");
        _filter.Width = 320;
        _filter.TextChanged += (_, _) => Build();
        foreach (var s in new[] { "Listening", "Connections", "Listening and connections" }) _show.Items.Add(s);
        _show.SelectedIndex = 0;
        _show.SelectionChanged += (_, _) => _ = LoadAsync();
        _networkOnly.IsCheckedChanged += (_, _) => Build();
        _live = look.Toggle(true, "Read them again every few seconds while this page is shown", on => { if (on && _visible) _timer.Start(); else _timer.Stop(); });
        var liveLabel = look.Text("Live", 12.5, wrap: false);
        liveLabel.VerticalAlignment = VerticalAlignment.Center;
        var tools = look.Row(12, _filter, _show, _networkOnly, look.Row(6, _live, liveLabel));
        tools.Margin = new Thickness(20, 0, 20, 8);
        DockPanel.SetDock(tools, Avalonia.Controls.Dock.Top);
        DockPanel.SetDock(_summary, Avalonia.Controls.Dock.Top);
        Content = new DockPanel { Children = { header, tools, _summary, new ScrollViewer { Content = _rows } } };
        _timer.Tick += (_, _) => { if (!_loading) _ = LoadAsync(); };
        _actions.Changed += () => Dispatcher.UIThread.Post(() => _ = LoadAsync());
    }

    public void OnShown()
    {
        _visible = true;
        _ = LoadAsync();
        if (_live.IsChecked == true) _timer.Start();
    }

    public void OnHidden()
    {
        _visible = false;
        _timer.Stop();
    }

    private bool Connections => _show.SelectedIndex >= 1;
    private bool ListeningToo => _show.SelectedIndex != 1;

    private async Task LoadAsync()
    {
        if (_loading) return;
        _loading = true;
        try
        {
            _all = await Task.Run(() => _actions.ReadAsync(Connections, ListeningToo));
            Build();
        }
        catch (Exception ex) { _summary.Text = "Could not read the ports: " + ex.GetBaseException().Message; }
        finally { _loading = false; }
    }

    private static bool Matches(PortRow r, string q) =>
        q.Length == 0 || r.Port.ToString() == q || r.Port.ToString().StartsWith(q, StringComparison.Ordinal)
        || new[] { r.Proto, r.Who, r.User, r.Known, r.Process?.CommandLine, r.Process?.Unit, r.Process?.Flatpak, r.Container, r.Remote, r.Pid?.ToString(), string.Join(" ", r.Addresses) }
            .Any(s => s?.Contains(q, StringComparison.OrdinalIgnoreCase) == true);

    private void Build()
    {
        var q = (_filter.Text ?? "").Trim();
        var rows = _all.Where(r => Matches(r, q) && (_networkOnly.IsChecked != true || !r.Listening || r.Reach != Reach.Local)).ToList();
        var listening = _all.Where(r => r.Listening).ToList();
        var unknown = _all.Count(r => r.Pid is null);
        _summary.Text = (ListeningToo ? $"{listening.Count} listening: {listening.Count(r => r.Reach == Reach.Everywhere)} on every network, " +
                                         $"{listening.Count(r => r.Reach == Reach.Network)} on one, {listening.Count(r => r.Reach == Reach.Local)} on this computer only." : "")
                        + (Connections ? $" {_all.Count(r => !r.Listening)} connections." : "")
                        + (unknown > 0 ? $" {unknown} belong to other users (the system's services): Find Owners shows which programs they are." : "")
                        + (rows.Count < _all.Count ? $" Showing {rows.Count}." : "");
        _owners.IsVisible = unknown > 0 || _catalog.HasAdminOwners;
        // The same rows as shown: nothing to redraw (keeps the place and any open menu).
        var shown = string.Join("\n", rows.Select(r => $"{r.Key}|{r.Process?.CommandLine}|{r.Container}"));
        if (shown == _shown) return;
        _shown = shown;
        _rows.Children.Clear();
        if (rows.Count == 0) _rows.Children.Add(_look.Text(_all.Count == 0 ? "Nothing yet." : "Nothing matches.", 12.5, "dim"));
        foreach (var r in rows) _rows.Children.Add(Row(r));
    }

    private Control Row(PortRow r)
    {
        var port = _look.Column(0, _look.Text(r.Port.ToString(), 17, bold: true, wrap: false),
            _look.Text(r.Proto.ToUpperInvariant() + (r.State is "LISTEN" or "BOUND" ? "" : " · " + r.State.ToLowerInvariant().Replace('_', ' ')), 11, "faint", wrap: false));
        port.VerticalAlignment = VerticalAlignment.Center;

        var chips = _look.Column(4);
        chips.VerticalAlignment = VerticalAlignment.Center;
        if (r.Listening)
        {
            var (text, token) = r.Reach switch { Reach.Local => ("this computer", "faint"), Reach.Network => ("one network", "accent"), _ => ("every network", "warn") };
            var chip = _look.Chip(text, token);
            chip.HorizontalAlignment = HorizontalAlignment.Left;
            ToolTip.SetTip(chip, $"Bound to {string.Join(", ", r.Addresses)}: reachable from {Net.Describe(r.Reach)}" + (r.Reach == Reach.Local ? "." : " (unless a firewall stops it)."));
            chips.Children.Add(chip);
        }
        if (r.Known is { } known) chips.Children.Add(_look.Text(known, 11, "dim", wrap: false));

        var title = _look.Row(8, _look.Text(r.Container is { } c ? $"{c} (container)" : r.Who, 13.5, bold: true, wrap: false));
        if (r.Pid is { } pid) title.Children.Add(_look.Text($"pid {pid} · {r.User}", 11.5, "faint", wrap: false));
        if (Lookup.IsService(r.Process?.Unit)) title.Children.Add(_look.Chip(r.Process!.Unit!, r.Process.UserUnit ? "purple" : "faint"));
        if (r.Process?.Flatpak is { } app) title.Children.Add(_look.Chip("Flatpak", "faint").With(x => ToolTip.SetTip(x, app)));
        foreach (var t in title.Children.OfType<TextBlock>()) t.VerticalAlignment = VerticalAlignment.Center;
        var detail = r.Listening
            ? r.Process?.CommandLine ?? (r.Pid is null ? $"Owned by {r.User}: Find Owners shows the program." : "")
            : $"{Net.WithPort(r.Addresses.FirstOrDefault() ?? "", r.Port)} → {r.Remote}" + (r.Process is { } p ? "   " + p.CommandLine : "");
        var text2 = _look.Column(1, title, _look.Text(detail, 11.5, "dim", wrap: false, mono: true));
        text2.VerticalAlignment = VerticalAlignment.Center;
        text2.Margin = new Thickness(8, 0, 8, 0);
        ToolTip.SetTip(text2, r.Process?.CommandLine);

        var buttons = _look.Row(0);
        buttons.VerticalAlignment = VerticalAlignment.Center;
        // Every row has the same buttons in the same places; those that do not apply hold their place, unseen.
        Button Maybe(Button b, bool applies)
        {
            if (!applies) { b.Opacity = 0; b.IsHitTestVisible = false; }
            return b;
        }
        buttons.Children.Add(_look.Icon(PathIcons.Info, "Look it up: the program, who started it, its service and package", () => _ = _actions.DetailsAsync(r, _all)));
        buttons.Children.Add(Maybe(_look.Icon(PathIcons.Web, $"Open http://localhost:{r.Port} in the browser", () => _actions.OpenInBrowser(r)), r.Listening && r.Proto == "tcp"));
        buttons.Children.Add(_look.Icon(PathIcons.Sparkles, "Ask AI about this…", () => _ = _actions.AskAiAsync(r, _all)));
        buttons.Children.Add(Maybe(_look.Icon(PathIcons.Close, "Kill the process…", () => _ = _actions.KillAsync(r, tree: false)), r.Pid is not null));
        buttons.Children.Add(More(r));

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("76,150,*,Auto") };
        grid.Children.Add(port);
        Grid.SetColumn(chips, 1); grid.Children.Add(chips);
        Grid.SetColumn(text2, 2); grid.Children.Add(text2);
        Grid.SetColumn(buttons, 3); grid.Children.Add(buttons);
        return _look.Box(grid);
    }

    private Button More(PortRow r)
    {
        var menu = new MenuFlyout();
        void Item(string text, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = text, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Item("Look Up…", () => _ = _actions.DetailsAsync(r, _all));
        Item("Ask AI About This…", () => _ = _actions.AskAiAsync(r, _all));
        Item("Search the Web", () => _actions.SearchWeb(r));
        if (r.Listening && r.Proto == "tcp") Item($"Open http://localhost:{r.Port}", () => _actions.OpenInBrowser(r));
        Item("Copy", () => _ = _actions.CopyAsync(r, _all, TopLevel.GetTopLevel(this)?.Clipboard));
        if (r.Process?.Exe is { } exe) Item("Show the Program in Its Folder", () => Proc.Reveal(exe));
        menu.Items.Add(new Separator());
        if (Lookup.IsService(r.Process?.Unit)) Item($"Stop the Service ({r.Process!.Unit})…", () => _ = _actions.StopServiceAsync(r));
        Item("Kill the Process…", () => _ = _actions.KillAsync(r, tree: false), r.Pid is not null);
        Item("Kill the Process Tree…", () => _ = _actions.KillAsync(r, tree: true), r.Pid is not null);
        if (r.Pid is null) Item("Find Owners (Administrator)…", () => _ = OwnersAsync());
        var b = _look.Icon(PathIcons.Dots, "More", () => { });
        b.Flyout = menu;
        return b;
    }

    private async Task OwnersAsync()
    {
        _summary.Text = "Asking for an administrator's password…";
        try
        {
            var n = await _catalog.LookUpOwnersAsync();
            _look.Context.Toast("Owners found", $"{n} sockets, with their programs.");
        }
        catch (OperationCanceledException) { _summary.Text = "No password was given."; return; }
        catch (Exception ex) { _look.Context.Toast("Could not find the owners", ex.GetBaseException().Message); }
        _shown = "";
        await LoadAsync();
    }
}

internal static class ControlExtensions
{
    public static T With<T>(this T control, Action<T> configure) { configure(control); return control; }
}
