using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Dock;

/// <summary>
/// XML property lists as JSON nodes: dict → object, array → array, string → string, integer → long, true/false → bool.
/// Values JSON has no type for are objects of one tagged key ({"$real": "1.5"}, {"$data": "base64"}, {"$date": "…"}),
/// so that writing a list back gives what was read.
/// </summary>
internal static class Plist
{
    public static JsonNode? Parse(string xml)
    {
        var root = XDocument.Parse(xml).Root ?? throw new FormatException("Not a property list.");
        var first = root.Name.LocalName == "plist" ? root.Elements().FirstOrDefault() : root;
        return first is null ? null : Node(first);
    }

    private static JsonNode? Node(XElement e) => e.Name.LocalName switch
    {
        "dict" => Dict(e),
        "array" => new JsonArray(e.Elements().Select(Node).ToArray()),
        "string" => JsonValue.Create(e.Value),
        "integer" => long.TryParse(e.Value.Trim(), CultureInfo.InvariantCulture, out var l) ? JsonValue.Create(l) : new JsonObject { ["$real"] = e.Value.Trim() },
        "real" => new JsonObject { ["$real"] = e.Value.Trim() },
        "true" => JsonValue.Create(true),
        "false" => JsonValue.Create(false),
        "data" => new JsonObject { ["$data"] = string.Concat(e.Value.Where(c => !char.IsWhiteSpace(c))) },
        "date" => new JsonObject { ["$date"] = e.Value.Trim() },
        _ => null,
    };

    private static JsonObject Dict(XElement e)
    {
        var o = new JsonObject();
        var children = e.Elements().ToList();
        for (var i = 0; i + 1 < children.Count; i += 2)
            if (children[i].Name.LocalName == "key") o[children[i].Value] = Node(children[i + 1]);
        return o;
    }

    public static string Write(JsonNode? node)
    {
        var b = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        b.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n<plist version=\"1.0\">\n");
        Write(b, node, 0);
        return b.Append("</plist>\n").ToString();
    }

    private static void Write(StringBuilder b, JsonNode? node, int depth)
    {
        var pad = new string('\t', depth);
        switch (node)
        {
            case JsonObject o when o.Count == 1 && o.First().Key is "$real" or "$data" or "$date":
                var (tag, value) = o.First();
                b.Append(pad).Append($"<{tag[1..]}>{SecurityElement.Escape(value?.ToString() ?? "")}</{tag[1..]}>\n");
                break;
            case JsonObject o:
                if (o.Count == 0) { b.Append(pad).Append("<dict/>\n"); break; }
                b.Append(pad).Append("<dict>\n");
                foreach (var (k, v) in o)
                {
                    b.Append(pad).Append('\t').Append($"<key>{SecurityElement.Escape(k)}</key>\n");
                    Write(b, v, depth + 1);
                }
                b.Append(pad).Append("</dict>\n");
                break;
            case JsonArray a:
                if (a.Count == 0) { b.Append(pad).Append("<array/>\n"); break; }
                b.Append(pad).Append("<array>\n");
                foreach (var v in a) Write(b, v, depth + 1);
                b.Append(pad).Append("</array>\n");
                break;
            case JsonValue v when v.TryGetValue<bool>(out var flag):
                b.Append(pad).Append(flag ? "<true/>\n" : "<false/>\n");
                break;
            case JsonValue v when v.TryGetValue<long>(out var l):
                b.Append(pad).Append($"<integer>{l}</integer>\n");
                break;
            case JsonValue v when v.TryGetValue<int>(out var i):
                b.Append(pad).Append($"<integer>{i}</integer>\n");
                break;
            case JsonValue v when v.TryGetValue<double>(out var d):
                b.Append(pad).Append($"<real>{d.ToString(CultureInfo.InvariantCulture)}</real>\n");
                break;
            case null:
                b.Append(pad).Append("<string></string>\n");
                break;
            default:
                b.Append(pad).Append($"<string>{SecurityElement.Escape(node.ToString())}</string>\n");
                break;
        }
    }
}

/// <summary>
/// The macOS Dock: its apps and its folders side (com.apple.dock persistent-apps and persistent-others), spaces,
/// position, size and hiding. Changes are imported with <c>defaults import</c> and take effect when the Dock restarts.
/// </summary>
internal sealed class MacDock : IDockBackend
{
    public string Name => "macOS Dock";
    public IReadOnlyList<string> Positions { get; } = ["bottom", "left", "right"];
    public (int Min, int Max) SizeRange => (16, 128);
    public bool RestartsOnApply => true;

