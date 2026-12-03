using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avamux.Views;

namespace Avamux.UiTests;

/// <summary>
/// The which-key panel, over a wiki window: keys one after another go into groups and run commands; Backspace goes
/// back up; Esc closes; repeatable commands keep the panel on their group; choices are made with 1–9 or by typing.
/// </summary>
public sealed class WhichKeyTests
{
    private static void Pages(WikiHarness w)
    {
        w.Wiki.Write("Home", "# Home\n\nStart here.\n");
        w.Wiki.Write("Notes/Todo", "# Todo\n\n- milk\n");
        w.Wiki.Write("Ideas", "# Ideas\n");
        w.Services.Config.Set("ui.whichKeyDelayMs", System.Text.Json.Nodes.JsonValue.Create(250));
    }

    private sealed class Over : IDisposable
    {
        public WikiHarness H { get; }
        public WikiWindow Window { get; }

        public Over(Action<WikiHarness>? prepare = null)
        {
            H = new WikiHarness(w => { Pages(w); prepare?.Invoke(w); }, open: "Home.md");
            Window = new WikiWindow("Home.md");
            Window.Show();
            H.Settle();
        }

        public WhichKeyWindow Open()
        {
            var panel = new WhichKeyWindow(new CommandContext(Window));
            panel.ShowOver(Window);
            H.Settle();
            return panel;
        }

        public void Type(WhichKeyWindow panel, string keys)
        {
            foreach (var k in keys.Split(' ')) panel.Press(k);
            H.Settle();
        }

        public void Dispose()
        {
            if (Window.IsVisible) Window.Close();
            foreach (var w in WikiWindow.All.ToList()) w.Close();
            H.Dispose();
        }
    }

    [AvaloniaFact]
    public void Keys_one_after_another_open_groups_and_run_the_command_at_the_end()
    {
        using var o = new Over();
        var panel = o.Open();
        // The top: topics as groups, and "." for the page in front (the wiki, here).
        Assert.Contains(panel.Entries, e => e.Key == "w" && e.Title == "+Wiki");
        Assert.Contains(panel.Entries, e => e.Key == "t" && e.Title == "+Terminals");
        Assert.Contains(panel.Entries, e => e.Key == "space");
        Assert.Contains(panel.Entries, e => e.Key == "." && e.Title.Contains("Wiki"));
        // It waits a moment before showing itself; keys work all the same.
        Assert.False(panel.Revealed);

        o.Type(panel, "w");
        Assert.Equal("w", panel.Path);
        Assert.Contains(panel.Entries, e => e.Key == "v" && e.Title == "Split Right");
        Assert.Contains(panel.Entries, e => e.Key == "g" && e.Title == "+Wiki git");
        o.Type(panel, "g");
        Assert.Equal("w g", panel.Path);
        Assert.Contains(panel.Entries, e => e.Key == "c" && e.Title.StartsWith("Commit"));
        // Backspace goes back up.
        panel.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
        o.H.Settle();
        Assert.Equal("w", panel.Path);

        o.Type(panel, "v");
        Assert.False(panel.IsVisible);
        Assert.Equal(2, o.Window.Page.Groups().Count());
        Assert.Equal("Home.md", o.Window.Page.CurrentPath);
    }

    [AvaloniaFact]
    public void A_key_that_does_nothing_shakes_and_Esc_closes()
    {
        using var o = new Over();
        var panel = o.Open();
        o.Type(panel, "w Z");
        Assert.True(panel.IsVisible);
        Assert.Equal("w", panel.Path);
        Assert.True(panel.Revealed); // a shake shows it at once, with why
        panel.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        o.H.Settle();
        Assert.False(panel.IsVisible);
        Assert.Single(o.Window.Page.Groups());
    }

    [AvaloniaFact]
    public void The_dot_opens_the_actions_of_the_page_in_front()
    {
        using var o = new Over();
        var panel = o.Open();
        o.Type(panel, ".");
        Assert.Equal("w", panel.Path);
        o.Type(panel, "s");
        Assert.Equal(2, o.Window.Page.Groups().Count());
        Assert.True(o.Window.Page.Groups().Last().Selected is not null);
    }

    [AvaloniaFact]
    public void Next_and_previous_keep_the_panel_open_to_press_again()
    {
        using var o = new Over();
        o.Window.Page.OpenIn("Ideas.md", WikiPlace.NewTab);
        o.Window.Page.OpenIn("Notes/Todo.md", WikiPlace.NewTab);
        o.H.Settle();
        Assert.Equal("Notes/Todo.md", o.Window.Page.CurrentPath);
        var panel = o.Open();
        o.Type(panel, "w ]");
        Assert.True(panel.IsVisible);
        Assert.True(panel.Repeating);
        Assert.Equal("Home.md", o.Window.Page.CurrentPath);
        o.Type(panel, "]");
        Assert.Equal("Ideas.md", o.Window.Page.CurrentPath);
        o.Type(panel, "[");
        Assert.Equal("Home.md", o.Window.Page.CurrentPath);
        // Any other key ends it (and does nothing else).
        o.Type(panel, "q");
        Assert.False(panel.IsVisible);
        Assert.Equal("Home.md", o.Window.Page.CurrentPath);
    }

