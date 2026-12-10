using System.Collections;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avamux.Core;
using Avamux.Core.SystemInfo;
using Avamux.Core.Text;
using Avamux.Views;
using AvaloniaEdit;

namespace Avamux.UiTests;

/// <summary>The markdown formatting bar, ticking tasks from the preview and files outside the wiki, on the real wiki page.</summary>
public sealed class WikiFormattingTests
{
    private static MarkdownToolbar Bar(WikiHarness h) => h.Page.GetVisualDescendants().OfType<MarkdownToolbar>().Single();

    [AvaloniaFact]
    public void Keys_and_buttons_format_the_word_at_the_caret_or_the_selection_and_undo_in_one_step()
    {
        using var h = new WikiHarness(w => w.Wiki.Write("Page", "hello world\nsecond line\n"), open: "Page.md");
        Assert.True(Bar(h).IsEffectivelyVisible);
        h.Editor.CaretOffset = 2;
        h.Keys(PhysicalKey.B, RawInputModifiers.Control);
        Assert.Equal("**hello** world\nsecond line\n", h.Text);
        Assert.Equal(4, h.Editor.CaretOffset);

        h.Editor.Select(10, 5); // "world"
        h.Keys(PhysicalKey.I, RawInputModifiers.Control);
        Assert.Equal("**hello** *world*\nsecond line\n", h.Text);
        Assert.Equal("world", h.Editor.SelectedText);

        // Both lines become tasks from the bar, and one undo takes that back.
        h.Editor.Select(0, h.Text.Length - 1);
        Bar(h).Apply(MarkdownStyle.Task);
        Assert.Equal("- [ ] **hello** *world*\n- [ ] second line\n", h.Text);
        h.Keys(PhysicalKey.Z, RawInputModifiers.Control);
        Assert.Equal("**hello** *world*\nsecond line\n", h.Text);

        // The buttons are there, and a text file that is not markdown gets no bar.
        Assert.Contains(Bar(h).GetVisualDescendants().OfType<Button>(), b => ToolTip.GetTip(b) as string == "Bold (Ctrl+B)");
        h.Wiki.Write("notes.txt", "plain");
        h.Page.Open("notes.txt");
        h.Settle();
        Assert.False(Bar(h).IsVisible);
    }

    [AvaloniaFact]
    public void A_checkbox_ticked_in_the_preview_ticks_the_task_in_the_page()
    {
        using var h = new WikiHarness(w => w.Wiki.Write("Tasks", "---\ntitle: t\n---\n# Tasks\n\n- [ ] milk\n- [x] bread\n"), open: "Tasks.md");
        var toggle = typeof(WikiView).GetMethod("ToggleTask", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        // Lines as the preview counts them: from 1, front matter included.
        toggle.Invoke(h.Page.ActiveView, [6, true]);
        Assert.Contains("- [x] milk", h.Text);
        toggle.Invoke(h.Page.ActiveView, [7, false]);
        Assert.Contains("- [ ] bread", h.Text);
        toggle.Invoke(h.Page.ActiveView, [7, false]);   // already so: nothing changes
        Assert.Contains("- [ ] bread", h.Text);
        toggle.Invoke(h.Page.ActiveView, [4, true]);    // the heading has no box
        Assert.Contains("# Tasks\n", h.Text);
        h.Keys(PhysicalKey.Z, RawInputModifiers.Control);
        Assert.Contains("- [x] bread", h.Text);
    }

    [AvaloniaFact]
    public void A_markdown_file_outside_the_wiki_opens_in_the_wiki_editor_and_saves_where_it_is()
    {
        using var h = new WikiHarness();
        var outside = Path.Combine(h.Root, "project");
        Directory.CreateDirectory(outside);
        var readme = Path.Combine(outside, "README.md");
        File.WriteAllText(readme, "# Project\n");
        var page = new WikiPage(h.Wiki.External(readme));
        var window = new Window { Width = 900, Height = 600, Content = page };
        window.Show();
        try
        {
            for (var i = 0; i < 10; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            var editor = page.GetVisualDescendants().OfType<TextEditor>().First();
            Assert.Equal("# Project\n", editor.Text);
            // Named by its real path, and not in the wiki's git.
            Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == readme);
            Assert.DoesNotContain(page.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Content is StackPanel s && s.Children.OfType<TextBlock>().Any(t => t.Text?.StartsWith("Git", StringComparison.Ordinal) == true));
            editor.Document.Insert(editor.Document.TextLength, "More.\n");
            editor.TextArea.Focus();
            window.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.Control);
            window.KeyReleaseQwerty(PhysicalKey.S, RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("# Project\nMore.\n", File.ReadAllText(readme));
            Assert.Empty(Directory.EnumerateFiles(h.Wiki.Root, "README.md", SearchOption.AllDirectories));
        }
        finally { window.Close(); }
    }
}

/// <summary>The terminal's heartbeat cursor, in the editors.</summary>
public sealed class EditorCursorTests
{
    [AvaloniaFact]
    public void The_heartbeat_cursor_replaces_the_editor_caret_when_switched_on()
    {
        using var h = new WikiHarness(w => w.Wiki.Write("Page", "text\n"), open: "Page.md");
        var area = h.Editor.TextArea;
        Assert.Single(area.TextView.GetVisualDescendants().OfType<EditorCursor>());
        Assert.NotEqual(Brushes.Transparent, area.CaretBrush);
        h.Services.Config.Set("terminal.cursorPulseEditors", System.Text.Json.Nodes.JsonValue.Create(true));
        h.Settle(minMs: 50);
        Assert.Equal(Brushes.Transparent, area.CaretBrush);
        h.Services.Config.Set("terminal.cursorPulseEditors", System.Text.Json.Nodes.JsonValue.Create(false));
        h.Settle(minMs: 50);
        Assert.NotEqual(Brushes.Transparent, area.CaretBrush);
    }

