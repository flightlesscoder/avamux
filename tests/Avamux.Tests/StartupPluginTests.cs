extern alias startup;
using startup::Avamux.Plugins.Shared;
using startup::Avamux.Plugins.Startup;

namespace Avamux.Tests;

/// <summary>The Startup plugin: autostart files, systemd, Plasma scripts, cron, launch agents, and avamux at login.</summary>
[Collection("fake processes")]
public sealed class StartupPluginTests : IDisposable
{
    private readonly Sandbox _box = new();
    private readonly StartupEnv _env;

    public StartupPluginTests()
    {
        _env = new StartupEnv(_box.Paths.HomeDir, Path.Combine(_box.Root, "config"), [Path.Combine(_box.Root, "etc-xdg")], ["KDE"], Mac: false);
        Proc.Fake = (program, args) => new ProcResult(1, "", program + " is not here in tests", false);
    }

    public void Dispose() { Proc.Fake = null; _box.Dispose(); }

    private string SystemAutostart(string name, string text)
    {
        var dir = Path.Combine(_box.Root, "etc-xdg", "autostart");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name), text);
        return Path.Combine(dir, name);
    }

    [Fact]
    public void Desktop_files_keep_what_they_do_not_change()
    {
        var e = new DesktopEntry("# made by hand\n[Desktop Entry]\nName=Thing\nName[de]=Ding\nExec=thing --go\n\n[Desktop Action new]\nName=New\nExec=thing --new\n");
        Assert.Equal("Thing", e.Get("Name"));
        Assert.Equal("New", e.Get("Name", "Desktop Action new"));
        e.Set("Hidden", "true");
        e.Set("Name", "Other");
        Assert.Equal("# made by hand\n[Desktop Entry]\nName=Other\nName[de]=Ding\nExec=thing --go\nHidden=true\n\n[Desktop Action new]\nName=New\nExec=thing --new\n", e.Text);
        e.Set("Hidden", null);
        Assert.DoesNotContain("Hidden", e.Text);
        e.Set("Comment", "two\nlines \\ slash");
        Assert.Contains("Comment=two\\nlines \\\\ slash", e.Text);
        Assert.Equal("two\nlines \\ slash", new DesktopEntry(e.Text).Get("Comment"));
    }

    [Fact]
    public void Exec_lines_are_quoted_and_read_back()
    {
        var exec = DesktopEntry.ExecOf(["sh", "-c", "echo \"$HOME\" 100% `date`"]);
        Assert.Equal("sh -c \"echo \\\"\\$HOME\\\" 100%% \\`date\\`\"", exec);
        Assert.Equal(["sh", "-c", "echo \"$HOME\" 100% `date`"], DesktopEntry.ArgsOf(exec));
        Assert.Equal("echo \"$HOME\" 100% `date`", DesktopEntry.Display(exec));
        Assert.Equal(["firefox", "--new-window"], DesktopEntry.ArgsOf("firefox --new-window %u"));
        // Written to a file and read again: the backslashes are escaped once more, and come back as they were.
        var e = DesktopEntry.NewApplication("x");
        e.Set("Exec", exec);
        Assert.Equal(exec, new DesktopEntry(e.Text).Get("Exec"));
    }

    [Fact]
    public async Task Autostart_entries_are_listed_added_edited_switched_and_removed()
    {
        SystemAutostart("tracker.desktop", "[Desktop Entry]\nType=Application\nName=Tracker\nExec=tracker daemon\n");
        SystemAutostart("gnome-only.desktop", "[Desktop Entry]\nType=Application\nName=Gnome thing\nExec=gthing\nOnlyShowIn=GNOME;\n");
        var source = new XdgAutostartSource(_env);
        var list = await source.ListAsync(false);
        var tracker = Assert.Single(list, i => i.Name == "Tracker");
        Assert.True(tracker.Enabled);
        Assert.Equal("system", tracker.Scope);
        Assert.False(tracker.CanRemove);
        var gnome = Assert.Single(list, i => i.Name == "Gnome thing");
        Assert.False(gnome.Enabled);                                   // not for KDE
        Assert.Contains("only GNOME", gnome.Note);

        // A system entry switched off: a copy in the user's folder, and switching it on again removes the copy.
        await source.SetEnabledAsync(tracker, false);
        var copy = Path.Combine(_env.UserAutostart, "tracker.desktop");
        Assert.Contains("Hidden=true", File.ReadAllText(copy));
        Assert.False(Assert.Single(await source.ListAsync(false), i => i.Name == "Tracker").Enabled);
        await source.SetEnabledAsync(tracker, true);
        Assert.False(File.Exists(copy));

        // One of the user's own, with a delay and a folder.
        var id = source.Add(new StartupSpec("Sync notes", "rsync -a ~/notes /mnt/backup/", "~/notes", 30));
        Assert.Equal("autostart:sync-notes.desktop", id);
        var mine = Assert.Single(await source.ListAsync(false), i => i.Id == id);
        Assert.Equal("rsync -a ~/notes /mnt/backup/", mine.Command);
        Assert.Equal(30, mine.Delay);
        Assert.True(mine.CanEdit && mine.CanRemove && mine.Enabled);
        var text = File.ReadAllText(mine.Location!);
        Assert.Contains("Exec=sh -c \"sleep 30; exec rsync -a ~/notes /mnt/backup/\"", text);
        Assert.Contains("Path=~/notes", text);
        await source.UpdateAsync(mine, new StartupSpec("Sync notes", "true", "", 0));
        mine = Assert.Single(await source.ListAsync(false), i => i.Id == id);
        Assert.Equal("true", mine.Command);
        Assert.DoesNotContain("sleep", File.ReadAllText(mine.Location!));
        await source.SetEnabledAsync(mine, false);
        Assert.False(Assert.Single(await source.ListAsync(false), i => i.Id == id).Enabled);
        await source.RemoveAsync(mine);
        Assert.DoesNotContain(await source.ListAsync(false), i => i.Id == id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.RemoveAsync(tracker));
    }

    [Fact]
    public async Task Systemd_units_are_read_from_systemctl_and_changed_through_it()
    {
        var calls = new List<string>();
        Proc.Fake = (program, args) =>
        {
            if (program != "systemctl") return new ProcResult(1, "", "no", false);
            calls.Add(string.Join(' ', args));
            if (args.Contains("list-unit-files") && args[0] == "--user")
                return new ProcResult(0, "syncthing.service enabled enabled\nbackup.timer disabled enabled\nfoo@.service disabled enabled\ndbus.service static -\n", "", false);
            if (args.Contains("list-units"))
                return new ProcResult(0, "syncthing.service loaded active running Syncthing - Open Source Continuous File Synchronization\nbackup.timer loaded inactive dead Nightly backup\n", "", false);
            return new ProcResult(0, "", "", false);
        };
        var units = Path.Combine(_env.ConfigHome, "systemd", "user");
        Directory.CreateDirectory(units);
        File.WriteAllText(Path.Combine(units, "backup.timer"), "[Timer]\n");
        var source = new SystemdSource(_env);
        var list = await source.ListAsync(false);
        Assert.Equal(["syncthing.service", "backup.timer"], list.Select(i => i.Name));   // switched on, or the user's own
        var sync = list[0];
        Assert.True(sync.Enabled && sync.Running == true && !sync.CanRemove);
        Assert.StartsWith("Syncthing", sync.Description);
        var backup = list[1];
        Assert.False(backup.Enabled);
        Assert.True(backup.CanRemove);
        Assert.Equal(4, (await source.ListAsync(true)).Count(i => i.Scope == "user") + 1); // everything: dbus too, templates never
        await source.SetEnabledAsync(backup, true);
        await source.RunAsync(sync, false);
        Assert.Contains("--user enable backup.timer", calls);
        Assert.Contains("--user stop syncthing.service", calls);
    }

    [Fact]
    public async Task Plasma_scripts_are_switched_off_by_renaming()
    {
        var env = Path.Combine(_env.ConfigHome, "plasma-workspace", "env");
        Directory.CreateDirectory(env);
        File.WriteAllText(Path.Combine(env, "ssh-agent.sh"), "eval $(ssh-agent)\n");
        var source = new PlasmaScriptSource(_env);
        Assert.True(source.Available);
        var item = Assert.Single(await source.ListAsync(false));
        Assert.Equal("before Plasma starts", item.Note);
        await source.SetEnabledAsync(item, false);
        Assert.True(File.Exists(Path.Combine(env, "ssh-agent.sh.disabled")));
        item = Assert.Single(await source.ListAsync(false));
        Assert.False(item.Enabled);
        Assert.Equal("ssh-agent.sh", item.Name);
        await source.SetEnabledAsync(item, true);
        Assert.True(File.Exists(Path.Combine(env, "ssh-agent.sh")));
    }

    [Fact]
    public void Crontab_reboot_lines_are_found()
    {
        var items = CronRebootSource.Parse("MAILTO=\"\"\n@reboot /home/me/bin/start.sh >> /tmp/log 2>&1\n#@reboot old-thing\n0 5 * * * backup\n@rebootish no\n");
        Assert.Equal(2, items.Count);
        Assert.True(items[0].Enabled);
        Assert.Equal("/home/me/bin/start.sh >> /tmp/log 2>&1", items[0].Command);
        Assert.False(items[1].Enabled);
        Assert.False(items[0].CanToggle);
    }

    [Fact]
    public void Launch_agents_are_read_and_written()
    {
        var agent = LaunchAgentSource.Parse("""{"Label":"com.example.sync","ProgramArguments":["/usr/local/bin/sync","--quiet"],"RunAtLoad":true,"WorkingDirectory":"/tmp"}""");
        Assert.Equal("com.example.sync", agent.Label);
        Assert.Equal("/usr/local/bin/sync --quiet", agent.Command);
        Assert.True(agent.RunAtLoad);
        var ours = LaunchAgentSource.Parse("""{"Label":"local.avamux.startup.x","ProgramArguments":["/bin/sh","-c","sleep 15; exec echo <hi> & bye"],"RunAtLoad":true}""");
        Assert.Equal("echo <hi> & bye", ours.ShellCommand);
        Assert.Equal(15, ours.Delay);
        var plist = LaunchAgentSource.Plist("local.avamux.startup.x", new StartupSpec("x", "echo <hi> & bye", "/tmp", 15));
        Assert.Contains("<string>sleep 15; exec echo &lt;hi&gt; &amp; bye</string>", plist);
        Assert.Contains("<key>RunAtLoad</key>\n\t<true/>", plist);
        var disabled = LaunchAgentSource.ParseDisabled("disabled services = {\n\t\"com.example.sync\" => disabled\n\t\"com.apple.x\" => enabled\n\t\"old\" => true\n}");
        Assert.True(disabled["com.example.sync"]);
        Assert.False(disabled["com.apple.x"]);
        Assert.True(disabled["old"]);
        var items = LoginItemSource.Parse("""[{"name":"Rectangle","path":"/Applications/Rectangle.app","hidden":false}]""");
        Assert.Equal("loginitem:Rectangle", Assert.Single(items).Id);
    }

    [Fact]
    public void Avamux_at_login_is_off_until_switched_on()
    {
        var at = new AvamuxAtLogin(_env);
        Assert.False(at.IsOn);
        at.Set(true, ["/opt/avamux/avamux"]);
        Assert.True(at.IsOn);
        Assert.Contains("Exec=/opt/avamux/avamux", File.ReadAllText(Path.Combine(_env.UserAutostart, "avamux.desktop")));
        at.Set(false);
        Assert.False(at.IsOn);
        var mac = new AvamuxAtLogin(_env with { Mac = true });
        mac.Set(true, ["/Applications/avamux.app/Contents/MacOS/avamux"]);
        Assert.True(mac.IsOn);
        Assert.Contains("<string>/Applications/avamux.app/Contents/MacOS/avamux</string>", File.ReadAllText(Path.Combine(_env.Home, "Library", "LaunchAgents", "local.avamux.app.plist")));
    }

    [Fact]
    public async Task Snapshots_record_everything_and_show_what_was_added_removed_or_changed()
    {
        SystemAutostart("tracker.desktop", "[Desktop Entry]\nType=Application\nName=Tracker\nExec=tracker daemon\n");
        var catalog = new StartupCatalog(_env);
        var autostart = (XdgAutostartSource)catalog.Sources[0];
        autostart.Add(new StartupSpec("Sync", "rsync -a ~/a ~/b"));
        var store = new SnapshotStore(Path.Combine(_box.Root, "snapshots"));
        var (first, _) = await store.TakeAsync(catalog, "clean install");
        Assert.Equal(2, first.Items.Count);
        Assert.Equal("clean install", first.Note);

        // Since then: something new starts at login, Sync runs something else, Tracker was switched off.
        autostart.Add(new StartupSpec("Miner", "/tmp/.x/miner --quiet"));
        var sync = (await autostart.ListAsync(true)).Single(i => i.Name == "Sync");
        await autostart.UpdateAsync(sync, new StartupSpec("Sync", "rsync -a ~/a ~/c"));
        await autostart.SetEnabledAsync((await autostart.ListAsync(true)).Single(i => i.Name == "Tracker"), false);

        var now = await Snapshot.NowAsync(catalog);
        var changes = SnapshotStore.Compare(first, now, out var skipped);
        Assert.Empty(skipped);
        var added = Assert.Single(changes, c => c.Kind == ChangeKind.Added);
        Assert.Equal("Miner", added.Item.Name);
        Assert.Contains(changes, c => c.Kind == ChangeKind.Changed && c.Item.Name == "Sync" && c.What.Any(w => w.Contains("~/c") && w.Contains("~/b")));
        Assert.Contains(changes, c => c.Kind == ChangeKind.Changed && c.Item.Name == "Tracker" && c.What.Contains("switched off"));

        var (second, same) = await store.TakeAsync(catalog);
        Assert.Null(same);
        await autostart.RemoveAsync((await autostart.ListAsync(true)).Single(i => i.Name == "Miner"));
        Assert.Equal(ChangeKind.Removed, Assert.Single(SnapshotStore.Compare(second, await Snapshot.NowAsync(catalog), out _)).Kind);
        Assert.Empty(SnapshotStore.Compare(first, first, out _));

        // Picking them again: by id, newest first, latest and previous.
        Assert.Equal([second.Id, first.Id], store.List().Select(s => s.Id));
        Assert.Equal(second.Id, store.Get("latest").Id);
        Assert.Equal(first.Id, store.Get("previous").Id);
        Assert.Equal(first.Id, store.Get("2").Id);
        Assert.Equal(3, store.Get(second.Id).Items.Count);                 // read back from its file
        var report = first.Report(k => k == "autostart" ? "Autostart" : k);
        Assert.Contains("clean install", report);
        Assert.Contains("[on ] Sync — rsync -a ~/a ~/b", report);
        Assert.Contains("[on ] Tracker (system) — tracker daemon", report);
        store.Delete(first.Id);
        Assert.Throws<KeyNotFoundException>(() => store.Get(first.Id));
    }

    [Fact]
    public void A_source_that_could_not_be_read_is_not_taken_for_emptied()
    {
        var item = new SnapshotItem("systemd:x.service", "systemd", "x.service", "", true, "user", null, "");
        var before = new Snapshot { Id = "a", Items = [item, item with { Id = "autostart:a.desktop", Source = "autostart", Name = "A" }] };
        var after = new Snapshot { Id = "b", Failed = ["systemd"], Items = [item with { Id = "autostart:a.desktop", Source = "autostart", Name = "A" }] };
        Assert.Empty(SnapshotStore.Compare(before, after, out var skipped));
        Assert.Equal(["systemd"], skipped);
    }

    [Fact]
    public async Task A_snapshot_the_same_as_the_latest_is_not_kept_again()
    {
        var catalog = new StartupCatalog(_env);
        var autostart = (XdgAutostartSource)catalog.Sources[0];
        autostart.Add(new StartupSpec("Sync", "rsync -a ~/a ~/b"));
        var store = new SnapshotStore(Path.Combine(_box.Root, "snapshots"));
        var (first, same) = await store.TakeAsync(catalog);
        Assert.Null(same);
        var (again, sameAs) = await store.TakeAsync(catalog, "after the update");
        Assert.Equal(first.Id, again.Id);
        Assert.Equal(first.Id, sameAs!.Id);
        Assert.Single(store.List());
        Assert.Equal("after the update", store.Get("latest").Note);    // the note went on the one kept

        // One that could not read a source holds less, not more: not kept either. One that reads it again is.
        var lessRead = new Snapshot { Id = "x", Taken = DateTime.Now, Failed = ["systemd"], Items = first.Items };
        Assert.True(SnapshotStore.Same(first, lessRead));
        Assert.False(SnapshotStore.Same(lessRead, first));
    }

    [Fact]
    public async Task The_daily_check_keeps_a_snapshot_only_when_something_changed_and_says_what()
    {
        var catalog = new StartupCatalog(_env);
        var autostart = (XdgAutostartSource)catalog.Sources[0];
        autostart.Add(new StartupSpec("Sync", "rsync -a ~/a ~/b"));
        var store = new SnapshotStore(Path.Combine(_box.Root, "snapshots"));
        var told = new List<(string Title, string Message)>();
        var stateFile = Path.Combine(_box.Root, "startup-state.json");
        using var check = new DailyCheck(stateFile, () => catalog, store, (t, m) => told.Add((t, m)));
        Assert.False(check.State.Daily);                                       // off until switched on
        Assert.False(check.Due(DateTime.Now));
        check.SetDaily(true);
        Assert.True(check.Due(DateTime.Now));

        var r = await check.CheckAsync();                                      // the first: a baseline, quietly
        Assert.Null(r.Against);
        Assert.NotNull(r.Kept);
        Assert.True(r.Kept!.Auto);
        Assert.Empty(told);
        Assert.False(check.Due(DateTime.Now));
        Assert.True(check.Due(DateTime.Now.AddDays(1)));

        for (var day = 0; day < 3; day++) await check.CheckAsync();             // nothing changed: nothing kept, nothing said
        Assert.Single(store.List());
        Assert.Empty(told);
        Assert.Equal("Nothing changed.", check.State.LastResult);

        autostart.Add(new StartupSpec("Miner", "/tmp/.x/miner --quiet"));
        r = await check.CheckAsync();
        Assert.Equal(2, store.List().Count);
        var added = Assert.Single(r.Changes);
        Assert.Equal("Miner", added.Item.Name);
        var (title, message) = Assert.Single(told);
        Assert.Contains("changed", title);
        Assert.Contains("added Miner", message);
        Assert.Equal("Added Miner.", check.State.LastResult);

        // Switched off, and kept so: a new check (as after a restart) is not due.
        check.SetDaily(false);
        using var later = new DailyCheck(stateFile, () => catalog, store, (_, _) => { });
        Assert.False(later.State.Daily);
        Assert.False(later.Due(DateTime.Now.AddDays(3)));
        Assert.NotNull(later.State.LastCheck);
    }
}
