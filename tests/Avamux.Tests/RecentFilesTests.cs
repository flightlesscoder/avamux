using System.Text.Json.Nodes;
using System.Xml.Linq;
using Avamux.Core;
using Avamux.Core.Commands;
using Avamux.Core.Config;
using Avamux.Core.OpenWith;

namespace Avamux.Tests;

public class RecentFilesTests
{
    private sealed class FakeSystemList : ISystemRecentList
    {
        public List<(string Path, string Mime, bool Folder)> Added { get; } = [];
        public string Name => "the fake list";
        public void Add(string fullPath, string mimeType, bool folder) => Added.Add((fullPath, mimeType, folder));
        public int RemoveOurs() { var n = Added.Count; Added.Clear(); return n; }
    }

    private static (RecentFiles Recent, RecentSettings Settings, FakeSystemList System) Make(Sandbox box, Action<RecentSettings>? set = null)
    {
        var settings = new RecentSettings();
        set?.Invoke(settings);
        var system = new FakeSystemList();
        return (new RecentFiles(box.Paths, () => settings, system), settings, system);
    }

    private static string File_(Sandbox box, string name, string text = "x")
    {
        var p = box.Home(name);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        return p;
    }

    [Fact]
    public void Newest_comes_first_each_path_once_and_the_list_keeps_to_its_limit()
    {
        using var box = new Sandbox();
        var (recent, _, _) = Make(box, s => s.Limit = 3);
        var a = File_(box, "a.md"); var b = File_(box, "b.sql"); var c = File_(box, "c.txt"); var d = File_(box, "d.cs");
        recent.Note(a, "markdown", "editor");
        recent.Note(b, "sql", "editor");
        recent.Note(a, "markdown", "editor");
        Assert.Equal([a, b], recent.Items().Select(i => i.Path));
        Assert.Equal(2, recent.Find(a)!.Count);
        recent.Note(c, "text", "editor");
        recent.Note(d, "csharp", "interactive");
        // b was the oldest of four: it goes.
        Assert.Equal([d, c, a], recent.Items().Select(i => i.Path));
        Assert.Equal("interactive", recent.Find(d)!.Action);
        // Folders are a group of their own, with a limit of their own.
        recent.Note(box.Paths.HomeDir, "folders", "terminal");
        Assert.Equal(RecentFiles.Folders, recent.Find(box.Paths.HomeDir)!.Group);
        Assert.Equal(3, recent.Items(RecentFiles.Files).Count);
    }

    [Fact]
    public void Pinned_items_stay_on_top_beyond_the_limit_and_through_clearing()
    {
        using var box = new Sandbox();
        var (recent, _, _) = Make(box, s => s.Limit = 2);
        var a = File_(box, "a.md"); var b = File_(box, "b.md"); var c = File_(box, "c.md");
        recent.Note(a, "markdown", "editor");
        Assert.True(recent.Pin(a, true));
        recent.Note(b, "markdown", "editor");
        recent.Note(c, "markdown", "editor");
        Assert.Equal([a, c, b], recent.Items().Select(i => i.Path));
        Assert.Equal(2, recent.Clear());
        Assert.Equal([a], recent.Items().Select(i => i.Path));
        Assert.Equal(1, recent.Clear(pinnedToo: true));
        Assert.Empty(recent.Items());
        Assert.False(recent.Pin(a, true));
    }

    [Fact]
    public void The_list_is_kept_between_runs_and_nothing_goes_on_it_while_it_is_off()
    {
        using var box = new Sandbox();
        var a = File_(box, "a.md");
        {
            var (recent, settings, _) = Make(box);
            recent.Note(a, "markdown", "editor");
            recent.NoteWiki("Home.md");
            settings.Enabled = false;
            recent.Note(File_(box, "b.md"), "markdown", "editor");
            recent.NoteWiki("Other.md");
        }
        var (again, _, _) = Make(box);
        Assert.Equal([a], again.Items(RecentFiles.Files).Select(i => i.Path));
        Assert.Equal(["Home.md"], again.Items(RecentFiles.Wiki).Select(i => i.Path));
    }