    [Fact]
    public void The_beat_follows_the_terminal_keyframes()
    {
        Assert.Equal((0.55, 0), EditorCursor.Beat(0, false));
        Assert.Equal(1, EditorCursor.Beat(0.36, false).Core, 1);   // the top of the beat (taken in steps)
        Assert.Equal(1, EditorCursor.Beat(0.36, false).Glow, 1);
        Assert.Equal((0.62, 0), EditorCursor.Beat(0.7, true));
        Assert.True(EditorCursor.Beat(0.15, true).Core > 0.7);
    }
}

/// <summary>The System page's process list.</summary>
public sealed class ProcessesViewTests
{
    [AvaloniaFact]
    public void Clicking_memory_opens_the_processes_sorted_by_memory_and_back_returns_to_the_cards()
    {
        var root = Path.Combine(Path.GetTempPath(), "avamux-processes-ui-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, "home"));
        var services = new AppServices(new AppPaths(Path.Combine(root, "data"), Path.Combine(root, "home"), root));
        typeof(App).GetProperty(nameof(App.Services))!.SetValue(null, services);
        var page = new SystemPage();
        var window = new Window { Width = 1200, Height = 800, Content = page };
        window.Show();
        try
        {
            page.OpenPart("processes:memory");
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            var view = page.GetVisualDescendants().OfType<ProcessesView>().Single();
            Assert.True(view.IsVisible);
            var list = view.GetVisualDescendants().OfType<ListBox>().Single();
            for (var i = 0; i < 100 && (list.ItemsSource as IList)?.Count is null or 0; i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(30); }
            var rows = ((IEnumerable)list.ItemsSource!).Cast<ProcessRow>().ToList();
            Assert.NotEmpty(rows);
            Assert.Equal(rows.Select(r => r.Memory).OrderDescending(), rows.Select(r => r.Memory));
            Assert.Contains(rows, r => r.Pid == Environment.ProcessId);
            Assert.Contains(view.GetVisualDescendants().OfType<Button>(), b => b.Content as string == "Memory ▼");

            // CPU sorts the other way in; a click on the column reverses it.
            page.OpenPart("processes:cpu");
            Dispatcher.UIThread.RunJobs();
            var cpu = view.GetVisualDescendants().OfType<Button>().First(b => (b.Content as string)?.StartsWith("CPU", StringComparison.Ordinal) == true);
            Assert.Equal("CPU ▼", cpu.Content);
            cpu.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("CPU ▲", cpu.Content);

            var back = view.GetVisualDescendants().OfType<Button>().First(b => ToolTip.GetTip(b) as string == "Back to the System page");
            back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(view.IsVisible);
        }
        finally
        {
            window.Close();
            try { services.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3)); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }
}

/// <summary>History in Repositories: a commit's files, one at a time, as a diff or the whole file.</summary>
public sealed class HistoryFileViewTests
{
    private static void Settle(Window w, int ms = 0)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        do { Dispatcher.UIThread.RunJobs(); w.UpdateLayout(); Thread.Sleep(20); } while (watch.ElapsedMilliseconds < ms);
    }

