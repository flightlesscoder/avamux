extern alias dock;
using System.Text.Json.Nodes;
using dock::Avamux.Plugins.Dock;
using dock::Avamux.Plugins.Shared;

namespace Avamux.Tests;

/// <summary>The Dock plugin: Plasma's panels, GNOME's dash, the macOS Dock's preferences, backups and launchers.</summary>
[Collection("fake processes")]
public sealed class DockPluginTests : IDisposable
{
    private readonly Sandbox _box = new();

    public DockPluginTests() => Proc.Fake = (program, args) => new ProcResult(1, "", program + " is not here in tests", false);

    public void Dispose() { Proc.Fake = null; _box.Dispose(); }

    private static readonly List<AppInfo> Apps = [new("org.mozilla.firefox.desktop", "Firefox", "/x/firefox.desktop"), new("org.kde.konsole.desktop", "Konsole", "/x/konsole.desktop")];

    private const string Panels = """
        [{"id":3,"location":"bottom","height":46,"hiding":"none","screen":0,"floating":true,
          "tasks":[{"id":6,"type":"org.kde.plasma.icontasks","launchers":"applications:org.mozilla.firefox.desktop,file:///tmp,preferred://browser,applications:gone.desktop"}]},
         {"id":30,"location":"left","height":40,"hiding":"dodgewindows","screen":1,"floating":false,"tasks":[]}]
        """;

    [Fact]
    public void Plasma_panels_become_areas_and_are_written_back_by_script()
    {
        var areas = PlasmaDock.Parse(Panels, Apps);
        var area = Assert.Single(areas);                                  // the second panel has no task manager
        Assert.Equal("3/6", area.Id);
        Assert.Equal("Panel 1 (bottom, screen 1)", area.Title);
        Assert.Equal(["Firefox", "tmp", "Default browser", "gone"], area.Items.Select(i => i.Label));
        Assert.Equal(DockItemKind.Folder, area.Items[1].Kind);
        Assert.Equal(46, area.Settings!.Size);
        Assert.False(area.Settings.AutoHide);
        Assert.Equal(["applications:org.mozilla.firefox.desktop", "file:///tmp", "preferred://browser", "applications:gone.desktop"], area.Items.Select(PlasmaDock.LauncherOf));

        area.Items.RemoveAt(3);
        area.Items.Insert(0, new DockItem { Kind = DockItemKind.App, Target = "org.kde.konsole.desktop" });
        area.Settings.AutoHide = true;
        area.Settings.Position = "top";
        var script = PlasmaDock.WriteScript(areas);
        Assert.Contains("launchers[\"6\"] = [\"applications:org.kde.konsole.desktop\",\"applications:org.mozilla.firefox.desktop\",\"file:///tmp\",\"preferred://browser\"];", script);
        Assert.Contains("settings[\"3\"] = {\"location\":\"top\",\"height\":46,\"hiding\":\"autohide\"};", script);
        Assert.Contains("w.writeConfig(\"launchers\", l);", script);
    }

    [Fact]
    public void Gdbus_replies_are_unquoted()
    {
        Assert.Equal("[{\"a\":\"it's\"}]\n", PlasmaDock.GVariantString("('[{\"a\":\"it\\'s\"}]\\n',)"));
    }

    [Fact]
    public void Gnome_favourites_are_read_and_written_as_gvariant_lists()
    {
        Assert.Equal(["firefox.desktop", "org.gnome.Nautilus.desktop"], GnomeDock.ParseStrings("['firefox.desktop', 'org.gnome.Nautilus.desktop']\n"));
        Assert.Empty(GnomeDock.ParseStrings("@as []"));
        Assert.Equal("['a.desktop', 'it\\'s.desktop']", GnomeDock.FormatStrings(["a.desktop", "it's.desktop"]));
    }

