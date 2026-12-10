using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avamux.Core;
using Avamux.Core.Wiki;
using Avamux.Views;

namespace Avamux.UiTests;

/// <summary>Pictures in the wiki editor: a click zooms in on them, a right-click offers what the preview's menu does.</summary>
public sealed class EditorPictureViewerTests
{
    private static void Folder(WikiHarness h)
    {
        h.WritePicture("Trips/img/sunset.png", 2400, 1200); // bigger than the editor keeps it: the viewer loads it whole
        File.WriteAllText(h.Full("Trips/Lake.md"), "# Lake\n\n![sunset](img/sunset.png)\n\nEnd\n");
    }

    private static Control Tile(WikiHarness h) => Assert.Single(h.Editor.GetVisualDescendants().OfType<Control>(), c => c.Tag is WikiPicture);
    private static Point Center(WikiHarness h, Control c) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), h.Window)!.Value;
    private static WikiView View(WikiHarness h) => h.Page.GetVisualDescendants().OfType<WikiView>().First();

    private static void Click(WikiHarness h, Point at, MouseButton button = MouseButton.Left, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        h.Window.MouseMove(at, modifiers);
        h.Window.MouseDown(at, button, modifiers);
        h.Window.MouseUp(at, button, modifiers);
        h.Settle();
    }

    [AvaloniaFact]
    public void Clicking_a_picture_zooms_in_on_it_over_the_editor_and_Escape_closes_it()
    {
        using var h = new WikiHarness(Folder, open: "Trips/Lake.md");
        var before = h.Text;
        Click(h, Center(h, Tile(h)));
        var viewer = View(h).Viewer;
        Assert.NotNull(viewer);
        Assert.True(viewer!.IsEffectivelyVisible);
        Assert.Equal(0, h.Editor.SelectionLength); // a click no longer selects the markdown
        // It fits the pane at first (the picture is far wider than the window), and zooms with the bar and the keys.
        for (var i = 0; i < 100 && viewer.Scale <= 0; i++) h.Settle(minMs: 10);
        var fitted = viewer.Scale;
        Assert.InRange(fitted, 0.05, 0.9);
        h.Window.KeyPress(Key.OemPlus, RawInputModifiers.None, PhysicalKey.Equal, "+");
        h.Settle();
        Assert.Equal(fitted * 1.25, viewer.Scale, 3);
        h.Window.KeyPress(Key.D1, RawInputModifiers.None, PhysicalKey.Digit1, "1");
        h.Settle();
        Assert.Equal(1, viewer.Scale, 3);
        h.Window.KeyPress(Key.D0, RawInputModifiers.None, PhysicalKey.Digit0, "0");
        h.Settle();
        Assert.Equal(fitted, viewer.Scale, 3);
        if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { Length: > 0 } dir) h.Window.CaptureRenderedFrame()?.Save(Path.Combine(dir, "picture-viewer.png"));

        h.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        h.Settle();
        Assert.Null(View(h).Viewer);
        Assert.False(viewer.IsOpen);
        Assert.Equal(before, h.Text);
    }

    [AvaloniaFact]
    public void Shift_click_still_selects_a_pictures_markdown()
    {
        using var h = new WikiHarness(Folder, open: "Trips/Lake.md");
        Click(h, Center(h, Tile(h)), modifiers: RawInputModifiers.Shift);
        Assert.Null(View(h).Viewer);
        Assert.Equal("![sunset](img/sunset.png)", h.Editor.SelectedText);
    }

    [AvaloniaFact]
    public void Right_clicking_a_picture_offers_the_previews_items_above_the_editing_ones()
    {
        using var h = new WikiHarness(Folder, open: "Trips/Lake.md");
        Click(h, Center(h, Tile(h)), MouseButton.Right);
        var menu = h.Editor.TextArea.ContextMenu!;
        Assert.True(menu.IsOpen);
        var headers = menu.Items.OfType<MenuItem>().Select(i => i.Header as string).ToList();
        Assert.Equal(["Show in Folder", "Copy", "Copy Path", "Open in Default App", "Open in Wiki", "Zoom…"], headers.Take(6));
        Assert.Contains("Cut", headers);
        Assert.Equal("![sunset](img/sunset.png)", h.Editor.SelectedText);

        // Zoom… opens the viewer; its own right-click menu has the same items, less Zoom….
        menu.Items.OfType<MenuItem>().First(i => i.Header as string == "Zoom…").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Close();
        h.Settle();
        var viewer = View(h).Viewer;
        Assert.NotNull(viewer);
        Assert.Equal(["Show in Folder", "Copy", "Copy Path", "Open in Default App", "Open in Wiki"], viewer!.MenuItems!().OfType<MenuItem>().Select(i => i.Header as string));

        // Opening the menu again (with the keyboard, not on a picture) has no picture items left over.
        viewer.Close();
        h.Editor.TextArea.Focus();
        h.Settle();
        h.Editor.TextArea.RaiseEvent(new ContextRequestedEventArgs());
        h.Settle();
        Assert.True(menu.IsOpen);
        Assert.DoesNotContain("Show in Folder", menu.Items.OfType<MenuItem>().Select(i => i.Header as string));
        menu.Close();
    }

    [AvaloniaFact]
    public void The_viewer_closes_when_another_page_opens()
    {
        using var h = new WikiHarness(h2 => { Folder(h2); File.WriteAllText(h2.Full("Other.md"), "# Other\n"); }, open: "Trips/Lake.md");
        Click(h, Center(h, Tile(h)));
        Assert.NotNull(View(h).Viewer);
        h.Page.Open("Other.md");
        h.Settle();
        Assert.Null(View(h).Viewer);
    }
}

