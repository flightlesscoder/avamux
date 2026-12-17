using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avamux.Neovim.Rpc;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Avim;

/// <summary>avim's section in Settings: which nvim and how it starts, the mouse, the font and the keys avamux keeps. Changes are saved at once.</summary>
internal sealed class SettingsView : StackPanel
{
    private readonly AvimHost _host;
    private readonly Look _look;
    private readonly TextBlock _found;
    private readonly StackPanel _profiles = new() { Spacing = 12 };
    private readonly StackPanel _places = new() { Spacing = 6 };

    public SettingsView(AvimHost host, Look look)
    {
        _host = host;
        _look = look;
        Spacing = 14;
        var s = host.Settings;
        _found = look.Text("Looking for Neovim…", 12.5, "dim");

        Children.Add(look.Text("Neovim inside avamux: one nvim on the avim page, with your config and plugins. " +
                               "Changes to how it starts apply when it starts again (Restart nvim).", 12.5, "dim"));
        Children.Add(look.Row(8,
            look.Button("Restart nvim", () => _ = host.RestartAsync(), tip: "End nvim (unsaved changes are lost) and start it again with these settings"),
            look.Button("Open :checkhealth", () => _ = CheckHealthAsync(), tip: "Show the avim page and run :checkhealth in it"),
            look.Button("Show log", () => host.Context.Navigate("logs"), tip: "avamux's log, where avim writes what goes wrong")));

        Children.Add(look.Field("Neovim program", Text(s.Path, "Found on PATH or in the usual places", v => Edit(x => x.Path = v.Trim())),
            "Leave empty to find it. 0.10 or newer."));
        Children.Add(_found);
        Children.Add(look.Field("Arguments", Lines(s.Args, v => Edit(x => x.Args = v)), "One per line, passed before the files (e.g. -u ~/my-init.lua)."));
        Children.Add(Switch("Start clean (--clean)", "No config and no plugins: nvim as it comes.", s.Clean, v => Edit(x => x.Clean = v)));
        Children.Add(look.Field("Config (NVIM_APPNAME)", Text(s.ConfigName, "nvim", v => Edit(x => x.ConfigName = v.Trim())),
            "A folder name under ~/.config, such as lazyvim for ~/.config/lazyvim. Empty: ~/.config/nvim."));
        Children.Add(look.Field("Environment", Lines(s.Env.Select(p => $"{p.Key}={p.Value}"), v => Edit(x => x.Env = Env(v))),
            "NAME=value, one per line, added to avamux's own."));
        Children.Add(look.Field("Start folder", Text(s.StartFolder, "~", v => Edit(x => x.StartFolder = v.Trim())), "Where nvim starts. Empty: the home folder."));
        Children.Add(Switch("Mouse", "Clicks, drags and the wheel go to nvim (when its 'mouse' option wants them). Off: a click only gives avim the keyboard.",
            s.MouseOn, v => Edit(x => x.Mouse = v ? "on" : "off")));
        Children.Add(look.Field("Font", Text(s.Font, "avamux's terminal font", v => Edit(x => x.Font = v.Trim())),
            "Families in order, separated by commas. Empty: the terminal font (Settings → Terminals)."));
        Children.Add(look.Field("Font size", Text(s.FontSize > 0 ? s.FontSize.ToString(CultureInfo.InvariantCulture) : "", "as the terminal",
            v => Edit(x => x.FontSize = double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 ? d : 0)), "In pixels, as the terminal's."));
        Children.Add(Switch("Use nvim's 'guifont'", "When the config sets guifont (as for Neovide), it wins over the font above.", s.UseGuifont, v => Edit(x => x.UseGuifont = v)));
        if (OperatingSystem.IsMacOS())
            Children.Add(Switch("Option is Alt (Meta)", "Option + a key goes to nvim as <M-…>, for mappings such as LazyVim's <A-j>. Off: Option types what the Mac gives it (å, and é after Option+e).",
                s.MacOptionIsMeta, v => Edit(x => x.MacOptionIsMeta = v)));
        if (!OperatingSystem.IsMacOS())
            Children.Add(Switch("Ctrl+Shift+V pastes", "Ctrl+Shift+V and Shift+Insert paste the clipboard into nvim, as in a terminal: in any mode, the : command line included. Off: the keys go to nvim, for your own mappings.",
                s.PasteKeys, v => Edit(x => x.PasteKeys = v)));
        Children.Add(look.Field("Keys avamux keeps", Text(string.Join(", ", s.HostKeys), "Ctrl+PageUp, Ctrl+PageDown",
            v => Edit(x => x.HostKeys = v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList())),
            "Not sent to nvim, separated by commas. The palette key and the boss key always stay with avamux. Every other key — F6, Ctrl+Tab, Shift+F10 — goes to nvim."));

        Children.Add(Switch("Pictures from terminal plugins",
            "avim tells nvim it is a terminal, answers its terminal questions and shows pictures sent with the kitty graphics protocol " +
            "(vim.ui.img, snacks.nvim's images, hologram.nvim). Pictures sent with nvim's newer ext_images events show either way.",
            s.Images, v => Edit(x => x.Images = v)));
        Children.Add(look.Field("Terminal name", Text(s.TerminalName, "avim", v => Edit(x => x.TerminalName = v.Trim())),
            "What avim answers when a plugin asks which terminal this is. kitty makes plugins that only know terminals by name treat avim as kitty."));
        Children.Add(Switch("snacks.nvim: treat avim as kitty", "Sets SNACKS_KITTY=1 for nvim (unless Environment sets it), so snacks.nvim shows its images here.",
            s.SnacksAsKitty, v => Edit(x => x.SnacksAsKitty = v)));
        Children.Add(Switch("hologram.nvim: use avim's copy", "For plugins that draw with hologram.nvim, such as pets.nvim: avim's copy works without a terminal " +
            "(nvim 0.12 or later). It is used in place of an installed hologram.nvim.", s.HologramShim, v => Edit(x => x.HologramShim = v)));

        var colours = new ComboBox
        {
            MinWidth = 260,
            ItemsSource = new[] { "Your config's", "avamux's theme", "avamux's theme with --clean" },
            SelectedIndex = s.Colors.Trim().ToLowerInvariant() switch { "avamux" => 1, "clean" => 2, _ => 0 },
        };
        colours.SelectionChanged += (_, _) => Edit(x => x.Colors = colours.SelectedIndex switch { 1 => "avamux", 2 => "clean", _ => "own" });
        Children.Add(look.Field("Colours", colours,
            "avamux's theme colours nvim to match the rest of avamux (code, Markdown as in the wiki, diffs and commit messages), and follows it as it " +
            "changes. With --clean: only nvims started --clean (a lean profile), so your own config keeps its colour scheme. A config can also call " +
            "require(\"avamux\").theme()."));

        Children.Add(Switch("Files opened go on Recent", "Files nvim reads (:e, your file explorer, a picker) go on avamux's recent list, " +
            "and open in avim again from there.", s.NoteRecent, v => Edit(x => x.NoteRecent = v)));

        Children.Add(_look.Text("Editors and profiles", 15, bold: true));
        Children.Add(_look.Text("avim can edit text in avamux's places (Settings → Editors chooses which places use it): each such editor is an nvim of its own. " +
                                "Profiles are other ways to start nvim for them, such as a lean one for small boxes.", 12.5, "dim"));
        Children.Add(Switch("Keep a spare nvim ready", "One nvim is started ahead for each profile in use, so the next editor opens at once (it costs an idle nvim). " +
            "Spares nobody used for 10 minutes are stopped.", s.Spare, v => Edit(x => x.Spare = v)));
        Children.Add(_profiles);
        Children.Add(_look.Row(8, _look.Button("Add Profile", AddProfile, tip: "Another way to start nvim, for some places")));
        Children.Add(_places);
        BuildProfiles();

        host.SettingsSaved += Probe;
        DetachedFromVisualTree += (_, _) => host.SettingsSaved -= Probe;
        Probe();
    }

