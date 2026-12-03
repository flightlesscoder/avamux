using System.Text.Json.Nodes;
using Avamux.Core.Logging;

namespace Avamux.Core.Keys;

/// <summary>
/// A which-key path: the keys typed after the palette key, written with spaces between them ("w g c", "t ]", "g D").
/// A key is one character (case matters) or a named key: space, tab, enter.
/// </summary>
public static class KeyPath
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["space"] = "space", ["spc"] = "space", ["tab"] = "tab", ["enter"] = "enter", ["return"] = "enter", ["cr"] = "enter",
    };

    /// <summary>The keys of a path, or null when one of them is not a key.</summary>
    public static List<string>? Parse(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var keys = new List<string>();
        foreach (var word in path.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Key(word) is not { } key) return null;
            keys.Add(key);
        }
        return keys.Count > 0 ? keys : null;
    }

    /// <summary>One key in its usual spelling, or null.</summary>
    public static string? Key(string word)
    {
        var w = word.Trim();
        if (w.Length == 0) return null;
        if (w.Length > 1 && w[0] == '<' && w[^1] == '>') w = w[1..^1];
        if (Names.TryGetValue(w, out var named)) return named;
        if (w.Length == 1 && !char.IsWhiteSpace(w[0]) && !char.IsControl(w[0])) return w;
        return null;
    }

    public static string Format(IEnumerable<string> keys) => string.Join(' ', keys);

    /// <summary>The path in its usual spelling, or null when it is not a path.</summary>
    public static string? Normalize(string? path) => Parse(path) is { } keys ? Format(keys) : null;

    /// <summary>How a key is shown on a key cap.</summary>
    public static string Show(string key) => key switch { "space" => "Space", "tab" => "Tab", "enter" => "Enter", _ => key };
}

/// <summary>Where a key path came from.</summary>
public enum KeySource { Default, File, Plugin, Auto }

/// <summary>
/// What the key map is built from, for one command. <paramref name="Default"/> is a built-in path;
/// <paramref name="Suggested"/> a plugin's wish, used when it is free; <paramref name="AutoUnder"/> asks for a free
/// letter under that group (a custom page under "g") when the command has no path otherwise.
/// </summary>
public sealed record KeyRequest(string Id, string Title, string? Default = null, string? Suggested = null, string? AutoUnder = null);

/// <summary>One key of the map: a group of further keys, or a command.</summary>
public sealed class KeyNode
{
    public required string Key { get; init; }
    /// <summary>The whole path to this key.</summary>
    public required string Path { get; init; }
    public string? CommandId { get; set; }
    public KeySource Source { get; set; }
    /// <summary>A group's name ("Wiki", "Go to page").</summary>
    public string? Name { get; set; }
    public SortedDictionary<string, KeyNode> Children { get; } = new(KeyOrder.Instance);
    public bool IsGroup => CommandId is null;

    public KeyNode? Find(string key) => Children.GetValueOrDefault(key);

    /// <summary>The node at the end of <paramref name="keys"/>, or null.</summary>
    public KeyNode? Walk(IEnumerable<string> keys)
    {
        KeyNode? node = this;
        foreach (var k in keys) if ((node = node!.Find(k)) is null) return null;
        return node;
    }

    /// <summary>Every command below this node, with its path.</summary>
    public IEnumerable<KeyNode> Leaves() => IsGroup ? Children.Values.SelectMany(c => c.Leaves()) : [this];
}

/// <summary>Keys in the order a which-key panel lists them: letters (lower case before upper case), digits, the rest.</summary>
public sealed class KeyOrder : IComparer<string>
{
    public static readonly KeyOrder Instance = new();

    private static (int Rank, string Text) Rank(string k) => k.Length != 1 ? (4, k)
        : char.IsLetter(k[0]) ? (0, char.ToLowerInvariant(k[0]) + (char.IsLower(k[0]) ? "0" : "1"))
        : char.IsDigit(k[0]) ? (2, k) : (3, k);

    public int Compare(string? x, string? y)
    {
        var (rx, tx) = Rank(x ?? "");
        var (ry, ty) = Rank(y ?? "");
        return rx != ry ? rx.CompareTo(ry) : string.CompareOrdinal(tx, ty);
    }
}

/// <summary>The effective key map: the tree of keys, each command's path, and what could not be placed.</summary>
public sealed class KeyMap
{
    public KeyNode Root { get; } = new() { Key = "", Path = "" };
    /// <summary>Command id → the paths that run it (the first is the one shown).</summary>
    public Dictionary<string, List<string>> PathsOf { get; } = new();
    public List<string> Conflicts { get; } = [];

    public string? PathOf(string commandId) => PathsOf.TryGetValue(commandId, out var p) && p.Count > 0 ? p[0] : null;