    private static List<string> Kinds(RepositoriesPage page)
    {
        var diff = (ListBox)typeof(RepositoriesPage).GetField("_diff", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(page)!;
        return ((IEnumerable?)diff.ItemsSource ?? Array.Empty<object>()).Cast<object>().Select(r => r.GetType().GetProperty("Kind")!.GetValue(r)!.ToString()!).ToList();
    }

    [AvaloniaFact]
    public async Task A_history_commit_shows_its_files_one_at_a_time_as_diff_or_file()
    {
        var root = Path.Combine(Path.GetTempPath(), "avamux-history-ui-" + Guid.NewGuid().ToString("N")[..8]);
        var dir = Path.Combine(root, "repo");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(root, "home"));
        var services = new AppServices(new AppPaths(Path.Combine(root, "data"), Path.Combine(root, "home"), root));
        typeof(App).GetProperty(nameof(App.Services))!.SetValue(null, services);
        async Task Git(params string[] args) { var r = await Shell.RunAsync("git", args, dir); Assert.True(r.ExitCode == 0, r.Stderr); }
        await Git("init", "-q", "-b", "main");
        await Git("config", "user.email", "t@example.com"); await Git("config", "user.name", "T"); await Git("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(dir, "a.txt"), "one\ntwo\nthree\n");
        File.WriteAllText(Path.Combine(dir, "b.txt"), "b\n");
        await Git("add", "."); await Git("commit", "-q", "-m", "first");
        File.WriteAllText(Path.Combine(dir, "a.txt"), "one\nTWO\nthree\nfour\n");
        File.WriteAllText(Path.Combine(dir, "b.txt"), "b changed\n");
        await Git("commit", "-q", "-am", "second");
        var repo = await services.Repos.AddAsync(dir);
        var page = new RepositoriesPage(repo);
        var window = new Window { Width = 1300, Height = 800, Content = page };
        window.Show();
        try
        {
            page.ShowTab("history");
            Button Find(string text) => page.GetVisualDescendants().OfType<Button>().First(b =>
                b.Content as string == text || b.Content is StackPanel s && s.Children.OfType<TextBlock>().Any(t => t.Text == text));
            for (var i = 0; i < 300 && !Kinds(page).Contains("Add"); i++) Settle(window, 30);
            Assert.True(Find("Files").IsEffectivelyVisible);  // the newest commit's whole diff, with a way into its files
            Assert.Contains("Add", Kinds(page));

            Find("Files").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 300 && !(Find("File").IsEffectivelyVisible && Kinds(page).Contains("Add") && page.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "a.txt")
                && page.GetVisualDescendants().OfType<ListBoxItem>().Any(i => i.Tag?.GetType().Name == "CommitFileRef")); i++) Settle(window, 30);
            var titles = page.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("a.txt", titles);
            Assert.Contains(page.GetVisualDescendants().OfType<ListBoxItem>(), i => i.Tag?.GetType().Name == "CommitFileRef");
            var diff = Kinds(page);
            Assert.Contains("Add", diff);
            Assert.DoesNotContain("Code", diff);

            // The whole file as the commit left it, its changed lines marked.
            Find("File").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 300 && !Kinds(page).Contains("Code"); i++) Settle(window, 30);
            Assert.Equal(["Code", "Code", "Code", "Code"], Kinds(page));
            Find("Diff").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 300 && Kinds(page).Contains("Code"); i++) Settle(window, 30);
            Assert.Contains("Add", Kinds(page));
        }
        finally
        {
            window.Close();
            try { await services.DisposeAsync(); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }
}

/// <summary>Which links are files on this computer.</summary>
public sealed class MarkdownFileLinkTests
{
    [Fact]
    public void Paths_home_paths_and_file_urls_are_local_files_and_web_links_are_not()
    {
        Assert.Equal("/tmp/a b.md", MarkdownFiles.LocalPath("/tmp/a%20b.md"));
        Assert.Equal("/tmp/x.md", MarkdownFiles.LocalPath("file:///tmp/x.md"));
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "notes/n.md"), MarkdownFiles.LocalPath("~/notes/n.md"));
        Assert.Null(MarkdownFiles.LocalPath("https://example.com/a.md"));
        Assert.Null(MarkdownFiles.LocalPath("notes.md"));
        Assert.Null(MarkdownFiles.LocalPath("//server/share.md"));
    }
}

