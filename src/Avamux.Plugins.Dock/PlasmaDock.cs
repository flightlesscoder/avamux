using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Dock;

/// <summary>
/// KDE Plasma's panels: the launchers pinned to each task manager, and each panel's position, thickness and hiding,
/// read and changed through plasmashell's scripting interface (org.kde.PlasmaShell.evaluateScript), the way Plasma's
/// own tools do. Editing the config file instead does not work while Plasma runs: it writes over it.
/// </summary>
internal sealed class PlasmaDock(string bus) : IDockBackend
{
    public string Name => "KDE Plasma";
    public IReadOnlyList<string> Positions { get; } = ["bottom", "top", "left", "right"];
    public (int Min, int Max) SizeRange => (16, 160);
    public bool RestartsOnApply => false;

    /// <summary>The program that talks to the session bus: a qdbus of Qt 6, else gdbus. Null when there is none.</summary>
    public static string? Bus() =>
        new[] { "qdbus-qt6", "qdbus6", "qdbus" }.FirstOrDefault(Proc.Exists) ?? (Proc.Exists("gdbus") ? "gdbus" : null);

    /// <summary>Runs a script in plasmashell and returns what it printed.</summary>
    private async Task<string> EvalAsync(string script)
    {
        var r = bus == "gdbus"
            ? await Proc.RunAsync("gdbus", ["call", "--session", "--dest", "org.kde.plasmashell", "--object-path", "/PlasmaShell", "--method", "org.kde.PlasmaShell.evaluateScript", script])
            : await Proc.RunAsync(bus, ["org.kde.plasmashell", "/PlasmaShell", "org.kde.PlasmaShell.evaluateScript", script]);
        if (!r.Ok) throw new InvalidOperationException("plasmashell did not run the script: " + r.Problem);
        var output = bus == "gdbus" ? GVariantString(r.Stdout) : r.Stdout;
        if (output.TrimStart().StartsWith("Error", StringComparison.Ordinal) || output.Contains("ReferenceError", StringComparison.Ordinal) || output.Contains("TypeError", StringComparison.Ordinal))
            throw new InvalidOperationException("plasmashell: " + output.Trim());
        return output;
    }

