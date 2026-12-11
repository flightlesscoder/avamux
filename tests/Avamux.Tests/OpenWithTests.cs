using System.Xml.Linq;
using Avamux.Core;
using Avamux.Core.Events;
using Avamux.Core.OpenWith;
using Avamux.Core.Repos;

namespace Avamux.Tests;

public class FileKindTests
{
    [Fact]
    public void Files_get_their_kind_by_name_and_folders_by_being_folders()
    {
        using var box = new Sandbox();
        string F(string name, string text = "x") { var p = box.Home(name); File.WriteAllText(p, text); return p; }
        Assert.Equal("folders", FileKinds.Of(box.Paths.HomeDir)?.Id);
        Assert.Equal("markdown", FileKinds.Of(F("a.md"))?.Id);
        Assert.Equal("csharp", FileKinds.Of(F("Program.cs"))?.Id);
        Assert.Equal("csharp", FileKinds.Of(F("tool.csx"))?.Id);
        Assert.Equal("sql", FileKinds.Of(F("q.SQL"))?.Id);
        Assert.Equal("html", FileKinds.Of(F("i.html"))?.Id);
        Assert.Equal("styles", FileKinds.Of(F("s.css"))?.Id);
        Assert.Equal("styles", FileKinds.Of(F("app.js"))?.Id);
        Assert.Equal("pictures", FileKinds.Of(F("p.png"))?.Id);
        Assert.Equal("pdf", FileKinds.Of(F("d.pdf"))?.Id);
        Assert.Equal("calendar", FileKinds.Of(F("invite.ics"))?.Id);
        Assert.Equal("patches", FileKinds.Of(F("1234.patch"))?.Id);
        Assert.Equal("patches", FileKinds.Of(F("x.diff"))?.Id);
        Assert.Equal("text", FileKinds.Of(F("notes.txt"))?.Id);
        Assert.Equal("text", FileKinds.Of(F("main.py"))?.Id);
        Assert.Equal("text", FileKinds.Of(F("README"))?.Id); // no extension, but text inside
        Assert.Null(FileKinds.Of(F("blob.bin", "a\0b")));
        Assert.Null(FileKinds.Of(F("song.mp3")));
    }

    [Fact]
    public void Ways_to_open_include_plugin_handlers_and_ask_each_time_only_when_there_is_a_choice()
    {
        var sql = FileKinds.Find("sql")!;
        Assert.Equal(["editor"], FileKinds.ActionsFor(sql, []).Select(a => a.Id));
        var data = new Avamux.Plugins.PluginFileHandler { Id = "data", Kind = "sql", Title = "Data page", Open = _ => Task.CompletedTask };
        var other = new Avamux.Plugins.PluginFileHandler { Id = "x", Kind = "pdf", Title = "X", Open = _ => Task.CompletedTask };
        var actions = FileKinds.ActionsFor(sql, [data, other]);
        Assert.Equal(["editor", "data", "choose"], actions.Select(a => a.Id));
        // A setting that names a way that is not there (the plugin is off) falls back to the first.
        Assert.Equal("editor", FileKinds.Pick(sql, FileKinds.ActionsFor(sql, []), "data").Id);
        Assert.Equal("data", FileKinds.Pick(sql, actions, "DATA").Id);
        Assert.Equal(["terminal", "repository", "diskmap", "choose"], FileKinds.ActionsFor(FileKinds.Find("folders")!, []).Select(a => a.Id));
    }

    [Fact]
    public void Every_kind_with_a_choice_has_a_setting_whose_default_is_one_of_its_ways()
    {
        var settings = new Avamux.Core.Config.OpenWithSettings();
        foreach (var kind in FileKinds.All)
        {
            var actions = FileKinds.ActionsFor(kind, []);
            if (actions.Count > 1) Assert.Contains(settings.For(kind.Id), actions.Select(a => a.Id));
            if (actions.Count > 1 || kind.Id == "sql") Assert.NotNull(Avamux.Core.Config.ConfigService.Canonical(kind.SettingKey));
        }
    }
}

public class IcsImportTests
{
    private static string Ics(params string[] lines) => "BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + string.Join("\r\n", lines) + "\r\nEND:VCALENDAR\r\n";