public sealed class FormattingBarSettingTests
{
    [AvaloniaFact]
    public void The_bar_can_be_hidden_and_the_shortcuts_still_work()
    {
        using var h = new WikiHarness(w => w.Wiki.Write("Page", "word\n"), open: "Page.md");
        var bar = h.Page.GetVisualDescendants().OfType<MarkdownToolbar>().Single();
        Assert.True(bar.IsVisible);
        h.Services.Config.Set("wiki.formattingBar", System.Text.Json.Nodes.JsonValue.Create(false));
        h.Settle(minMs: 200);
        Assert.False(bar.IsVisible);
        h.Editor.CaretOffset = 1;
        h.Keys(PhysicalKey.B, RawInputModifiers.Control);
        Assert.Equal("**word**\n", h.Text);
        h.Services.Config.Set("wiki.formattingBar", System.Text.Json.Nodes.JsonValue.Create(true));
        h.Settle(minMs: 200);
        Assert.True(bar.IsVisible);
    }
}

/// <summary>The wiki's left pane can be dragged wider or narrower and folded away; both are remembered.</summary>
public sealed class WikiSidebarTests
{
    private static TreeView Tree(WikiPage page) => page.GetVisualDescendants().OfType<TreeView>().First();
    private static GridSplitter Divider(WikiPage page) => page.GetVisualDescendants().OfType<GridSplitter>().First(s => s.Classes.Contains("divider"));