    /// <summary>The string in gdbus's reply: ('text',) with GVariant escapes.</summary>
    public static string GVariantString(string reply)
    {
        var t = reply.Trim();
        var start = t.IndexOfAny(['\'', '"']);
        if (start < 0) return t;
        var quote = t[start];
        var b = new StringBuilder();
        for (var i = start + 1; i < t.Length; i++)
        {
            var c = t[i];
            if (c == quote) break;
            if (c == '\\' && i + 1 < t.Length)
            {
                var n = t[++i];
                b.Append(n switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => n });
                continue;
            }
            b.Append(c);
        }
        return b.ToString();
    }

    /// <summary>Every panel with its settings and its task managers' launchers, as JSON.</summary>
    private const string ReadScript = """
        var out = [];
        panels().forEach(function (p) {
          var tasks = [];
          p.widgets().forEach(function (w) {
            if (w.type == "org.kde.plasma.taskmanager" || w.type == "org.kde.plasma.icontasks") {
              w.currentConfigGroup = ["General"];
              tasks.push({ id: w.id, type: w.type, launchers: String(w.readConfig("launchers", "")) });
            }
          });
          out.push({ id: p.id, location: p.location, height: p.height, hiding: p.hiding, screen: p.screen, floating: p.floating, tasks: tasks });
        });
        print(JSON.stringify(out));
        """;

    public Task<string> SnapshotAsync() => EvalAsync(ReadScript);

    public async Task<List<DockArea>> ReadAsync() => Parse(await SnapshotAsync(), LinuxApps.List());

    /// <summary>The panels' JSON as areas: one per task manager, the panel's settings on the first of each panel.</summary>
    public static List<DockArea> Parse(string json, IReadOnlyList<AppInfo> apps)
    {
        var areas = new List<DockArea>();
        var panels = JsonNode.Parse(json) as JsonArray ?? [];
        var number = 0;
        foreach (var p in panels.OfType<JsonObject>())
        {
            number++;
            var tasks = (p["tasks"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            for (var t = 0; t < tasks.Count; t++)
            {
                var w = tasks[t];
                var hiding = p["hiding"]?.ToString() ?? "none";
                var settings = new DockSettings
                {
                    Position = p["location"]?.ToString(), Size = p["height"]?.GetValue<int>(), AutoHide = hiding != "none",
                    More = { ["hiding"] = hiding, ["floating"] = p["floating"]?.DeepClone() },
                };
                areas.Add(new DockArea
                {
                    Id = $"{p["id"]}/{w["id"]}",
                    Title = $"Panel {number} ({p["location"]}, screen {(p["screen"]?.GetValue<int>() ?? 0) + 1})" + (tasks.Count > 1 ? $", task manager {t + 1}" : ""),
                    Items = Launchers(w["launchers"]?.ToString() ?? "", apps), Settings = settings, SettingsShared = t > 0,
                    AllowsFolders = true, AllowsSpacers = false,
                });
            }
        }
        return areas;
    }

    /// <summary>The launchers setting: a comma-separated list of applications:foo.desktop, file:///…, preferred://browser.</summary>
    public static List<DockItem> Launchers(string value, IReadOnlyList<AppInfo> apps) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => Item(l, apps)).ToList();

    private static DockItem Item(string launcher, IReadOnlyList<AppInfo> apps)
    {
        if (launcher.StartsWith("applications:", StringComparison.Ordinal))
        {
            var id = launcher["applications:".Length..];
            return new DockItem { Kind = DockItemKind.App, Target = id, Label = LinuxApps.NameOf(id, apps) };
        }
        if (launcher.StartsWith("file://", StringComparison.Ordinal) && Uri.TryCreate(launcher, UriKind.Absolute, out var uri))
        {
            var path = uri.LocalPath;
            if (path.EndsWith(".desktop", StringComparison.Ordinal))
                return new DockItem { Kind = DockItemKind.App, Target = path, Label = File.Exists(path) ? DesktopEntry.Load(path).Get("Name") ?? Path.GetFileName(path) : Path.GetFileName(path) };
            return new DockItem { Kind = Directory.Exists(path) ? DockItemKind.Folder : DockItemKind.File, Target = path, Label = Path.GetFileName(path.TrimEnd('/')) is { Length: > 0 } n ? n : path };
        }
        if (launcher.StartsWith("preferred://", StringComparison.Ordinal))
            return new DockItem { Kind = DockItemKind.App, Target = launcher, Label = "Default " + launcher["preferred://".Length..] };
        return new DockItem { Kind = DockItemKind.Url, Target = launcher, Label = launcher };
    }

    /// <summary>An item as the launchers setting writes it.</summary>
    public static string LauncherOf(DockItem item) => item.Kind switch
    {
        DockItemKind.App when item.Target.Contains("://", StringComparison.Ordinal) => item.Target,
        DockItemKind.App when item.Target.StartsWith('/') => new Uri(item.Target).AbsoluteUri,
        DockItemKind.App => "applications:" + item.Target,
        DockItemKind.Folder or DockItemKind.File => new Uri(item.Target).AbsoluteUri,
        _ => item.Target,
    };

    /// <summary>The script that writes the areas: each task manager's launchers, each panel's settings once.</summary>
    public static string WriteScript(IReadOnlyList<DockArea> areas)
    {
        var b = new StringBuilder("var launchers = {}; var settings = {};\n");
        foreach (var a in areas)
        {
            var parts = a.Id.Split('/');
            b.Append($"launchers[{JsonSerializer.Serialize(parts[1])}] = {JsonSerializer.Serialize(a.Items.Select(LauncherOf).ToArray())};\n");
            if (a.Settings is { } s && !a.SettingsShared)
            {
                var hiding = s.AutoHide == true ? (s.More.GetValueOrDefault("hiding")?.ToString() is { } h && h != "none" ? h : "autohide") : "none";
                b.Append($"settings[{JsonSerializer.Serialize(parts[0])}] = {new JsonObject { ["location"] = s.Position, ["height"] = s.Size, ["hiding"] = hiding }.ToJsonString()};\n");
            }
        }
        b.Append("""
            panels().forEach(function (p) {
              var s = settings[String(p.id)];
              if (s) {
                if (s.location && p.location != s.location) p.location = s.location;
                if (s.height && p.height != s.height) p.height = s.height;
                if (s.hiding && p.hiding != s.hiding) p.hiding = s.hiding;
              }
              p.widgets().forEach(function (w) {
                var l = launchers[String(w.id)];
                if (l === undefined) return;
                w.currentConfigGroup = ["General"];
                w.writeConfig("launchers", l);
                w.reloadConfig();
              });
            });
            print("ok");
            """);
        return b.ToString();
    }

    public async Task WriteAsync(IReadOnlyList<DockArea> areas)
    {
        var result = await EvalAsync(WriteScript(areas));
        if (!result.Contains("ok", StringComparison.Ordinal)) throw new InvalidOperationException("plasmashell: " + result.Trim());
    }

    public async Task RestoreAsync(string snapshot) => await WriteAsync(Parse(snapshot, LinuxApps.List()));

    public Task<List<AppInfo>> AppsAsync() => Task.Run(() => LinuxApps.List());

    public DockItem ItemFor(AppInfo app) => new() { Kind = DockItemKind.App, Target = app.Id, Label = app.Name };

    public DockItem ItemForPath(string path) =>
        path.EndsWith(".desktop", StringComparison.Ordinal) && File.Exists(path)
            ? new DockItem { Kind = DockItemKind.App, Target = path, Label = DesktopEntry.Load(path).Get("Name") ?? Path.GetFileName(path) }
            : new DockItem { Kind = Directory.Exists(path) ? DockItemKind.Folder : DockItemKind.File, Target = path, Label = Path.GetFileName(path.TrimEnd('/')) };
}