    [Fact]
    public void Reads_title_place_notes_and_times_with_folded_lines_and_escapes()
    {
        var events = IcsImport.Read(Ics(
            "BEGIN:VEVENT", "UID:abc@example.com", "SUMMARY:Team sync\\, weekly", "LOCATION:Room 4", "DESCRIPTION:Line one\\nLine",
            "  two", "DTSTART:20261215T090000", "DTEND:20261215T093000",
            "BEGIN:VALARM", "TRIGGER:-PT15M", "DESCRIPTION:Reminder", "END:VALARM", "END:VEVENT"));
        var e = Assert.Single(events).Item;
        Assert.Equal("Team sync, weekly", e.Title);
        Assert.Equal("Room 4", e.Location);
        Assert.Equal("Line one\nLine two", e.Notes);
        Assert.Equal("abc@example.com", e.Uid);
        Assert.Equal(new DateTime(2026, 12, 15, 9, 0, 0), e.Start);
        Assert.Equal(new DateTime(2026, 12, 15, 9, 30, 0), e.End);
        Assert.Equal(EventKind.Calendar, e.Kind);
        Assert.Equal(DateTimeKind.Unspecified, e.Start.Kind);
    }

    [Fact]
    public void Utc_and_named_zones_become_local_time()
    {
        var events = IcsImport.Read(Ics(
            "BEGIN:VEVENT", "SUMMARY:UTC", "DTSTART:20260701T120000Z", "DURATION:PT1H", "END:VEVENT",
            "BEGIN:VEVENT", "SUMMARY:Tokyo", "DTSTART;TZID=Asia/Tokyo:20260701T210000", "END:VEVENT",
            "BEGIN:VEVENT", "SUMMARY:Odd zone", "DTSTART;TZID=Not/AZone:20260701T080000", "END:VEVENT"));
        var utc = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc).ToLocalTime();
        Assert.Equal(utc, events[0].Item.Start);
        Assert.Equal(utc.AddHours(1), events[0].Item.End);
        Assert.Equal(utc, events[1].Item.Start); // 21:00 in Tokyo is 12:00 UTC
        Assert.Equal(new DateTime(2026, 7, 1, 8, 0, 0), events[2].Item.Start);
        Assert.Contains(events[2].Notes, n => n.Contains("Not/AZone"));
    }

    [Fact]
    public void All_day_events_end_on_their_last_day()
    {
        var events = IcsImport.Read(Ics(
            "BEGIN:VEVENT", "SUMMARY:Holiday", "DTSTART;VALUE=DATE:20261224", "DTEND;VALUE=DATE:20261227", "END:VEVENT",
            "BEGIN:VEVENT", "SUMMARY:One day", "DTSTART;VALUE=DATE:20261231", "END:VEVENT"));
        Assert.True(events[0].Item.AllDay);
        Assert.Equal(new DateTime(2026, 12, 24), events[0].Item.Start);
        Assert.Equal(new DateTime(2026, 12, 26, 23, 59, 59), events[0].Item.End);
        Assert.Equal(new DateTime(2026, 12, 31, 23, 59, 59), events[1].Item.End);
    }

    [Fact]
    public void Repeats_skipped_dates_and_what_could_not_be_carried_over()
    {
        var events = IcsImport.Read(Ics(
            "BEGIN:VEVENT", "SUMMARY:Standup", "DTSTART:20261214T093000", "RRULE:FREQ=WEEKLY;BYDAY=MO,WE,FR;COUNT=10", "EXDATE:20261216T093000,20261218T093000", "END:VEVENT",
            "BEGIN:VEVENT", "SUMMARY:Weekdays", "DTSTART:20261214T080000", "RRULE:FREQ=DAILY;BYDAY=MO,TU,WE,TH,FR;UNTIL=20261231", "END:VEVENT",
            "BEGIN:VEVENT", "SUMMARY:Second Tuesday", "DTSTART:20261208T100000", "RRULE:FREQ=MONTHLY;BYDAY=2TU", "END:VEVENT",
            "BEGIN:VEVENT", "SUMMARY:Moved one", "RECURRENCE-ID:20261216T093000", "DTSTART:20261216T110000", "END:VEVENT",
            "BEGIN:VEVENT", "SUMMARY:Gone", "STATUS:CANCELLED", "DTSTART:20261220T100000", "END:VEVENT"));
        Assert.Equal(4, events.Count); // the moved occurrence is not an event of its own
        var standup = events[0].Item;
        Assert.Equal(RecurrenceFreq.Weekly, standup.Recurrence.Freq);
        Assert.Equal([DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday], standup.Recurrence.Days);
        Assert.Equal(10, standup.Recurrence.Count);
        Assert.Equal([new DateOnly(2026, 12, 16), new DateOnly(2026, 12, 18)], standup.SkippedDates);
        Assert.Empty(events[0].Notes);

        var weekdays = events[1].Item;
        Assert.Equal(RecurrenceFreq.Weekly, weekdays.Recurrence.Freq);
        Assert.Equal(5, weekdays.Recurrence.Days.Count);
        Assert.Equal(new DateTime(2026, 12, 31, 23, 59, 59), weekdays.Recurrence.Until);

        Assert.Equal(RecurrenceFreq.Monthly, events[2].Item.Recurrence.Freq);
        Assert.Contains(events[2].Notes, n => n.Contains("BYDAY") || n.Contains("2TU"));
        Assert.Contains("Imported:", events[2].Item.Notes);

        Assert.False(events[3].Item.Enabled);
    }

    [Fact]
    public void Durations()
    {
        Assert.Equal(TimeSpan.FromMinutes(90), IcsImport.Duration("PT1H30M"));
        Assert.Equal(TimeSpan.FromDays(15), IcsImport.Duration("P2W1D"));
        Assert.Equal(TimeSpan.FromMinutes(-15), IcsImport.Duration("-PT15M"));
        Assert.Null(IcsImport.Duration("1H"));
    }
}