    /// <summary>
    /// Builds the map. Highest first: the user's key file, the built-in defaults, plugins' suggestions where free, then
    /// free letters for what asks for them (kept as they were last time when still free: <paramref name="auto"/> is
    /// read and updated). A path whose start is already a command, or which is already a group, is a conflict.
    /// </summary>
    public static KeyMap Build(IReadOnlyList<KeyRequest> commands, KeyFile? file, IReadOnlyDictionary<string, string>? groupNames, IDictionary<string, string>? auto = null)
    {
        var map = new KeyMap();
        var known = commands.Select(c => c.Id).ToHashSet();
        var removed = new HashSet<string>(StringComparer.Ordinal);
        // The key file first: it wins every path it names.
        if (file is not null)
            foreach (var (rawPath, id) in file.Sequences)
            {
                if (KeyPath.Normalize(rawPath) is not { } path) { map.Conflicts.Add($"keys file: \"{rawPath}\" is not a key path"); continue; }
                if (id is null) { removed.Add(path); continue; }
                if (!known.Contains(id)) { map.Conflicts.Add($"keys file: \"{path}\" runs {id}, which is not a command"); continue; }
                map.Place(path, id, KeySource.File);
            }
        foreach (var c in commands)
            if (KeyPath.Normalize(c.Default) is { } path && !removed.Contains(path))
                map.Place(path, c.Id, KeySource.Default);
        foreach (var c in commands)
            if (!map.PathsOf.ContainsKey(c.Id) && KeyPath.Normalize(c.Suggested) is { } path && !removed.Contains(path) && map.Free(path))
                map.Place(path, c.Id, KeySource.Plugin);
        // Letters given before keep their place first; then the new ones, in order.
        var wanting = commands.Where(c => KeyPath.Normalize(c.AutoUnder) is not null)
            .OrderBy(c => auto is not null && auto.ContainsKey(c.Id) ? 0 : 1).ToList();
        foreach (var c in wanting)
        {
            if (map.PathsOf.ContainsKey(c.Id) || KeyPath.Normalize(c.AutoUnder) is not { } under) continue;
            var path = auto is not null && auto.TryGetValue(c.Id, out var kept) && KeyPath.Normalize(kept) is { } k && k.StartsWith(under + " ", StringComparison.Ordinal) && map.Free(k) && !removed.Contains(k)
                ? k : map.FreeUnder(under, c.Title, removed);
            if (path is null) { map.Conflicts.Add($"no free key under \"{under}\" for {c.Id}"); continue; }
            map.Place(path, c.Id, KeySource.Auto);
            if (auto is not null) auto[c.Id] = path;
        }
        // Names for the groups: the built-in ones, then the key file's.
        void Name(string rawPath, string name)
        {
            if (KeyPath.Parse(rawPath) is { } keys && map.Root.Walk(keys) is { IsGroup: true } g) g.Name = name;
        }
        if (groupNames is not null) foreach (var (p, n) in groupNames) Name(p, n);
        if (file is not null) foreach (var (p, n) in file.Groups) Name(p, n);
        return map;
    }

    private bool Free(string path)
    {
        KeyNode? node = Root;
        foreach (var k in path.Split(' '))
        {
            if (!node!.IsGroup && node != Root) return false;
            if ((node = node!.Find(k)) is null) return true;
        }
        return false;
    }

    /// <summary>A free key under a group for a name: its letters in order, then their upper case, then any letter or digit.</summary>
    private string? FreeUnder(string under, string title, HashSet<string> removed)
    {
        var letters = title.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).Distinct().ToList();
        var candidates = letters.Select(c => c.ToString())
            .Concat(letters.Where(char.IsLetter).Select(c => char.ToUpperInvariant(c).ToString()))
            .Concat("abcdefghijklmnopqrstuvwxyz".Select(c => c.ToString()))
            .Concat("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789".Select(c => c.ToString()));
        foreach (var key in candidates)
        {
            var path = under + " " + key;
            if (!removed.Contains(path) && Free(path)) return path;
        }
        return null;
    }

    private void Place(string path, string id, KeySource source)
    {
        var keys = path.Split(' ');
        var node = Root;
        for (var i = 0; i < keys.Length; i++)
        {
            if (node != Root && !node.IsGroup) { Conflicts.Add($"\"{path}\" ({id}): \"{node.Path}\" already runs {node.CommandId}"); return; }
            var next = node.Find(keys[i]);
            if (next is null)
            {
                next = new KeyNode { Key = keys[i], Path = string.Join(' ', keys[..(i + 1)]) };
                node.Children[keys[i]] = next;
                if (i == keys.Length - 1)
                {
                    next.CommandId = id;
                    next.Source = source;
                    (PathsOf.TryGetValue(id, out var list) ? list : PathsOf[id] = []).Add(path);
                    return;
                }
            }
            else if (i == keys.Length - 1)
            {
                // Already there: a command placed by a stronger layer keeps it; a group can't become a command.
                if (next.IsGroup) Conflicts.Add($"\"{path}\" ({id}): it is a group of other keys");
                else if (next.CommandId != id && next.Source != KeySource.File) Conflicts.Add($"\"{path}\" ({id}): already runs {next.CommandId} ({next.Source.ToString().ToLowerInvariant()})");
                return;
            }
            node = next;
        }
    }
}

