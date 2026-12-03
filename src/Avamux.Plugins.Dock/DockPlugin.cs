using System.Text.Json.Nodes;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Dock;

/// <summary>What the page and the commands share: the desktop's dock, its backups and the user's launchers.</summary>
internal sealed class DockService(IDockBackend? backend, DockBackups backups, ILaunchers launchers)
{
    public IDockBackend? Backend => backend;
    public DockBackups Backups => backups;
    public ILaunchers Launchers => launchers;

    public IDockBackend Require() => backend ?? throw new InvalidOperationException(DockBackends.Unsupported());

    /// <summary>Writes the areas after a backup of the dock as it was.</summary>
    public async Task ApplyAsync(IReadOnlyList<DockArea> areas, string reason)
    {
        var b = Require();
        await backups.TakeAsync(b, reason);
        await b.WriteAsync(areas);
    }

    /// <summary>
    /// The launcher behind a pinned app: the user's own (Linux: the same desktop file id in their folder; macOS: an app
    /// avamux made), else the installed app's, which is copied to the user's folder when it is first saved.
    /// </summary>
    public (Launcher? Own, AppInfo? App) LauncherOf(DockItem item, IReadOnlyList<AppInfo> apps)
    {
        if (item.Kind != DockItemKind.App || item.Target.StartsWith("preferred://", StringComparison.Ordinal)) return (null, null);
        var own = OperatingSystem.IsMacOS()
            ? launchers.List().FirstOrDefault(l => l.Path.TrimEnd('/') == item.Target.TrimEnd('/'))
            : launchers.List().FirstOrDefault(l => l.Id == item.Target || l.Path == item.Target);
        if (own is not null || OperatingSystem.IsMacOS()) return (own, null);
        if (item.Target.StartsWith('/') && item.Target.EndsWith(".desktop", StringComparison.Ordinal) && File.Exists(item.Target))
            return (null, new AppInfo(Path.GetFileName(item.Target), item.Label, item.Target));
        return (null, apps.FirstOrDefault(a => a.Id == item.Target));
    }

    /// <summary>Saves a pinned app's launcher (copying the installed app's first, if it is not the user's yet).</summary>
    public Launcher SaveLauncher(Launcher? own, AppInfo? app, LauncherSpec spec) =>
        launchers.Save(spec, own ?? (app is not null ? launchers.Customize(app) : throw new InvalidOperationException("There is no launcher to change.")));

    public static DockArea Area(IReadOnlyList<DockArea> areas, string? id)
    {
        if (areas.Count == 0) throw new InvalidOperationException("No dock or task manager was found to pin to.");
        if (string.IsNullOrEmpty(id)) return areas[0];
        return areas.FirstOrDefault(a => a.Id == id) ?? (int.TryParse(id, out var n) && n >= 1 && n <= areas.Count ? areas[n - 1] : null)
            ?? throw new KeyNotFoundException($"No area '{id}'. `avamux dock show` lists them.");
    }

    public static int IndexOf(DockArea area, string item)
    {
        var i = area.Items.FindIndex(x => string.Equals(x.Label, item, StringComparison.OrdinalIgnoreCase) || x.Target == item);
        if (i < 0 && int.TryParse(item, out var n) && n >= 1 && n <= area.Items.Count) i = n - 1;
        return i >= 0 ? i : throw new KeyNotFoundException($"Nothing called '{item}' in {area.Title}.");
    }
}

/// <summary>The Dock page and <c>avamux dock …</c>: what is pinned to the dock or taskbar, its settings, backups, and launchers.</summary>
public sealed class DockPlugin : IAvamuxPlugin
{
    private IPluginContext? _context;
    internal DockService? Service { get; set; }

    public string Id => "dock";
    public string Name => "Dock";
    public string Description => "Edit what is pinned to your dock or taskbar (KDE Plasma, GNOME, macOS) and its position, size and hiding, with a backup before every change; make launchers for any command.";