    [Fact]
    public void Wiki_pages_are_their_own_group_shown_below_and_follow_renames()
    {
        using var box = new Sandbox();
        var (recent, settings, _) = Make(box, s => s.WikiPages = 2);
        var a = File_(box, "a.md");
        recent.Note(a, "markdown", "editor");
        recent.Note(box.Paths.HomeDir, "folders", "terminal");
        recent.NoteWiki("Notes/One.md");
        recent.NoteWiki("Two.md");
        recent.NoteWiki("Two.md"); // shown again: not opened again
        recent.NoteWiki("Three.md");
        recent.NoteWiki("@file/abc/x.md"); // a file outside the wiki is noted as a file, not here
        Assert.Equal(1, recent.Find("Two.md")!.Count);
        var (outside, wiki) = recent.Shown();
        Assert.Equal([box.Paths.HomeDir, a], outside.Select(i => i.Path));
        Assert.Equal(["Three.md", "Two.md"], wiki.Select(i => i.Path));
        settings.ShowFolders = false;
        settings.WikiPages = 0;
        (outside, wiki) = recent.Shown();
        Assert.Equal([a], outside.Select(i => i.Path));
        Assert.Empty(wiki);

        recent.RenameWiki("Notes", "Archive/Notes");
        Assert.NotNull(recent.Find("Archive/Notes/One.md"));
        Assert.Equal("One", recent.Find("Archive/Notes/One.md")!.Name);
        recent.ForgetWiki("Archive");
        Assert.Null(recent.Find("Archive/Notes/One.md"));
    }

    [Fact]
    public void The_system_list_hears_of_files_only_when_switched_on()
    {
        using var box = new Sandbox();
        var (recent, settings, system) = Make(box);
        var a = File_(box, "a.md");
        recent.Note(a, "markdown", "editor");
        Assert.Empty(system.Added);
        settings.AddToSystem = true;
        recent.Note(a, "markdown", "editor");
        recent.Note(box.Paths.HomeDir, "folders", "terminal");
        recent.NoteWiki("Home.md"); // wiki pages stay avamux's own
        Assert.Equal([(a, "text/markdown", false), (box.Paths.HomeDir, "inode/directory", true)], system.Added);
        Assert.Equal("Took 2 entries avamux added off the fake list.", recent.RemoveFromSystem());
    }

    [Fact]
    public void Mime_types_come_from_the_name_then_the_kind()
    {
        Assert.Equal("text/markdown", RecentFiles.MimeOf("markdown", "/x/a.md"));
        Assert.Equal("application/sql", RecentFiles.MimeOf("sql", "/x/q.sql"));
        Assert.Equal("text/x-patch", RecentFiles.MimeOf("patches", "/x/fix.patch"));
        Assert.Equal("audio/mpeg", RecentFiles.MimeOf(null, "/x/song.mp3"));
        Assert.Equal("application/octet-stream", RecentFiles.MimeOf(null, "/x/blob.bin"));
    }

    private sealed class OpeningHost : NullAppHost, IAppHost
    {
        public List<(IReadOnlyList<string> Paths, string? Action)> Files { get; } = [];
        public List<string> Pages { get; } = [];
        void IAppHost.OpenFiles(IReadOnlyList<string> paths, string? action) => Files.Add((paths, action));
        public override void OpenWikiPage(string path) => Pages.Add(path);
    }