    public async Task<string> SnapshotAsync()
    {
        var r = await Proc.RunAsync("defaults", ["export", "com.apple.dock", "-"]);
        if (!r.Ok) throw new InvalidOperationException("defaults export com.apple.dock: " + r.Problem);
        return r.Stdout;
    }

    public async Task<List<DockArea>> ReadAsync() => Parse(await SnapshotAsync());

    /// <summary>The Dock's two sides, the settings on the apps side.</summary>
    public static List<DockArea> Parse(string xml)
    {
        var root = Plist.Parse(xml) as JsonObject ?? new JsonObject();
        var settings = new DockSettings
        {
            Position = root["orientation"]?.ToString() ?? "bottom",
            Size = Number(root["tilesize"]) is { } size ? (int)Math.Round(size) : 64,
            AutoHide = root["autohide"] is JsonValue v && v.TryGetValue<bool>(out var hide) && hide,
        };
        foreach (var key in new[] { "magnification", "show-recents", "largesize", "minimize-to-application" })
            if (root[key] is { } value) settings.More[key] = value.DeepClone();
        return
        [
            new DockArea { Id = "apps", Title = "Apps", Items = Tiles(root["persistent-apps"]), Settings = settings, AllowsSpacers = true, AllowsFolders = false },
            new DockArea { Id = "others", Title = "Folders and files", Items = Tiles(root["persistent-others"]), Settings = settings, SettingsShared = true, AllowsSpacers = true, AllowsFolders = true, AllowsApps = false },
        ];
    }

    private static double? Number(JsonNode? n) => n switch
    {
        JsonValue v when v.TryGetValue<long>(out var l) => l,
        JsonValue v when v.TryGetValue<double>(out var d) => d,
        JsonObject o when o["$real"]?.ToString() is { } s && double.TryParse(s, CultureInfo.InvariantCulture, out var r) => r,
        _ => null,
    };

    /// <summary>The names a folder tile's display options have in the Dock's preferences.</summary>
    public static readonly string[] FolderOptions = ["displayas", "showas", "arrangement"];

    private static List<DockItem> Tiles(JsonNode? list) => (list as JsonArray ?? []).OfType<JsonObject>().Select(t =>
    {
        var (kind, label, path) = Read(t);
        var item = new DockItem { Kind = kind, Label = label, Target = path, Raw = t.DeepClone() };
        if (kind == DockItemKind.Folder && t["tile-data"] is JsonObject data)
            foreach (var key in FolderOptions)
                if (Number(data[key]) is { } n) item.Options[key] = (long)n;
        return item;
    }).ToList();

    /// <summary>What a tile is, what it is called and what it points at.</summary>
    private static (DockItemKind Kind, string Label, string Path) Read(JsonObject t)
    {
        var type = t["tile-type"]?.ToString() ?? "";
        var data = t["tile-data"] as JsonObject;
        var label = data?["file-label"]?.ToString() ?? data?["label"]?.ToString() ?? "";
        var url = data?["file-data"]?["_CFURLString"]?.ToString() ?? data?["url"]?["_CFURLString"]?.ToString() ?? "";
        var path = url.StartsWith("file://", StringComparison.Ordinal) && Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.LocalPath.TrimEnd('/') : url;
        var kind = type switch
        {
            "spacer-tile" => DockItemKind.Spacer,
            "small-spacer-tile" => DockItemKind.SmallSpacer,
            "directory-tile" => DockItemKind.Folder,
            "url-tile" => DockItemKind.Url,
            _ => path.EndsWith(".app", StringComparison.Ordinal) ? DockItemKind.App : DockItemKind.File,
        };
        return (kind, label.Length > 0 ? label : Path.GetFileNameWithoutExtension(path), path);
    }

    private static JsonObject FileData(DockItem item) => new()
    {
        ["_CFURLString"] = new Uri(item.Target + (item.Kind is DockItemKind.Folder or DockItemKind.App ? "/" : "")).AbsoluteUri, ["_CFURLStringType"] = 15L,
    };