    public void Activate(IPluginContext context)
    {
        _context = context;
        Service ??= new DockService(
            DockBackends.ForThisDesktop(context.DataDirectory),
            new DockBackups(Path.Combine(context.DataDirectory, "backups")),
            OperatingSystem.IsMacOS() ? MacLaunchers.ForUser() : LinuxLaunchers.ForUser());
        var look = new Look(context);
        var service = Service;
        context.AddPage(new PluginPage
        {
            Id = "dock", Name = "Dock", Icon = PathIcons.Dock, Tip = "What is pinned to your dock or taskbar, and launchers",
            CreateView = () => new DockPage(look, service),
        });
        foreach (var c in Commands()) context.AddCommand(c);
        context.AddAction(new PluginAction { Id = "reload", Title = "Read the Dock Again", Keys = "k r", Icon = "refresh", Page = "dock", Run = () => On(context, p => p.Reload()) });
        context.AddAction(new PluginAction { Id = "apply", Title = "Apply the Changes", Keys = "k a", Icon = "check", Page = "dock", Run = () => On(context, p => p.Apply()) });
        context.AddAction(new PluginAction { Id = "discard", Title = "Discard the Changes", Keys = "k d", Icon = "undo", Page = "dock", Run = () => On(context, p => { p.Discard(); return Task.CompletedTask; }) });
        context.AddAction(new PluginAction { Id = "pin-app", Title = "Pin an App…", Keys = "k p", Icon = "plus", Page = "dock", Run = () => On(context, p => p.PinApp()) });
    }

    /// <summary>Shows the page, then does something on it (an action of the palette or which-key).</summary>
    private static Task On(IPluginContext context, Func<DockPage, Task> act)
    {
        context.Navigate("dock");
        return DockPage.Last is { } page ? act(page) : Task.CompletedTask;
    }

    public void Deactivate() => _context = null;

    private static JsonObject Json(DockArea a) => new()
    {
        ["id"] = a.Id, ["title"] = a.Title,
        ["items"] = new JsonArray(a.Items.Select(i => (JsonNode)new JsonObject { ["kind"] = i.Kind.ToString().ToLowerInvariant(), ["label"] = i.ToString(), ["target"] = i.Target }).ToArray()),
        ["settings"] = a.Settings is { } s && !a.SettingsShared ? new JsonObject { ["position"] = s.Position, ["size"] = s.Size, ["autoHide"] = s.AutoHide } : null,
    };

    private static void Confirm(IDockBackend backend, PluginArgs a)
    {
        if (backend.RestartsOnApply && !a.Flag("yes")) throw new InvalidOperationException("This restarts the Dock (it disappears for a moment). Run it again with --yes.");
    }

    private DockService S => Service ?? throw new InvalidOperationException("The Dock plugin is off.");

    private static readonly PluginCommandParam Yes = PluginCommandParam.Switch("yes", "On macOS: go ahead although the Dock restarts.");
    private static readonly PluginCommandParam AreaParam = PluginCommandParam.Option("area", "Which panel or side, by id or number (see dock show). Default: the first.");

    /// <summary>Changes one area, after a backup, and returns it as it is then.</summary>
    private async Task<JsonNode?> ChangeAsync(PluginArgs a, string reason, Action<DockArea, IDockBackend> change)
    {
        var backend = S.Require();
        Confirm(backend, a);
        var areas = await backend.ReadAsync();
        var area = DockService.Area(areas, a.Str("area"));
        change(area, backend);
        await S.ApplyAsync(areas, reason);
        return Json(DockService.Area(await backend.ReadAsync(), area.Id));
    }