    [Fact]
    public async Task Commands_list_open_pin_remove_and_clear()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        var host = new OpeningHost();
        app.Host = host;
        var registry = CommandRegistry.Build(null);
        async Task<JsonNode> Run(params string[] args)
        {
            var parsed = CliParser.Parse(registry, args);
            Assert.Null(parsed.Error);
            var r = await app.Commands.ExecuteAsync(parsed.Command!.Name, parsed.Args);
            Assert.True(r["ok"]!.GetValue<bool>(), r.ToJsonString());
            return r["result"]!;
        }
        var patch = File_(box, "fix.patch", "diff --git a/x b/x\n");
        var notes = File_(box, "notes.md", "# Notes\n");
        app.Wiki.Write("Home", "# Home\n");
        app.Recent.Note(patch, "patches", "apply");
        app.Recent.Note(notes, "markdown", "editor");
        app.Recent.NoteWiki("Home.md");

        var list = (await Run("recent", "list")).AsArray();
        Assert.Equal([notes, patch, "Home.md"], list.Select(i => i!["path"]!.GetValue<string>()));
        Assert.True(list[2]!["exists"]!.GetValue<bool>());

        // Again the way it was opened last, unless told otherwise; a wiki page on the Wiki page.
        await Run("recent", "open", "2");
        Assert.Equal([patch], host.Files[^1].Paths);
        Assert.Equal("apply", host.Files[^1].Action);
        await Run("recent", "open", "fix.patch", "--as", "editor");
        Assert.Equal("editor", host.Files[^1].Action);
        await Run("recent", "open", "1", "--group", "wiki");
        Assert.Equal(["Home.md"], host.Pages);

        // Opened by another program (avim notes what nvim reads): to the top, opening again as that program.
        var added = await Run("recent", "add", notes, "--as", "avim");
        Assert.Equal("avim", added["as"]!.GetValue<string>());
        await Run("recent", "open", "1");
        Assert.Equal("avim", host.Files[^1].Action);

        await Run("recent", "pin", patch);
        Assert.Equal(patch, (await Run("recent", "list", "--group", "files")).AsArray()[0]!["path"]!.GetValue<string>());
        await Run("recent", "remove", "notes.md");
        Assert.Null(app.Recent.Find(notes));
        await Run("recent", "clear");
        Assert.Equal([patch], app.Recent.Items().Select(i => i.Path));

        // A file that went away is said so.
        File.Delete(patch);
        var gone = await app.Commands.ExecuteAsync("recent open", CliParser.Parse(registry, ["recent", "open", "1"]).Args);
        Assert.False(gone["ok"]!.GetValue<bool>());
        Assert.Contains("not there any more", gone.ToJsonString());
    }
}

public class XbelRecentListTests
{
    private static readonly XNamespace Bm = "http://www.freedesktop.org/standards/desktop-bookmarks";

    private const string OtherApps = """
        <?xml version="1.0" encoding="UTF-8"?>
        <xbel version="1.0"
              xmlns:bookmark="http://www.freedesktop.org/standards/desktop-bookmarks"
              xmlns:mime="http://www.freedesktop.org/standards/shared-mime-info"
        >
          <bookmark href="file:///tmp/shared.txt" added="2026-01-01T10:00:00.000000Z" modified="2026-01-01T10:00:00.000000Z" visited="2026-01-01T10:00:00.000000Z">
            <info>
              <metadata owner="http://freedesktop.org">
                <mime:mime-type type="text/plain"/>
                <bookmark:applications>
                  <bookmark:application name="gedit" exec="&apos;gedit %u&apos;" modified="2026-01-01T10:00:00.000000Z" count="3"/>
                </bookmark:applications>
              </metadata>
            </info>
          </bookmark>
          <bookmark href="file:///tmp/theirs.pdf" added="2026-01-01T10:00:00.000000Z" modified="2026-01-01T10:00:00.000000Z" visited="2026-01-01T10:00:00.000000Z">
            <info>
              <metadata owner="http://freedesktop.org">
                <mime:mime-type type="application/pdf"/>
                <bookmark:applications>
                  <bookmark:application name="okular" exec="&apos;okular %u&apos;" modified="2026-01-01T10:00:00.000000Z" count="1"/>
                </bookmark:applications>
              </metadata>
            </info>
          </bookmark>
        </xbel>
        """;