    /// <summary>Which places start which profile ("page" is the avim page).</summary>
    private static readonly string[] PlaceKeys = ["page", .. EditorPlaces.All];

    private void BuildProfiles()
    {
        var s = _host.Settings;
        _profiles.Children.Clear();
        for (var i = 0; i < s.Profiles.Count; i++)
        {
            var index = i;
            var p = s.Profiles[i];
            void EditP(Action<AvimProfile> change) => Edit(x => { if (index < x.Profiles.Count) change(x.Profiles[index]); });
            var body = _look.Column(10,
                _look.Field("Name", Text(p.Name, "lean", v => { EditP(x => x.Name = v.Trim()); BuildPlaces(); }), "What the Places list calls it."),
                _look.Field("Neovim program", Text(p.Path, "as the default profile", v => EditP(x => x.Path = v.Trim()))),
                _look.Field("Arguments", Lines(p.Args, v => EditP(x => x.Args = v)), "One per line."),
                Switch("Start clean (--clean)", "No config and no plugins: quick to start, for small boxes.", p.Clean, v => EditP(x => x.Clean = v)),
                _look.Field("Config (NVIM_APPNAME)", Text(p.ConfigName, "nvim", v => EditP(x => x.ConfigName = v.Trim())), "A folder name under ~/.config."),
                _look.Field("Environment", Lines(p.Env.Select(e => $"{e.Key}={e.Value}"), v => EditP(x => x.Env = Env(v))), "NAME=value, one per line."),
                _look.Field("Start folder", Text(p.StartFolder, "~", v => EditP(x => x.StartFolder = v.Trim()))),
                _look.Row(8, _look.Button("Remove Profile", () => { Edit(x => { if (index < x.Profiles.Count) x.Profiles.RemoveAt(index); }); BuildProfiles(); }, tip: "Places that start it go back to the default profile")));
            _profiles.Children.Add(_look.Box(body));
        }
        BuildPlaces();
    }

