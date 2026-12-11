using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avamux.Core.Wiki;
using Avamux.Views;
using AvaloniaEdit.Editing;

namespace Avamux.UiTests;

/// <summary>Feedback round 5: the wiki explorer follows pages opened from elsewhere, and Enter in it goes on to the editor.</summary>
public sealed class WikiExplorerFollowTests
{
    private static TreeView Tree(WikiHarness h) => h.Page.GetVisualDescendants().OfType<TreeView>().First();

    private static void Pages(WikiHarness h)
    {
        h.Wiki.Write("Home", "# Home\n");
        Directory.CreateDirectory(h.Full("Notes"));
        File.WriteAllText(h.Full("Notes/Deep.md"), "# Deep\n");
        File.WriteAllText(h.Full("Notes/Other.md"), "# Other\n");
    }

    [AvaloniaFact]
    public void A_page_opened_from_elsewhere_is_selected_in_the_explorer()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        h.Page.Open("Notes/Deep.md");
        h.Settle();
        Assert.Equal("Notes/Deep.md", ((Tree(h).SelectedItem as TreeViewItem)?.Tag as WikiNode)?.Path);
    }

    [AvaloniaFact]
    public void A_page_in_a_closed_folder_opens_the_folder_to_show_it()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        var notes = Tree(h).Items.OfType<TreeViewItem>().First(i => (i.Tag as WikiNode)?.Path == "Notes");
        notes.IsExpanded = false;
        h.Settle();
        h.Page.Open("Notes/Deep.md");
        h.Settle();
        var selected = Tree(h).SelectedItem as TreeViewItem;
        Assert.Equal("Notes/Deep.md", (selected?.Tag as WikiNode)?.Path);
        Assert.True(Tree(h).Items.OfType<TreeViewItem>().First(i => (i.Tag as WikiNode)?.Path == "Notes").IsExpanded);
    }

    [AvaloniaFact]
    public void Enter_on_a_page_in_the_explorer_opens_it_and_the_editor_takes_the_keyboard()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        AppKeys.Install();
        var tree = Tree(h);
        var home = tree.GetVisualDescendants().OfType<TreeViewItem>().First(i => (i.Tag as WikiNode)?.Path == "Home.md");
        Assert.True(home.IsSelected);
        home.Focus(NavigationMethod.Directional);
        h.Settle();
        // Arrows move through the tree without opening anything.
        for (var i = 0; i < 6 && ((tree.SelectedItem as TreeViewItem)?.Tag as WikiNode)?.Path != "Notes/Other.md"; i++)
        {
            h.Window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
            h.Settle();
        }
        Assert.Equal("Notes/Other.md", ((tree.SelectedItem as TreeViewItem)?.Tag as WikiNode)?.Path);
        Assert.Equal("Home.md", h.Page.CurrentPath);
        Assert.IsType<TreeViewItem>(h.Window.FocusManager?.GetFocusedElement());
        h.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        h.Settle(minMs: 100);
        Assert.Equal("Notes/Other.md", h.Page.CurrentPath);
        Assert.IsType<TextArea>(h.Window.FocusManager?.GetFocusedElement());
        h.Window.KeyTextInput("x");
        h.Settle();
        Assert.Contains("x", h.Text);
        Assert.Contains("# Other", h.Text);
    }
}

/// <summary>Feedback round 5: an × that empties text boxes.</summary>
public sealed class TextBoxClearTests
{
    [AvaloniaFact]
    public void A_one_line_box_with_text_gets_an_x_that_empties_it_and_keeps_the_keyboard()
    {
        TextBoxClear.Install();
        var box = new TextBox { Text = "" };
        var many = new TextBox { AcceptsReturn = true, Text = "a\nb" };
        var locked = new TextBox { IsReadOnly = true, Text = "x" };
        var secret = new TextBox { PasswordChar = '•', Text = "x" };
        var opted = new TextBox { Classes = { "noclear" }, Text = "x" };
        var w = new Window { Width = 400, Height = 300, Content = new StackPanel { Children = { box, many, locked, secret, opted } } };
        w.Show();
        try
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var x = Assert.IsType<Button>(box.InnerRightContent);
            Assert.False(x.IsVisible); // nothing to clear yet
            box.Text = "hello";
            Assert.True(x.IsVisible);
            Assert.False(x.Focusable); // Tab does not stop on it
            x.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("", box.Text ?? "");
            Assert.False(x.IsVisible);
            Assert.Same(box, w.FocusManager?.GetFocusedElement());
            foreach (var other in new[] { many, locked, secret, opted }) Assert.Null(other.InnerRightContent);
        }
        finally { w.Close(); }
    }
}