    private static XElement? Bookmark(string file, string href) => XDocument.Load(file).Root!.Elements("bookmark").FirstOrDefault(b => (string?)b.Attribute("href") == href);
    private static IEnumerable<string> Apps(XElement mark) => mark.Descendants(Bm + "application").Select(a => (string)a.Attribute("name")!);

    [Fact]
    public void A_new_file_is_made_for_its_owner_only_and_reads_as_a_bookmark_file()
    {
        using var box = new Sandbox();
        var file = Path.Combine(box.Root, "share", "recently-used.xbel");
        var list = new XbelRecentList(file, "avamux", "/opt/avamux --open %u");
        list.Add("/tmp/a b.md", "text/markdown", false);
        list.Add("/tmp/a b.md", "text/markdown", false);
        var mark = Bookmark(file, "file:///tmp/a%20b.md")!;
        Assert.Equal(["avamux"], Apps(mark));
        var app = mark.Descendants(Bm + "application").Single();
        Assert.Equal("'/opt/avamux --open %u'", (string)app.Attribute("exec")!);
        Assert.Equal("2", (string)app.Attribute("count")!);
        Assert.Equal("text/markdown", (string)mark.Descendants(XNamespace.Get("http://www.freedesktop.org/standards/shared-mime-info") + "mime-type").Single().Attribute("type")!);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{6}Z$", (string)mark.Attribute("visited")!);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, ".recently-used*"));
    }

    [Fact]
    public void Adding_and_taking_back_leave_other_apps_entries_alone()
    {
        using var box = new Sandbox();
        var file = Path.Combine(box.Root, "recently-used.xbel");
        File.WriteAllText(file, OtherApps);
        var list = new XbelRecentList(file, "avamux", "avamux --open %u");
        list.Add("/tmp/shared.txt", "text/plain", false);
        list.Add("/tmp/mine.sql", "application/sql", false);
        Assert.Equal(["gedit", "avamux"], Apps(Bookmark(file, "file:///tmp/shared.txt")!));
        Assert.Equal(["okular"], Apps(Bookmark(file, "file:///tmp/theirs.pdf")!));
        Assert.NotNull(Bookmark(file, "file:///tmp/mine.sql"));

        Assert.Equal(2, list.RemoveOurs());
        Assert.Equal(["gedit"], Apps(Bookmark(file, "file:///tmp/shared.txt")!));
        Assert.Equal("3", (string)Bookmark(file, "file:///tmp/shared.txt")!.Descendants(Bm + "application").Single().Attribute("count")!);
        Assert.Null(Bookmark(file, "file:///tmp/mine.sql"));
        Assert.NotNull(Bookmark(file, "file:///tmp/theirs.pdf"));
        Assert.Equal(0, list.RemoveOurs());
    }

    [Fact]
    public void A_file_that_is_not_a_bookmark_file_is_left_as_it_is()
    {
        using var box = new Sandbox();
        var file = Path.Combine(box.Root, "recently-used.xbel");
        File.WriteAllText(file, "<xbel><bookmark");
        var list = new XbelRecentList(file, "avamux", "avamux --open %u");
        Assert.Throws<InvalidOperationException>(() => list.Add("/tmp/a.md", "text/markdown", false));
        Assert.Equal("<xbel><bookmark", File.ReadAllText(file));
    }

    [Fact]
    public void The_oldest_bookmarks_go_when_the_file_is_full()
    {
        using var box = new Sandbox();
        var file = Path.Combine(box.Root, "recently-used.xbel");
        File.WriteAllText(file, OtherApps);
        var list = new XbelRecentList(file, "avamux", "avamux --open %u", keep: 2);
        list.Add("/tmp/new.md", "text/markdown", false);
        var hrefs = XDocument.Load(file).Root!.Elements("bookmark").Select(b => (string)b.Attribute("href")!).ToList();
        Assert.Equal(2, hrefs.Count);
        Assert.Contains("file:///tmp/new.md", hrefs);
    }
}