    [AvaloniaFact]
    public void A_command_that_needs_a_choice_lists_them_and_takes_a_number_or_what_is_typed()
    {
        using var o = new Over();
        var panel = o.Open();
        o.Type(panel, "w f");
        Assert.True(panel.Picking);
        Assert.Equal(["Home.md", "Ideas.md", "Notes/Todo.md"], panel.Choices.Select(c => c.Title).Order());
        var second = panel.Choices[1].Title;
        Assert.Equal("2", panel.Entries[1].Key);
        o.Type(panel, "2");
        Assert.False(panel.IsVisible);
        Assert.Equal(second, o.Window.Page.CurrentPath);

        // Typing narrows the choices (digits too, once something is typed); Enter takes the first.
        var again = o.Open();
        o.Type(again, "w F t o d");
        Assert.Equal("Notes/Todo.md", Assert.Single(again.Choices).Title);
        again.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        o.H.Settle();
        Assert.False(again.IsVisible);
        Assert.Equal("Notes/Todo.md", o.Window.Page.CurrentPath);
        Assert.Equal(2, o.Window.Page.Groups().Single().Tabs.Count); // in a new tab

        // Backspace while choosing: first what was typed, then back to the group.
        var third = o.Open();
        o.Type(third, "w f x");
        Assert.Empty(third.Choices);
        third.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
        third.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
        o.H.Settle();
        Assert.False(third.Picking);
        Assert.Equal("w", third.Path);
        third.Close();
    }

    [AvaloniaFact]
    public void Letters_typed_on_the_keyboard_count_with_their_case()
    {
        using var o = new Over();
        var panel = o.Open();
        panel.KeyTextInput("w");
        panel.KeyTextInput("T"); // New Tab (lower case t is Today's note)
        o.H.Settle();
        Assert.False(panel.IsVisible);
        Assert.Equal(2, o.Window.Page.Groups().Single().Tabs.Count);
    }

    [AvaloniaFact]
    public void The_key_file_moves_and_removes_keys()
    {
        using var o = new Over(w => File.WriteAllText(Path.Combine(w.Services.Paths.HomeDir, "avamux.keys.json"),
            """{ "sequences": { "w V": "wiki.split.right", "w v": null, "w s": null }, "groups": { "w": "Notes" } }"""));
        o.H.Services.Keys.Reload();
        var panel = o.Open();
        Assert.Contains(panel.Entries, e => e.Key == "w" && e.Title == "+Notes");
        o.Type(panel, "w");
        Assert.DoesNotContain(panel.Entries, e => e.Key == "v");
        Assert.DoesNotContain(panel.Entries, e => e.Key == "s");
        Assert.Contains(panel.Entries, e => e.Key == "V" && e.Title == "Split Right");
        o.Type(panel, "V");
        Assert.Equal(2, o.Window.Page.Groups().Count());
    }

