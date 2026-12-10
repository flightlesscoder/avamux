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

    private static List<string?> Headers(ContextMenu menu) => menu.Items.OfType<MenuItem>().Select(i => i.Header as string).ToList();

    /// <summary>A right-click as a person makes it: press, a moment, let go.</summary>
    private static void RightClick(WikiHarness h, Point at)
    {
        h.Window.MouseMove(at);
        h.Window.MouseDown(at, MouseButton.Right);
        h.Settle();
        h.Window.MouseUp(at, MouseButton.Right);
        h.Settle();
    }

    [AvaloniaFact]
    public void A_pictures_menu_opens_whatever_menu_was_open_before_and_in_any_order()
    {
        using var h = new WikiHarness(h2 =>
        {
            h2.WritePicture("Trips/img/sunset.png", 300, 150);
            h2.WritePicture("Trips/img/dawn.png", 200, 100);
            File.WriteAllText(h2.Full("Trips/Lake.md"), "# Lake\n\nSome words to select here.\n\n![sunset](img/sunset.png)\n\n![dawn](img/dawn.png)\n\nEnd\n");
        }, open: "Trips/Lake.md");
        var menu = h.Editor.TextArea.ContextMenu!;
        // Fetched afresh each time: the editor builds them again as it redraws.
        List<Control> Tiles() => h.Editor.GetVisualDescendants().OfType<Control>().Where(c => c.Tag is WikiPicture).OrderBy(c => c.TranslatePoint(default, h.Window)!.Value.Y).ToList();
        Assert.Equal(2, Tiles().Count);
        // Beside the text, at the right of the editor: the menus open down and to the right, and must not cover what is
        // clicked next (a press on an open menu is the menu's).
        var line3 = h.Editor.TextArea.TextView.GetVisualPosition(new AvaloniaEdit.TextViewPosition(3, 6), AvaloniaEdit.Rendering.VisualYPosition.LineMiddle) - h.Editor.TextArea.TextView.ScrollOffset;
        var onWords = h.Editor.TextArea.TextView.TranslatePoint(new Point(h.Editor.TextArea.TextView.Bounds.Width - 20, line3.Y), h.Window)!.Value;
        Point TopOf(Control c) => c.TranslatePoint(new Point(10, 10), h.Window)!.Value;

        // Text selected, its menu open, then a picture: the picture's menu, at once.
        h.Editor.Select(h.Text.IndexOf("Some", StringComparison.Ordinal), 10);
        RightClick(h, onWords);
        Assert.True(menu.IsOpen);
        Assert.DoesNotContain("Show in Folder", Headers(menu));
        RightClick(h, Center(h, Tiles()[1]));
        Assert.True(menu.IsOpen);
        Assert.Equal("Show in Folder", Headers(menu)[0]);
        Assert.Equal("![dawn](img/dawn.png)", h.Editor.SelectedText);

        // One picture's menu open, then the other picture: the other one's menu.
        RightClick(h, TopOf(Tiles()[0]));
        Assert.True(menu.IsOpen);
        Assert.Equal("Show in Folder", Headers(menu)[0]);
        Assert.Equal("![sunset](img/sunset.png)", h.Editor.SelectedText);

        // Then the text again: no picture items.
        RightClick(h, onWords);
        Assert.True(menu.IsOpen);
        Assert.DoesNotContain("Show in Folder", Headers(menu));
        menu.Close();
        h.Settle();

        // Closed with Escape between two right-clicks on a picture: it opens again every time.
        for (var i = 0; i < 3; i++)
        {
            RightClick(h, TopOf(Tiles()[i % 2]));
            Assert.True(menu.IsOpen, $"right-click {i}");
            Assert.Equal("Show in Folder", Headers(menu)[0]);
            menu.Close();
            h.Settle();
        }
    }

    [AvaloniaFact]
    public void The_viewers_menu_opens_when_the_right_button_is_let_go()
    {
        using var h = new WikiHarness(Folder, open: "Trips/Lake.md");
        Click(h, Center(h, Tile(h)));
        var viewer = View(h).Viewer!;
        for (var i = 0; i < 100 && viewer.Scale <= 0; i++) h.Settle(minMs: 10);
        var at = viewer.TranslatePoint(new Point(viewer.Bounds.Width / 2, viewer.Bounds.Height / 3), h.Window)!.Value;
        h.Window.MouseDown(at, MouseButton.Right);
        h.Settle();
        Assert.Null(viewer.Menu);
        h.Window.MouseUp(at, MouseButton.Right);
        h.Settle();
        var first = viewer.Menu;
        Assert.True(first?.IsOpen);
        Assert.Equal("Show in Folder", first!.Items.OfType<MenuItem>().First().Header);
        Assert.True(viewer.IsOpen); // still zoomed in: a right-click does not close it
        // A second right-click, the first menu still open: a menu again.
        h.Window.MouseDown(at, MouseButton.Right);
        h.Settle();
        h.Window.MouseUp(at, MouseButton.Right);
        h.Settle();
        Assert.True(viewer.Menu?.IsOpen);
        Assert.True(viewer.IsOpen);
        viewer.Menu!.Close();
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
    public async Task Pictures_show_before_and_after_markdown_renders_and_binary_files_give_their_sizes()
    {
        var root = Path.Combine(Path.GetTempPath(), "avamux-commit-preview-" + Guid.NewGuid().ToString("N")[..8]);
        var dir = Path.Combine(root, "repo");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(root, "home"));
        var services = new AppServices(new AppPaths(Path.Combine(root, "data"), Path.Combine(root, "home"), root));
        typeof(App).GetProperty(nameof(App.Services))!.SetValue(null, services);
        async Task<string> Git(params string[] args) { var r = await Shell.RunAsync("git", args, dir); Assert.True(r.ExitCode == 0, r.Stderr); return r.Stdout; }
        void Picture(string name, int w, int h) { using var b = WikiHarness.Picture(w, h); b.Save(Path.Combine(dir, name), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default); }
        await Git("init", "-q", "-b", "main");
        await Git("config", "user.email", "t@example.com"); await Git("config", "user.name", "T"); await Git("config", "commit.gpgsign", "false");
        Picture("a-photo.png", 40, 20);
        File.WriteAllText(Path.Combine(dir, "b-notes.md"), "# Notes\n\nOld words.\n");
        File.WriteAllBytes(Path.Combine(dir, "c-data.bin"), new byte[2048]);
        await Git("add", "."); await Git("commit", "-q", "-m", "first");
        Picture("a-photo.png", 60, 30);
        await Git("add", "a-photo.png"); // staged: HEAD against the index
        File.WriteAllText(Path.Combine(dir, "b-notes.md"), "# Notes\n\nNew **words**.\n");
        File.WriteAllBytes(Path.Combine(dir, "c-data.bin"), new byte[4096]);
        var repo = await services.Repos.AddAsync(dir);
        var window = new CommitWindow(repo, everything: true) { Width = 1300, Height = 800 };
        window.Show();
        try
        {
            var page = window.Page;
            var list = (ListBox)typeof(RepositoriesPage).GetField("_list", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(page)!;
            ListBoxItem Row(string path) => list.Items.OfType<ListBoxItem>().First(i => i.Tag?.GetType().Name == "ChangeRef" && i.Tag.ToString()!.Contains(path, StringComparison.Ordinal));
            var host = (ContentControl)typeof(RepositoriesPage).GetField("_previewHost", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(page)!;
            Until(window, () => list.Items.OfType<ListBoxItem>().Count(i => i.Tag?.GetType().Name == "ChangeRef") == 3);
            IEnumerable<string?> Texts() => host.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Inlines is { Count: > 0 } inlines ? string.Concat(inlines.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text)) : t.Text);
            Button Mode(string name) => page.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == name);

            // The picture: before and after side by side, with their sizes; Diff and File have nothing to offer for it.
            list.SelectedItem = Row("a-photo.png");
            Until(window, () => host.IsVisible && host.GetVisualDescendants().OfType<Image>().Count() == 2);
            Assert.Contains("40 × 20 → 60 × 30", string.Join("|", Texts()));
            Assert.Contains("Before", Texts());
            Assert.Contains("After", Texts());
            Assert.False(Mode("Diff").IsVisible);
            if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { Length: > 0 } caps) { Settle(window, 300); window.CaptureRenderedFrame()?.Save(Path.Combine(caps, "commit-picture.png")); }

            // A click on the after picture zooms in on it; Escape lets go of it without closing the window.
            var after = host.GetVisualDescendants().OfType<Border>().Where(b => b.Tag as string == "picture").Last();
            var at = after.TranslatePoint(new Point(after.Bounds.Width / 2, after.Bounds.Height / 2), window)!.Value;
            window.MouseDown(at, MouseButton.Left); window.MouseUp(at, MouseButton.Left);
            Settle(window, 100);
            Assert.NotNull(page.Viewer);
            Assert.Equal(new PixelSize(60, 30), ((Avalonia.Media.Imaging.Bitmap)page.Viewer!.GetVisualDescendants().OfType<Image>().First().Source!).PixelSize);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Settle(window, 100);
            Assert.Null(page.Viewer);
            Assert.True(window.IsVisible);

            // Markdown: Diff by default, and Preview renders it.
            list.SelectedItem = Row("b-notes.md");
            Until(window, () => !host.IsVisible && Mode("Preview").IsVisible);
            Mode("Preview").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(window, () => host.IsVisible);
            Assert.Contains("Notes", Texts());
            if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { Length: > 0 } caps2) { Settle(window, 300); window.CaptureRenderedFrame()?.Save(Path.Combine(caps2, "commit-markdown.png")); }
            Assert.DoesNotContain(Texts(), t => t?.Contains("**", StringComparison.Ordinal) == true);
            Mode("Diff").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(window, () => !host.IsVisible);

            // A binary file: its size before and after under git's "Binary files differ".
            list.SelectedItem = Row("c-data.bin");
            var diff = (ListBox)typeof(RepositoriesPage).GetField("_diff", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(page)!;
            Until(window, () => diff.ItemsSource?.Cast<object>().Any(r => r.ToString()!.Contains("2 KB → 4 KB", StringComparison.Ordinal)) == true);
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