    [Fact]
    public async Task Gnome_reads_the_dash_and_dash_to_dock_through_gsettings()
    {
        var sets = new List<string>();
        Proc.Fake = (program, args) =>
        {
            if (program != "gsettings") return new ProcResult(1, "", "no", false);
            if (args[0] == "set") { sets.Add(string.Join(' ', args.Skip(1))); return new ProcResult(0, "", "", false); }
            return args[2] switch
            {
                "favorite-apps" => new ProcResult(0, "['org.mozilla.firefox.desktop']\n", "", false),
                "dock-position" => new ProcResult(0, "'BOTTOM'\n", "", false),
                "dash-max-icon-size" => new ProcResult(0, "48\n", "", false),
                "dock-fixed" => new ProcResult(0, "false\n", "", false),
                _ => new ProcResult(1, "", "No such key", false),
            };
        };
        var gnome = new GnomeDock();
        var area = Assert.Single(await gnome.ReadAsync());
        Assert.Equal("BOTTOM", area.Settings!.Position);
        Assert.Equal(48, area.Settings.Size);
        Assert.True(area.Settings.AutoHide);
        area.Items.Add(new DockItem { Kind = DockItemKind.App, Target = "org.kde.konsole.desktop" });
        area.Settings.AutoHide = false;
        await gnome.WriteAsync([area]);
        Assert.Contains("org.gnome.shell favorite-apps ['org.mozilla.firefox.desktop', 'org.kde.konsole.desktop']", sets);
        Assert.Contains("org.gnome.shell.extensions.dash-to-dock dock-fixed true", sets);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => gnome.ItemForPath("/tmp"));
    }

    private const string DockPlist = """
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
        	<key>autohide</key>
        	<false/>
        	<key>largesize</key>
        	<real>79.5</real>
        	<key>mod-count</key>
        	<integer>42</integer>
        	<key>orientation</key>
        	<string>left</string>
        	<key>persistent-apps</key>
        	<array>
        		<dict>
        			<key>GUID</key>
        			<integer>1234</integer>
        			<key>tile-data</key>
        			<dict>
        				<key>book</key>
        				<data>Ym9va21hcms=</data>
        				<key>file-data</key>
        				<dict>
        					<key>_CFURLString</key>
        					<string>file:///System/Applications/Mail.app/</string>
        					<key>_CFURLStringType</key>
        					<integer>15</integer>
        				</dict>
        				<key>file-label</key>
        				<string>Mail</string>
        			</dict>
        			<key>tile-type</key>
        			<string>file-tile</string>
        		</dict>
        		<dict>
        			<key>tile-data</key>
        			<dict/>
        			<key>tile-type</key>
        			<string>spacer-tile</string>
        		</dict>
        	</array>
        	<key>persistent-others</key>
        	<array>
        		<dict>
        			<key>tile-data</key>
        			<dict>
        				<key>file-data</key>
        				<dict>
        					<key>_CFURLString</key>
        					<string>file:///Users/me/Downloads/</string>
        					<key>_CFURLStringType</key>
        					<integer>15</integer>
        				</dict>
        				<key>file-label</key>
        				<string>Downloads</string>
        			</dict>
        			<key>tile-type</key>
        			<string>directory-tile</string>
        		</dict>
        	</array>
        	<key>tilesize</key>
        	<real>48</real>
        </dict>
        </plist>
        """;

    [Fact]
    public void Plists_round_trip_with_their_types()
    {
        var node = Plist.Parse(DockPlist);
        var again = Plist.Parse(Plist.Write(node));
        Assert.True(JsonNode.DeepEquals(node, again));
        var text = Plist.Write(node);
        Assert.Contains("<real>79.5</real>", text);
        Assert.Contains("<data>Ym9va21hcms=</data>", text);
        Assert.Contains("<integer>42</integer>", text);
        Assert.Contains("<dict/>", text);
    }

    [Fact]
    public void The_mac_dock_is_read_and_changed_keeping_what_it_does_not_know()
    {
        var areas = MacDock.Parse(DockPlist);
        var apps = areas[0];
        Assert.Equal(["Mail", "(space)"], apps.Items.Select(i => i.ToString()));
        Assert.Equal("/System/Applications/Mail.app", apps.Items[0].Target);
        Assert.Equal(DockItemKind.Spacer, apps.Items[1].Kind);
        Assert.Equal("left", apps.Settings!.Position);
        Assert.Equal(48, apps.Settings.Size);
        Assert.Equal(DockItemKind.Folder, Assert.Single(areas[1].Items).Kind);

        apps.Items.RemoveAt(1);
        apps.Items.Add(new MacDock().ItemFor(new AppInfo("/Applications/Safari.app", "Safari", "/Applications/Safari.app")));
        apps.Items.Add(new DockItem { Kind = DockItemKind.SmallSpacer });
        areas[1].Items.Add(new MacDock().ItemForPath(_box.Root));
        apps.Settings.AutoHide = true;
        apps.Settings.Size = 36;
        var written = Plist.Parse(MacDock.Apply(DockPlist, areas)) as JsonObject;
        var tiles = (JsonArray)written!["persistent-apps"]!;
        Assert.Equal("Ym9va21hcms=", tiles[0]!["tile-data"]!["book"]!["$data"]!.ToString());   // the tile read is kept whole
        Assert.Equal("file:///Applications/Safari.app/", tiles[1]!["tile-data"]!["file-data"]!["_CFURLString"]!.ToString());
        Assert.Equal("small-spacer-tile", tiles[2]!["tile-type"]!.ToString());
        Assert.Equal("directory-tile", ((JsonArray)written["persistent-others"]!)[1]!["tile-type"]!.ToString());
        Assert.True(written["autohide"]!.GetValue<bool>());
        Assert.Equal(36, written["tilesize"]!.GetValue<long>());
        Assert.Equal(42, written["mod-count"]!.GetValue<long>());
        Assert.Equal("79.5", written["largesize"]!["$real"]!.ToString());
    }

    private sealed class FakeDock : IDockBackend
    {
        public string State = "one";
        public string Name => "Fake";
        public IReadOnlyList<string> Positions => ["bottom"];
        public (int Min, int Max) SizeRange => (16, 64);
        public bool RestartsOnApply => false;
        public Task<List<DockArea>> ReadAsync() => Task.FromResult(new List<DockArea> { new() { Id = "a", Title = "A", Items = [new DockItem { Label = State, Target = State }] } });
        public Task WriteAsync(IReadOnlyList<DockArea> areas) { State = string.Join(",", areas[0].Items.Select(i => i.Target)); return Task.CompletedTask; }
        public Task<string> SnapshotAsync() => Task.FromResult(State);
        public Task RestoreAsync(string snapshot) { State = snapshot; return Task.CompletedTask; }
        public Task<List<AppInfo>> AppsAsync() => Task.FromResult(new List<AppInfo>());
        public DockItem ItemFor(AppInfo app) => new() { Label = app.Name, Target = app.Id };
        public DockItem ItemForPath(string path) => new() { Label = path, Target = path };
    }

    [Fact]
    public async Task Every_change_is_backed_up_first_and_can_be_undone()
    {
        var fake = new FakeDock();
        var backups = new DockBackups(Path.Combine(_box.Root, "backups"));
        var service = new DockService(fake, backups, new LinuxLaunchers(Path.Combine(_box.Root, "apps")));
        var areas = await fake.ReadAsync();
        areas[0].Items.Add(new DockItem { Target = "two" });
        await service.ApplyAsync(areas, "adding two");
        Assert.Equal("one,two", fake.State);
        var b = Assert.Single(backups.List());
        Assert.Equal("adding two", b.Reason);
        await backups.RestoreAsync(fake, "latest");
        Assert.Equal("one", fake.State);
        Assert.Equal(2, backups.List().Count);                    // restoring took one of how it was
        Assert.Contains("one,two", await File.ReadAllTextAsync(backups.List()[0].File)); // that one has the dock as it was before
        Assert.Throws<KeyNotFoundException>(() => backups.Find("nope"));
    }

    [Fact]
    public void Installed_apps_come_from_the_application_folders_first_one_wins()
    {
        var a = Path.Combine(_box.Root, "a", "applications");
        var b = Path.Combine(_box.Root, "b", "applications");
        Directory.CreateDirectory(Path.Combine(a, "kde"));
        Directory.CreateDirectory(b);
        File.WriteAllText(Path.Combine(a, "editor.desktop"), "[Desktop Entry]\nType=Application\nName=My Editor\nExec=ed\n");
        File.WriteAllText(Path.Combine(b, "editor.desktop"), "[Desktop Entry]\nType=Application\nName=System Editor\nExec=ed\n");
        File.WriteAllText(Path.Combine(a, "kde", "tool.desktop"), "[Desktop Entry]\nType=Application\nName=Tool\nExec=tool\n");
        File.WriteAllText(Path.Combine(b, "hidden.desktop"), "[Desktop Entry]\nType=Application\nName=Hidden\nExec=h\nNoDisplay=true\n");
        var apps = LinuxApps.List([a, b]);
        Assert.Equal(["My Editor", "Tool"], apps.Select(x => x.Name));
        Assert.Equal("kde-tool.desktop", apps[1].Id);
    }

    [Fact]
    public void Linux_launchers_are_made_edited_customized_and_removed()
    {
        var folder = Path.Combine(_box.Root, "applications");
        var launchers = new LinuxLaunchers(folder) { SystemIds = () => ["firefox.desktop"] };
        var made = launchers.Save(new LauncherSpec("Notes", "code ~/notes", "accessories-text-editor", "My notes", "", false, "Utility;"));
        Assert.Equal("avamux-notes.desktop", made.Id);
        Assert.True(made.MadeHere);
        var text = File.ReadAllText(made.Path);
        Assert.Contains("Exec=sh -c \"code ~/notes\"", text);       // ~ needs a shell
        Assert.Contains("Categories=Utility;", text);
        Assert.Equal("code ~/notes", made.Spec.Command);
        var plain = launchers.Save(new LauncherSpec("Top", "htop --tree", Terminal: true));
        Assert.Contains("Exec=htop --tree", File.ReadAllText(plain.Path));
        Assert.Contains("Terminal=true", File.ReadAllText(plain.Path));
        launchers.Save(made.Spec with { Name = "Notes 2" }, made);
        Assert.Equal("Notes 2", launchers.List().Single(l => l.Id == made.Id).Spec.Name);

        var system = Path.Combine(_box.Root, "firefox.desktop");
        File.WriteAllText(system, "[Desktop Entry]\nType=Application\nName=Firefox\nExec=firefox %u\n");
        var copy = launchers.Customize(new AppInfo("firefox.desktop", "Firefox", system));
        Assert.True(copy.OverridesSystem);
        Assert.False(copy.MadeHere);
        Assert.Equal("firefox", copy.Spec.Command);
        launchers.Remove(copy);
        Assert.Equal(2, launchers.List().Count);
    }

    [Fact]
    public void Mac_launchers_are_small_apps_that_run_a_command()
    {
        var launchers = new MacLaunchers(Path.Combine(_box.Root, "Applications"));
        var l = launchers.Save(new LauncherSpec("Deploy site", "make -C ~/site deploy", Cwd: "/tmp/it's here"));
        Assert.Equal("Deploy site.app", l.Id);
        var script = File.ReadAllText(Path.Combine(l.Path, "Contents", "MacOS", "launcher"));
        Assert.Contains("cd '/tmp/it'\\''s here'\nexec make -C ~/site deploy\n", script);
        Assert.Contains("<key>CFBundleExecutable</key><string>launcher</string>", File.ReadAllText(Path.Combine(l.Path, "Contents", "Info.plist")));
        var read = Assert.Single(launchers.List());
        Assert.Equal("make -C ~/site deploy", read.Spec.Command);
        Assert.Equal("/tmp/it's here", read.Spec.Cwd);
        launchers.Remove(read);
        Assert.Empty(launchers.List());
    }

    [Fact]
    public void A_pinned_apps_launcher_is_edited_as_the_users_own_copy_keeping_what_was_not_changed()
    {
        var folder = Path.Combine(_box.Root, "applications");
        var launchers = new LinuxLaunchers(folder) { SystemIds = () => ["firefox.desktop"] };
        var service = new DockService(null, new DockBackups(Path.Combine(_box.Root, "backups")), launchers);
        var system = Path.Combine(_box.Root, "system", "firefox.desktop");
        Directory.CreateDirectory(Path.GetDirectoryName(system)!);
        File.WriteAllText(system, "[Desktop Entry]\nType=Application\nName=Firefox\nName[de]=Feuerfuchs\nComment=Browse\nExec=firefox %u\nTryExec=firefox\nIcon=firefox\nMimeType=text/html;\n");
        var app = new AppInfo("firefox.desktop", "Firefox", system, "firefox");
        var pinned = new DockItem { Kind = DockItemKind.App, Target = "firefox.desktop", Label = "Firefox" };

        var (own, found) = service.LauncherOf(pinned, [app]);
        Assert.Null(own);
        Assert.Equal(system, found!.Path);
        var spec = LinuxLaunchers.SpecOf(DesktopEntry.Load(system), system);
        Assert.Equal("firefox", spec.Command);                               // shown without its %u
        Assert.Equal("/usr/bin/flatpak run --file-forwarding org.mozilla.firefox", DesktopEntry.Display("/usr/bin/flatpak run --file-forwarding org.mozilla.firefox @@u %u @@"));

        // A new name and icon: the copy keeps the same id (so the pin follows), its Exec with %u, its MimeType.
        var saved = service.SaveLauncher(own, found, spec with { Name = "Web", Icon = "/pics/web.svg" });
        Assert.Equal("firefox.desktop", saved.Id);
        Assert.Equal(Path.Combine(folder, "firefox.desktop"), saved.Path);
        var text = File.ReadAllText(saved.Path);
        Assert.Contains("Exec=firefox %u", text);
        Assert.Contains("TryExec=firefox", text);
        Assert.Contains("MimeType=text/html;", text);
        Assert.Contains("Name=Web", text);
        Assert.DoesNotContain("Feuerfuchs", text);                           // a new name in every language
        Assert.Contains("Icon=/pics/web.svg", text);
        Assert.Contains("Comment=Browse", text);
        Assert.DoesNotContain("Terminal=", text);                            // not touched, so not written

        // From now on it is the user's own; a new command replaces Exec (and TryExec, which named the old program).
        (own, found) = service.LauncherOf(pinned, [app]);
        Assert.Equal(saved.Path, own!.Path);
        service.SaveLauncher(own, found, own.Spec with { Command = "firefox --private-window" });
        text = File.ReadAllText(saved.Path);
        Assert.Contains("Exec=firefox --private-window", text);
        Assert.DoesNotContain("TryExec", text);
        Assert.Equal("firefox --private-window", launchers.Find("firefox.desktop")!.Spec.Command);
    }

    [Fact]
    public void An_edited_mac_tile_keeps_the_docks_own_keys_and_drops_what_pointed_at_the_old_target()
    {
        var areas = MacDock.Parse(DockPlist);
        var mail = areas[0].Items[0];
        var downloads = areas[1].Items[0];
        Assert.Empty(downloads.Options);

        // Unchanged: written back exactly as read.
        Assert.Equal(mail.Raw!.ToJsonString(), MacDock.Tile(mail).ToJsonString());

        var edited = downloads.Clone();
        edited.Target = "/Users/me/Projects";
        edited.Label = "Projects";
        edited.Options["showas"] = 2;
        edited.Options["arrangement"] = 3;
        var tile = MacDock.Tile(edited);
        var data = (JsonObject)tile["tile-data"]!;
        Assert.Equal("directory-tile", tile["tile-type"]!.ToString());
        Assert.Equal("file:///Users/me/Projects/", data["file-data"]!["_CFURLString"]!.ToString());
        Assert.Equal("Projects", data["file-label"]!.ToString());
        Assert.Equal(2, data["showas"]!.GetValue<long>());
        Assert.Equal(3, data["arrangement"]!.GetValue<long>());

        var moved = mail.Clone();
        moved.Target = "/Applications/Thunderbird.app";
        var mailTile = MacDock.Tile(moved);
        Assert.Equal(1234, mailTile["GUID"]!.GetValue<long>());               // the Dock's own key kept
        Assert.Null(mailTile["tile-data"]!["book"]);                         // the bookmark of Mail would lead back to Mail
        Assert.Equal("file:///Applications/Thunderbird.app/", mailTile["tile-data"]!["file-data"]!["_CFURLString"]!.ToString());

        // Read back, a folder's options are there to edit.
        areas[1].Items[0] = edited;
        var again = MacDock.Parse(MacDock.Apply(DockPlist, areas));
        Assert.Equal(2, again[1].Items[0].Options["showas"]);
    }

    [Fact]
    public void Icons_are_found_in_the_theme_then_the_themes_it_inherits_then_pixmaps()
    {
        var icons = Path.Combine(_box.Root, "icons");
        void Put(string rel, string text = "x") { var f = Path.Combine(icons, rel); Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllText(f, text); }
        Put("mine/index.theme", "[Icon Theme]\nName=Mine\nInherits=base\nDirectories=32x32/apps,64x64/apps,scalable/apps\n\n[32x32/apps]\nSize=32\nType=Fixed\n\n[64x64/apps]\nSize=64\nType=Fixed\n\n[scalable/apps]\nSize=48\nMinSize=8\nMaxSize=512\nType=Scalable\n");
        Put("mine/32x32/apps/editor.png");
        Put("mine/64x64/apps/editor.png");
        Put("mine/scalable/apps/terminal.svg");
        Put("base/index.theme", "[Icon Theme]\nName=Base\nDirectories=48x48/apps\n\n[48x48/apps]\nSize=48\nType=Threshold\n");
        Put("base/48x48/apps/browser.png");
        Put("base/48x48/apps/terminal.png");                                  // the theme's own comes first
        Put("hicolor/index.theme", "[Icon Theme]\nName=Hicolor\nDirectories=48x48/apps\n\n[48x48/apps]\nSize=48\n");
        Put("hicolor/48x48/apps/org.example.App.png");
        var pixmaps = Path.Combine(_box.Root, "pixmaps");
        Directory.CreateDirectory(pixmaps);
        File.WriteAllText(Path.Combine(pixmaps, "old.xpm.png"), "x");

        var theme = new IconTheme("mine", [icons], [pixmaps]);
        Assert.Equal(["mine", "base", "hicolor"], theme.Chain);
        Assert.EndsWith("mine/64x64/apps/editor.png", theme.Find("editor", 64));
        Assert.EndsWith("mine/32x32/apps/editor.png", theme.Find("editor", 30));
        Assert.EndsWith("mine/scalable/apps/terminal.svg", theme.Find("terminal", 48));
        Assert.EndsWith("base/48x48/apps/browser.png", theme.Find("browser", 64));
        Assert.EndsWith("hicolor/48x48/apps/org.example.App.png", theme.Find("org.example.App"));
        Assert.EndsWith("pixmaps/old.xpm.png", theme.Find("old.xpm"));
        Assert.Null(theme.Find("nothing"));
        Assert.Equal("/abs/none.png" is var p && File.Exists(p) ? p : null, theme.Find("/abs/none.png"));

        // A pinned app's icon: its desktop file's Icon=, then its id (as flatpaks are named), from the user's copy first.
        var apps = Path.Combine(_box.Root, "apps");
        Directory.CreateDirectory(apps);
        File.WriteAllText(Path.Combine(apps, "code.desktop"), "[Desktop Entry]\nType=Application\nName=Code\nIcon=editor\nExec=code\n");
        var before = AppIcons.AppFolders;
        AppIcons.AppFolders = () => [apps];
        try
        {
            Assert.Equal(["editor", "code", "application-x-executable", "applications-other", "system-run"], AppIcons.AppIconNames("code.desktop", null));
            Assert.Equal("org.example.App", AppIcons.AppIconNames("org.example.App.desktop", null)[0]);
            Assert.Equal(["internet-web-browser"], AppIcons.AppIconNames("preferred://browser", null));
        }
        finally { AppIcons.AppFolders = before; }
    }
}