public class LinuxOpenWithTests
{
    /// <summary>A desktop whose gio says who opens what (anything not listed: nobody), with every tool run recorded.</summary>
    private sealed class FakeDesktop : IDisposable
    {
        public Sandbox Box { get; } = new();
        public Dictionary<string, string> Defaults { get; } = new() { ["text/plain"] = "org.kde.kate.desktop", ["inode/directory"] = "org.kde.dolphin.desktop" };
        public List<string> Ran { get; } = [];
        public bool HasGio { get; set; } = true;
        public LinuxOpenWith Platform { get; }
        public OpenWithService Service { get; }
        public string DataHome => Path.Combine(Box.Root, "share");
        public string ConfigHome => Path.Combine(Box.Root, "config");
        public string DesktopFile => Path.Combine(DataHome, "applications", "avamux.desktop");
        public string MimeApps => Path.Combine(ConfigHome, "mimeapps.list");

        public FakeDesktop()
        {
            Platform = new LinuxOpenWith(new LinuxOpenWith.Env(DataHome, ConfigHome, "/opt/my apps/avamux", Run));
            Service = new OpenWithService(Box.Paths, Platform);
        }

        private Task<(int, string, string)?> Run(string file, string[] args)
        {
            Ran.Add(file + " " + string.Join(' ', args));
            if (file == "gio")
            {
                if (!HasGio) return Task.FromResult<(int, string, string)?>(null);
                var type = args[1];
                // Parent types count, as with gio: a patch or C# file is text.
                var app = Defaults.GetValueOrDefault(type) ?? (type.StartsWith("text/x-", StringComparison.Ordinal) ? Defaults.GetValueOrDefault("text/plain") : null);
                return Task.FromResult<(int, string, string)?>((0, app is null ? $"No default applications for “{type}”\n" : $"Default application for “{type}”: {app}\nRegistered applications:\n\t{app}\n", ""));
            }
            if (file == "xdg-mime") return Task.FromResult<(int, string, string)?>(null);
            return Task.FromResult<(int, string, string)?>((0, "", ""));
        }

        public void Dispose() => Box.Dispose();
    }