    [AvaloniaFact]
    public void The_palette_finds_commands_by_their_keys_and_other_words_and_shows_choices_in_its_list()
    {
        var ran = new List<string>();
        var owner = new Window { Width = 900, Height = 600 };
        owner.Show();
        try
        {
            var commands = new List<PaletteCommand>
            {
                new("Split Right", "Wiki", null, () => ran.Add("split")) { Keys = "w v", Words = ["vertical"] },
                new("Split Down", "Wiki", null, () => ran.Add("down")) { Keys = "w s" },
                new("New Terminal from Profile…", "Terminals", null, () => ran.Add("never")) { Keys = "t p", Pick = () => [new("bash", "", null, () => ran.Add("bash")), new("fish", "", null, () => ran.Add("fish"))] },
            };
            var palette = new CommandPaletteWindow(commands, owner, null);
            palette.ShowOver(owner);
            palette.Filter.Text = "wv"; Dispatcher.UIThread.RunJobs();
            Assert.Equal("Split Right", palette.Selected!.Title);
            palette.Filter.Text = "vertical"; Dispatcher.UIThread.RunJobs();
            Assert.Equal("Split Right", Assert.Single(palette.Shown).Title);
            palette.Filter.Text = "profile"; Dispatcher.UIThread.RunJobs();
            palette.Run(palette.Selected!);
            Dispatcher.UIThread.RunJobs();
            Assert.True(palette.IsVisible);
            Assert.NotNull(palette.Picking);
            Assert.Equal(["bash", "fish"], palette.Shown.Select(c => c.Title));
            palette.Filter.Text = "fi"; Dispatcher.UIThread.RunJobs();
            palette.Run(palette.Selected!);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(["fish"], ran);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public void The_panel_shows_each_key_and_what_it_does()
    {
        using var o = new Over(w => w.Services.Config.Set("ui.whichKeyDelayMs", System.Text.Json.Nodes.JsonValue.Create(0)));
        var panel = o.Open();
        Assert.True(panel.Revealed);
        var top = panel.CaptureRenderedFrame();
        Assert.NotNull(top);
        o.Type(panel, "w");
        var wiki = panel.CaptureRenderedFrame()!;
        o.Type(panel, "f");
        var pick = panel.CaptureRenderedFrame()!;
        if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { } dir)
        {
            top!.Save(Path.Combine(dir, "which-key-top.png"));
            wiki.Save(Path.Combine(dir, "which-key-wiki.png"));
            pick.Save(Path.Combine(dir, "which-key-pick.png"));
        }
        panel.Close();
    }
}

/// <summary>A plugin with actions for the palette and which-key.</summary>
public sealed class TestActionsPlugin : Avamux.Plugins.IAvamuxPlugin
{
    public static List<string> Ran { get; } = [];
    public string Id => "test-actions";
    public string Name => "Test actions";
    public string Description => "Adds actions.";
    public void Activate(Avamux.Plugins.IPluginContext context)
    {
        context.AddAction(new Avamux.Plugins.PluginAction { Id = "hello", Title = "Say Hello", Keys = "z h", Run = () => { Ran.Add("hello"); return Task.CompletedTask; } });
        // Wants a key avamux has: gets a free one beside it.
        context.AddAction(new Avamux.Plugins.PluginAction { Id = "split", Title = "Quack", Keys = "w v", Run = () => { Ran.Add("quack"); return Task.CompletedTask; } });
    }
    public void Deactivate() { }
}

public sealed class WhichKeyMapTests
{
    [AvaloniaFact]
    public void Every_built_in_key_finds_its_place_and_each_page_group_exists()
    {
        using var h = new WikiHarness(w => w.Wiki.Write("Home", "# Home\n"), open: "Home.md");
        var all = CommandCatalog.All();
        var map = CommandCatalog.Map(all);
        Assert.Empty(map.Conflicts);
        Assert.Equal(all.Count(c => c.Keys is not null), map.PathsOf.Count);
        // The page groups "." opens are groups of the map, with names.
        foreach (var (page, path) in CommandCatalog.PageGroups)
        {
            var node = map.Root.Walk(path.Split(' '));
            Assert.True(node is { IsGroup: true }, $"{page}: {path}");
            Assert.False(string.IsNullOrEmpty(node!.Name), path);
        }
        // Every group the built-in keys make has a name.
        void Named(Avamux.Core.Keys.KeyNode n)
        {
            foreach (var child in n.Children.Values.Where(c => c.IsGroup))
            {
                Assert.False(string.IsNullOrEmpty(child.Name), $"group \"{child.Path}\" has no name");
                Named(child);
            }
        }
        Named(map.Root);
        // Ids are unique.
        Assert.Equal(all.Count, all.Select(c => c.Id).Distinct().Count());
    }

    [AvaloniaFact]
    public void A_plugins_actions_take_the_keys_they_ask_for_when_free_and_run_from_the_panel()
    {
        using var h = new WikiHarness(w => w.Wiki.Write("Home", "# Home\n"), open: "Home.md");
        TestActionsPlugin.Ran.Clear();
        h.Services.Plugins.AddBuiltIn(() => new TestActionsPlugin());
        h.Services.Plugins.Start();
        var map = CommandCatalog.Map();
        Assert.Equal("z h", map.PathOf("plugin.test-actions.hello"));
        var quack = map.PathOf("plugin.test-actions.split");
        Assert.NotNull(quack);
        Assert.NotEqual("w v", quack);
        Assert.StartsWith("w ", quack);
        Assert.Equal("wiki.split.right", map.Root.Walk(["w", "v"])!.CommandId);

        var window = new WikiWindow("Home.md");
        window.Show();
        try
        {
            var panel = new WhichKeyWindow(new CommandContext(window));
            panel.ShowOver(window);
            h.Settle();
            panel.Press("z");
            panel.Press("h");
            h.Settle(minMs: 50);
            Assert.Equal(["hello"], TestActionsPlugin.Ran);
            // Switched off, its actions go.
            h.Services.Plugins.SetEnabled("test-actions", false);
            Assert.Null(CommandCatalog.Map().PathOf("plugin.test-actions.hello"));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void An_action_that_cannot_run_here_says_why_and_the_window_actions_work_on_their_window()
    {
        using var h = new WikiHarness(w => w.Wiki.Write("Home", "# Home\n"), open: "Home.md");
        var window = new WikiWindow("Home.md");
        window.Show();
        h.Settle();
        var panel = new WhichKeyWindow(new CommandContext(window));
        panel.ShowOver(window);
        h.Settle();
        panel.Press("B");
        Assert.Contains(panel.Entries, e => e.Key == "r" && e.Title == "Reload");
        panel.Press("r"); // no browser pane here
        h.Settle();
        Assert.True(panel.IsVisible);
        Assert.True(panel.Revealed);
        panel.Close();

        var again = new WhichKeyWindow(new CommandContext(window));
        again.ShowOver(window);
        h.Settle();
        again.Press("o");
        again.Press("w");
        h.Settle(minMs: 50);
        Assert.False(window.IsVisible);
    }
}
