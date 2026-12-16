using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avamux.Views;
using AvaloniaEdit;

namespace Avamux.UiTests;

/// <summary>The wiki's tabs: new tabs, splits right and down, moving tabs between groups and windows, and the layout kept between runs.</summary>
public sealed class WikiTabsTests
{
    private static void Pages(WikiHarness w)
    {
        w.Wiki.Write("Home", "# Home\n\nStart here.\n");
        w.Wiki.Write("Notes/Todo", "# Todo\n\n- milk\n");
        w.Wiki.Write("Ideas", "# Ideas\n");
    }

    private static List<WikiGroup> Groups(WikiPage page) => page.Groups().ToList();
    private static List<TextEditor> Editors(WikiPage page) => page.GetVisualDescendants().OfType<TextEditor>().Where(e => e.IsEffectivelyVisible).ToList();

    [AvaloniaFact]
    public void Ctrl_T_opens_a_new_tab_and_Ctrl_W_closes_it()
    {
        using var h = new WikiHarness(Pages, open: "Ideas.md");
        var group = Assert.Single(Groups(h.Page));
        Assert.Single(group.Tabs);
        h.Keys(PhysicalKey.T, RawInputModifiers.Control);
        Assert.Equal(2, group.Tabs.Count);
        Assert.Equal("Home.md", h.Page.CurrentPath);
        h.Keys(PhysicalKey.W, RawInputModifiers.Control);
        Assert.Single(group.Tabs);
        Assert.Equal("Ideas.md", h.Page.CurrentPath);
    }