    [Fact]
    public async Task Adding_makes_a_desktop_file_and_keeps_todays_defaults()
    {
        using var d = new FakeDesktop();
        var r = await d.Service.ApplyAsync(["folders", "patches", "calendar"]);
        var desk = File.ReadAllText(d.DesktopFile);
        Assert.Contains("MimeType=inode/directory;text/x-patch;text/x-diff;text/calendar;", desk);
        Assert.Contains("Exec=\"/opt/my apps/avamux\" --open %F", desk);
        var mimeapps = File.ReadAllText(d.MimeApps);
        Assert.Contains("[Default Applications]", mimeapps);
        Assert.Contains("inode/directory=org.kde.dolphin.desktop;", mimeapps);
        Assert.Contains("text/x-patch=org.kde.kate.desktop;", mimeapps); // inherited from text/plain
        Assert.DoesNotContain("text/calendar", mimeapps); // nothing opens it, so nothing to keep
        Assert.Contains(r.Left, l => l.Contains("text/calendar"));
        Assert.Contains(d.Ran, x => x.StartsWith("update-desktop-database", StringComparison.Ordinal));
        Assert.Contains(d.Ran, x => x.StartsWith("kbuildsycoca6", StringComparison.Ordinal));

        var st = d.Service.Status();
        Assert.True(st.Supported && st.CanRemove);
        Assert.Equal(["folders", "patches", "calendar"], st.Kinds);
    }

    [Fact]
    public async Task Removing_takes_back_exactly_what_avamux_wrote()
    {
        using var d = new FakeDesktop();
        // An installed entry with a line of its own, and a mimeapps.list with the user's own choices.
        Directory.CreateDirectory(Path.GetDirectoryName(d.DesktopFile)!);
        File.WriteAllText(d.DesktopFile, "[Desktop Entry]\nType=Application\nName=avamux\nExec=/home/u/.local/lib/avamux/avamux\nMimeType=x-scheme-handler/avamux;\nIcon=avamux\n");
        Directory.CreateDirectory(d.ConfigHome);
        File.WriteAllText(d.MimeApps, "# mine\n[Default Applications]\ntext/html=firefox.desktop;\n\n[Added Associations]\napplication/pdf=okular.desktop;\n");

        await d.Service.ApplyAsync(["folders", "sql"]);
        var desk = File.ReadAllText(d.DesktopFile);
        Assert.Contains("MimeType=x-scheme-handler/avamux;inode/directory;application/sql;text/x-sql;", desk);
        Assert.Contains("Exec=/home/u/.local/lib/avamux/avamux --open %F", desk);

        // The user makes avamux the default for SQL themselves, by hand.
        var list = IniLines.Load(d.MimeApps);
        list.Set("Default Applications", "application/sql", "avamux.desktop;");
        File.WriteAllText(d.MimeApps, list.ToString());

        var r = await d.Service.RemoveAsync();
        desk = File.ReadAllText(d.DesktopFile);
        Assert.Contains("MimeType=x-scheme-handler/avamux;", desk);
        Assert.DoesNotContain("inode/directory", desk);
        Assert.Contains("Exec=/home/u/.local/lib/avamux/avamux\n", desk);
        var after = File.ReadAllText(d.MimeApps);
        Assert.Contains("# mine", after);
        Assert.Contains("text/html=firefox.desktop;", after);
        Assert.Contains("application/pdf=okular.desktop;", after);
        Assert.DoesNotContain("inode/directory", after);
        Assert.DoesNotContain("text/x-sql", after);
        Assert.Contains("application/sql=avamux.desktop;", after); // the user's, so it stays…
        Assert.Contains(r.Left, l => l.Contains("application/sql") && l.Contains("default")); // …and is reported
        Assert.Contains(r.Left, l => l.Contains("x-scheme-handler/avamux"));
        Assert.Empty(d.Service.Status().Kinds);
        Assert.False(File.Exists(d.Box.Paths.StateFile("open-with")));
    }

    [Fact]
    public async Task A_desktop_file_avamux_made_is_deleted_and_unticked_kinds_go_on_update()
    {
        using var d = new FakeDesktop();
        await d.Service.ApplyAsync(["folders", "markdown"]);
        await d.Service.ApplyAsync(["markdown"]);
        Assert.DoesNotContain("inode/directory", File.ReadAllText(d.DesktopFile));
        Assert.DoesNotContain("inode/directory", File.ReadAllText(d.MimeApps)); // its kept default went with it
        Assert.Equal(["markdown"], d.Service.Status().Kinds);
        await d.Service.RemoveAsync();
        Assert.False(File.Exists(d.DesktopFile));
        Assert.False(File.Exists(d.MimeApps)); // avamux made it, and nothing else is in it
    }

