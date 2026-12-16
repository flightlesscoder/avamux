using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avamux.Core.OpenWith;
using Avamux.Views;

namespace Avamux.UiTests;

/// <summary>Opening files from inside avamux, and the recent list (the Open button, the wiki's Recent view, Open Recent…).</summary>
public sealed class OpenRecentTests
{
    private static void Pages(WikiHarness w)
    {
        w.Wiki.Write("Home", "# Home\n");
        w.Wiki.Write("Ideas", "# Ideas\n");
    }

    private static void Pump(WikiHarness h, int ms = 150)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        do { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); h.Window.UpdateLayout(); Thread.Sleep(15); } while (watch.ElapsedMilliseconds < ms);
    }

    private static string Outside(WikiHarness h, string name, string text)
    {
        var path = Path.Combine(h.Root, "home", name);
        File.WriteAllText(path, text);
        return path;
    }

    private static ListBoxItem? Entry(MainWindow main, string key) =>
        main.GetVisualDescendants().OfType<ListBoxItem>().FirstOrDefault(i => (i.Tag as string) == key);

    [AvaloniaFact]
    public void The_Open_entry_opens_its_menu_keeps_the_page_selected_and_goes_with_its_setting()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        var main = new MainWindow();
        main.Show();
        try
        {
            main.Navigate("wiki");
            h.Settle();
            var open = Entry(main, "open");
            Assert.NotNull(open);
            open!.FindAncestorOfType<ListBox>()!.SelectedItem = open;
            Pump(h);
            Assert.NotNull(OpenMenu.Current);
            Assert.True(Entry(main, "wiki")!.IsSelected);
            Assert.False(open.IsSelected);
            Assert.Equal("wiki", main.CurrentPage);
            OpenMenu.Current!.Hide();
            // Not one of the pages to go to.
            Assert.DoesNotContain(main.Destinations(), d => d.Key == "open");

            h.Services.Config.Set("recent.navButton", JsonValue.Create(false));
            Pump(h, 300);
            Assert.Null(Entry(main, "open"));
            h.Services.Config.Set("recent.navButton", JsonValue.Create(true));
            Pump(h, 300);
            Assert.NotNull(Entry(main, "open"));
        }
        finally
        {
            OpenMenu.Current?.Hide();
            main.Close();
        }
    }

    [AvaloniaFact]
    public async Task Files_opened_go_on_the_list_and_wiki_pages_below_them()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        var notes = Outside(h, "notes.md", "# Notes\n");
        var query = Outside(h, "q.sql", "select 1;\n");
        try
        {
            await OpenFiles.OpenAsync(notes);
            await OpenFiles.OpenAsync(query);
            Pump(h);
            h.Page.Open("Ideas.md");
            h.Settle();
            var recent = h.Services.Recent;
            Assert.Equal(("markdown", "editor"), (recent.Find(notes)!.Kind, recent.Find(notes)!.Action));
            Assert.Equal([query, notes], recent.Items(RecentFiles.Files).Select(i => i.Path));
            Assert.Equal("Ideas.md", recent.Items(RecentFiles.Wiki)[0].Path);

            // The list shows files first, then the wiki pages under a divider.
            var list = new RecentList();
            var window = new Window { Width = 400, Height = 500, Content = list };
            window.Show();
            Pump(h);
            Assert.Equal([query, notes, "Ideas.md", "Home.md"], list.Shown.Select(i => i.Path));
            Assert.Contains(list.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Wiki pages");
            // Which groups show is up to the settings.
            h.Services.Config.Set("recent.wikiPages", JsonValue.Create(1));
            h.Services.Config.Set("recent.showFiles", JsonValue.Create(false));
            Pump(h, 300);
            Assert.Equal(["Ideas.md"], list.Shown.Select(i => i.Path));
            window.Close();
        }
        finally { foreach (var w in WikiWindow.All.ToList()) w.Close(); }
    }

    [AvaloniaFact]
    public async Task A_file_avamux_cannot_open_gets_a_window_saying_what_it_is_and_stays_off_the_list()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        var blob = Path.Combine(h.Root, "home", "thing.bin");
        File.WriteAllBytes(blob, [1, 0, 2, 0, 3]);
        OpenFiles.DialogOwner = h.Window;
        try
        {
            var opening = OpenFiles.OpenAsync(blob);
            Pump(h, 400);
            var dialog = Assert.Single(h.Window.OwnedWindows.OfType<AppWindow>());
            Assert.Equal("avamux cannot open this file", dialog.Title);
            var texts = dialog.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToList();
            Assert.Contains(texts, t => t.Contains("no way to open thing.bin"));
            // What it is, once the system has said (the size always).
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (!dialog.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "5 bytes") && watch.ElapsedMilliseconds < 8000) Pump(h, 50);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "5 bytes");
            dialog.GetVisualDescendants().OfType<Button>().First(b => (b.Content as string) == "Close").Command?.Execute(null);
            dialog.Close();
            await opening;
            Assert.Empty(WikiWindow.All);
            Assert.Null(h.Services.Recent.Find(blob));
        }
        finally { OpenFiles.DialogOwner = null; }
    }

    [AvaloniaFact]
    public async Task Opening_what_is_gone_or_unreadable_fails_quietly()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        var notes = Outside(h, "gone.md", "# Gone\n");
        await OpenFiles.OpenAsync(notes);
        Pump(h);
        foreach (var w in WikiWindow.All.ToList()) w.Close();
        File.Delete(notes);
        await OpenFiles.OpenAllAsync([notes]);
        // Still listed (it may be on a drive that is not there now), shown as gone.
        Assert.False(RecentFiles.Exists(h.Services.Recent.Find(notes)!));

        if (!OperatingSystem.IsWindows())
        {
            var locked = Outside(h, "locked.md", "# Locked\n");
            File.SetUnixFileMode(locked, UnixFileMode.None);
            try
            {
                var readable = true;
                try { using var _ = File.OpenRead(locked); } catch (UnauthorizedAccessException) { readable = false; }
                if (!readable)
                {
                    await OpenFiles.OpenAllAsync([locked]);
                    Pump(h);
                    Assert.Empty(WikiWindow.All);
                    Assert.Null(h.Services.Recent.Find(locked));
                }
            }
            finally { File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        }
    }

    [AvaloniaFact]
    public void The_wiki_sidebar_Recent_view_is_off_by_default_and_follows_its_setting()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        h.Page.Open("Ideas.md");
        h.Settle();
        Assert.False(h.Page.RecentTab.IsVisible);
        h.Page.ShowPane("recent");
        Assert.True(h.Page.IsShowingExplorer); // not while it is off

        h.Services.Config.Set("recent.wikiSidebar", JsonValue.Create(true));
        Pump(h, 300);
        Assert.True(h.Page.RecentTab.IsVisible);
        h.Page.ShowPane("recent");
        Pump(h);
        Assert.True(h.Page.RecentPane.IsVisible);
        Assert.Equal(["Ideas.md", "Home.md"], h.Page.RecentPane.Shown.Select(i => i.Path));
        // A wiki page picked there opens in this wiki.
        _ = OpenFiles.OpenRecentAsync(h.Page.RecentPane.Shown[1], wiki: h.Page);
        h.Settle();
        Assert.Equal("Home.md", h.Page.CurrentPath);

        h.Services.Config.Set("recent.wikiSidebar", JsonValue.Create(false));
        Pump(h, 300);
        Assert.False(h.Page.RecentTab.IsVisible);
        Assert.True(h.Page.IsShowingExplorer);
    }

    [AvaloniaFact]
    public void The_Open_menu_has_the_pickers_a_drop_zone_and_the_list_with_pinned_and_gone_entries()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        var plan = Outside(h, "plan.md", "# Plan\n");
        var gone = Outside(h, "old.sql", "select 1;\n");
        var recent = h.Services.Recent;
        recent.Note(gone, "sql", "editor");
        recent.Note(Path.Combine(h.Root, "home"), "folders", "terminal");
        recent.Note(plan, "markdown", "editor");
        recent.Pin(gone, true);
        File.Delete(gone);
        h.Page.Open("Ideas.md");
        h.Settle();
        var closed = 0;
        var (panel, list, _) = OpenMenu.Build(() => closed++, h.Window);
        var window = new Window { Width = 420, Height = 560, Content = new Border { Padding = new Avalonia.Thickness(10), Child = panel } };
        window.Show();
        Pump(h, 300);
        var texts = panel.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToList();
        Assert.Contains("Open File…", texts);
        Assert.Contains("Open Folder…", texts);
        Assert.Contains("Drop files or folders here to open them", texts);
        Assert.Contains(texts, t => t.StartsWith("Not there any more", StringComparison.Ordinal));
        // Pinned first (gone or not), then newest first; wiki pages under the divider.
        Assert.Equal([gone, plan, Path.Combine(h.Root, "home"), "Ideas.md", "Home.md"], list.Shown.Select(i => i.Path));
        if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { Length: > 0 } dir)
        {
            window.CaptureRenderedFrame()?.Save(Path.Combine(dir, "open-menu.png"));
            h.Services.Config.Set("recent.wikiSidebar", JsonValue.Create(true));
            Pump(h, 300);
            h.Page.ShowPane("recent");
            Pump(h, 300);
            h.Window.CaptureRenderedFrame()?.Save(Path.Combine(dir, "wiki-recent.png"));
        }
        window.Close();
        Assert.Equal(0, closed);
    }

    [AvaloniaFact]
    public void Open_File_Open_Folder_and_Open_Recent_are_commands_with_keys()
    {
        using var h = new WikiHarness(Pages, open: "Home.md");
        var all = CommandCatalog.All();
        Assert.Equal("o o", all.Single(c => c.Id == "open.file").Keys);
        Assert.Equal("o d", all.Single(c => c.Id == "open.folder").Keys);
        var recent = all.Single(c => c.Id == "open.recent");
        Assert.Equal("o r", recent.Keys);
        h.Page.Open("Ideas.md");
        h.Settle();
        var picks = recent.Pick!(null!) ?? [];
        Assert.Equal(["Ideas", "Home"], picks.Select(p => p.Title));
        Assert.IsType<RecentItem>(picks[0].Value);
    }
}