    private void AddProfile()
    {
        var names = _host.Settings.Profiles.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = names.Contains("lean") ? Enumerable.Range(2, 100).Select(n => $"profile {n}").First(n => !names.Contains(n)) : "lean";
        Edit(x => x.Profiles.Add(new AvimProfile { Name = name, Clean = name == "lean" }));
        BuildProfiles();
    }

    private void BuildPlaces()
    {
        var s = _host.Settings;
        _places.Children.Clear();
        _places.Children.Add(_look.Text("Places", 13, bold: true));
        _places.Children.Add(_look.Text("Which profile each place starts. The avim page is \"page\"; the others are used where Settings → Editors chooses avim.", 11.5, "dim"));
        var names = new List<string> { AvimSettings.DefaultProfile };
        names.AddRange(s.Profiles.Select(p => p.Name).Where(n => n.Trim().Length > 0));
        foreach (var place in PlaceKeys)
        {
            var combo = new ComboBox { MinWidth = 180, ItemsSource = names };
            combo.SelectedItem = s.Places.TryGetValue(place, out var chosen) && names.Contains(chosen, StringComparer.OrdinalIgnoreCase)
                ? names.First(n => n.Equals(chosen, StringComparison.OrdinalIgnoreCase)) : AvimSettings.DefaultProfile;
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedItem is not string pick) return;
                Edit(x => { if (pick == AvimSettings.DefaultProfile) x.Places.Remove(place); else x.Places[place] = pick; });
            };
            var label = _look.Text(place == "page" ? "the avim page" : EditorPlaces.Describe(place), 12.5);
            label.Width = 300;
            label.VerticalAlignment = VerticalAlignment.Center;
            _places.Children.Add(_look.Row(10, label, combo));
        }
    }

    private void Edit(Action<AvimSettings> change)
    {
        var copy = _host.Settings.Copy();
        change(copy);
        _look.Try("Could not save avim's settings", () => _host.SaveSettings(copy));
    }

    private void Probe()
    {
        var path = _host.Settings.Path;
        _ = Task.Run(() => NvimLocator.Find(path)).ContinueWith(t => _host.Context.Post(() =>
        {
            var (found, problem) = t.Result;
            _found.Text = found is not null ? $"Uses {found.Path} (Neovim {found.VersionText})." : problem ?? "Neovim was not found.";
            _found.Foreground = _look.Brush(found is not null ? "dim" : "error");
        }), TaskScheduler.Default);
    }

    private async Task CheckHealthAsync()
    {
        _host.Context.Navigate("avim");
        _host.Start();
        for (var i = 0; i < 400 && !_host.Running && _host.Session?.End is null; i++) await Task.Delay(25);
        _host.Session?.Input("<Esc>:checkhealth<CR>");
        _host.Page?.FocusView();
    }

    private static Dictionary<string, string> Env(IEnumerable<string> lines)
    {
        var d = new Dictionary<string, string>();
        foreach (var line in lines)
        {
            var eq = line.IndexOf('=');
            if (eq > 0) d[line[..eq].Trim()] = line[(eq + 1)..];
        }
        return d;
    }

    private Control Switch(string label, string help, bool on, Action<bool> changed)
    {
        var t = _look.Toggle(on, label, changed);
        var text = _look.Column(2, _look.Text(label, 12.5, bold: true), _look.Text(help, 11.5, "dim"));
        DockPanel.SetDock(t, Dock.Right);
        return new DockPanel { Children = { t, text } };
    }

    /// <summary>A text box saved when it loses the keyboard or Enter is pressed.</summary>
    private TextBox Text(string value, string placeholder, Action<string> saved)
    {
        var box = _look.Box(value, placeholder);
        box.MaxWidth = 560;
        box.HorizontalAlignment = HorizontalAlignment.Left;
        box.MinWidth = 320;
        var last = value;
        void Save()
        {
            var now = box.Text ?? "";
            if (now == last) return;
            last = now;
            saved(now);
        }
        box.LostFocus += (_, _) => Save();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Save(); };
        return box;
    }

    private TextBox Lines(IEnumerable<string> value, Action<List<string>> saved)
    {
        var box = _look.Box(string.Join('\n', value), "", mono: true, multiline: true, height: 70);
        box.MaxWidth = 560;
        box.MinWidth = 320;
        box.HorizontalAlignment = HorizontalAlignment.Left;
        var last = box.Text ?? "";
        box.LostFocus += (_, _) =>
        {
            var now = box.Text ?? "";
            if (now == last) return;
            last = now;
            saved(now.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).ToList());
        };
        return box;
    }
}