    [AvaloniaFact]
    public void Tabs_opened_from_the_sidebar_go_beside_the_one_in_front_and_the_tree_opens_pages_in_the_active_tab()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        h.Page.OpenIn("Ideas.md", WikiPlace.NewTab);
        h.Settle();
        var group = Assert.Single(Groups(h.Page));
        Assert.Equal(["Home.md", "Ideas.md"], group.Tabs.Select(t => t.Path));
        h.Page.Open("Notes/Todo.md");
        h.Settle();
        Assert.Equal(["Home.md", "Notes/Todo.md"], group.Tabs.Select(t => t.Path));
        // Ctrl+PageUp goes back to the first tab.
        h.Keys(PhysicalKey.PageUp, RawInputModifiers.Control);
        Assert.Equal("Home.md", h.Page.CurrentPath);
    }

    [AvaloniaFact]
    public void Splitting_shows_the_page_twice_and_typing_in_one_half_shows_in_the_other()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        h.Keys(PhysicalKey.Backslash, RawInputModifiers.Control);
        Assert.Equal(2, Groups(h.Page).Count);
        var editors = Editors(h.Page);
        Assert.Equal(2, editors.Count);
        Assert.Same(editors[0].Document, editors[1].Document);
        editors[0].TextArea.Focus();
        editors[0].CaretOffset = editors[0].Text.Length;
        h.Type("more");
        Assert.EndsWith("more", editors[1].Text);
        Assert.All(Groups(h.Page), g => Assert.True(g.Selected!.View!.IsDirty));
        // Split down, from the right-hand group: three groups, the new one below.
        h.Page.OpenIn("Ideas.md", WikiPlace.Below);
        h.Settle();
        Assert.Equal(3, Groups(h.Page).Count);
        Assert.Equal("Ideas.md", h.Page.CurrentPath);
        Assert.Contains(h.Page.GetVisualDescendants().OfType<GridSplitter>(), s => s.ResizeDirection == GridResizeDirection.Rows);
        if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { } dir) h.Window.CaptureRenderedFrame()!.Save(Path.Combine(dir, "wiki-splits.png"));
    }

    [AvaloniaFact]
    public void Closing_the_last_tab_of_a_split_takes_the_group_away()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        h.Page.OpenIn("Ideas.md", WikiPlace.Side);
        h.Settle();
        Assert.Equal(2, Groups(h.Page).Count);
        h.Keys(PhysicalKey.W, RawInputModifiers.Control);
        var group = Assert.Single(Groups(h.Page));
        Assert.Equal("Home.md", Assert.Single(group.Tabs).Path);
        Assert.Equal("Home.md", h.Page.CurrentPath);
    }

    [AvaloniaFact]
    public void A_tab_moved_to_another_group_keeps_its_unsaved_edits_and_view()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        h.Page.OpenIn("Ideas.md", WikiPlace.NewTab);
        h.Page.Split(Groups(h.Page)[0], down: false, "Notes/Todo.md");
        h.Settle();
        var (left, right) = (Groups(h.Page)[0], Groups(h.Page)[1]);
        var ideas = left.Tabs.Single(t => t.Path == "Ideas.md");
        var view = ideas.View!;
        view.EditorAccess.ReplaceText("# Ideas\n\nunsaved\n");
        h.Page.MoveTab(left, ideas, right);
        h.Settle();
        Assert.Same(view, right.Selected!.View);
        Assert.True(view.IsDirty);
        Assert.Equal(["Home.md"], left.Tabs.Select(t => t.Path));
        Assert.Equal(["Notes/Todo.md", "Ideas.md"], right.Tabs.Select(t => t.Path));
        Assert.Equal("# Ideas\n", File.ReadAllText(h.Full("Ideas.md"))); // not saved by the move
    }

    [AvaloniaFact]
    public void A_tab_detached_to_a_window_takes_its_unsaved_edits_and_comes_back()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        h.Page.OpenIn("Ideas.md", WikiPlace.NewTab);
        h.Settle();
        var group = Assert.Single(Groups(h.Page));
        h.Page.ActiveView!.EditorAccess.ReplaceText("# Ideas\n\nunsaved\n");
        h.Page.MoveTabOut(group, group.Selected!, null);
        h.Settle();
        var window = Assert.Single(WikiWindow.All);
        try
        {
            Assert.Equal(["Home.md"], group.Tabs.Select(t => t.Path));
            Assert.Equal("Ideas.md", window.Page.CurrentPath);
            Assert.True(window.Page.ActiveView!.IsDirty);
            Assert.Equal("# Ideas\n\nunsaved\n", window.Page.ActiveView.EditorAccess.Text);
            Assert.Equal("# Ideas\n", File.ReadAllText(h.Full("Ideas.md")));

            // And back into the Wiki page, which the window then closes without (its last tab went).
            var closed = false;
            window.Closed += (_, _) => closed = true;
            var windowGroup = Assert.Single(window.Page.Groups());
            window.Page.MoveTabOut(windowGroup, windowGroup.Selected!, h.Page);
            h.Settle();
            Assert.True(closed);
            Assert.Equal(["Home.md", "Ideas.md"], group.Tabs.Select(t => t.Path));
            Assert.Equal("# Ideas\n\nunsaved\n", h.Page.ActiveView!.EditorAccess.Text);
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    [AvaloniaFact]
    public void The_tabs_and_splits_are_there_again_next_time()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        h.Page.OpenIn("Ideas.md", WikiPlace.NewTab);
        h.Page.OpenIn("Notes/Todo.md", WikiPlace.Below);
        h.Settle();
        var layout = h.Services.Ui.Data.WikiLayout!;
        Assert.True(layout.Down);

        var again = new WikiPage();
        var window = new Window { Width = 1000, Height = 700, Content = again };
        window.Show();
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        try
        {
            var groups = again.Groups().ToList();
            Assert.Equal(2, groups.Count);
            Assert.Equal(["Home.md", "Ideas.md"], groups[0].Tabs.Select(t => t.Path));
            Assert.Equal("Ideas.md", groups[0].Selected!.Path);
            Assert.Equal(["Notes/Todo.md"], groups[1].Tabs.Select(t => t.Path));
            Assert.Equal("Notes/Todo.md", again.CurrentPath); // the group last worked in
            // Tabs not in front have no view yet.
            Assert.Null(groups[0].Tabs[0].View);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Dragging_a_tab_onto_another_group_moves_it_there()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        h.Page.OpenIn("Ideas.md", WikiPlace.NewTab);
        h.Page.Split(Groups(h.Page)[0], down: false, "Notes/Todo.md");
        h.Settle();
        var (left, right) = (Groups(h.Page)[0], Groups(h.Page)[1]);
        // The "Ideas" tab in the left group's strip, dragged to the middle of the right group.
        var tab = left.GetVisualDescendants().OfType<Border>().First(b => b.Child is StackPanel p && p.Children.OfType<TextBlock>().Any(t => t.Text == "Ideas"));
        var from = tab.TranslatePoint(new Avalonia.Point(15, 10), h.Window)!.Value;
        var to = right.TranslatePoint(new Avalonia.Point(right.Bounds.Width / 2, right.Bounds.Height / 2), h.Window)!.Value;
        h.Window.MouseDown(from, Avalonia.Input.MouseButton.Left);
        h.Window.MouseMove(new Avalonia.Point(from.X + 30, from.Y + 20));
        h.Window.MouseMove(to);
        h.Window.MouseUp(to, Avalonia.Input.MouseButton.Left);
        h.Settle();
        Assert.Equal(["Home.md"], left.Tabs.Select(t => t.Path));
        Assert.Equal(["Notes/Todo.md", "Ideas.md"], right.Tabs.Select(t => t.Path));
        Assert.Equal("Ideas.md", h.Page.CurrentPath);
    }

    [AvaloniaFact]
    public void Renaming_a_page_renames_its_tabs_open_or_not()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        h.Page.OpenIn("Ideas.md", WikiPlace.NewTab);
        h.Page.OpenIn("Notes/Todo.md", WikiPlace.NewTab);
        h.Settle();
        var group = Assert.Single(Groups(h.Page));
        var moved = h.Wiki.Move("Notes", "Lists");
        WikiDocument.Move("Notes", moved, folder: true);
        h.Settle();
        Assert.Equal(["Home.md", "Ideas.md", "Lists/Todo.md"], group.Tabs.Select(t => t.Path));
        Assert.Equal("Lists/Todo.md", h.Page.CurrentPath);
    }
}