/// <summary>Feedback round 5: Space searches from any level of the which-key panel; / filters the level shown.</summary>
public sealed class WhichKeySearchTests
{
    private static (WikiHarness H, WikiWindow Window) Over()
    {
        var h = new WikiHarness(w => { w.Wiki.Write("Home", "# Home\n"); w.Wiki.Write("Ideas", "# Ideas\n"); }, open: "Home.md");
        var window = new WikiWindow("Home.md");
        window.Show();
        h.Settle();
        return (h, window);
    }

    private static WhichKeyWindow Panel(WikiHarness h, WikiWindow window)
    {
        var panel = new WhichKeyWindow(new CommandContext(window));
        panel.ShowOver(window);
        h.Settle();
        return panel;
    }

    private static void Close(WikiHarness h, WikiWindow window)
    {
        if (CommandPalette.Current is { } open) open.Close();
        foreach (var w in WikiWindow.All.ToList()) w.Close();
        h.Dispose();
    }

    [AvaloniaFact]
    public void Space_in_a_group_opens_the_palette_search()
    {
        var (h, window) = Over();
        try
        {
            var panel = Panel(h, window);
            panel.Press("w");
            panel.Press("g");
            h.Settle();
            Assert.Equal("w g", panel.Path);
            panel.Press("space");
            h.Settle(minMs: 450);
            Assert.False(panel.IsVisible);
            Assert.IsType<CommandPaletteWindow>(CommandPalette.Current);
        }
        finally { Close(h, window); }
    }

    [AvaloniaFact]
    public void Slash_filters_the_commands_under_the_level_shown_and_Enter_runs_one()
    {
        var (h, window) = Over();
        try
        {
            var panel = Panel(h, window);
            panel.Press("w");
            panel.Press("/");
            h.Settle();
            Assert.True(panel.Filtering);
            // Only the wiki's commands, with their keys from here.
            Assert.All(panel.Filtered, c => Assert.StartsWith("wiki.", c.Command.Id));
            Assert.Contains(panel.Filtered, c => c.Keys == "g c" && c.Command.Id == "wiki.git.commit");
            foreach (var ch in "split rig") panel.Press(ch == ' ' ? "space" : ch.ToString());
            h.Settle();
            Assert.Equal("wiki.split.right", panel.Filtered[0].Command.Id);
            Assert.Equal("v", panel.Entries[0].Key);
            // Backspace erases, then leaves the filter.
            panel.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
            h.Settle();
            Assert.True(panel.Filtering);
            Assert.Equal(1, window.Page.GroupCount);
            panel.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            h.Settle(minMs: 450);
            Assert.False(panel.IsVisible);
            Assert.Equal(2, window.Page.GroupCount); // split right ran in the window it was asked from
        }
        finally { Close(h, window); }
    }

    [AvaloniaFact]
    public void Left_and_Right_move_between_columns_while_filtering()
    {
        var (h, window) = Over();
        try
        {
            window.Width = 1400;
            var panel = Panel(h, window);
            panel.Press("w");
            panel.Press("/");
            h.Settle();
            var count = Math.Min(panel.Filtered.Count, 36);
            Assert.True(count > 8, $"only {count} entries");
            Assert.Equal(0, panel.Chosen);
            panel.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            h.Settle();
            var rows = panel.Chosen;
            Assert.True(rows > 0 && rows < count, $"Right went to {rows}");
            panel.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
            panel.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
            h.Settle();
            Assert.Equal(1, panel.Chosen); // same row, one column back
            panel.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
            h.Settle();
            var last = (count - 1) / rows * rows; // round to the last column, same row (or its last entry)
            Assert.Equal(Math.Min(last + 1, count - 1), panel.Chosen);
            panel.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            h.Settle(minMs: 450);
            Assert.False(panel.IsVisible);
        }
        finally { Close(h, window); }
    }
}

