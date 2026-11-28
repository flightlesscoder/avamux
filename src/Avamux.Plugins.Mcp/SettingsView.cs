using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avamux.Plugins;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Mcp;

/// <summary>
/// Under the plugin in Settings → Plugins: the tool profiles (new, edit, remove, the one avamux uses by default), and
/// the avamux-wide switches for when no profile is in force: every category, its packs and their tools.
/// </summary>
internal sealed class SettingsView : UserControl
{
    private readonly ToolHost _host;
    private readonly IPluginContext _context;
    private readonly Look _look;
    private readonly StackPanel _profiles = new() { Spacing = 4 };
    private readonly StackPanel _list = new() { Spacing = 2 };
    private readonly ComboBox _default = new() { MinWidth = 240 };
    private bool _filling;

    public SettingsView(ToolHost host, IPluginContext context)
    {
        _host = host;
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
                _look.Text("A profile is a named set of tools (\"Read only\", \"Networking\"). While one is in force for a chat it says exactly which tools the chat gets; the chat's Tools list can still change single tools. A chat picks one in its Tools list; a provider with `avamux mcp use <profile> --provider <id>`.", 12.5, "dim"),
                _look.Row(_look.Text("New chats use", 12.5, wrap: false), _default, _look.Button("New profile…", () => Edit(null))),
                _profiles,
                _look.Text("Without a profile", 14, bold: true),
                _look.Text("Which tools avamux offers when no profile is in force. Reads run freely; writing, running programs and admin tools ask first in the chat (unless allowed for the chat, or the provider has full access); destructive ones always ask.", 12.5, "dim"),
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
            var profiles = _host.Profiles;
            var current = _host.Snapshot().DefaultProfile ?? "";
            _default.Items.Clear();
            _default.Items.Add(new ComboBoxItem { Content = "No profile (the switches below)", Tag = "" });
            foreach (var p in profiles) _default.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p.Id });
            _default.SelectedItem = _default.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == current) ?? _default.Items[0];

            _profiles.Children.Clear();
            foreach (var p in profiles)
            {
                var row = new DockPanel();
                var buttons = _look.Row(4, _look.Button("Edit…", () => Edit(p), flat: true), _look.Button("Remove", () => _ = RemoveAsync(p), flat: true));
                DockPanel.SetDock(buttons, Dock.Right);
                row.Children.Add(buttons);
                var what = p.On.Count == 0 ? "no tools" : string.Join(", ", p.On.Select(k => k.StartsWith("tool:", StringComparison.Ordinal) ? k[5..] : k));
                row.Children.Add(_look.Column(0, _look.Text(p.Name, 13, bold: true, wrap: false), _look.Text(p.Description.Length > 0 ? $"{p.Description}  ·  {what}" : what, 11.5, "dim", wrap: false)));
                _profiles.Children.Add(row);
            }
        }
        finally { _filling = false; }

        _list.Children.Clear();
        foreach (var s in Shown(_host.Switches(Everywhere)))
            _list.Children.Add(SwitchBox(s, want => Switch(s.Key, want)));
    }

    /// <summary>A check box for a category, pack or tool, indented by level; "asks" beside tools that ask first.</summary>
    internal CheckBox SwitchBox(AiToolSwitch s, Action<bool> changed)
    {
        var box = new CheckBox { IsChecked = s.Partial ? null : s.On, Margin = new Thickness(s.Level * 22, s.Level == 0 ? 8 : 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        label.Children.Add(_look.Text(s.Name, s.Level == 0 ? 13.5 : 12.5, bold: s.Level < 2, wrap: false, mono: s.Level == 2));
        if (s.Risk is { } risk and not AiToolRisk.Read) label.Children.Add(_look.Text(risk == AiToolRisk.Destructive ? "always asks" : "asks", 11, risk == AiToolRisk.Destructive ? "danger" : "warn", wrap: false));
        if (s.Level < 2 && s.Description.Length > 0) label.Children.Add(_look.Text(s.Description, 11.5, "dim", wrap: false));
        box.Content = label;
        ToolTip.SetTip(box, s.Description);
        box.IsCheckedChanged += (_, _) => changed(box.IsChecked == true);
        return box;
    }

    /// <summary>Keeps the file small: a key is only written when it differs from what it would be without it.</summary>
    private void Switch(string key, bool want)
    {
        _host.SetGlobal(key, null);
        if (_host.Switches(Everywhere).FirstOrDefault(x => x.Key == key) is { } now && (now.On != want || now.Partial)) _host.SetGlobal(key, want);
    }

    private async Task RemoveAsync(AiToolProfile p)
    {
        if (await _context.ConfirmAsync("Remove profile", $"Remove the tool profile \"{p.Name}\"? Chats and providers that use it go back to the switches.", "Remove"))
            _host.RemoveProfile(p.Id);
    }

    /// <summary>A window to name a profile and tick what it turns on. Ticking a category or pack takes it whole (tools added to it later too).</summary>
    private void Edit(AiToolProfile? profile)
    {
        var name = new TextBox { Text = profile?.Name ?? "", Watermark = "Networking and network troubleshooting", MinWidth = 360 };
        var description = new TextBox { Text = profile?.Description ?? "", Watermark = "What it is for (optional)", MinWidth = 360 };
        var on = new HashSet<string>(profile?.On ?? []);
        var tree = new StackPanel { Spacing = 2 };
        var all = Shown(_host.Switches(Everywhere));
        void Draw()
        {
            tree.Children.Clear();
            string? category = null, pack = null;
            foreach (var s in all)
            {
                if (s.Level == 0) category = s.Key;
                if (s.Level == 0) pack = null;
                if (s.Level == 1) pack = s.Key;
                var whole = s.Level >= 1 && on.Contains(category!) || s.Level == 2 && pack is not null && on.Contains(pack);
                var box = SwitchBox(s with { On = whole || on.Contains(s.Key), Partial = false, Description = s.Level == 2 ? s.Description : "" }, want =>
                {
                    if (want) on.Add(s.Key); else on.Remove(s.Key);
                    Draw();
                });
                box.IsEnabled = !whole;
                tree.Children.Add(box);
            }
        }
        Draw();
        IPluginWindow? window = null;
        var error = _look.Text("", 12, "danger");
        var save = _look.Button("Save", () =>
        {
            try
            {
                _host.SaveProfile(new AiToolProfile(profile?.Id ?? "", name.Text ?? "", description.Text ?? "", on.ToList()));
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
                    _look.Text("Turns on (everything else is off while the profile is in force)", 12.5, bold: true)).Dock(Dock.Top),
                new ScrollViewer { Content = tree, Margin = new Thickness(0, 6, 0, 10) },
            },
        };
        window = _context.ShowWindow(profile is null ? "New tool profile" : $"Tool profile: {profile.Name}", content, 620, 640);
    }
}

internal static class DockExtensions
{
    public static T Dock<T>(this T control, Dock dock) where T : Control { DockPanel.SetDock(control, dock); return control; }
}