/// <summary>
/// The user's key file (~/avamux.keys.json, with ~/avamux.keys.local.json over it): which-key paths, names of
/// groups, and (later) shortcuts. Comments and trailing commas are allowed.
/// </summary>
public sealed class KeyFile
{
    /// <summary>Key path → command id; null takes a built-in path away.</summary>
    public Dictionary<string, string?> Sequences { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Groups { get; } = new(StringComparer.Ordinal);
    /// <summary>Kept as written, for the shortcuts that come later.</summary>
    public JsonObject? Shortcuts { get; set; }

    public static KeyFile Parse(string text) => From(JsonUtil.Parse(text) as JsonObject ?? throw new FormatException("The key file must hold a JSON object."));

    public static KeyFile From(JsonObject o)
    {
        var f = new KeyFile();
        f.Add(o);
        return f;
    }

    /// <summary>Lays another file over this one (the local file over the shared one).</summary>
    public void Add(JsonObject o)
    {
        if (o["sequences"] is JsonObject seq)
            foreach (var (path, value) in seq)
                Sequences[KeyPath.Normalize(path) ?? path] = value is null ? null : value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();
        if (o["groups"] is JsonObject groups)
            foreach (var (path, value) in groups)
                if (value?.GetValueKind() == System.Text.Json.JsonValueKind.String) Groups[KeyPath.Normalize(path) ?? path] = value.GetValue<string>();
        if (o["shortcuts"] is JsonObject shortcuts)
        {
            Shortcuts ??= new JsonObject();
            foreach (var (k, v) in shortcuts) Shortcuts[k] = v?.DeepClone();
        }
    }
}

/// <summary>Reads, watches and changes the key files in the home folder.</summary>
public sealed class KeyFileStore : IDisposable
{
    private readonly string _dir;
    private FileSystemWatcher? _watcher;
    private Timer? _debounce;
    private readonly object _gate = new();

    public KeyFileStore(AppPaths paths) : this(paths.HomeDir) { }

    public KeyFileStore(string dir)
    {
        _dir = dir;
        Reload();
    }

    public string MainFile => Path.Combine(_dir, "avamux.keys.json");
    public string LocalFile => Path.Combine(_dir, "avamux.keys.local.json");

    public KeyFile Current { get; private set; } = new();
    /// <summary>Why a file could not be read, when one could not.</summary>
    public string? Error { get; private set; }

    public event Action? Changed;

    public void Reload()
    {
        var file = new KeyFile();
        string? error = null;
        foreach (var path in new[] { MainFile, LocalFile })
        {
            if (!File.Exists(path)) continue;
            try
            {
                var text = File.ReadAllText(path);
                if (text.Trim().Length == 0) continue;
                if (JsonUtil.Parse(text) is JsonObject o) file.Add(o);
                else error = $"{Path.GetFileName(path)} does not hold a JSON object";
            }
            catch (Exception ex)
            {
                error = $"{Path.GetFileName(path)}: {ex.Message}";
                Log.Warn("keys", "Could not read " + path + ": " + ex.Message);
            }
        }
        lock (_gate) { Current = file; Error = error; }
        Changed?.Invoke();
    }

    public void Watch()
    {
        try
        {
            _watcher = new FileSystemWatcher(_dir, "avamux.keys*.json") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
            FileSystemEventHandler h = (_, _) => (_debounce ??= new Timer(_ => Reload())).Change(300, Timeout.Infinite);
            _watcher.Changed += h; _watcher.Created += h; _watcher.Deleted += h; _watcher.Renamed += (_, _) => h(_watcher, null!);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) { Log.Warn("keys", $"Cannot watch {_dir}: {ex.Message}"); }
    }

    /// <summary>Sets (or with a null id, takes away) a which-key path in the main key file, keeping the rest of it.</summary>
    public void SetSequence(string path, string? commandId, bool remove = false)
    {
        var normalized = KeyPath.Normalize(path) ?? throw new ArgumentException($"\"{path}\" is not a key path. Write keys with spaces between them: \"w g c\".");
        Edit(o =>
        {
            var seq = o["sequences"] as JsonObject ?? (JsonObject)(o["sequences"] = new JsonObject());
            // Another spelling of the same path goes.
            foreach (var key in seq.Select(p => p.Key).Where(k => k != normalized && KeyPath.Normalize(k) == normalized).ToList()) seq.Remove(key);
            if (remove) seq.Remove(normalized);
            else seq[normalized] = commandId is null ? null : JsonValue.Create(commandId);
            if (seq.Count == 0) o.Remove("sequences");
        });
    }

    /// <summary>Takes every which-key path out of the main key file (groups and shortcuts stay).</summary>
    public void ResetSequences() => Edit(o => o.Remove("sequences"));

    private void Edit(Action<JsonObject> change)
    {
        JsonObject o;
        if (File.Exists(MainFile))
        {
            var text = File.ReadAllText(MainFile);
            o = text.Trim().Length == 0 ? new JsonObject() : JsonUtil.Parse(text) as JsonObject ?? throw new FormatException($"{MainFile} does not hold a JSON object.");
        }
        else o = new JsonObject();
        change(o);
        File.WriteAllText(MainFile, JsonUtil.Pretty(o) + "\n");
        Reload();
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _debounce?.Dispose();
    }
}