/// <summary>Feedback round 5: moving between wiki splits, across windows too.</summary>
public sealed class WikiSplitCycleTests
{
    [AvaloniaFact]
    public void Next_split_goes_round_every_split_of_every_wiki_window()
    {
        using var h = new WikiHarness(w => { w.Wiki.Write("Home", "# Home\n"); w.Wiki.Write("Ideas", "# Ideas\n"); w.Wiki.Write("Far", "# Far\n"); }, open: "Home.md");
        var window = new WikiWindow("Far.md");
        window.Show();
        try
        {
            h.Page.SplitActive(down: false);
            h.Settle();
            var groups = h.Page.AllGroups();
            Assert.Equal(3, groups.Count); // two splits here, one in the window
            Assert.Same(window.Page, groups[2].Page);
            var start = groups.FindIndex(g => ReferenceEquals(g.Page, h.Page) && h.Page.IsActive(g.Group));
            Assert.True(start >= 0);
            var at = h.Page;
            for (var i = 1; i <= 3; i++)
            {
                Assert.True(at.CycleSplit(1));
                h.Settle();
                var expected = groups[(start + i) % groups.Count];
                at = WikiPage.LastUsed!;
                Assert.Same(expected.Page, at);
                Assert.True(at.IsActive(expected.Group));
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void With_one_split_there_is_nowhere_to_go()
    {
        using var h = new WikiHarness(w => w.Wiki.Write("Home", "# Home\n"), open: "Home.md");
        Assert.False(h.Page.CycleSplit(1));
    }
}

/// <summary>Feedback round 5: code opens in Edit mode, without changing the mode markdown opens in.</summary>
public sealed class CodeOpensInEditTests
{
    [AvaloniaFact]
    public void A_code_file_opens_in_Edit_and_markdown_keeps_the_chosen_mode()
    {
        using var h = new WikiHarness(w => { w.Wiki.Write("Home", "# Home\n"); File.WriteAllText(w.Full("tool.py"), "print('hi')\n"); }, open: "Home.md");
        var view = h.Page.GetVisualDescendants().OfType<WikiView>().First();
        view.SetMode(1);
        Assert.Equal(1, view.Mode);
        h.Page.Open("tool.py");
        h.Settle();
        Assert.Equal(0, view.Mode);
        view.SetMode(2); // a choice made for the code file is for it alone
        Assert.Equal(2, view.Mode);
        h.Page.Open("Home.md");
        h.Settle();
        Assert.Equal(1, view.Mode);
        Assert.Equal("split", h.Services.Ui.Data.WikiMode);
    }
}

/// <summary>Feedback round 5: Settings in sections.</summary>
public sealed class SettingsSectionTests
{
    private static bool Shown(SettingsPage page, string title) =>
        page.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == title && t.Classes.Contains("h2") && t.IsEffectivelyVisible);

    [AvaloniaFact]
    public void A_section_shows_only_its_settings_and_a_search_looks_through_all_of_them()
    {
        using var h = new WikiHarness(w => w.Wiki.Write("Home", "# Home\n"), open: "Home.md");
        var page = new SettingsPage();
        h.Window.Content = page;
        h.Settle(minMs: 200);
        Assert.Equal("all", page.Section);
        Assert.True(Shown(page, "Terminals") && Shown(page, "Wiki"));

        page.ShowSection("terminal");
        h.Settle(minMs: 200);
        Assert.True(Shown(page, "Terminals"));
        Assert.False(Shown(page, "Wiki"));
        Assert.False(Shown(page, "Hotkeys"));
        Assert.Equal("terminal", h.Services.Ui.Data.SettingsSection);

        page.Find("save automatically");
        h.Settle(minMs: 400);
        Assert.True(Shown(page, "Wiki")); // found in another section

        page.Find("");
        h.Settle(minMs: 400);
        Assert.False(Shown(page, "Wiki"));

        page.Reveal("wiki.autoSave"); // from Search: its section comes up
        h.Settle(minMs: 200);
        Assert.Equal("wiki", page.Section);
        Assert.True(Shown(page, "Wiki"));
        Assert.False(Shown(page, "Terminals"));
    }
}

/// <summary>Feedback round 5: Enter on a Search result opens it, and the wiki's explorer shows it.</summary>
public sealed class SearchEnterTests
{
    [AvaloniaFact]
    public void Enter_on_a_result_the_keyboard_reached_opens_it()
    {
        using var h = new WikiHarness(w => { w.Wiki.Write("Home", "# Home\n"); w.Wiki.Write("Notes/Zebra facts", "# Zebras\n\nStripes.\n"); }, open: "Home.md");
        var main = new MainWindow();
        main.Show();
        main.Activate();
        h.Settle();
        try
        {
            main.Navigate("search");
            var search = main.Page<SearchPage>("search")!;
            search.Run("Stripes");
            h.Settle(minMs: 600);
            var hit = search.GetVisualDescendants().OfType<ListBoxItem>().First(i => i.Tag is Avamux.Core.Search.SearchHit { Source: "wiki" });
            hit.Focus(NavigationMethod.Tab); // focused, not selected
            h.Settle();
            main.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            h.Settle(minMs: 200);
            Assert.Equal("wiki", main.CurrentPage);
            var wiki = main.Page<WikiPage>("wiki")!;
            Assert.Equal("Notes/Zebra facts.md", wiki.CurrentPath);
            var tree = wiki.GetVisualDescendants().OfType<TreeView>().First();
            Assert.Equal("Notes/Zebra facts.md", ((tree.SelectedItem as TreeViewItem)?.Tag as WikiNode)?.Path);
        }
        finally { main.Close(); }
    }
}
