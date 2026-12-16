using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avamux.Views;
using AvaloniaEdit;

namespace Avamux.UiTests;

/// <summary>Feedback round 6: a wiki window closing gives its tabs to an empty main wiki.</summary>
public sealed class WikiWindowHandBackTests
{
    private static void Pages(WikiHarness w)
    {
        w.Wiki.Write("Home", "# Home\n");
        w.Wiki.Write("Ideas", "# Ideas\n");
        w.Wiki.Write("Far", "# Far\n");
    }

    /// <summary>Runs queued work for a while (the harness's own Settle wants an editor, and the main wiki may have none).</summary>
    private static void Pump(WikiHarness h, int ms = 150)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        do { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); h.Window.UpdateLayout(); Thread.Sleep(15); } while (watch.ElapsedMilliseconds < ms);
    }

    private static List<string?> Tabs(WikiPage page) => page.Groups().SelectMany(g => g.Tabs).Select(t => t.Path).ToList();

    [AvaloniaFact]
    public void Closing_a_wiki_window_opens_its_tabs_in_the_main_wiki_when_that_has_none()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        h.Page.CloseTab();
        Pump(h);
        Assert.Empty(Tabs(h.Page));
        var window = WikiWindow.Show("Ideas.md");
        try
        {
            Pump(h);
            window.Page.OpenIn("Far.md", WikiPlace.NewTab);
            window.Page.StepTab(-1); // Ideas in front again
            Pump(h);
            Assert.Equal("Ideas.md", window.Page.CurrentPath);
            // An edit not saved yet goes along.
            var editor = window.Page.GetVisualDescendants().OfType<TextEditor>().First(e => e.IsEffectivelyVisible);
            editor.Document.Insert(editor.Document.TextLength, "Unsaved line\n");
            window.Page.FocusActive();
            Pump(h);
            Assert.Same(window.Page, WikiPage.LastUsed);
        }
        finally { window.Close(); }
        Pump(h);
        Assert.Equal(["Ideas.md", "Far.md"], Tabs(h.Page));
        Assert.Equal("Ideas.md", h.Page.CurrentPath);
        Assert.Contains("Unsaved line", h.Page.GetVisualDescendants().OfType<TextEditor>().First(e => e.IsEffectivelyVisible).Text);
        // Today's note now opens in the main wiki: the window is gone, and the wiki its tabs went to was used last.
        Assert.Same(h.Page, WikiPage.LastUsed);
        // One tab left, as the harness expects when it deletes the wiki (else the files going closes tabs after it).
        h.Page.CloseTab();
        Pump(h);
    }

    [AvaloniaFact]
    public void A_main_wiki_with_a_tab_open_keeps_to_itself()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        var window = WikiWindow.Show("Ideas.md");
        h.Settle();
        window.Close();
        h.Settle();
        Assert.Equal(["Home.md"], Tabs(h.Page));
    }

    [AvaloniaFact]
    public void Moving_a_tab_back_to_the_main_wiki_makes_it_the_wiki_used_last()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        var window = WikiWindow.Show("Ideas.md");
        try
        {
            h.Settle();
            window.Page.OpenIn("Far.md", WikiPlace.NewTab);
            window.Page.FocusActive();
            h.Settle();
            Assert.Same(window.Page, WikiPage.LastUsed);
            var group = window.Page.Groups().First();
            window.Page.MoveTabOut(group, group.Selected!, h.Page);
            h.Settle();
            Assert.True(window.IsVisible); // Ideas is still there
            Assert.Equal("Far.md", h.Page.CurrentPath);
            Assert.Same(h.Page, WikiPage.LastUsed);
        }
        finally { window.Close(); }
    }
}

/// <summary>Feedback round 6: Today in the navigation, whichever wiki it opened in before.</summary>
public sealed class TodayButtonTests
{
    private static ListBoxItem Entry(MainWindow main, string key) =>
        main.GetVisualDescendants().OfType<ListBoxItem>().First(i => (i.Tag as string) == key);

    private static void Click(MainWindow main, string key)
    {
        var entry = Entry(main, key);
        (entry.FindAncestorOfType<ListBox>()!).SelectedItem = entry;
    }