    [Fact]
    public async Task A_default_changed_since_is_left_and_reported()
    {
        using var d = new FakeDesktop();
        await d.Service.ApplyAsync(["folders"]);
        File.WriteAllText(d.MimeApps, File.ReadAllText(d.MimeApps).Replace("inode/directory=org.kde.dolphin.desktop;", "inode/directory=org.gnome.Nautilus.desktop;"));
        var r = await d.Service.RemoveAsync();
        Assert.Contains("inode/directory=org.gnome.Nautilus.desktop;", File.ReadAllText(d.MimeApps));
        Assert.Contains(r.Left, l => l.Contains("inode/directory"));
    }

    [Fact]
    public async Task Without_gio_or_xdg_mime_it_says_it_could_not_check()
    {
        using var d = new FakeDesktop { HasGio = false };
        var r = await d.Service.ApplyAsync(["patches"]);
        Assert.Contains(r.Left, l => l.Contains("Could not ask"));
        Assert.False(File.Exists(d.MimeApps));
    }

    [Fact]
    public void Ini_lines_keep_everything_else()
    {
        var ini = new IniLines("# c\n[A]\nx=1\n\n[B]\ny=2\n");
        ini.Set("A", "z", "3");
        ini.Set("A", "x", "9");
        ini.Set("C", "w", "4");
        Assert.True(ini.Remove("B", "y"));
        Assert.Equal("# c\n[A]\nx=9\nz=3\n\n[B]\n\n[C]\nw=4\n", ini.ToString());
        Assert.Equal("app", LinuxOpenWith.FirstWord("app --x %F"));
        Assert.Equal("/a b/app", LinuxOpenWith.FirstWord("\"/a b/app\" --open %F"));
    }
}

public class MacOpenWithTests
{
    private static string Bundle(Sandbox box)
    {
        var bundle = Path.Combine(box.Root, "Applications", "avamux.app");
        Directory.CreateDirectory(Path.Combine(bundle, "Contents", "MacOS"));
        File.WriteAllText(Path.Combine(bundle, "Contents", "Info.plist"),
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
            "<plist version=\"1.0\">\n<dict>\n\t<key>CFBundleIdentifier</key>\n\t<string>local.avamux</string>\n</dict>\n</plist>\n");
        return bundle;
    }

    [Fact]
    public void Finds_the_bundle_it_runs_from()
    {
        Assert.Equal("/Users/me/Applications/avamux.app", MacOpenWith.BundleOf("/Users/me/Applications/avamux.app/Contents/MacOS/avamux"));
        Assert.Null(MacOpenWith.BundleOf("/Users/me/src/avamux/bin/Debug/avamux"));
    }

    [Fact]
    public async Task Adds_document_types_ranked_alternate_signs_and_registers_but_cannot_remove()
    {
        using var box = new Sandbox();
        var bundle = Bundle(box);
        var ran = new List<string>();
        var platform = new MacOpenWith(new MacOpenWith.Env(bundle, (f, a) => { ran.Add(Path.GetFileName(f) + " " + string.Join(' ', a)); return Task.FromResult<(int, string, string)?>((0, "", "")); }));
        var service = new OpenWithService(box.Paths, platform);
        Assert.True(service.Status().Supported);
        Assert.False(service.Status().CanRemove);

        var r = await service.ApplyAsync(["pictures", "csharp"]);
        var plist = XDocument.Load(Path.Combine(bundle, "Contents", "Info.plist"));
        var types = plist.Root!.Element("dict")!.Elements("key").First(k => k.Value == "CFBundleDocumentTypes").ElementsAfterSelf().First();
        var dicts = types.Elements("dict").ToList();
        Assert.Equal(2, dicts.Count);
        Assert.All(dicts, d => Assert.Contains(d.Elements("string"), s => s.Value == "Alternate"));
        Assert.Contains(dicts[0].Descendants("string"), s => s.Value == "public.image");
        Assert.Contains(dicts[1].Descendants("string"), s => s.Value == "cs");
        Assert.Equal(["pictures", "csharp"], service.Status().Kinds);
        Assert.Contains(ran, x => x.StartsWith("codesign --force --deep --sign -", StringComparison.Ordinal));
        Assert.Contains(ran, x => x.StartsWith("lsregister -f", StringComparison.Ordinal));

        // Unticking a kind cannot take it out: it stays, and the result says so.
        r = await service.ApplyAsync(["pictures"]);
        Assert.Equal(["pictures", "csharp"], service.Status().Kinds);
        Assert.Contains(r.Left, l => l.Contains("C#"));
        await Assert.ThrowsAsync<InvalidOperationException>(service.RemoveAsync);
    }