/// <summary>The last wiki used gets today's note, when it is a wiki window.</summary>
public sealed class TodayNoteTests
{
    [AvaloniaFact]
    public void The_wiki_used_last_is_remembered_while_its_window_is_open()
    {
        using var h = new WikiHarness(h2 => File.WriteAllText(h2.Full("A.md"), "# A\n"), open: "A.md");
        h.Editor.TextArea.Focus();
        h.Settle();
        Assert.Same(h.Page, WikiPage.LastUsed);
        var window = WikiWindow.Show("A.md");
        try
        {
            h.Settle();
            window.Page.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().First().TextArea.Focus();
            h.Settle();
            Assert.Same(window.Page, WikiPage.LastUsed);
        }
        finally { window.Close(); }
        h.Settle();
        Assert.Null(WikiPage.LastUsed); // its window has gone: the main wiki takes it
    }
}

/// <summary>The commit window: the changes view of one repository with the commit's message under its files.</summary>
public sealed class CommitWindowTests
{
    private static void Settle(Window w, int ms = 0)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        do { Dispatcher.UIThread.RunJobs(); w.UpdateLayout(); Thread.Sleep(20); } while (watch.ElapsedMilliseconds < ms);
    }

    private static void Until(Window w, Func<bool> done, int ms = 8000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            if (watch.ElapsedMilliseconds > ms) throw new TimeoutException("Not done in time.");
            Settle(w, 20);
        }
    }

    [AvaloniaFact]
    public async Task It_lists_every_change_stages_with_a_click_and_commits_what_was_chosen()
    {
        var root = Path.Combine(Path.GetTempPath(), "avamux-commit-ui-" + Guid.NewGuid().ToString("N")[..8]);
        var dir = Path.Combine(root, "repo");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(root, "home"));
        var services = new AppServices(new AppPaths(Path.Combine(root, "data"), Path.Combine(root, "home"), root));
        typeof(App).GetProperty(nameof(App.Services))!.SetValue(null, services);
        async Task<string> Git(params string[] args) { var r = await Shell.RunAsync("git", args, dir); Assert.True(r.ExitCode == 0, r.Stderr); return r.Stdout; }
        await Git("init", "-q", "-b", "main");
        await Git("config", "user.email", "t@example.com"); await Git("config", "user.name", "T"); await Git("config", "commit.gpgsign", "false");
        for (var i = 0; i < 15; i++) File.WriteAllText(Path.Combine(dir, $"f{i:00}.txt"), "one\n");
        await Git("add", "."); await Git("commit", "-q", "-m", "first");
        for (var i = 0; i < 15; i++) File.WriteAllText(Path.Combine(dir, $"f{i:00}.txt"), "two\n");
        var repo = await services.Repos.AddAsync(dir);
        var window = new CommitWindow(repo, everything: false);
        window.Show();
        try
        {
            var page = window.Page;
            // The list's own items: only those in view have containers on screen.
            var list = (ListBox)typeof(RepositoriesPage).GetField("_list", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(page)!;
            List<ListBoxItem> Rows() => list.Items.OfType<ListBoxItem>().Where(i => i.Tag?.GetType().Name == "ChangeRef").ToList();
            Button Commit() => window.GetVisualDescendants().OfType<Button>().First(b => b.Content is string s && s.StartsWith("Commit", StringComparison.Ordinal));
            Until(window, () => Rows().Count == 15);
            // Every file is listed (no "… and N more"), the first one's diff is shown, and nothing is staged yet.
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("more", StringComparison.Ordinal) == true && t.Text.Contains("…"));
            Assert.False(Commit().IsEnabled);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Commit to repo");

            // The button on a file's row stages it.
            var stage = Rows()[0].GetVisualDescendants().OfType<Button>().First();
            stage.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(window, () => Commit().IsEnabled);
            Assert.Equal("Commit 1 file", Commit().Content);
            if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { Length: > 0 } caps) { Settle(window, 300); window.CaptureRenderedFrame()?.Save(Path.Combine(caps, "commit-window.png")); }

            // Everything that changed, instead: all fifteen.
            window.GetVisualDescendants().OfType<RadioButton>().First(r => (r.Content as string)?.StartsWith("Everything", StringComparison.Ordinal) == true).IsChecked = true;
            Settle(window);
            Assert.Equal("Commit 15 files", Commit().Content);
            window.GetVisualDescendants().OfType<RadioButton>().First(r => (r.Content as string)?.StartsWith("Only", StringComparison.Ordinal) == true).IsChecked = true;
            Settle(window);

            var message = window.GetVisualDescendants().OfType<TextBox>().First(t => t.AcceptsReturn);
            message.Text = "Just the first";
            Commit().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(window, () => window.Committed);
            Assert.Contains("Just the first", await Git("log", "-1", "--format=%s"));
            Assert.Equal("f00.txt", (await Git("show", "--name-only", "--format=", "HEAD")).Trim());
        }
        finally
        {
            window.Close();
            try { await services.DisposeAsync(); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [AvaloniaFact]
    public void A_long_list_shows_the_first_lines_and_the_rest_on_a_click()
    {
        var lines = Enumerable.Range(1, 20).Select(i => $"file{i}.png").ToList();
        var list = (StackPanel)RepositoriesPage.ExpandableList(lines, 8);
        var window = new Window { Content = list };
        window.Show();
        try
        {
            var text = list.Children.OfType<TextBlock>().First();
            var more = list.Children.OfType<Button>().First();
            Assert.Equal(8, text.Text!.Split('\n').Length);
            Assert.Equal("… and 12 more", more.Content);
            more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(20, text.Text!.Split('\n').Length);
            Assert.Equal("Show fewer", more.Content);
        }
        finally { window.Close(); }
    }
}
