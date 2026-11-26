using System.Text.Json;
using System.Text.Json.Nodes;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Dock;

internal enum DockItemKind { App, Folder, File, Url, Spacer, SmallSpacer }

/// <summary>One thing pinned to a dock or taskbar.</summary>
internal sealed class DockItem
{
    public DockItemKind Kind { get; set; }
    /// <summary>What it is called in the list.</summary>
    public string Label { get; set; } = "";
    /// <summary>What it points at: a desktop file id (firefox.desktop), an app bundle or folder path, an address.</summary>
    public string Target { get; set; } = "";
    /// <summary>The desktop's own record of it, kept so that writing it back loses nothing (macOS tiles).</summary>
    public JsonNode? Raw { get; set; }
    /// <summary>How a macOS folder shows (displayas, showas, arrangement), by the Dock's own names.</summary>
    public Dictionary<string, long> Options { get; set; } = new();

    public DockItem Clone() => new() { Kind = Kind, Label = Label, Target = Target, Raw = Raw?.DeepClone(), Options = new(Options) };
    public override string ToString() => Kind is DockItemKind.Spacer or DockItemKind.SmallSpacer ? "(space)" : Label;
}

/// <summary>Position, size and hiding of a dock or panel; null where the desktop has no such setting.</summary>
internal sealed class DockSettings
{
    public string? Position { get; set; }
    public int? Size { get; set; }
    public bool? AutoHide { get; set; }
    /// <summary>Extra numbers or switches a desktop has (macOS: magnification…), by name.</summary>
    public Dictionary<string, JsonNode?> More { get; set; } = new();

    public DockSettings Clone() => new() { Position = Position, Size = Size, AutoHide = AutoHide, More = More.ToDictionary(k => k.Key, k => k.Value?.DeepClone()) };
}

/// <summary>A row of pinned things: a Plasma task manager, GNOME's dash, the macOS Dock's apps or its folders side.</summary>
internal sealed class DockArea
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public List<DockItem> Items { get; set; } = [];
    /// <summary>The panel or dock this row is on; areas on the same dock share one (macOS: apps and folders).</summary>
    public DockSettings? Settings { get; set; }
    /// <summary>The settings belong to another area (shown and saved there).</summary>
    public bool SettingsShared { get; init; }
    public bool AllowsSpacers { get; init; }
    public bool AllowsFolders { get; init; }
    public bool AllowsApps { get; init; } = true;

    public DockArea Clone() => new()
    {
        Id = Id, Title = Title, Items = Items.Select(i => i.Clone()).ToList(), Settings = Settings?.Clone(), SettingsShared = SettingsShared,
        AllowsSpacers = AllowsSpacers, AllowsFolders = AllowsFolders, AllowsApps = AllowsApps,
    };
}

/// <summary>An installed app that can be pinned.</summary>
internal sealed record AppInfo(string Id, string Name, string Path, string Icon = "", string Comment = "");

/// <summary>A desktop's dock or taskbar.</summary>
internal interface IDockBackend
{
    /// <summary>"KDE Plasma", "GNOME", "macOS Dock".</summary>
    string Name { get; }
    /// <summary>Positions the settings take, in the desktop's words.</summary>
    IReadOnlyList<string> Positions { get; }
    /// <summary>The smallest and largest size.</summary>
    (int Min, int Max) SizeRange { get; }
    /// <summary>Whether applying a change restarts the dock (it blinks), so the user is asked first.</summary>
    bool RestartsOnApply { get; }
    Task<List<DockArea>> ReadAsync();
    /// <summary>Writes the areas (items and settings) as given.</summary>
    Task WriteAsync(IReadOnlyList<DockArea> areas);
    /// <summary>Everything needed to put the dock back as it is now, as text.</summary>
    Task<string> SnapshotAsync();
    Task RestoreAsync(string snapshot);
    /// <summary>The installed apps, by name.</summary>
    Task<List<AppInfo>> AppsAsync();
    /// <summary>An item for an app, folder, file or address chosen by the user.</summary>
    DockItem ItemFor(AppInfo app);
    DockItem ItemForPath(string path);
}

/// <summary>Picks the backend for the desktop that is running; null when it is not one avamux knows yet.</summary>
internal static class DockBackends
{
    public static IDockBackend? ForThisDesktop(string dataDir)
    {
        if (OperatingSystem.IsMacOS()) return new MacDock();
        var desktops = DesktopEntry.CurrentDesktops();
        if (desktops.Any(d => d.Equals("KDE", StringComparison.OrdinalIgnoreCase)) && PlasmaDock.Bus() is { } bus) return new PlasmaDock(bus);
        if (desktops.Any(d => d is "GNOME" or "ubuntu" or "Unity" or "Pantheon" || d.StartsWith("GNOME", StringComparison.OrdinalIgnoreCase)) && Proc.Exists("gsettings")) return new GnomeDock();
        return null;
    }