    [Fact]
    public void Without_a_bundle_it_says_how_to_get_one()
    {
        using var box = new Sandbox();
        var st = new OpenWithService(box.Paths, new MacOpenWith(new MacOpenWith.Env(null, (_, _) => Task.FromResult<(int, string, string)?>(null)))).Status();
        Assert.False(st.Supported);
        Assert.Contains("install-mac.sh", st.About);
    }
}

public class PatchFileTests
{
    private static async Task<string> Git(string dir, params string[] args)
    {
        var r = await Shell.RunAsync("git", args, dir);
        Assert.True(r.ExitCode == 0, r.Stderr);
        return r.Stdout;
    }

    [Fact]
    public async Task Mailed_commits_apply_as_commits_and_plain_diffs_as_changes()
    {
        using var box = new Sandbox();
        var repoDir = Path.Combine(box.Root, "repo");
        Directory.CreateDirectory(repoDir);
        await Git(repoDir, "init", "-q", "-b", "main");
        await Git(repoDir, "config", "user.email", "t@example.com");
        await Git(repoDir, "config", "user.name", "T");
        File.WriteAllText(Path.Combine(repoDir, "a.txt"), "one\n");
        await Git(repoDir, "add", ".");
        await Git(repoDir, "commit", "-qm", "first");
        File.WriteAllText(Path.Combine(repoDir, "a.txt"), "one\ntwo\n");
        await Git(repoDir, "commit", "-qam", "second");
        var mail = await Git(repoDir, "format-patch", "-1", "--stdout");
        var diff = await Git(repoDir, "diff", "HEAD~1");
        await Git(repoDir, "reset", "-q", "--hard", "HEAD~1");

        Assert.True(RepoService.IsMailPatch(mail));
        Assert.False(RepoService.IsMailPatch(diff));
        Assert.Equal(["a.txt"], RepoService.PatchFiles(mail));

        var repos = new RepoService(box.Paths, new Avamux.Core.Config.ConfigService(box.Paths));
        var repo = await repos.AddAsync(repoDir);
        var mailFile = Path.Combine(box.Root, "c.patch");
        File.WriteAllText(mailFile, mail);
        var diffFile = Path.Combine(box.Root, "c.diff");
        File.WriteAllText(diffFile, diff);

        Assert.Equal("It applies cleanly.", await repos.ApplyFileAsync(repo, diffFile, asCommits: false, checkOnly: true));
        await repos.ApplyFileAsync(repo, mailFile, asCommits: true);
        Assert.Contains("second", await Git(repoDir, "log", "--oneline"));

        // A patch that conflicts fails, and git am is put back as it was.
        await Git(repoDir, "reset", "-q", "--hard", "HEAD~1");
        File.WriteAllText(Path.Combine(repoDir, "a.txt"), "uno\n");
        await Git(repoDir, "commit", "-qam", "conflicting");
        await Assert.ThrowsAsync<InvalidOperationException>(() => repos.ApplyFileAsync(repo, mailFile, asCommits: true));
        Assert.False(Directory.Exists(Path.Combine(repoDir, ".git", "rebase-apply")));
        Assert.Contains("conflicting", (await Git(repoDir, "log", "-1", "--format=%s")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => repos.ApplyFileAsync(repo, diffFile, asCommits: false, checkOnly: true));

        await Git(repoDir, "reset", "-q", "--hard", "HEAD~1");
        await repos.ApplyFileAsync(repo, diffFile, asCommits: false);
        Assert.Equal("one\ntwo\n", File.ReadAllText(Path.Combine(repoDir, "a.txt")));
        Assert.Contains("a.txt", await Git(repoDir, "status", "--porcelain"));
    }
}