    [AvaloniaFact]
    public void The_sidebar_folds_away_by_button_or_key_and_stays_as_left()
    {
        using var h = new WikiHarness(w => w.Wiki.Write("Page", "text\n"), open: "Page.md");
        Assert.True(h.Page.SidebarShown);
        Assert.True(Tree(h.Page).IsEffectivelyVisible);
        Assert.True(Divider(h.Page).IsEffectivelyVisible);
        var width = Tree(h.Page).Bounds.Width;

        h.Page.ToggleSidebar(false);
        h.Settle();
        Assert.False(Tree(h.Page).IsEffectivelyVisible);
        Assert.False(Divider(h.Page).IsVisible);
        Assert.True(h.Services.Ui.Data.WikiSidebarHidden);
        // The editor takes the room.
        Assert.True(h.Editor.Bounds.Width > 0);

        // Ctrl+Shift+E brings it back, and hides it again.
        h.Keys(PhysicalKey.E, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.True(Tree(h.Page).IsEffectivelyVisible);
        Assert.Equal(width, Tree(h.Page).Bounds.Width, 0);
        h.Keys(PhysicalKey.E, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.False(Tree(h.Page).IsEffectivelyVisible);
        Assert.Equal("text\n", h.Text); // the key typed nothing

        // A wiki page opened later starts the same way, at the width it had.
        h.Services.Ui.Data.WikiSidebarWidth = 333;
        var again = new WikiPage();
        var window = new Window { Width = 1100, Height = 700, Content = again };
        window.Show();
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        Assert.False(again.SidebarShown);
        again.ToggleSidebar(true);
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        Assert.Equal(333, Tree(again).GetVisualAncestors().OfType<Border>().Last(b => b.Bounds.Width > 0 && b.Bounds.X == 0).Bounds.Width, 0);
        window.Close();
    }

    [AvaloniaFact]
    public void A_wiki_window_starts_without_its_sidebar_and_folding_it_there_is_not_remembered()
    {
        using var h = new WikiHarness(w => w.Wiki.Write("Page", "text\n"), open: "Page.md");
        var alone = new WikiPage("Page.md");
        var window = new Window { Width = 900, Height = 600, Content = alone };
        window.Show();
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        Assert.False(alone.SidebarShown);
        alone.ToggleSidebar(true);
        Assert.True(alone.SidebarShown);
        alone.ToggleSidebar(false);
        Assert.False(alone.SidebarShown);
        Assert.False(h.Services.Ui.Data.WikiSidebarHidden); // the main page's choice is untouched
        window.Close();
    }
}

/// <summary>Edit, Split or Preview is remembered, for the next wiki page opened and the next run.</summary>
public sealed class WikiModeMemoryTests
{
    [AvaloniaFact]
    public void The_chosen_mode_is_remembered()
    {
        using var h = new WikiHarness(w => w.Wiki.Write("Page", "text\n"), open: "Page.md");
        Assert.Equal("split", h.Services.Ui.Data.WikiMode);
        h.Page.SetMode(0);
        h.Settle();
        Assert.Equal("edit", h.Services.Ui.Data.WikiMode);

        var again = new WikiPage("Page.md");
        var window = new Window { Width = 900, Height = 600, Content = again };
        window.Show();
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        var editor = again.GetVisualDescendants().OfType<TextEditor>().First();
        var preview = again.GetVisualDescendants().OfType<NativeWebView>().First();
        Assert.True(editor.IsEffectivelyVisible);
        Assert.False(preview.IsEffectivelyVisible);
        window.Close();

        h.Page.SetMode(2);
        Assert.Equal("preview", h.Services.Ui.Data.WikiMode);
        // Saved to ui-state.json, so it holds over a restart.
        h.Services.Ui.Save();
        Assert.Contains("\"wikiMode\": \"preview\"", File.ReadAllText(Path.Combine(h.Services.Paths.DataDir, "ui-state.json")), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Pages say what they show, for the window's title.</summary>
public sealed class PageTitleTests
{
    [Fact]
    public void Titles_put_avamux_first_then_the_page_then_what_is_shown()
    {
        Assert.Equal("avamux — Wiki — Notes/Plan.md", PageTitle.Compose("Notes/Plan.md", "Wiki"));
        Assert.Equal("avamux — Wiki", PageTitle.Compose(null, "Wiki"));
        Assert.Equal("avamux — bash", PageTitle.Compose("bash", null));
        Assert.Equal("avamux", PageTitle.Compose(" ", null));
    }

    [AvaloniaFact]
    public void The_wiki_page_names_the_file_open()
    {
        using var h = new WikiHarness(w => { w.Wiki.Write("Page", "text\n"); w.Wiki.Write("Notes/Other", "x\n"); }, open: "Page.md");
        Assert.Equal("Page.md", PageTitle.GetDetail(h.Page));
        h.Page.Open("Notes/Other.md");
        h.Settle();
        Assert.Equal("Notes/Other.md", PageTitle.GetDetail(h.Page));
        // Unsaved edits do not change it on every key.
        h.Type("y");
        Assert.Equal("Notes/Other.md", PageTitle.GetDetail(h.Page));
    }

    [AvaloniaFact]
    public void Markdown_and_html_files_are_avamux_s_to_open()
    {
        Assert.True(MarkdownFiles.Handles("/a/b.md"));
        Assert.True(MarkdownFiles.Handles("/a/b.html"));
        Assert.True(MarkdownFiles.Handles("/a/b.HTM"));
        Assert.False(MarkdownFiles.Handles("/a/b.pdf"));
    }
}

/// <summary>The wiki editor colours code files (HTML first) as their language, and markdown and plain text as markdown.</summary>
public sealed class WikiEditorLanguageTests
{
    [AvaloniaFact]
    public void Html_is_coloured_as_html_and_markdown_and_text_as_markdown()
    {
        using var h = new WikiHarness(w =>
        {
            w.Wiki.Write("Page", "# Title\n");
            File.WriteAllText(w.Full("site.html"), "<p class=\"x\">Hi</p>\n");
            File.WriteAllText(w.Full("data.json"), "{\"a\": 1}\n");
            File.WriteAllText(w.Full("notes.txt"), "plain #tag\n");
        }, open: "site.html");
        Assert.Equal("xml", h.Page.EditorLanguage);
        // The tag's name is drawn in another colour than the words between tags.
        var line = h.Editor.TextArea.TextView.GetOrConstructVisualLine(h.Editor.Document.GetLineByNumber(1));
        var brushes = line.Elements.Select(e => (e.TextRunProperties.ForegroundBrush as ISolidColorBrush)?.Color).Distinct().Count();
        Assert.True(brushes > 1, "the HTML line is drawn in one colour");

        h.Page.Open("data.json"); h.Settle();
        Assert.Equal("json", h.Page.EditorLanguage);
        h.Page.Open("Page.md"); h.Settle();
        Assert.Null(h.Page.EditorLanguage);
        h.Page.Open("notes.txt"); h.Settle();
        Assert.Null(h.Page.EditorLanguage);
    }
}
