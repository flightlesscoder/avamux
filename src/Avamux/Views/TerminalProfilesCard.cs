using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avamux.Core;
using Avamux.Core.Config;
using Avamux.Core.Terminal;

namespace Avamux.Views;

/// <summary>
/// Settings → Terminal: the profiles new tabs start from (terminal.profiles). Saved into the settings file that holds
/// them already, else the home one, so a folder's avamux.json can keep profiles of its own.
/// </summary>
public sealed class TerminalProfilesCard : UserControl
{
    private const string Key = "terminal.profiles";
    private readonly StackPanel _list = new() { Spacing = 4 };
    private readonly TextBlock _where = new() { Foreground = Ui.Dim, FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
    private static ConfigService Config => App.Services.Config;

    public TerminalProfilesCard()
    {
        Button? found = null;
        found = Ui.IconButton(Icons.Magnify, "Add a shell or container found on this computer", () => _ = FoundMenuAsync(found!), "Add Found…");
        Content = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Ui.Text("Profiles", "h3"),
                _where,
                _list,
                Ui.Row(8,
                    Ui.IconButton(Icons.Plus, "Add a profile", () => _ = EditAsync(null), "Add a Profile"),
                    found),
            },
        };
        var refresh = Ui.Debounced(Build);
        Config.Changed += refresh;
        DetachedFromVisualTree += (_, _) => Config.Changed -= refresh;
        Build();
    }

    public bool Matches(string query) =>
        "terminal profile profiles shell ssh distrobox toolbox powershell pwsh zsh bash fish new tab".Contains(query, StringComparison.OrdinalIgnoreCase)
        || Config.Settings.Terminal.Profiles.Any(p => p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || p.Summary.Contains(query, StringComparison.OrdinalIgnoreCase));

    /// <summary>The settings file the profiles are saved to: the one they come from, else the home folder's.</summary>
    private static ConfigScope Scope() =>
        Config.Describe().FirstOrDefault(v => v.Path == Key)?.Source is { } s && s != ConfigScope.Default ? s : ConfigScope.Home;

    private static List<TerminalProfile> Profiles() => Config.Settings.Terminal.Profiles.Select(p => p.Clone()).ToList();

    private void Save(List<TerminalProfile> profiles) =>
        Ui.Try(this, () => Config.Set(Key, JsonUtil.ToNode(profiles), Scope()), "Could not save the profiles");

    private void Build()
    {
        _list.Children.Clear();
        var settings = Config.Settings.Terminal;
        var profiles = settings.Profiles;
        _where.Text = "Ways to start a tab: a shell, ssh to a host, a container, a program. The arrow beside the new-tab button lists them, " +
                      "and Ctrl+Shift+1…9 starts the first nine. Ctrl+Shift+T and + start the default one. " +
                      $"With none here, tabs start your shell. Saved in {Config.FileFor(Scope())}; `avamux terminal profiles` lists them.";
        if (profiles.Count == 0)
        {
            _list.Children.Add(Ui.Text("No profiles: new tabs start your shell" + (settings.DetectProfiles ? ", and the menu offers the shells, containers and coding agents found here." : "."), "dim", 12.5));
            return;
        }
        var chosen = TerminalProfiles.Default(settings, TerminalProfiles.Detected);
        var offered = TerminalProfiles.All(settings, TerminalProfiles.Detected);
        for (var i = 0; i < profiles.Count; i++)
        {
            var index = i;
            var p = profiles[i];
            var here = p.ForThisSystem;
            var title = Ui.Row(8, new TextBlock { Text = p.Name.Length > 0 ? p.Name : "(no name)", FontWeight = FontWeight.SemiBold });
            if (ReferenceEquals(p, chosen)) title.Children.Add(Ui.Chip("default", Ui.Tk("accent")));
            if (!here) title.Children.Add(Ui.Chip("only on " + p.Platform, Ui.Tk("faint")));
            if (offered.IndexOf(p) is var number and >= 0 and < 9)
                title.Children.Add(new TextBlock { Text = $"Ctrl+Shift+{number + 1}", Foreground = Ui.Tk("faint"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
            var text = Ui.Column(2, title,
                new TextBlock { Text = p.Summary + (p.Cwd.Length > 0 ? "  in " + p.Cwd : ""), Foreground = Ui.Dim, FontSize = 11.5, FontFamily = Ui.Mono, TextTrimming = TextTrimming.CharacterEllipsis });
            text.Opacity = here ? 1 : 0.55;
            var buttons = Ui.Row(0,
                Ui.Apply(Ui.IconButton(Icons.ArrowUp, "Move up", () => Move(index, -1)), b => { if (index == 0) { b.IsHitTestVisible = false; b.Opacity = 0.3; } }),
                Ui.Apply(Ui.IconButton(Icons.ArrowDown, "Move down", () => Move(index, 1)), b => { if (index == profiles.Count - 1) { b.IsHitTestVisible = false; b.Opacity = 0.3; } }),
                Ui.IconButton(Icons.Play, "Open a tab with it", () => { if (Ui.Main is { } main) { main.Navigate("terminals"); main.Terminals.NewTerminal(p.Clone()); } }),
                Ui.IconButton(Icons.Star, "Make it the default (Ctrl+Shift+T and +)", () => Ui.Try(this, () => Config.Set("terminal.defaultProfile", JsonValue.Create(p.Name), Scope()))),
                Ui.IconButton(Icons.Pencil, "Edit", () => _ = EditAsync(index)),
                Ui.IconButton(Icons.Delete, "Remove", () => _ = RemoveAsync(index)));
            var dot = new Border
            {
                Width = 10, Height = 10, CornerRadius = new CornerRadius(5), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left,
                Background = Core.Theming.Rgb.TryParse(p.Color, out var c) ? Ui.Raw(c.Hex) : Brushes.Transparent,
                BorderBrush = Ui.Tk("lineSoft"), BorderThickness = new Thickness(1),
            };
            _list.Children.Add(new Border
            {
                Background = Ui.Tk("bgDeep"), CornerRadius = Ui.R(6), Padding = new Thickness(10, 6),
                Child = new Grid { ColumnDefinitions = new ColumnDefinitions("22,*,Auto"), Children = { dot, text.At(0, 1), buttons.At(0, 2) } },
            });
        }
    }

    private void Move(int index, int by)
    {
        var list = Profiles();
        var to = index + by;
        if (to < 0 || to >= list.Count) return;
        (list[index], list[to]) = (list[to], list[index]);
        Save(list);
    }

    private async Task RemoveAsync(int index)
    {
        var list = Profiles();
        if (index >= list.Count) return;
        if (!await Ui.ConfirmAsync(Ui.Owner(this), "Remove profile", $"Remove the profile \"{list[index].Name}\"? Tabs already started with it stay open.")) return;
        list.RemoveAt(index);
        Save(list);
    }

    private async Task FoundMenuAsync(Control anchor)
    {
        var detected = await TerminalProfiles.DetectAsync();
        var have = Config.Settings.Terminal.Profiles;
        var menu = new ContextMenu();
        string? group = null;
        foreach (var d in detected.Where(d => !have.Any(h => string.Equals(h.Name, d.Name, StringComparison.OrdinalIgnoreCase))))
        {
            if (d.Group != group && menu.Items.Count > 0)
            {
                menu.Items.Add(new Separator());
                if (d.Group is { } heading) menu.Items.Add(new MenuItem { Header = heading, IsEnabled = false });
            }
            group = d.Group;
            var item = Ui.Item(d.Name, () => { var list = Profiles(); list.Add(d.Clone()); Save(list); });
            ToolTip.SetTip(item, d.Summary);
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "Nothing more found: every shell, container and agent here has a profile", IsEnabled = false });
        menu.Open(anchor);
    }

    private static TextBox Box(string text, string placeholder, bool mono = false)
    {
        var box = new TextBox { Text = text, PlaceholderText = placeholder };
        if (mono) box.Classes.Add("mono");
        return box;
    }

    private async Task EditAsync(int? index)
    {
        var list = Profiles();
        var existing = index is { } i && i < list.Count ? list[i] : null;
        var p = existing?.Clone() ?? new TerminalProfile();
        var name = Box(p.Name, "Shown in the new-tab menu: Work server, PowerShell, Fedora box");
        var shell = Box(p.Shell, "Your shell (terminal.shell, else $SHELL)    zsh    pwsh    /usr/bin/fish", true);
        var args = new TextBox { Text = string.Join('\n', p.Args), AcceptsReturn = true, Height = 64, PlaceholderText = "One per line. Empty for a shell: a login shell.", Classes = { "mono" } };
        var command = Box(p.Command, "ssh me@example.com     distrobox enter dev     htop", true);
        var cwd = Box(p.Cwd, "Home folder    ~/projects/site");
        var env = new TextBox
        {
            Text = string.Join('\n', p.Env.Select(e => $"{e.Key}={e.Value}")), AcceptsReturn = true, Height = 64, Classes = { "mono" },
            PlaceholderText = "NAME=value, one per line. $OTHER and ~ are expanded.",
        };
        var color = Box(p.Color, "#3fb950 (empty: none)", true);
        var fontFamily = Box(p.FontFamily, "The terminal font (terminal.fontFamily)");
        var fontSize = Box(p.FontSize > 0 ? p.FontSize.ToString(System.Globalization.CultureInfo.InvariantCulture) : "", "The terminal size (terminal.fontSize)");
        var background = Box(p.Background, "The theme's (#1e1e2e)", true);
        var foreground = Box(p.Foreground, "The theme's (#cdd6f4)", true);
        var platform = new ComboBox { Items = { "Everywhere", "Linux only", "macOS only" }, MinWidth = 180 };
        platform.SelectedIndex = p.Platform.Trim().ToLowerInvariant() switch { "linux" => 1, "macos" or "mac" or "osx" or "darwin" => 2, _ => 0 };
        var swatch = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(4), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        void ShowSwatch() => swatch.Background = Core.Theming.Rgb.TryParse(color.Text ?? "", out var c) ? Ui.Raw(c.Hex) : Brushes.Transparent;
        color.TextChanged += (_, _) => ShowSwatch();
        ShowSwatch();

        var body = Ui.Column(14,
            Ui.Field("Name", name),
            Ui.Field("Program", shell, "The shell or program the tab starts."),
            Ui.Field("Arguments", args),
            Ui.Field("Command", command, "Optional: a command line the program runs (as `program -c \"…\"`, a login shell for bash, zsh and fish). The tab ends when it does."),
            Ui.Field("Start in", cwd),
            Ui.Field("Environment", env),
            Ui.Field("Tab colour", new DockPanel { Children = { swatch.Dock(Dock.Right), color } }),
            Ui.Field("Look", Ui.Column(8,
                new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,140"), Children = { fontFamily, fontSize.At(0, 2) } },
                new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,*"), Children = { background, foreground.At(0, 2) } }),
                "Font, size, background and text colour of its tabs. Empty follows the terminal settings and the theme."),
            Ui.Field("Offered", platform, "Settings files can be shared between computers: a profile can be kept to one system."));

        await Ui.FormAsync(Ui.Owner(this), existing is null ? "Add a profile" : $"Edit {existing.Name}", body, () =>
        {
            p.Name = (name.Text ?? "").Trim();
            if (p.Name.Length == 0) return Task.FromResult<string?>("Give the profile a name.");
            if (list.Where((x, j) => j != index).Any(x => string.Equals(x.Name.Trim(), p.Name, StringComparison.OrdinalIgnoreCase)))
                return Task.FromResult<string?>($"There is already a profile called {p.Name}.");
            p.Shell = (shell.Text ?? "").Trim();
            p.Args = (args.Text ?? "").Split('\n').Select(a => a.TrimEnd('\r')).Where(a => a.Length > 0).ToList();
            p.Command = (command.Text ?? "").Trim();
            p.Cwd = (cwd.Text ?? "").Trim();
            p.Env = new Dictionary<string, string>();
            foreach (var line in (env.Text ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
            {
                var eq = line.IndexOf('=');
                if (eq <= 0) return Task.FromResult<string?>($"\"{line}\" is not NAME=value.");
                p.Env[line[..eq].Trim()] = line[(eq + 1)..];
            }
            foreach (var (box, what) in new[] { (color, "tab colour"), (background, "background"), (foreground, "text colour") })
                if ((box.Text ?? "").Trim() is { Length: > 0 } hex && !Core.Theming.Rgb.TryParse(hex, out _))
                    return Task.FromResult<string?>($"The {what} \"{hex}\" is not a colour like #3fb950.");
            p.Color = (color.Text ?? "").Trim();
            p.Background = (background.Text ?? "").Trim();
            p.Foreground = (foreground.Text ?? "").Trim();
            p.FontFamily = (fontFamily.Text ?? "").Trim();
            if ((fontSize.Text ?? "").Trim() is { Length: > 0 } size)
            {
                if (!double.TryParse(size, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) || n < 6 || n > 72)
                    return Task.FromResult<string?>("The font size is a number from 6 to 72.");
                p.FontSize = n;
            }
            else p.FontSize = 0;
            p.Platform = platform.SelectedIndex switch { 1 => "linux", 2 => "macos", _ => "" };
            if (existing is null) list.Add(p); else list[index!.Value] = p;
            Save(list);
            return Task.FromResult<string?>(null);
        }, existing is null ? "Add" : "Save", width: 640);
    }
}
