using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Avamux.Plugins.Startup;

/// <summary>One startup entry as a snapshot keeps it.</summary>
internal sealed record SnapshotItem(string Id, string Source, string Name, string Command, bool Enabled, string Scope, string? Location, string Note)
{
    public static SnapshotItem Of(StartupItem i) => new(i.Id, i.Source, i.Name, i.Command, i.Enabled, i.Scope, i.Location, i.Note);
}

/// <summary>
/// Everything set to start at login at one moment: every source's entries (switched on or not, the system's
/// included), and the sources that could not be read then, so a comparison does not take them for emptied.
/// </summary>
internal sealed class Snapshot
{
    public string Id { get; set; } = "";
    public DateTime Taken { get; set; }
    public string Note { get; set; } = "";
    /// <summary>Taken by the daily check rather than by the user.</summary>
    public bool Auto { get; set; }
    public List<string> Failed { get; set; } = [];
    public List<SnapshotItem> Items { get; set; } = [];

    /// <summary>What is set up now, as a snapshot that is not saved (the "Now" side of a comparison).</summary>
    public static async Task<Snapshot> NowAsync(StartupCatalog catalog)
    {
        var (items, _, failed) = await catalog.ReadAsync(everything: true);
        return new Snapshot { Id = "now", Taken = DateTime.Now, Failed = failed, Items = items.Select(SnapshotItem.Of).OrderBy(i => i.Source).ThenBy(i => i.Id, StringComparer.Ordinal).ToList() };
    }

    /// <summary>The snapshot as a report to read or keep: by source, each entry on or off, with what it runs and where it is kept.</summary>
    public string Report(Func<string, string> sourceTitle)
    {
        var b = new StringBuilder();
        b.Append($"Startup snapshot, {Taken:yyyy-MM-dd HH:mm:ss}");
        if (Note.Length > 0) b.Append($": {Note}");
        b.Append($"\n{Items.Count} entries, {Items.Count(i => i.Enabled)} on.\n");
        foreach (var f in Failed) b.Append($"Could not be read then: {sourceTitle(f)}\n");
        foreach (var group in Items.GroupBy(i => i.Source))
        {
            b.Append($"\n{sourceTitle(group.Key)}\n");
            foreach (var i in group.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
            {
                b.Append($"  [{(i.Enabled ? "on " : "off")}] {i.Name}");
                if (i.Scope == "system") b.Append(" (system)");
                if (i.Command.Length > 0 && i.Command != i.Name) b.Append($" — {i.Command}");
                if (i.Location is { Length: > 0 } l) b.Append($"\n        {l}");
                b.Append('\n');
            }
        }
        return b.ToString();
    }
}

internal enum ChangeKind { Added, Removed, Changed }

/// <summary>A difference between two snapshots: an entry that came, went, or is not as it was.</summary>
internal sealed record SnapshotChange(ChangeKind Kind, SnapshotItem Item, SnapshotItem? Before, List<string> What);

/// <summary>Snapshots kept as JSON files in the plugin's data folder, and the differences between them.</summary>
internal sealed class SnapshotStore(string folder)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string Folder => folder;