    [AvaloniaFact]
    public void Today_works_again_after_opening_in_a_wiki_window_that_closed_and_after_moving_a_tab_back()
    {
        using var h = new WikiHarness(w => { w.Wiki.Write("Home", "# Home\n"); w.Wiki.Write("Ideas", "# Ideas\n"); w.Wiki.Write("Far", "# Far\n"); }, open: "Home.md");
        var note = h.Wiki.EnsureDailyNote(DateTime.Now, h.Services.Config.Settings.Wiki);
        var main = new MainWindow();
        main.Show();
        main.Activate();
        h.Settle();
        try
        {
            main.Navigate("wiki");
            h.Settle();
            var wiki = main.Page<WikiPage>("wiki")!;
            wiki.Open("Home.md");
            h.Settle();

            // Used last: a wiki window. Today opens there, and the navigation stays on the page shown.
            var window = WikiWindow.Show("Ideas.md");
            h.Settle();
            window.Page.FocusActive();
            h.Settle();
            Click(main, "today");
            h.Settle();
            Assert.Equal(note, window.Page.CurrentPath);
            Assert.True(Entry(main, "wiki").IsSelected);
            Assert.False(Entry(main, "today").IsSelected);

            // Its window closed: Today goes to the main window's wiki (a second click on the same entry still counts).
            window.Close();
            h.Settle();
            Click(main, "today");
            h.Settle();
            Assert.Equal("wiki", main.CurrentPage);
            Assert.Equal(note, wiki.CurrentPath);

            // A tab moved back from a wiki window: the main wiki is the one in use.
            wiki.Open("Home.md");
            var other = WikiWindow.Show("Ideas.md");
            h.Settle();
            other.Page.OpenIn("Far.md", WikiPlace.NewTab);
            other.Page.FocusActive();
            h.Settle();
            var group = other.Page.Groups().First();
            other.Page.MoveTabOut(group, group.Selected!, wiki);
            h.Settle();
            Assert.True(other.IsVisible);
            Click(main, "today");
            h.Settle();
            Assert.Equal(note, wiki.CurrentPath);
            Assert.Equal("Ideas.md", other.Page.CurrentPath);
            other.Close();
        }
        finally
        {
            foreach (var w in WikiWindow.All.ToList()) w.Close();
            main.Close();
        }
    }
}

/// <summary>Feedback round 6: after next or previous tab, the which-key panel closes by itself after a pause.</summary>
public sealed class WhichKeyRepeatCloseTests
{
    private static void Run(int closeMs, Action<WikiHarness, WikiWindow, WhichKeyWindow> test)
    {
        using var h = new WikiHarness(w =>
        {
            w.Wiki.Write("Home", "# Home\n");
            w.Wiki.Write("Ideas", "# Ideas\n");
            w.Services.Config.Set("ui.whichKeyDelayMs", JsonValue.Create(0));
            w.Services.Config.Set("ui.whichKeyRepeatCloseMs", JsonValue.Create(closeMs));
        }, open: "Home.md");
        var window = new WikiWindow("Home.md");
        window.Show();
        h.Settle();
        try
        {
            window.Page.OpenIn("Ideas.md", WikiPlace.NewTab);
            h.Settle();
            var panel = new WhichKeyWindow(new CommandContext(window));
            panel.ShowOver(window);
            h.Settle();
            test(h, window, panel);
            if (panel.IsVisible) panel.Close();
        }
        finally { foreach (var w in WikiWindow.All.ToList()) w.Close(); }
    }

    [AvaloniaFact]
    public void The_panel_closes_once_no_key_comes_for_the_time_set()
    {
        Run(700, (h, window, panel) =>
        {
            panel.Press("w");
            panel.Press("]");
            h.Settle();
            Assert.True(panel.IsVisible && panel.Repeating);
            Assert.Equal("Home.md", window.Page.CurrentPath);
            h.Settle(minMs: 400);
            panel.Press("]"); // pressing again starts the wait over
            h.Settle(minMs: 400);
            Assert.True(panel.IsVisible);
            Assert.Equal("Ideas.md", window.Page.CurrentPath);
            h.Settle(minMs: 700);
            Assert.False(panel.IsVisible);
            Assert.Equal("Ideas.md", window.Page.CurrentPath);
        });
    }

    [AvaloniaFact]
    public void Zero_keeps_the_panel_open_until_another_key()
    {
        Run(0, (h, _, panel) =>
        {
            panel.Press("w");
            panel.Press("]");
            h.Settle(minMs: 600);
            Assert.True(panel.IsVisible && panel.Repeating);
        });
    }
}