    /// <summary>What it says when there is no backend.</summary>
    public static string Unsupported() =>
        $"The dock of this desktop ({(DesktopEntry.CurrentDesktops() is { Count: > 0 } d ? string.Join(", ", d) : "unknown")}) is not supported yet. " +
        "KDE Plasma, GNOME (with or without Dash to Dock) and macOS are.";
}

/// <summary>Snapshots of the dock taken before every change, in the plugin's data folder, newest first.</summary>
internal sealed class DockBackups(string folder)
{
    public sealed record Backup(string Id, DateTime Taken, string Backend, string Reason, string File);

    private const int Keep = 50;

    public List<Backup> List()
    {
        if (!Directory.Exists(folder)) return [];
        var list = new List<Backup>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
        {
            try
            {
                var o = JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
                list.Add(new Backup(Path.GetFileNameWithoutExtension(file), o?["taken"]?.GetValue<DateTime>() ?? File.GetLastWriteTime(file),
                    o?["backend"]?.ToString() ?? "", o?["reason"]?.ToString() ?? "", file));
            }
            catch { /* not one of ours */ }
        }
        return list.OrderByDescending(b => b.Taken).ToList();
    }

    public async Task<Backup> TakeAsync(IDockBackend backend, string reason)
    {
        Directory.CreateDirectory(folder);
        var taken = DateTime.Now;
        var id = taken.ToString("yyyyMMdd-HHmmss-fff");
        var file = Path.Combine(folder, id + ".json");
        var o = new JsonObject { ["taken"] = taken, ["backend"] = backend.Name, ["reason"] = reason, ["snapshot"] = await backend.SnapshotAsync() };
        await File.WriteAllTextAsync(file, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        foreach (var old in List().Skip(Keep)) { try { File.Delete(old.File); } catch { } }
        return new Backup(id, taken, backend.Name, reason, file);
    }

    public Backup Find(string id) =>
        List().FirstOrDefault(b => b.Id == id) ?? (id == "latest" ? List().FirstOrDefault() : null)
        ?? throw new KeyNotFoundException($"No backup '{id}'. `avamux dock backups` lists them.");

    public async Task RestoreAsync(IDockBackend backend, string id)
    {
        var b = Find(id);
        if (b.Backend != backend.Name) throw new InvalidOperationException($"That backup is of {b.Backend}, and this is {backend.Name}.");
        var snapshot = (JsonNode.Parse(await File.ReadAllTextAsync(b.File)) as JsonObject)?["snapshot"]?.ToString() ?? throw new InvalidOperationException("The backup is empty.");
        await TakeAsync(backend, "before restoring " + b.Id);
        await backend.RestoreAsync(snapshot);
    }

    public void Delete(string id) => File.Delete(Find(id).File);
}

/// <summary>The installed apps on Linux: the .desktop files in the XDG data folders (Flatpak's exports included), as menus list them.</summary>
internal static class LinuxApps
{
    public static IEnumerable<string> Folders()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } h ? h : Path.Combine(home, ".local", "share");
        var dirs = (Environment.GetEnvironmentVariable("XDG_DATA_DIRS") is { Length: > 0 } d ? d : "/usr/local/share:/usr/share").Split(':', StringSplitOptions.RemoveEmptyEntries);
        return new[] { dataHome }.Concat(dirs)
            .Concat([Path.Combine(dataHome, "flatpak", "exports", "share"), "/var/lib/flatpak/exports/share"])
            .Select(x => Path.Combine(x, "applications")).Distinct();
    }

    /// <summary>Every app a menu would show, by desktop file id; the first folder that has an id wins, as for menus.</summary>
    public static List<AppInfo> List(IEnumerable<string>? folders = null)
    {
        var seen = new Dictionary<string, AppInfo?>(StringComparer.Ordinal);
        foreach (var dir in folders ?? Folders())
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.desktop", SearchOption.AllDirectories))
            {
                // Files in sub-folders have ids with dashes: kde/foo.desktop is kde-foo.desktop.
                var id = Path.GetRelativePath(dir, file).Replace(Path.DirectorySeparatorChar, '-');
                if (seen.ContainsKey(id)) continue;
                try
                {
                    var e = DesktopEntry.Load(file);
                    var shown = e.Get("Type") == "Application" && !e.GetBool("NoDisplay", false) && !e.GetBool("Hidden", false);
                    seen[id] = shown ? new AppInfo(id, e.Get("Name") ?? id, file, e.Get("Icon") ?? "", e.Get("Comment") ?? "") : null;
                }
                catch { seen[id] = null; }
            }
        }
        return seen.Values.OfType<AppInfo>().OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The name an app's desktop file gives it, or its id without ".desktop".</summary>
    public static string NameOf(string desktopId, IReadOnlyList<AppInfo>? apps = null)
    {
        var app = (apps ?? List()).FirstOrDefault(a => a.Id == desktopId);
        return app?.Name ?? (desktopId.EndsWith(".desktop", StringComparison.Ordinal) ? desktopId[..^8] : desktopId);
    }
}
