using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avamux.Plugins;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Mcp;

/// <summary>
/// Under the plugin in Settings → Plugins: the tool profiles (new, edit, remove, the one avamux uses by default), and
/// the avamux-wide settings for when no profile is in force: every category, its packs and their tools, each on (used
/// freely), ask (the user is asked before each use) or off.
/// </summary>
internal sealed class SettingsView : UserControl
{
    private readonly ToolHost _host;
    private readonly External.ExternalServers? _servers;
    private readonly IPluginContext _context;
    private readonly StackPanel _serverList = new() { Spacing = 4 };
    private readonly CheckBox _clients = new() { Content = "Let other agents use avamux's tools (avamux mcp serve)" };
    private readonly Look _look;
    private readonly StackPanel _profiles = new() { Spacing = 4 };
    private readonly StackPanel _list = new() { Spacing = 2 };
    private readonly ComboBox _default = new() { MinWidth = 240 };
    private readonly TextBox _searxng = new() { PlaceholderText = "http://localhost:8888 (empty: DuckDuckGo)", MinWidth = 360 };
    private bool _filling;

    public SettingsView(ToolHost host, IPluginContext context, External.ExternalServers? servers = null)
    {
        _host = host;
        _servers = servers;
        _clients.IsCheckedChanged += (_, _) => { if (!_filling && _clients.IsChecked is { } on && on != _host.ClientsAllowed) _host.SetClientsAllowed(on); };
        _context = context;
        _look = new Look(context);
        _default.SelectionChanged += (_, _) =>
        {
            if (_filling || _default.SelectedItem is not ComboBoxItem { Tag: string id }) return;
            _host.SetDefaultProfile(id.Length == 0 ? null : id);
        };
        Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                _look.Text("Profiles", 14, bold: true),
                _look.Text("A profile is a named set of tools (\"Read only\", \"Networking\"), each on, ask or off. While one is in force for a chat it says exactly which tools the chat gets and how; the chat's Tools list can still change single tools. A chat picks one in its Tools list; a provider with `avamux mcp use <profile> --provider <id>`.", 12.5, "dim"),
                _look.Row(_look.Text("New chats use", 12.5, wrap: false), _default, _look.Button("New profile…", () => Edit(null))),
                _profiles,
                _look.Text("Web search", 14, bold: true),
                _look.Text("web_search asks DuckDuckGo unless a SearXNG server of yours is named here (with JSON output on in its settings.yml).", 12.5, "dim"),
                _look.Row(_searxng, _look.Button("Save", () => _host.SetOption(Packs.WebPack.SearxngOption, _searxng.Text))),
                _look.Text("External MCP servers", 14, bold: true),
                _look.Text("Tools of other MCP servers, offered under External. A server starts when a chat first calls one of its tools and stops after 10 idle minutes. `avamux mcp server import ~/.claude.json` brings in Claude Code's.", 12.5, "dim"),
                _look.Row(_look.Button("Add server…", AddServer)),
                _serverList,
                _look.Text("Other agents", 14, bold: true),
                _look.Text("`avamux mcp serve` is an MCP server for another agent to start (claude mcp add avamux -- avamux mcp serve); it runs avamux's tools here. Claude Code providers in AI Chat have \"Use avamux's tools\" for this. Files, the shell and questions are off for them at first; `avamux mcp set <key> on|ask|off --provider mcp-clients` changes which.", 12.5, "dim"),
                _clients,
                _look.Text("Without a profile", 14, bold: true),
                _look.Text("How avamux offers its tools when no profile is in force. On: the model uses it freely. Ask: you are asked before each use (Allow, Allow for this chat, Deny). Off: not offered. Until you choose, reads are on and everything else asks. Setting a category or pack sets all of its tools.", 12.5, "dim"),
                _list,
            },
        };
        Fill();
        host.Changed += Refresh;
        DetachedFromVisualTree += (_, _) => host.Changed -= Refresh;
    }

    private void Refresh() => _context.Post(Fill);

    /// <summary>The switches to show: a category's only pack is left out when it has the category's name ("Files", "Files").</summary>
    internal static List<AiToolSwitch> Shown(IReadOnlyList<AiToolSwitch> all)
    {
        var shown = new List<AiToolSwitch>();
        for (var i = 0; i < all.Count; i++)
        {
            var s = all[i];
            if (s.Level == 1 && i > 0 && all[i - 1].Level == 0 && all[i - 1].Name == s.Name && !all.Skip(i + 1).TakeWhile(x => x.Level > 0).Any(x => x.Level == 1)) continue;
            shown.Add(s);
        }
        return shown;
    }

    private static readonly AiToolScope Everywhere = new("", null, "");

    private void Fill()
    {
        _filling = true;
        try
        {
            if (!_searxng.IsFocused) _searxng.Text = _host.Option(Packs.WebPack.SearxngOption) ?? "";
            _clients.IsChecked = _host.ClientsAllowed;
            FillServers();
            var profiles = _host.Profiles;
            var current = _host.Snapshot().DefaultProfile ?? "";
            _default.Items.Clear();
            _default.Items.Add(new ComboBoxItem { Content = "No profile (the settings below)", Tag = "" });
            foreach (var p in profiles) _default.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p.Id });
            _default.SelectedItem = _default.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == current) ?? _default.Items[0];

            _profiles.Children.Clear();
            foreach (var p in profiles)
            {
                var row = new DockPanel();
                var buttons = _look.Row(4, _look.Button("Edit…", () => Edit(p), flat: true), _look.Button("Remove", () => _ = RemoveAsync(p), flat: true));
                DockPanel.SetDock(buttons, Dock.Right);
                row.Children.Add(buttons);
                var what = McpPlugin.ToolsText(p).Replace("tool:", "");
                row.Children.Add(_look.Column(0, _look.Text(p.Name, 13, bold: true, wrap: false), _look.Text(p.Description.Length > 0 ? $"{p.Description}  ·  {what}" : what, 11.5, "dim", wrap: false)));
                _profiles.Children.Add(row);
            }
        }
        finally { _filling = false; }

        _list.Children.Clear();
        var snapshot = _host.Snapshot().Switches;
        foreach (var s in Shown(_host.Switches(Everywhere)))
            _list.Children.Add(Row(s, snapshot.ContainsKey(s.Key), mode => _host.SetGlobal(s.Key, mode)));
    }

    /// <summary>
    /// A category, pack or tool with Off / Ask / On, indented by level. Clicking the chosen one again on a row that was
    /// set here goes back to what it would be otherwise.
    /// </summary>
    internal DockPanel Row(AiToolSwitch s, bool setHere, Action<AiToolMode?> changed)
    {
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(s.Level * 22, s.Level == 0 ? 8 : 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        label.Children.Add(_look.Text(s.Name, s.Level == 0 ? 13.5 : 12.5, bold: s.Level < 2, wrap: false, mono: s.Level == 2));
        if (s.Risk is AiToolRisk.Destructive) label.Children.Add(_look.Text("cannot be undone", 11, "danger", wrap: false));
        if (s.Level < 2 && s.Description.Length > 0) label.Children.Add(_look.Text(s.Description, 11.5, "dim", wrap: false));
        if (s.Mixed) label.Children.Add(_look.Text("mixed", 11, "dim", wrap: false));
        ToolTip.SetTip(label, s.Description);
        var picker = Picker(s.Mixed ? null : s.Mode, setHere, changed);
        var row = new DockPanel { Margin = new Thickness(0, 1) };
        DockPanel.SetDock(picker, Dock.Right);
        row.Children.Add(picker);
        row.Children.Add(label);
        return row;
    }

    internal static StackPanel Picker(AiToolMode? current, bool setHere, Action<AiToolMode?> changed)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (var (mode, text, tip) in new[] { (AiToolMode.Off, "Off", "Not offered"), (AiToolMode.Ask, "Ask", "Asks you before each use"), (AiToolMode.On, "On", "Used freely") })
        {
            var b = new ToggleButton { Content = text, IsChecked = current == mode, Padding = new Thickness(10, 2), MinWidth = 46, FontSize = 12, HorizontalContentAlignment = HorizontalAlignment.Center };
            ToolTip.SetTip(b, current == mode && setHere ? tip + " (click again to follow the default)" : tip);
            b.Click += (_, _) => changed(current == mode && setHere ? null : mode);
            panel.Children.Add(b);
        }
        return panel;
    }

    private void FillServers()
    {
        _serverList.Children.Clear();
        foreach (var (id, server) in _host.Snapshot().Servers.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var row = new DockPanel();
            var key = id;
            var buttons = _look.Row(4,
                _look.Button("Refresh", () => _ = RunAsync(() => _servers!.RefreshAsync(key)), flat: true),
                _look.Button(server.Enabled ? "Switch off" : "Switch on", () => _ = RunAsync(() => _context.CommandAsync("mcp server set", new System.Text.Json.Nodes.JsonObject { ["server"] = key, ["value"] = server.Enabled ? "off" : "on" })), flat: true),
                _look.Button("Remove", () => _ = RemoveServerAsync(key, server.Name), flat: true));
            DockPanel.SetDock(buttons, Dock.Right);
            row.Children.Add(buttons);
            var state = !server.Enabled ? "off" : _servers?.Error(id) is { } e ? "failed: " + e.Split('\n')[0] : _servers?.Running(id) == true ? "running" : "starts when needed";
            var runs = server.Url ?? $"{server.Command} {string.Join(' ', server.Args)}".Trim();
            row.Children.Add(_look.Column(0, _look.Text(server.Name, 13, bold: true, wrap: false),
                _look.Text($"{runs}  ·  {server.Tools.Count} tools  ·  {state}", 11.5, state.StartsWith("failed", StringComparison.Ordinal) ? "danger" : "dim", wrap: false)));
            _serverList.Children.Add(row);
        }
        if (_serverList.Children.Count == 0) _serverList.Children.Add(_look.Text("None yet.", 12, "dim"));
    }

    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { _context.Toast("MCP server", ex.Message.Split('\n')[0]); }
        _context.Post(Fill);
    }

    private async Task RemoveServerAsync(string id, string name)
    {
        if (await _context.ConfirmAsync("Remove MCP server", $"Remove {name}? Its tools are no longer offered.", "Remove"))
            await RunAsync(() => _context.CommandAsync("mcp server remove", new System.Text.Json.Nodes.JsonObject { ["server"] = id }));
    }

    /// <summary>A window to add an external server: a name, then a command line or an address, and its environment or headers.</summary>
    private void AddServer()
    {
        var name = new TextBox { PlaceholderText = "GitHub", MinWidth = 420 };
        var command = new TextBox { PlaceholderText = "npx -y @modelcontextprotocol/server-everything", MinWidth = 420, FontFamily = "monospace" };
        var url = new TextBox { PlaceholderText = "https://example.com/mcp", MinWidth = 420 };
        var env = new TextBox { PlaceholderText = "NAME=value, one a line (${VAR} takes avamux's)", AcceptsReturn = true, MinHeight = 60, MinWidth = 420, FontFamily = "monospace" };
        var headers = new TextBox { PlaceholderText = "Authorization=Bearer ${TOKEN}, one a line", AcceptsReturn = true, MinHeight = 60, MinWidth = 420, FontFamily = "monospace" };
        var error = _look.Text("", 12, "danger");
        IPluginWindow? window = null;
        static System.Text.Json.Nodes.JsonArray Lines(string? text) =>
            new((text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => (System.Text.Json.Nodes.JsonNode)l).ToArray());
        var add = _look.Button("Add", () => _ = Task.Run(async () =>
        {
            var args = new System.Text.Json.Nodes.JsonObject { ["name"] = "" };
            string? n = null, c = null, u = null, e = null, h = null;
            await Dispatch(() => { n = name.Text; c = command.Text; u = url.Text; e = env.Text; h = headers.Text; error.Text = "Starting it to learn its tools…"; });
            args["name"] = n?.Trim() ?? "";
            if (!string.IsNullOrWhiteSpace(c)) args["command"] = c.Trim();
            if (!string.IsNullOrWhiteSpace(u)) args["url"] = u.Trim();
            args["env"] = Lines(e);
            args["header"] = Lines(h);
            try
            {
                var said = await _context.CommandAsync("mcp server add", args);
                await Dispatch(() => { window?.Close(); _context.Toast("MCP server", said?.ToString().Split('\n')[0] ?? "Added."); });
            }
            catch (Exception ex) { await Dispatch(() => error.Text = ex.Message); }
        }), accent: true);
        var content = new DockPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                _look.Row(add, _look.Button("Cancel", () => window?.Close()), error).Dock(Dock.Bottom),
                new ScrollViewer
                {
                    Content = _look.Column(6, _look.Text("Name", 12.5, bold: true), name,
                        _look.Text("Command line (a program that speaks MCP on stdin and stdout)", 12.5, bold: true), command,
                        _look.Text("…or its address (streamable HTTP)", 12.5, bold: true), url,
                        _look.Text("Environment", 12.5, bold: true), env, _look.Text("HTTP headers", 12.5, bold: true), headers),
                },
            },
        };
        window = _context.ShowWindow("Add an MCP server", content, 560, 560);
    }

    private Task Dispatch(Action action)
    {
        var done = new TaskCompletionSource();
        _context.Post(() => { try { action(); done.SetResult(); } catch (Exception ex) { done.SetException(ex); } });
        return done.Task;
    }

    private async Task RemoveAsync(AiToolProfile p)
    {
        if (await _context.ConfirmAsync("Remove profile", $"Remove the tool profile \"{p.Name}\"? Chats and providers that use it go back to the settings.", "Remove"))
            _host.RemoveProfile(p.Id);
    }

    /// <summary>A window to name a profile and set what it offers and how. Setting a category or pack sets all of it (tools added to it later too).</summary>
    private void Edit(AiToolProfile? profile)
    {
        var name = new TextBox { Text = profile?.Name ?? "", PlaceholderText = "Networking and network troubleshooting", MinWidth = 360 };
        var description = new TextBox { Text = profile?.Description ?? "", PlaceholderText = "What it is for (optional)", MinWidth = 360 };
        var tools = new Dictionary<string, AiToolMode?>(profile?.Tools ?? new Dictionary<string, AiToolMode?>());
        var tree = new StackPanel { Spacing = 2 };
        void Draw()
        {
            tree.Children.Clear();
            string category = "", pack = "";
            // What each tool is in this profile alone, for its own row and the rows of its pack and category.
            var modes = new Dictionary<string, AiToolMode>();
            var all = _host.Switches(Everywhere);
            foreach (var s in all)
            {
                if (s.Level == 0) { category = s.Key; pack = ""; }
                else if (s.Level == 1) pack = s.Key;
                else modes[s.Key] = ToolHost.InProfile(tools, s.Risk ?? AiToolRisk.Read, s.Key, pack, category);
            }
            foreach (var s in Shown(all))
            {
                var under = s.Level == 2 ? [s.Key] : _host.Under(s.Key).Where(k => k.StartsWith("tool:", StringComparison.Ordinal)).ToList();
                var mine = under.Select(k => modes.GetValueOrDefault(k)).Distinct().ToList();
                var shown = s with { Mode = mine.Count > 0 ? mine.Max() : AiToolMode.Off, Mixed = mine.Count > 1 };
                var key = s.Key;
                tree.Children.Add(Row(shown, tools.ContainsKey(key), mode =>
                {
                    foreach (var k in _host.Under(key)) tools.Remove(k);
                    // Off in a profile is not naming it (anything not named is off).
                    if (mode is null or AiToolMode.Off) tools.Remove(key); else tools[key] = mode;
                    Draw();
                }));
            }
        }
        Draw();
        IPluginWindow? window = null;
        var error = _look.Text("", 12, "danger");
        var save = _look.Button("Save", () =>
        {
            try
            {
                _host.SaveProfile(new AiToolProfile(profile?.Id ?? "", name.Text ?? "", description.Text ?? "", tools));
                window?.Close();
            }
            catch (ArgumentException ex) { error.Text = ex.Message; }
        }, accent: true);
        var content = new DockPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                _look.Row(save, _look.Button("Cancel", () => window?.Close()), error).Dock(Dock.Bottom),
                _look.Column(6, _look.Text("Name", 12.5, bold: true), name, _look.Text("Description", 12.5, bold: true), description,
                    _look.Text("What it offers, and how (anything left off is not offered while the profile is in force)", 12.5, bold: true)).Dock(Dock.Top),
                new ScrollViewer { Content = tree, Margin = new Thickness(0, 6, 0, 10) },
            },
        };
        window = _context.ShowWindow(profile is null ? "New tool profile" : $"Tool profile: {profile.Name}", content, 760, 680);
    }
}

internal static class DockExtensions
{
    public static T Dock<T>(this T control, Dock dock) where T : Control { DockPanel.SetDock(control, dock); return control; }
}
