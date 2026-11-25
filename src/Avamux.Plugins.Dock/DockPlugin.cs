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
                return new JsonObject { ["desktop"] = b.Name, ["areas"] = new JsonArray((await b.ReadAsync()).Select(a => (JsonNode)Json(a)).ToArray()) };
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