    /// <summary>Every snapshot, newest first.</summary>
    public List<Snapshot> List()
    {
        if (!Directory.Exists(folder)) return [];
        var list = new List<Snapshot>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
        {
            try { if (JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(file), Json) is { } s) list.Add(s); }
            catch { /* not one of ours */ }
        }
        return list.OrderByDescending(s => s.Taken).ToList();
    }

    /// <summary>A snapshot by id, or "latest", "previous" (the one before the latest), or a number (1 is the latest).</summary>
    public Snapshot Get(string id)
    {
        var all = List();
        var found = id switch
        {
            "latest" => all.ElementAtOrDefault(0),
            "previous" => all.ElementAtOrDefault(1),
            _ => all.FirstOrDefault(s => s.Id == id) ?? (int.TryParse(id, out var n) && n >= 1 ? all.ElementAtOrDefault(n - 1) : null),
        };
        return found ?? throw new KeyNotFoundException(all.Count == 0
            ? "There are no snapshots yet: take one with `avamux startup snapshot`."
            : $"No snapshot '{id}'. `avamux startup snapshots` lists them.");
    }

    /// <summary>
    /// Takes a snapshot and keeps it, unless it holds the same as the latest one: then nothing new is written (a copy
    /// would only be noise), the latest takes the note if it had none, and <c>SameAs</c> is that latest snapshot.
    /// </summary>
    public async Task<(Snapshot Snapshot, Snapshot? SameAs)> TakeAsync(StartupCatalog catalog, string note = "", bool auto = false)
    {
        var s = await Snapshot.NowAsync(catalog);
        s.Note = note.Trim();
        s.Auto = auto;
        if (List().FirstOrDefault() is { } latest && Same(latest, s))
        {
            if (s.Note.Length > 0 && latest.Note.Length == 0)
            {
                latest.Note = s.Note;
                await WriteAsync(latest);
            }
            return (latest, latest);
        }
        s.Id = s.Taken.ToString("yyyyMMdd-HHmmss");
        for (var i = 2; File.Exists(Path.Combine(folder, s.Id + ".json")); i++) s.Id = $"{s.Taken:yyyyMMdd-HHmmss}-{i}";
        await WriteAsync(s);
        return (s, null);
    }

    private async Task WriteAsync(Snapshot s)
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, s.Id + ".json");
        await File.WriteAllTextAsync(file + ".tmp", JsonSerializer.Serialize(s, Json));
        File.Move(file + ".tmp", file, true);
    }

    /// <summary>
    /// Whether a newer snapshot holds nothing the older one does not: no entry added, removed or changed, and no source
    /// read that the older one could not read. (One that could not read a source the older one did adds nothing either.)
    /// </summary>
    public static bool Same(Snapshot older, Snapshot newer) =>
        Compare(older, newer, out _).Count == 0 && !older.Failed.Except(newer.Failed).Any();

    public void Delete(string id)
    {
        var s = Get(id);
        File.Delete(Path.Combine(folder, s.Id + ".json"));
    }

    /// <summary>
    /// What changed from <paramref name="from"/> to <paramref name="to"/>: entries added, removed, switched on or off,
    /// running something else, or kept elsewhere. Sources that could not be read on either side are left out (named in
    /// <paramref name="skipped"/>), as their entries would otherwise all look added or removed.
    /// </summary>
    public static List<SnapshotChange> Compare(Snapshot from, Snapshot to, out List<string> skipped)
    {
        var skip = from.Failed.Union(to.Failed).ToHashSet();
        skipped = skip.ToList();
        var before = from.Items.Where(i => !skip.Contains(i.Source)).GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First());
        var after = to.Items.Where(i => !skip.Contains(i.Source)).GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First());
        var changes = new List<SnapshotChange>();
        foreach (var (id, now) in after)
        {
            if (!before.TryGetValue(id, out var was)) { changes.Add(new(ChangeKind.Added, now, null, [])); continue; }
            var what = new List<string>();
            if (was.Enabled != now.Enabled) what.Add(now.Enabled ? "switched on" : "switched off");
            if (was.Command != now.Command) what.Add($"runs {Show(now.Command)}, was {Show(was.Command)}");
            if (was.Name != now.Name) what.Add($"called {now.Name}, was {was.Name}");
            // A system entry switched on or off for the user is a copy of the same file in their folder: that is the switch, not news.
            var sameFile = Path.GetFileName(was.Location ?? "") == Path.GetFileName(now.Location ?? "");
            if (was.Location != now.Location && !(sameFile && was.Enabled != now.Enabled))
                what.Add(sameFile ? $"now read from {Path.GetDirectoryName(now.Location)}, was {Path.GetDirectoryName(was.Location)}" : $"kept in {now.Location ?? "nothing"}, was {was.Location ?? "nothing"}");
            if (was.Scope != now.Scope) what.Add($"{now.Scope}, was {was.Scope}");
            if (what.Count > 0) changes.Add(new(ChangeKind.Changed, now, was, what));
        }
        foreach (var (id, was) in before)
            if (!after.ContainsKey(id)) changes.Add(new(ChangeKind.Removed, was, was, []));
        return changes.OrderBy(c => c.Kind).ThenBy(c => c.Item.Source).ThenBy(c => c.Item.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string Show(string command) => command.Length == 0 ? "nothing" : $"“{command}”";
}