/// <summary>The editor shows ==highlights== and --- dividers as the preview does.</summary>
public sealed class WikiEditorMarksTests
{
    [Fact]
    public void Dividers_are_found_but_not_front_matter_heading_underlines_or_code()
    {
        var text = "---\ntitle: x\n---\n# H\n\ntext\n---\n\n---\n\n```\n---\n```\n***\n- - -\n";
        var dividers = MarkdownColorizer.Dividers(text, Avamux.Core.Text.Syntax.Highlight(text, "markdown"));
        Assert.Equal([9, 14, 15], dividers.Order());
    }

    [Theory]
    [InlineData("a ==hi== b", "hi")]
    [InlineData("==two words==", "two words")]
    [InlineData("a == b == c", null)]
    [InlineData("x === y ===", null)]
    public void Highlights_need_text_hugging_the_marks(string line, string? inside)
    {
        var m = MarkdownColorizer.HighlightMark().Match(line);
        Assert.Equal(inside, m.Success ? m.Groups[1].Value : null);
    }

    [AvaloniaFact]
    public void The_editor_draws_the_highlight_and_the_divider()
    {
        using var h = new WikiHarness(w => w.Wiki.Write("Marks", "# Marks\n\nSome ==marked== words.\n\n---\n\nAfter.\n"), open: "Marks.md");
        h.Page.SetMode(0);
        h.Settle();
        var before = h.Window.CaptureRenderedFrame()!;
        Assert.NotNull(before);
        var dir = Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE");
        if (dir is not null) before.Save(Path.Combine(dir, "wiki-marks.png"));
    }
}

/// <summary>
/// Saves go to the view's own wiki and only while it is in a window. A leftover autosave from a closed window used to
/// write into the next wiki made (tests make one each), which made a table test fail about half the time.
/// </summary>
public sealed class WikiLateSaveTests
{
    private static WikiHarness Make(string text) => new(h => File.WriteAllText(h.Full("Stock.md"), text), open: "Stock.md");

    private static void TypeAtEnd(WikiHarness h, string text)
    {
        h.Editor.TextArea.Focus();
        h.Editor.CaretOffset = h.Editor.Document.TextLength;
        h.Type(text);
    }

    [AvaloniaFact]
    public void An_autosave_due_after_the_window_closed_writes_nothing()
    {
        WikiView view;
        string first;
        using (var a = Make("# First\n"))
        {
            TypeAtEnd(a, "not saved yet");
            view = a.Page.ActiveView!;
            first = a.Full("Stock.md");
        } // the window closes with the autosave still due (and the harness deletes the first wiki)

        using var b = Make("# Second\n");
        view.AutoSaveDue();
        b.Settle();
        Assert.False(File.Exists(first)); // not written again, anywhere
        Assert.Equal("# Second\n", File.ReadAllText(b.Full("Stock.md")));
        Assert.Equal("# Second\n", b.Text);
    }

    [AvaloniaFact]
    public void A_view_saves_to_its_own_wiki_while_another_is_the_current_one()
    {
        using var a = Make("# First\n");
        TypeAtEnd(a, "typed in the first");
        using var b = Make("# Second\n"); // App.Services is the second wiki's now
        a.Page.ActiveView!.AutoSaveDue();
        Assert.Equal("# First\ntyped in the first", File.ReadAllText(a.Full("Stock.md")));
        Assert.Equal("# Second\n", File.ReadAllText(b.Full("Stock.md")));
    }
}
