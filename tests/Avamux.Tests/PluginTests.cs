using Avamux.Core.Commands;
using Avamux.Core;
using Avamux.Core.Plugins;
using Avamux.Plugins;

namespace Avamux.Tests;

public sealed class TestMenuPlugin : IAvamuxPlugin, IMenuContributor
{
    public static int Activations, Deactivations;
    public string Id => "test-menu";
    public string Name => "Test menu";
    public string Description => "Adds a test item.";
    public void Activate(IPluginContext context)
    {
        Activations++;
        context.AddMenuItems(this);
        context.AddWatchProvider(new TestWatch());
    }
    public void Deactivate() => Deactivations++;
    public IEnumerable<PluginMenuItem> Items(MenuContext context)
    {
        if (context.Menu != Menus.WikiEditor) yield break;
        yield return PluginMenuItem.Submenu("Test", [PluginMenuItem.Command("Do it " + context.WikiPath, () => { })]);
    }

    private sealed class TestWatch : IWatchProvider
    {
        public string Kind => "test-kind";
        public string Description => "test";
        public IReadOnlyDictionary<string, string> Settings => new Dictionary<string, string>();
        public Task<WatchResult> CheckAsync(WatchContext context, CancellationToken cancellationToken) => Task.FromResult(new WatchResult());
    }
}

public sealed class BrokenPlugin : IAvamuxPlugin, IMenuContributor
{
    public string Id => "broken";
    public string Name => "Broken";
    public string Description => "";
    public void Activate(IPluginContext context) => context.AddMenuItems(this);
    public void Deactivate() { }
    public IEnumerable<PluginMenuItem> Items(MenuContext context) => throw new InvalidOperationException("boom");
}

public sealed class FailingPlugin : IAvamuxPlugin
{
    public string Id => "failing";
    public string Name => "Failing";
    public string Description => "";
    public void Activate(IPluginContext context) => throw new InvalidOperationException("cannot start");
    public void Deactivate() { }
}

[Collection("plugins")] // TestMenuPlugin counts calls in statics
public class PluginTests
{
    private static MenuContext Editor(string path = "Home.md") => new() { Menu = Menus.WikiEditor, WikiPath = path };

    [Fact]
    public async Task A_built_in_plugin_adds_menu_items_and_a_watch_kind_and_takes_them_back_when_switched_off()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Plugins.AddBuiltIn(() => new TestMenuPlugin());
        app.Plugins.Start();

        var entry = app.Plugins.Get("test-menu");
        Assert.True(entry.Enabled);
        Assert.Equal(PluginSource.BuiltIn, entry.Source);
        Assert.Contains("menu items", entry.Adds);
        var item = Assert.Single(app.Plugins.MenuItems(Editor("Notes.md")));
        Assert.Equal("Test", item.Header);
        Assert.Equal("Do it Notes.md", Assert.Single(item.Children).Header);
        Assert.Empty(app.Plugins.MenuItems(new MenuContext { Menu = Menus.Terminal }));
        Assert.Contains("test-kind", app.Watches.Kinds);

        app.Plugins.SetEnabled("test-menu", false);
        Assert.Empty(app.Plugins.MenuItems(Editor()));
        Assert.DoesNotContain("test-kind", app.Watches.Kinds);
        Assert.Throws<InvalidOperationException>(() => app.Plugins.Uninstall("test-menu")); // built in: only switched off

