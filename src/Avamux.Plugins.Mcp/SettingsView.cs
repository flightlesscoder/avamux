using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avamux.Plugins;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Mcp;

/// <summary>
/// The avamux-wide switches, under the plugin in Settings → Plugins: every category, its packs and their tools, each
/// with a check box. A provider or a chat can differ (`avamux mcp set … --provider/--chat`, or a chat's Tools list).
/// </summary>
internal sealed class SettingsView : UserControl
{
    private readonly ToolHost _host;
    private readonly IPluginContext _context;
    private readonly Look _look;
    private readonly StackPanel _list = new() { Spacing = 2 };

    public SettingsView(ToolHost host, IPluginContext context)
    {
        _host = host;
        _context = context;
        _look = new Look(context);
        Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                _look.Text("Which tools avamux offers to models, avamux-wide. Reads run freely; writing, running programs and admin tools ask first in the chat (unless allowed for the chat, or the provider has full access); destructive ones always ask. A provider or a chat can differ: a chat's Tools list in AI Chat, or `avamux mcp set <key> on|off --provider <id> | --chat <id>`.", 12.5, "dim"),
                _list,
            },
        };
        Fill();
        host.Changed += Refresh;
        DetachedFromVisualTree += (_, _) => host.Changed -= Refresh;
    }

    private void Refresh() => _context.Post(Fill);

    private static readonly AiToolScope Everywhere = new("", null, "");

    private void Fill()
    {
        _list.Children.Clear();
        foreach (var s in _host.Switches(Everywhere))
        {
            var box = new CheckBox { IsChecked = s.On, Margin = new Thickness(s.Level * 22, s.Level == 0 ? 8 : 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            label.Children.Add(_look.Text(s.Name, s.Level == 0 ? 13.5 : 12.5, bold: s.Level < 2, wrap: false, mono: s.Level == 2));
            if (s.Risk is { } risk and not AiToolRisk.Read) label.Children.Add(_look.Text(risk == AiToolRisk.Destructive ? "always asks" : "asks", 11, risk == AiToolRisk.Destructive ? "danger" : "warn", wrap: false));
            if (s.Level < 2 && s.Description.Length > 0) label.Children.Add(_look.Text(s.Description, 11.5, "dim", wrap: false));
            box.Content = label;
            ToolTip.SetTip(box, s.Description);
            var key = s.Key;
            box.IsCheckedChanged += (_, _) => Switch(key, box.IsChecked == true);
            _list.Children.Add(box);
        }
    }

    /// <summary>Keeps the file small: a key is only written when it differs from what it would be without it.</summary>
    private void Switch(string key, bool want)
    {
        _host.SetGlobal(key, null);
        if (_host.Switches(Everywhere).FirstOrDefault(x => x.Key == key)?.On != want) _host.SetGlobal(key, want);
    }
}