    /// <summary>
    /// The tile to write for an item: one read from the Dock as it was, with what was edited here changed in it (its
    /// label, what it points at, a folder's options), so the Dock's own keys are kept; a new one for an item added here.
    /// </summary>
    public static JsonObject Tile(DockItem item)
    {
        if (item.Raw is JsonObject raw)
        {
            var t = (JsonObject)raw.DeepClone();
            var (_, label, path) = Read(t);
            var data = t["tile-data"] as JsonObject ?? new JsonObject();
            t["tile-data"] = data;
            if (item.Label != label && item.Kind is not (DockItemKind.Spacer or DockItemKind.SmallSpacer))
                data[item.Kind == DockItemKind.Url ? "label" : "file-label"] = item.Label;
            if (item.Target != path)
            {
                if (item.Kind == DockItemKind.Url) data["url"] = new JsonObject { ["_CFURLString"] = item.Target, ["_CFURLStringType"] = 15L };
                else
                {
                    data["file-data"] = FileData(item);
                    // What the Dock kept about the old target would point it back there.
                    foreach (var stale in new[] { "book", "bundle-identifier", "file-mod-date", "parent-mod-date", "file-type" }) data.Remove(stale);
                }
            }
            foreach (var (key, value) in item.Options) data[key] = value;
            return t;
        }
        if (item.Kind is DockItemKind.Spacer or DockItemKind.SmallSpacer)
            return new JsonObject { ["tile-data"] = new JsonObject(), ["tile-type"] = item.Kind == DockItemKind.Spacer ? "spacer-tile" : "small-spacer-tile" };
        if (item.Kind == DockItemKind.Url)
            return new JsonObject
            {
                ["tile-data"] = new JsonObject { ["label"] = item.Label, ["url"] = new JsonObject { ["_CFURLString"] = item.Target, ["_CFURLStringType"] = 15L } },
                ["tile-type"] = "url-tile",
            };
        var folder = item.Kind == DockItemKind.Folder;
        var fresh = new JsonObject { ["file-data"] = FileData(item), ["file-label"] = item.Label };
        if (folder)
        {
            fresh["arrangement"] = 1L; fresh["displayas"] = 0L; fresh["showas"] = 0L;
            foreach (var (key, value) in item.Options) fresh[key] = value;
        }
        return new JsonObject { ["tile-data"] = fresh, ["tile-type"] = folder ? "directory-tile" : "file-tile" };
    }

    /// <summary>The Dock's preferences with the areas put in (everything else as it was).</summary>
    public static string Apply(string xml, IReadOnlyList<DockArea> areas)
    {
        var root = Plist.Parse(xml) as JsonObject ?? new JsonObject();
        foreach (var a in areas)
            root[a.Id == "apps" ? "persistent-apps" : "persistent-others"] = new JsonArray(a.Items.Select(i => (JsonNode)Tile(i)).ToArray());
        if (areas.FirstOrDefault(a => a.Settings is not null && !a.SettingsShared)?.Settings is { } s)
        {
            if (s.Position is { } p) root["orientation"] = p;
            if (s.Size is { } size) root["tilesize"] = (long)size;
            if (s.AutoHide is { } hide) root["autohide"] = hide;
            foreach (var (k, v) in s.More) root[k] = v?.DeepClone();
        }
        return Plist.Write(root);
    }

    public async Task WriteAsync(IReadOnlyList<DockArea> areas) => await ImportAsync(Apply(await SnapshotAsync(), areas));

    public Task RestoreAsync(string snapshot) => ImportAsync(snapshot);

    private static async Task ImportAsync(string xml)
    {
        var file = Path.Combine(Path.GetTempPath(), $"avamux-dock-{Guid.NewGuid():N}.plist");
        await File.WriteAllTextAsync(file, xml);
        try
        {
            var r = await Proc.RunAsync("defaults", ["import", "com.apple.dock", file]);
            if (!r.Ok) throw new InvalidOperationException("defaults import com.apple.dock: " + r.Problem);
        }
        finally { File.Delete(file); }
        await Proc.RunAsync("killall", ["Dock"]); // it starts again by itself, with the new preferences
    }

    public Task<List<AppInfo>> AppsAsync() => Task.Run(() =>
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new[] { "/Applications", "/Applications/Utilities", "/System/Applications", "/System/Applications/Utilities", Path.Combine(home, "Applications") }
            .Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateDirectories(d, "*.app"))
            .Select(p => new AppInfo(p, Path.GetFileNameWithoutExtension(p), p))
            .DistinctBy(a => a.Id).OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    });

    public DockItem ItemFor(AppInfo app) => new() { Kind = DockItemKind.App, Target = app.Path, Label = app.Name };

    public DockItem ItemForPath(string path) => new()
    {
        Kind = path.EndsWith(".app", StringComparison.Ordinal) ? DockItemKind.App : Directory.Exists(path) ? DockItemKind.Folder : DockItemKind.File,
        Target = path.TrimEnd('/'), Label = Path.GetFileNameWithoutExtension(path.TrimEnd('/')),
    };
}