    private IEnumerable<PluginCommand> Commands()
    {
        yield return new PluginCommand
        {
            Name = "dock show", Help = "What is pinned to the dock or taskbar, by panel (or side), with the settings.",
            Run = async _ =>
            {
                var b = S.Require();
                var areas = await b.ReadAsync();
                var json = new JsonObject { ["desktop"] = b.Name, ["areas"] = new JsonArray(areas.Select(a => (JsonNode)Json(a)).ToArray()) };
                // Each item's icon file, for scripts that show them.
                for (var i = 0; i < areas.Count; i++)
                    for (var j = 0; j < areas[i].Items.Count; j++)
                        json["areas"]![i]!["items"]![j]!["icon"] = await AppIcons.FileForAsync(areas[i].Items[j], null, 64);
                return json;
            },
        };
        yield return new PluginCommand
        {
            Name = "dock apps", Help = "The installed apps that can be pinned.",
            Params = [PluginCommandParam.RestOf("filter", "Only those whose name or id has this.")],
            Run = async a =>
            {
                var filter = a.Str("filter") ?? "";
                var apps = await S.Require().AppsAsync();
                return new JsonArray(apps.Where(x => x.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || x.Id.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    .Select(x => (JsonNode)new JsonObject { ["id"] = x.Id, ["name"] = x.Name, ["path"] = x.Path }).ToArray());
            },
        };
        yield return new PluginCommand
        {
            Name = "dock pin", Help = "Pin an app (by id or name, see dock apps), a folder or a file.",
            Params = [PluginCommandParam.Arg("what", "An app id or name, or a path.", true), AreaParam, PluginCommandParam.Option("at", "Position, 1 for the first (default: the end)."), Yes],
            Run = async a =>
            {
                var what = a.Require("what");
                var backend = S.Require();
                DockItem item;
                var path = what.StartsWith('~') ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), what.TrimStart('~', '/')) : what;
                if (path.StartsWith('/') && (File.Exists(path) || Directory.Exists(path))) item = backend.ItemForPath(path);
                else
                {
                    var apps = await backend.AppsAsync();
                    var app = apps.FirstOrDefault(x => x.Id == what || x.Id == what + ".desktop") ?? apps.FirstOrDefault(x => string.Equals(x.Name, what, StringComparison.OrdinalIgnoreCase))
                        ?? throw new KeyNotFoundException($"No app '{what}'. `avamux dock apps {what}` lists the ones like it.");
                    item = backend.ItemFor(app);
                }
                return await ChangeAsync(a, "before pinning " + item.Label, (area, _) =>
                {
                    var at = a.Int("at") is { } n ? Math.Clamp(n - 1, 0, area.Items.Count) : area.Items.Count;
                    area.Items.Insert(at, item);
                });
            },
        };
        yield return new PluginCommand
        {
            Name = "dock unpin", Help = "Take something off the dock, by its name, target or position.",
            Params = [PluginCommandParam.Arg("item", "Its name, target or position.", true), AreaParam, Yes],
            Run = a => ChangeAsync(a, "before unpinning " + a.Require("item"), (area, _) => area.Items.RemoveAt(DockService.IndexOf(area, a.Require("item")))),
        };
        yield return new PluginCommand
        {
            Name = "dock move", Help = "Move something on the dock to another position.",
            Params = [PluginCommandParam.Arg("item", "Its name, target or position.", true), PluginCommandParam.Arg("to", "The new position, 1 for the first.", true), AreaParam, Yes],
            Run = a => ChangeAsync(a, "before moving " + a.Require("item"), (area, _) =>
            {
                var from = DockService.IndexOf(area, a.Require("item"));
                var item = area.Items[from];
                area.Items.RemoveAt(from);
                area.Items.Insert(Math.Clamp((a.Int("to") ?? 1) - 1, 0, area.Items.Count), item);
            }),
        };
        yield return new PluginCommand
        {
            Name = "dock space", Help = "Add a space between the Dock's items (macOS).",
            Params = [AreaParam, PluginCommandParam.Option("at", "Position, 1 for the first (default: the end)."), PluginCommandParam.Switch("small", "A small space."), Yes],
            Run = a => ChangeAsync(a, "before adding a space", (area, _) =>
            {
                if (!area.AllowsSpacers) throw new InvalidOperationException("This dock has no spaces.");
                var at = a.Int("at") is { } n ? Math.Clamp(n - 1, 0, area.Items.Count) : area.Items.Count;
                area.Items.Insert(at, new DockItem { Kind = a.Flag("small") ? DockItemKind.SmallSpacer : DockItemKind.Spacer });
            }),
        };
        yield return new PluginCommand
        {
            Name = "dock set", Help = "Change where the dock or panel is, its size, and whether it hides.",
            Params = [AreaParam, PluginCommandParam.Option("position", "bottom, top, left or right."), PluginCommandParam.Option("size", "Icon size or panel thickness, in pixels."),
                      PluginCommandParam.Option("autohide", "on or off."), Yes],
            Run = a => ChangeAsync(a, "before changing the settings", (area, backend) =>
            {
                var s = area.Settings ?? throw new InvalidOperationException($"{area.Title} has no settings avamux can change.");
                if (a.Str("position") is { } p)
                    s.Position = backend.Positions.FirstOrDefault(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException($"Position is one of {string.Join(", ", backend.Positions)}.");
                if (a.Int("size") is { } size) s.Size = Math.Clamp(size, backend.SizeRange.Min, backend.SizeRange.Max);
                if (a.Str("autohide") is { } hide) s.AutoHide = hide.ToLowerInvariant() is "on" or "true" or "yes" or "1";
            }),
        };
        yield return new PluginCommand
        {
            Name = "dock edit",
            Help = "Change something pinned. An app: its launcher's name, command, icon or comment (Linux; saved as your own copy, so the dock follows at once). " +
                   "A folder, file or address: what it points at (--target), and its --name on macOS.",
            Params =
            [
                PluginCommandParam.Arg("item", "Its name, target or position.", true), AreaParam,
                PluginCommandParam.Option("name", "A new name."), PluginCommandParam.Option("command", "An app's new command line."),
                PluginCommandParam.Option("icon", "An app's new icon: a name from the icon theme or a picture file."), PluginCommandParam.Option("comment", "An app's new comment."),
                PluginCommandParam.Option("target", "A folder's, file's or address's new target."), Yes,
            ],
            Run = async a =>
            {
                var backend = S.Require();
                var areas = await backend.ReadAsync();
                var area = DockService.Area(areas, a.Str("area"));
                var index = DockService.IndexOf(area, a.Require("item"));
                var item = area.Items[index];
                if (item.Kind == DockItemKind.App)
                {
                    if (a.Str("target") is not null) throw new ArgumentException("An app's target is the app: unpin it and pin another instead.");
                    var (own, app) = S.LauncherOf(item, await backend.AppsAsync());
                    if (own is null && app is null) throw new InvalidOperationException($"{item.Label} has no launcher avamux can change" + (OperatingSystem.IsMacOS() ? " (on macOS, only launchers made here)." : "."));
                    var was = own?.Spec ?? LinuxLaunchers.SpecOf(DesktopEntry.Load(app!.Path), app.Path);
                    var spec = was with
                    {
                        Name = a.Str("name") ?? was.Name, Command = a.Str("command") ?? was.Command, Icon = a.Str("icon") ?? was.Icon, Comment = a.Str("comment") ?? was.Comment,
                    };
                    var saved = S.SaveLauncher(own, app, spec);
                    return new JsonObject { ["launcher"] = saved.Path, ["name"] = saved.Spec.Name, ["command"] = saved.Spec.Command, ["icon"] = saved.Spec.Icon };
                }
                if (item.Kind is DockItemKind.Spacer or DockItemKind.SmallSpacer) throw new InvalidOperationException("A space has nothing to change.");
                Confirm(backend, a);
                var edited = item.Clone();
                if (a.Str("target") is { } t)
                {
                    if (item.Kind == DockItemKind.Url) edited.Target = t;
                    else
                    {
                        var path = t.StartsWith('~') ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), t.TrimStart('~', '/')) : t;
                        if (!File.Exists(path) && !Directory.Exists(path)) throw new FileNotFoundException($"{path} is not there.");
                        edited = OperatingSystem.IsMacOS() && (item.Kind == DockItemKind.Folder) == Directory.Exists(path) ? edited : backend.ItemForPath(path);
                        edited.Target = path.TrimEnd('/');
                        edited.Label = Path.GetFileNameWithoutExtension(edited.Target);
                    }
                }
                if (a.Str("name") is { } n) edited.Label = n;
                area.Items[index] = edited;
                await S.ApplyAsync(areas, "before editing " + item.Label);
                return Json(DockService.Area(await backend.ReadAsync(), area.Id));
            },
        };
        yield return new PluginCommand
        {
            Name = "dock backups", Help = "The backups of the dock, newest first (one is taken before every change).",
            Run = _ => Task.FromResult<JsonNode?>(new JsonArray(S.Backups.List().Select(b => (JsonNode)new JsonObject
            {
                ["id"] = b.Id, ["taken"] = b.Taken, ["desktop"] = b.Backend, ["reason"] = b.Reason,
            }).ToArray())),
        };
        yield return new PluginCommand
        {
            Name = "dock backup", Help = "Take a backup of the dock now.",
            Params = [PluginCommandParam.RestOf("note", "Why, for the list.")],
            Run = async a => { var b = await S.Backups.TakeAsync(S.Require(), a.Str("note") ?? "taken by hand"); return new JsonObject { ["id"] = b.Id }; },
        };
        yield return new PluginCommand
        {
            Name = "dock restore", Help = "Put the dock back as a backup has it (after a backup of it as it is now).",
            Params = [PluginCommandParam.Arg("id", "The backup's id, or latest.", true), Yes],
            Run = async a =>
            {
                Confirm(S.Require(), a);
                await S.Backups.RestoreAsync(S.Require(), a.Require("id"));
                return "restored " + a.Require("id");
            },
        };
        yield return new PluginCommand
        {
            Name = "dock launchers", Help = "Your own launchers (desktop files in ~/.local/share/applications; apps made here in ~/Applications on macOS).",
            Run = _ => Task.FromResult<JsonNode?>(new JsonArray(S.Launchers.List().Select(l => (JsonNode)new JsonObject
            {
                ["id"] = l.Id, ["name"] = l.Spec.Name, ["command"] = l.Spec.Command, ["icon"] = l.Spec.Icon, ["madeHere"] = l.MadeHere, ["replacesSystem"] = l.OverridesSystem, ["file"] = l.Path,
            }).ToArray())),
        };
        yield return new PluginCommand
        {
            Name = "dock launcher add", Help = "Make a launcher for a command line, which then shows in menus and can be pinned.",
            Params =
            [
                PluginCommandParam.Arg("name", "What it is called.", true), PluginCommandParam.Option("command", "The command line it runs.", true),
                PluginCommandParam.Option("icon", "An icon name or a picture file."), PluginCommandParam.Option("comment", "A line about it."),
                PluginCommandParam.Option("cwd", "Folder to run it in."), PluginCommandParam.Switch("terminal", "Run it in a terminal (Linux)."),
            ],
            Run = a =>
            {
                var l = S.Launchers.Save(new LauncherSpec(a.Require("name"), a.Require("command"), a.Str("icon") ?? "", a.Str("comment") ?? "", a.Str("cwd") ?? "", a.Flag("terminal")));
                return Task.FromResult<JsonNode?>(new JsonObject { ["id"] = l.Id, ["file"] = l.Path });
            },
        };
        yield return new PluginCommand
        {
            Name = "dock launcher remove", Help = "Remove one of your launchers (one that replaced an app's gives the app's back).",
            Params = [PluginCommandParam.Arg("id", "Its id or name (see dock launchers).", true)],
            Run = a =>
            {
                var id = a.Require("id");
                var l = S.Launchers.List().FirstOrDefault(x => x.Id == id || string.Equals(x.Spec.Name, id, StringComparison.OrdinalIgnoreCase))
                    ?? throw new KeyNotFoundException($"No launcher '{id}'.");
                S.Launchers.Remove(l);
                return Task.FromResult<JsonNode?>("removed " + l.Spec.Name);
            },
        };
    }
}