/// <summary>
/// GNOME's dash (the favourite apps, org.gnome.shell favorite-apps), and Dash to Dock's or Ubuntu Dock's position,
/// icon size and hiding when that extension is installed.
/// </summary>
internal sealed class GnomeDock : IDockBackend
{
    private const string Shell = "org.gnome.shell", Dock = "org.gnome.shell.extensions.dash-to-dock";

    public string Name => "GNOME";
    public IReadOnlyList<string> Positions { get; } = ["BOTTOM", "LEFT", "RIGHT", "TOP"];
    public (int Min, int Max) SizeRange => (16, 128);
    public bool RestartsOnApply => false;

    private static async Task<string?> Get(string schema, string key)
    {
        var r = await Proc.RunAsync("gsettings", ["get", schema, key]);
        return r.Ok ? r.Stdout.Trim() : null;
    }

    private static async Task Set(string schema, string key, string value)
    {
        var r = await Proc.RunAsync("gsettings", ["set", schema, key, value]);
        if (!r.Ok) throw new InvalidOperationException($"gsettings set {schema} {key}: {r.Problem}");
    }

    /// <summary>A GVariant string array: ['a.desktop', 'b.desktop'] or @as [].</summary>
    public static List<string> ParseStrings(string variant)
    {
        var list = new List<string>();
        var t = variant.Trim();
        for (var i = 0; i < t.Length; i++)
        {
            if (t[i] is not ('\'' or '"')) continue;
            var quote = t[i];
            var b = new StringBuilder();
            for (i++; i < t.Length && t[i] != quote; i++)
            {
                if (t[i] == '\\' && i + 1 < t.Length) i++;
                b.Append(t[i]);
            }
            list.Add(b.ToString());
        }
        return list;
    }

    public static string FormatStrings(IEnumerable<string> items) =>
        "[" + string.Join(", ", items.Select(s => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'")) + "]";

    public async Task<List<DockArea>> ReadAsync()
    {
        var apps = LinuxApps.List();
        var favorites = ParseStrings(await Get(Shell, "favorite-apps") ?? "[]");
        var area = new DockArea
        {
            Id = "dash", Title = "Dash (favourite apps)", AllowsFolders = false,
            Items = favorites.Select(id => new DockItem { Kind = DockItemKind.App, Target = id, Label = LinuxApps.NameOf(id, apps) }).ToList(),
        };
        if (await Get(Dock, "dock-position") is { } position)
        {
            var size = await Get(Dock, "dash-max-icon-size");
            var fixedDock = await Get(Dock, "dock-fixed");
            area.Settings = new DockSettings { Position = position.Trim('\''), Size = int.TryParse(size, out var n) ? n : null, AutoHide = fixedDock is null ? null : fixedDock != "true" };
        }
        return [area];
    }

    public async Task WriteAsync(IReadOnlyList<DockArea> areas)
    {
        var area = areas.Single();
        await Set(Shell, "favorite-apps", FormatStrings(area.Items.Where(i => i.Kind == DockItemKind.App).Select(i => i.Target)));
        if (area.Settings is { } s)
        {
            if (s.Position is { } p) await Set(Dock, "dock-position", $"'{p.ToUpperInvariant()}'");
            if (s.Size is { } n) await Set(Dock, "dash-max-icon-size", n.ToString());
            if (s.AutoHide is { } hide) await Set(Dock, "dock-fixed", hide ? "false" : "true");
        }
    }

    public async Task<string> SnapshotAsync() => new JsonObject
    {
        ["favorites"] = await Get(Shell, "favorite-apps"), ["position"] = await Get(Dock, "dock-position"),
        ["size"] = await Get(Dock, "dash-max-icon-size"), ["fixed"] = await Get(Dock, "dock-fixed"),
    }.ToJsonString();

    public async Task RestoreAsync(string snapshot)
    {
        var o = JsonNode.Parse(snapshot) as JsonObject ?? throw new InvalidOperationException("Not a GNOME backup.");
        if (o["favorites"]?.ToString() is { } f) await Set(Shell, "favorite-apps", f);
        if (o["position"]?.ToString() is { } p) await Set(Dock, "dock-position", p);
        if (o["size"]?.ToString() is { } s) await Set(Dock, "dash-max-icon-size", s);
        if (o["fixed"]?.ToString() is { } x) await Set(Dock, "dock-fixed", x);
    }

    public Task<List<AppInfo>> AppsAsync() => Task.Run(() => LinuxApps.List());
    public DockItem ItemFor(AppInfo app) => new() { Kind = DockItemKind.App, Target = app.Id, Label = app.Name };
    public DockItem ItemForPath(string path) =>
        path.EndsWith(".desktop", StringComparison.Ordinal) ? new DockItem { Kind = DockItemKind.App, Target = Path.GetFileName(path), Label = Path.GetFileNameWithoutExtension(path) }
        : throw new InvalidOperationException("GNOME's dash holds apps only, not folders or files.");
}