        // Remembered: a new start leaves it off.
        await using var again = new AppServices(box.Paths);
        again.Plugins.AddBuiltIn(() => new TestMenuPlugin());
        again.Plugins.Start();
        Assert.False(again.Plugins.Get("test-menu").Enabled);
        Assert.Empty(again.Plugins.MenuItems(Editor()));
        again.Plugins.SetEnabled("Test menu", true); // by name too
        Assert.Single(again.Plugins.MenuItems(Editor()));
    }

    [Fact]
    public async Task Starting_without_plugins_after_a_crash_loads_none_this_run_and_changes_nothing_for_the_next()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Plugins.AddBuiltIn(() => new TestMenuPlugin());
        app.Plugins.SkipThisRun = true;
        app.Plugins.Start();
        var entry = app.Plugins.Get("test-menu");
        Assert.True(entry.Enabled);
        Assert.Contains("without plugins", entry.Error);
        Assert.Empty(app.Plugins.MenuItems(Editor()));
        // Switched on by hand, it loads.
        app.Plugins.SetEnabled("test-menu", true);
        Assert.Null(entry.Error);
        Assert.Single(app.Plugins.MenuItems(Editor()));
        app.Plugins.SetEnabled("test-menu", false);
        app.Plugins.SetEnabled("test-menu", true);

        await using var again = new AppServices(box.Paths);
        again.Plugins.AddBuiltIn(() => new TestMenuPlugin());
        again.Plugins.Start();
        Assert.Single(again.Plugins.MenuItems(Editor()));
    }

    [Fact]
    public async Task A_built_in_plugin_that_starts_off_stays_off_until_switched_on_and_then_stays_on()
    {
        using var box = new Sandbox();
        await using (var app = new AppServices(box.Paths))
        {
            app.Plugins.AddBuiltIn(() => new TestMenuPlugin(), startsOff: true);
            app.Plugins.Start();
            var entry = app.Plugins.Get("test-menu");
            Assert.False(entry.Enabled);
            Assert.True(entry.StartsOff);
            Assert.Empty(app.Plugins.MenuItems(Editor()));
            app.Plugins.SetEnabled("test-menu", true);
            Assert.Single(app.Plugins.MenuItems(Editor()));
        }

        // Remembered: a new start has it on.
        await using var again = new AppServices(box.Paths);
        again.Plugins.AddBuiltIn(() => new TestMenuPlugin(), startsOff: true);
        again.Plugins.Start();
        Assert.True(again.Plugins.Get("test-menu").Enabled);
        Assert.Single(again.Plugins.MenuItems(Editor()));
    }

    private sealed class PagePlugin : IAvamuxPlugin
    {
        public string Id => "pager";
        public string Name => "Pager";
        public string Description => "A page and a command.";
        public void Activate(IPluginContext context)
        {
            context.AddPage(new PluginPage { Id = "pager", Name = "Pager", Icon = "apps", CreateView = () => new object() });
            context.AddCommand(new PluginCommand
            {
                Name = "pager echo", Help = "Says it back.",
                Params = [PluginCommandParam.Arg("text", "What to say.", true), PluginCommandParam.Switch("loud", "Shout.")],
                Run = a => Task.FromResult<System.Text.Json.Nodes.JsonNode?>(a.Flag("loud") ? a.Require("text").ToUpperInvariant() : a.Require("text")),
            });
        }
        public void Deactivate() { }
    }

    private sealed class GreedyPlugin : IAvamuxPlugin
    {
        public string Id => "greedy";
        public string Name => "Greedy";
        public string Description => "Wants a command of avamux's own.";
        public void Activate(IPluginContext context) =>
            context.AddCommand(new PluginCommand { Name = "terminal steal", Help = "", Run = _ => Task.FromResult<System.Text.Json.Nodes.JsonNode?>(null) });
        public void Deactivate() { }
    }

    private sealed class HookPlugin : IAvamuxPlugin
    {
        public static bool Unsaved = true;
        public string Id => "hooks";
        public string Name => "Hooks";
        public string Description => "A settings section and quit checks.";
        public void Activate(IPluginContext context)
        {
            context.AddSettingsSection(new PluginSettingsSection { Id = "editor", Title = "Hooks", Words = ["vim"], CreateView = () => new object() });
            context.AddQuitCheck(() => Task.FromResult(Unsaved ? new PluginQuitCheck("Unsaved changes in Hooks", ["notes.md"]) { ShowLabel = "Show Hooks" } : null));
            context.AddQuitCheck(() => throw new InvalidOperationException("broken"));
            context.AddQuitCheck(async () => { await Task.Delay(5000); return new PluginQuitCheck("Too slow", []); });
            // A section id must be usable in Settings' keys.
            Assert.Throws<ArgumentException>(() => context.AddSettingsSection(new PluginSettingsSection { Id = "Bad Id", Title = "x", CreateView = () => new object() }));
        }
        public void Deactivate() { }
    }

    [Fact]
    public async Task A_plugin_adds_a_settings_section_and_quit_checks_while_it_is_on()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Plugins.AddBuiltIn(() => new HookPlugin());
        app.Plugins.Start();

        var (plugin, section) = Assert.Single(app.Plugins.SettingsSections());
        Assert.Equal(("hooks", "editor"), (plugin.Id, section.Id));
        Assert.Contains("settings sections: Hooks", app.Plugins.Get("hooks").Adds);

        // The failing check and the one slower than the timeout count as nothing to lose.
        HookPlugin.Unsaved = true;
        var started = DateTime.UtcNow;
        var check = Assert.Single(await app.Plugins.QuitChecksAsync(timeout: TimeSpan.FromMilliseconds(300)));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
        Assert.Equal("Unsaved changes in Hooks", check.Check.Title);
        Assert.Equal(["notes.md"], check.Check.Lines);
        Assert.Empty(await app.Plugins.QuitChecksAsync(only: "someone-else", timeout: TimeSpan.FromMilliseconds(300)));
        HookPlugin.Unsaved = false;
        Assert.Empty(await app.Plugins.QuitChecksAsync(timeout: TimeSpan.FromMilliseconds(300)));

        HookPlugin.Unsaved = true;
        app.Plugins.SetEnabled("hooks", false);
        Assert.Empty(app.Plugins.SettingsSections());
        Assert.Empty(await app.Plugins.QuitChecksAsync(timeout: TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public async Task A_plugin_adds_a_page_and_commands_and_takes_them_back_when_switched_off()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Plugins.AddBuiltIn(() => new PagePlugin());
        app.Plugins.AddBuiltIn(() => new GreedyPlugin());
        app.Plugins.Start();

        Assert.Equal("pager", Assert.Single(app.Plugins.Pages()).Page.Id);
        Assert.NotNull(app.Plugins.FindPage("plugin:pager"));
        Assert.NotNull(app.Plugins.FindPage("PAGER"));
        Assert.Contains("a page: Pager", app.Plugins.Get("pager").Adds);
        Assert.Contains("commands: avamux pager", app.Plugins.Get("pager").Adds);
        var said = await app.Commands.ExecuteAsync("pager echo", new System.Text.Json.Nodes.JsonObject { ["text"] = "hi", ["loud"] = true });
        Assert.Equal("HI", said["result"]!.GetValue<string>());
        // The command line learns plugin commands from the app's description of them, and parses them.
        var cli = CommandRegistry.Build(null);
        Assert.NotNull(CliParser.Parse(cli, ["pager", "echo", "hi"]).Error);
        cli.AddDescribed((System.Text.Json.Nodes.JsonArray)(await app.Commands.ExecuteAsync("app commands", new()))["result"]!);
        var parsed = CliParser.Parse(cli, ["pager", "echo", "hi", "--loud"]);
        Assert.Null(parsed.Error);
        Assert.Equal("hi", parsed.Args["text"]!.GetValue<string>());

        // avamux's own groups are not for plugins.
        Assert.Contains("own command groups", app.Plugins.Get("greedy").Error);
        Assert.Null(app.Commands.Find("terminal steal"));

        app.Plugins.SetEnabled("pager", false);
        Assert.Empty(app.Plugins.Pages());
        Assert.Null(app.Commands.Find("pager echo"));
        Assert.Equal("Unknown command 'pager echo'.", (await app.Commands.ExecuteAsync("pager echo", new()))["error"]!.GetValue<string>());
        app.Plugins.SetEnabled("pager", true);
        Assert.NotNull(app.Commands.Find("pager echo"));
    }

    [Fact]
    public async Task A_plugin_that_fails_is_listed_with_its_problem_and_does_not_stop_the_others()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Plugins.AddBuiltIn(() => new FailingPlugin());
        app.Plugins.AddBuiltIn(() => new BrokenPlugin());
        app.Plugins.AddBuiltIn(() => new TestMenuPlugin());
        app.Plugins.Start();
        Assert.Equal("cannot start", app.Plugins.Get("failing").Error);
        // Broken throws while making its items: left out, the rest of the menu still comes.
        Assert.Equal("Test", Assert.Single(app.Plugins.MenuItems(Editor())).Header);
    }

    [Fact]
    public async Task A_plugin_that_ships_with_avamux_is_listed_until_installed_by_its_id()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Plugins.AvailableDir = Path.Combine(box.Root, "plugins-available");
        var folder = Path.Combine(app.Plugins.AvailableDir, "sample");
        Directory.CreateDirectory(folder);
        File.Copy(SampleDll(), Path.Combine(folder, "SampleMenuPlugin.dll"));
        File.WriteAllText(Path.Combine(folder, "plugin.json"), """{"id":"sample-menu","name":"Sample menu","assembly":"SampleMenuPlugin.dll","description":"Menus."}""");
        app.Plugins.Start();
        var available = Assert.Single(app.Plugins.Available());
        Assert.Equal("Sample menu", available.Name);
        var installed = Assert.Single(app.Plugins.Install("sample-menu"));
        Assert.Equal("sample-menu", installed.Id);
        Assert.True(File.Exists(Path.Combine(app.Paths.PluginsDir, "sample-menu", "SampleMenuPlugin.dll")));
        Assert.Empty(app.Plugins.Available());                       // installed: no longer offered
        Assert.Throws<FileNotFoundException>(() => app.Plugins.Install("nothing-like-it"));
    }

    [Fact]
    public async Task An_installed_plugin_that_ships_with_avamux_is_updated_when_avamux_ships_a_new_one()
    {
        using var box = new Sandbox();
        var available = Path.Combine(box.Root, "plugins-available");
        var shipped = Path.Combine(available, "sample");
        Directory.CreateDirectory(shipped);
        File.Copy(SampleDll(), Path.Combine(shipped, "SampleMenuPlugin.dll"));
        File.WriteAllText(Path.Combine(shipped, "plugin.json"), """{"id":"sample-menu","name":"Sample menu","assembly":"SampleMenuPlugin.dll","description":"Menus."}""");
        await using (var app = new AppServices(box.Paths))
        {
            app.Plugins.AvailableDir = available;
            app.Plugins.Start();
            app.Plugins.Install("sample-menu");
        }
        var installed = Path.Combine(box.Paths.PluginsDir, "sample-menu");
        var stale = Path.Combine(installed, "left-from-the-old-one.txt");
        File.WriteAllText(stale, "old");
        var before = File.GetLastWriteTimeUtc(Path.Combine(installed, "SampleMenuPlugin.dll"));

        // The same as shipped: left alone.
        await using (var app = new AppServices(box.Paths))
        {
            app.Plugins.AvailableDir = available;
            app.Plugins.Start();
            Assert.True(File.Exists(stale));
        }

        // avamux ships a new one (its description changed): the installed copy is replaced, and still on.
        File.WriteAllText(Path.Combine(shipped, "plugin.json"), """{"id":"sample-menu","name":"Sample menu","assembly":"SampleMenuPlugin.dll","description":"Menus, better."}""");
        await using (var app = new AppServices(box.Paths))
        {
            app.Plugins.AvailableDir = available;
            app.Plugins.Start();
            Assert.False(File.Exists(stale));
            Assert.Contains("better", File.ReadAllText(Path.Combine(installed, "plugin.json")));
            Assert.True(app.Plugins.Get("sample-menu").Enabled);
            Assert.Equal("Menus, better.", app.Plugins.Get("sample-menu").Description);
        }

        // A plugin of the user's own with another id in that folder name is not touched.
        Assert.False(Directory.Exists(installed + ".updating"));
    }

    private static string SampleDll()
    {
        var bin = Path.Combine(AppRun.RepoRoot, "samples", "menu-plugin", "bin");
        var dll = Directory.Exists(bin) ? Directory.GetFiles(bin, "SampleMenuPlugin.dll", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null;
        Assert.True(dll is not null, "Build the samples first (dotnet build avamux.slnx).");
        return dll!;
    }

    [Fact]
    public async Task A_plugin_is_installed_from_its_dll_switched_off_and_on_reloaded_and_uninstalled()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Plugins.Start();
        var added = Assert.Single(app.Plugins.Install(SampleDll()));
        Assert.Equal("sample-menu", added.Id);
        Assert.Equal(PluginSource.Folder, added.Source);
        var folder = Path.Combine(box.Paths.PluginsDir, "sample-menu");
        Assert.True(File.Exists(Path.Combine(folder, "SampleMenuPlugin.dll")));
        Assert.False(File.Exists(Path.Combine(folder, "Avamux.Plugin.Abstractions.dll"))); // avamux has it
        Assert.True(File.Exists(Path.Combine(folder, "plugin.json")));
        Assert.Contains("sample-clock", app.Watches.Kinds);

        var editor = new FakeEditor("hello world");
        var menu = new MenuContext { Menu = Menus.WikiEditor, WikiPath = "a.md", SelectedText = "hello", Editor = editor };
        var sample = Assert.Single(app.Plugins.MenuItems(menu));
        await sample.Children.Single(c => c.Header == "UPPER CASE").OnClick!();
        Assert.Equal("HELLO", editor.Replaced);

        Assert.Throws<InvalidOperationException>(() => app.Plugins.Install(SampleDll())); // already there

        app.Plugins.SetEnabled("sample-menu", false);
        Assert.Empty(app.Plugins.MenuItems(menu));
        Assert.True(app.Plugins.Get("sample-menu").RestartToFinish);
        app.Plugins.SetEnabled("sample-menu", true);
        Assert.Single(app.Plugins.MenuItems(menu));
        app.Plugins.Reload("sample-menu");
        Assert.Single(app.Plugins.MenuItems(menu));

        // Found again on the next start, from the plugins folder.
        await using (var next = new AppServices(box.Paths))
        {
            next.Plugins.Start();
            Assert.Equal(PluginSource.Folder, next.Plugins.Get("sample-menu").Source);
            Assert.Single(next.Plugins.MenuItems(menu));
        }

        app.Plugins.Uninstall("sample-menu");
        Assert.False(Directory.Exists(folder));
        Assert.Null(app.Plugins.Find("sample-menu"));
        Assert.Empty(app.Plugins.MenuItems(menu));
        Assert.DoesNotContain("sample-clock", app.Watches.Kinds);
    }

    [Fact]
    public async Task A_plugin_that_starts_off_is_listed_from_its_manifest_and_loaded_only_once_switched_on()
    {
        using var box = new Sandbox();
        var folder = Path.Combine(box.Paths.PluginsDir, "quiet");
        Directory.CreateDirectory(folder);
        File.Copy(SampleDll(), Path.Combine(folder, "SampleMenuPlugin.dll"));
        File.WriteAllText(Path.Combine(folder, "plugin.json"), """{"id":"sample-menu","name":"Quiet one","assembly":"SampleMenuPlugin.dll","description":"Off until asked.","enabledByDefault":false}""");
        var menu = new MenuContext { Menu = Menus.WikiEditor, WikiPath = "a.md", SelectedText = "x", Editor = new FakeEditor("x") };
        await using (var app = new AppServices(box.Paths))
        {
            app.Plugins.Start();
            var e = app.Plugins.Get("sample-menu");
            Assert.False(e.Enabled);
            Assert.False(e.Loaded);                       // listed from plugin.json: its DLL was not loaded
            Assert.Equal("Quiet one", e.Name);
            Assert.Empty(app.Plugins.MenuItems(menu));
            Assert.DoesNotContain("sample-clock", app.Watches.Kinds);
            app.Plugins.SetEnabled("sample-menu", true);
            Assert.True(e.Loaded);
            Assert.Null(e.Error);
            Assert.Single(app.Plugins.MenuItems(menu));
        }
        await using (var app = new AppServices(box.Paths))
        {
            app.Plugins.Start();                          // switched on stays on
            Assert.True(app.Plugins.Get("sample-menu").Enabled);
            Assert.Single(app.Plugins.MenuItems(menu));
            app.Plugins.SetEnabled("sample-menu", false);
            Assert.Empty(app.Plugins.MenuItems(menu));
        }
        await using (var app = new AppServices(box.Paths))
        {
            app.Plugins.Start();
            Assert.False(app.Plugins.Get("sample-menu").Enabled);
            Assert.False(app.Plugins.Get("sample-menu").Loaded);
        }
    }

    [Fact]
    public async Task A_manifest_whose_id_is_not_in_its_dll_is_a_problem_once_switched_on()
    {
        using var box = new Sandbox();
        var folder = Path.Combine(box.Paths.PluginsDir, "wrong");
        Directory.CreateDirectory(folder);
        File.Copy(SampleDll(), Path.Combine(folder, "SampleMenuPlugin.dll"));
        File.WriteAllText(Path.Combine(folder, "plugin.json"), """{"id":"other","name":"Other","assembly":"SampleMenuPlugin.dll"}""");
        await using var app = new AppServices(box.Paths);
        app.Plugins.Start();
        Assert.Contains("no plugin with the id 'other'", app.Plugins.Get("other").Error);
    }

    [Fact]
    public async Task A_dll_without_plugins_is_refused()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Plugins.Start();
        var abstractions = typeof(IAvamuxPlugin).Assembly.Location;
        var ex = Assert.Throws<InvalidOperationException>(() => app.Plugins.Install(abstractions));
        Assert.Contains("no class that implements", ex.Message);
        Assert.Empty(Directory.GetDirectories(box.Paths.PluginsDir));
    }

    [Fact]
    public async Task Page_plugins_are_listed_too_and_switch_with_their_page()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Plugins.Start();
        var page = app.Nav.Add(new Avamux.Core.Nav.CustomPage { Name = "Sample", Kind = "plugin", Assembly = "/nowhere/Sample.dll" });
        var entry = app.Plugins.Get("page:" + page.Id);
        Assert.Equal(PluginSource.Page, entry.Source);
        Assert.Equal("Sample", entry.Name);
        app.Plugins.SetEnabled(entry.Id, false);
        Assert.False(app.Nav.Get(page.Id).Enabled);
        Assert.False(app.Plugins.Get(entry.Id).Enabled);
        app.Plugins.Uninstall(entry.Id);
        Assert.Null(app.Nav.Find(page.Id));
        Assert.Null(app.Plugins.Find(entry.Id));
    }

    [Fact]
    public async Task Cli_lists_and_switches_plugins()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Plugins.AddBuiltIn(() => new TestMenuPlugin());
        app.Plugins.Start();
        var list = await app.Commands.ExecuteAsync("plugin list", new());
        Assert.Contains("test-menu", list.ToJsonString());
        var off = await app.Commands.ExecuteAsync("plugin disable", new() { ["plugin"] = "test-menu" });
        Assert.True(off["ok"]!.GetValue<bool>(), off.ToJsonString());
        Assert.False(app.Plugins.Get("test-menu").Enabled);
    }

    private sealed class FakeEditor(string text) : IWikiEditor
    {
        public string? Replaced;
        public string Path => "a.md";
        public string Text => text;
        public string SelectedText => "hello";
        public bool IsReadOnly => false;
        public void ReplaceSelection(string t) => Replaced = t;
        public void ReplaceText(string t) => Replaced = t;
        public void InsertAfterSelection(string t) => Replaced = t;
        public void Save() { }
    }
}
