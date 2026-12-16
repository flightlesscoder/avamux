using Avamux.Core.Config;
using Avamux.Core.Logging;

namespace Avamux.Core.OpenWith;

/// <summary>One thing opened: a file or a folder (by its full path) or a wiki page (by its wiki path).</summary>
public sealed class RecentItem
{
    public string Path { get; set; } = "";
    /// <summary><see cref="RecentFiles.Files"/>, <see cref="RecentFiles.Folders"/> or <see cref="RecentFiles.Wiki"/>.</summary>
    public string Group { get; set; } = RecentFiles.Files;
    /// <summary>The kind of file it is (<see cref="FileKinds"/>), if it is one avamux knows.</summary>
    public string? Kind { get; set; }
    /// <summary>The way it was opened last (an action of its kind, or "preview"): opening it from the list opens it that way again.</summary>
    public string? Action { get; set; }
    public DateTime Opened { get; set; }
    public int Count { get; set; }
    /// <summary>Pinned items stay at the top and are not dropped when the list is full or cleared.</summary>
    public bool Pinned { get; set; }

    /// <summary>The name shown: the file or folder's name, or a wiki page's name without .md.</summary>
    public string Name
    {
        get
        {
            var name = System.IO.Path.GetFileName(Path.TrimEnd('/', '\\'));
            if (name.Length == 0) name = Path;
            return Group == RecentFiles.Wiki && name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? name[..^3] : name;
        }
    }

    /// <summary>Where it is: the folder holding it (a wiki page's folder in the wiki, empty at the top).</summary>
    public string Where => System.IO.Path.GetDirectoryName(Path.TrimEnd('/', '\\')) ?? "";
}

/// <summary>The data saved in &lt;data&gt;/recent.json.</summary>
public sealed class RecentData
{
    /// <summary>Most recently opened first.</summary>
    public List<RecentItem> Items { get; set; } = [];
}

/// <summary>
/// What was opened in avamux: files and folders (from the Open button, the palette, files dropped on avamux, the
/// system's Open with and <c>avamux open</c>) and wiki pages. Kept in &lt;data&gt;/recent.json, newest first, up to
/// <see cref="RecentSettings.Limit"/> of each group; pinned items besides. With
/// <see cref="RecentSettings.AddToSystem"/> files and folders also go on the system's recent list.
/// </summary>
public sealed class RecentFiles
{
    public const string Files = "files", Folders = "folders", Wiki = "wiki";
    public static readonly string[] Groups = [Files, Folders, Wiki];
    /// <summary>Wiki pages kept, whatever the setting shows: enough to show more without starting over.</summary>
    public const int WikiKept = 50;

    private readonly string _file;
    private readonly Func<RecentSettings> _settings;
    private readonly object _gate = new();
    private readonly RecentData _data;

    public RecentFiles(AppPaths paths, Func<RecentSettings> settings, ISystemRecentList? system = null)
    {
        _file = paths.StateFile("recent");
        _settings = settings;
        _data = JsonUtil.LoadFile<RecentData>(_file);
        _data.Items.RemoveAll(i => string.IsNullOrWhiteSpace(i.Path) || !Groups.Contains(i.Group));
        SystemList = system ?? SystemRecentLists.ForThisSystem();
    }

    /// <summary>The system's recent list (none where avamux cannot add to one). The UI may replace it (the Mac's needs the app's main thread).</summary>
    public ISystemRecentList? SystemList { get; set; }

    public event Action? Changed;

    /// <summary>The items of a group (all when null: files and folders, then wiki pages, as the lists show them), pinned first, then newest first.</summary>
    public IReadOnlyList<RecentItem> Items(string? group = null)
    {
        lock (_gate)
            return _data.Items.Where(i => group is null || i.Group == group)
                .OrderBy(i => i.Group == Wiki).ThenByDescending(i => i.Pinned).ThenByDescending(i => i.Opened).Select(Copy).ToList();
    }

    /// <summary>The items the lists show, by the settings: files and folders together, then wiki pages (at most <see cref="RecentSettings.WikiPages"/>).</summary>
    public (IReadOnlyList<RecentItem> Outside, IReadOnlyList<RecentItem> WikiPages) Shown()
    {
        var s = _settings();
        var outside = Items().Where(i => i.Group == Files && s.ShowFiles || i.Group == Folders && s.ShowFolders).ToList();
        var wiki = s.WikiPages > 0 ? Items(Wiki).Take(s.WikiPages).ToList() : [];
        return (outside, wiki);
    }

    public RecentItem? Find(string path, string? group = null)
    {
        lock (_gate) return _data.Items.FirstOrDefault(i => i.Path == path && (group is null || i.Group == group)) is { } i ? Copy(i) : null;
    }

    /// <summary>A file or folder was opened (by its full path), as a kind and a way; it goes to the top.</summary>
    public void Note(string fullPath, string? kind, string? action)
    {
        if (!_settings().Enabled) return;
        var path = Full(fullPath);
        var folder = Directory.Exists(path);
        Add(path, folder ? Folders : Files, kind, action);
        if (_settings().AddToSystem && SystemList is { } system)
        {
            try { system.Add(path, folder ? "inode/directory" : MimeOf(kind, path), folder); }
            catch (Exception ex) { Log.Warn("recent", $"Could not add {path} to {system.Name}: {ex.Message}"); }
        }
    }

    /// <summary>A wiki page was opened (by its wiki path).</summary>
    public void NoteWiki(string wikiPath)
    {
        if (!_settings().Enabled || wikiPath.Length == 0 || Avamux.Core.Wiki.WikiService.IsExternal(wikiPath)) return;
        lock (_gate)
        {
            // The page that is newest already (a tab shown again) does not count as opened again.
            if (_data.Items.FirstOrDefault(i => i.Group == Wiki) is { } first && first.Path == wikiPath && !first.Pinned) return;
        }
        Add(wikiPath, Wiki, "markdown", null);
    }

    private void Add(string path, string group, string? kind, string? action)
    {
        lock (_gate)
        {
            var item = _data.Items.FirstOrDefault(i => i.Path == path && i.Group == group) ?? new RecentItem { Path = path, Group = group };
            _data.Items.Remove(item);
            item.Kind = kind ?? item.Kind;
            item.Action = action ?? item.Action;
            item.Opened = DateTime.Now;
            item.Count++;
            _data.Items.Insert(0, item);
            Trim();
        }
        SaveAndTell();
    }

    /// <summary>Drops the oldest unpinned items beyond each group's limit.</summary>
    private void Trim()
    {
        var limit = Math.Max(1, _settings().Limit);
        foreach (var group in Groups)
        {
            var keep = group == Wiki ? WikiKept : limit;
            var extra = _data.Items.Where(i => i.Group == group && !i.Pinned).Skip(keep).ToList();
            foreach (var i in extra) _data.Items.Remove(i);
        }
    }

    /// <summary>Takes an item off the list. False when it was not on it.</summary>
    public bool Remove(string path, string? group = null)
    {
        int n;
        lock (_gate) n = _data.Items.RemoveAll(i => i.Path == path && (group is null || i.Group == group));
        if (n > 0) SaveAndTell();
        return n > 0;
    }

    /// <summary>Empties a group (every group when null); pinned items stay unless <paramref name="pinnedToo"/>. Gives how many went.</summary>
    public int Clear(string? group = null, bool pinnedToo = false)
    {
        int n;
        lock (_gate) n = _data.Items.RemoveAll(i => (group is null || i.Group == group) && (pinnedToo || !i.Pinned));
        if (n > 0) SaveAndTell();
        return n;
    }

    /// <summary>Pins or unpins an item. False when it is not on the list.</summary>
    public bool Pin(string path, bool pinned, string? group = null)
    {
        lock (_gate)
        {
            var item = _data.Items.FirstOrDefault(i => i.Path == path && (group is null || i.Group == group));
            if (item is null) return false;
            item.Pinned = pinned;
            if (!pinned) Trim();
        }
        SaveAndTell();
        return true;
    }

    /// <summary>A wiki page or folder was renamed or moved: its entries follow.</summary>
    public void RenameWiki(string from, string to)
    {
        var changed = false;
        lock (_gate)
            foreach (var i in _data.Items.Where(i => i.Group == Wiki))
            {
                if (i.Path == from) i.Path = to;
                else if (i.Path.StartsWith(from + "/", StringComparison.Ordinal)) i.Path = to + i.Path[from.Length..];
                else continue;
                changed = true;
            }
        if (changed) SaveAndTell();
    }

    /// <summary>A wiki page or folder was deleted: its entries go.</summary>
    public void ForgetWiki(string path)
    {
        int n;
        lock (_gate) n = _data.Items.RemoveAll(i => i.Group == Wiki && (i.Path == path || i.Path.StartsWith(path + "/", StringComparison.Ordinal)));
        if (n > 0) SaveAndTell();
    }

    /// <summary>Whether an item is still there: a file or folder on disk, a page in the wiki (given the wiki's full path for it).</summary>
    public static bool Exists(RecentItem item, Func<string, string>? wikiFull = null)
    {
        try
        {
            return item.Group switch
            {
                Folders => Directory.Exists(item.Path),
                Wiki => wikiFull is not null && File.Exists(wikiFull(item.Path)),
                _ => File.Exists(item.Path),
            };
        }
        catch { return false; }
    }

    /// <summary>The MIME type to give the system's list: the kind's first, or a guess by the name, or plain bytes.</summary>
    public static string MimeOf(string? kind, string path)
    {
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        var known = ext switch
        {
            ".md" or ".markdown" => "text/markdown", ".txt" or ".log" => "text/plain", ".csv" => "text/csv", ".json" => "application/json",
            ".yaml" or ".yml" => "application/x-yaml", ".xml" => "application/xml", ".sh" => "application/x-shellscript", ".py" => "text/x-python",
            ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", ".svg" => "image/svg+xml",
            ".mp3" => "audio/mpeg", ".wav" => "audio/x-wav", ".ogg" => "audio/ogg", ".flac" => "audio/flac", ".mp4" => "video/mp4", ".webm" => "video/webm",
            ".mkv" => "video/x-matroska", ".zip" => "application/zip", _ => null,
        };
        if (known is not null) return known;
        return kind is not null && FileKinds.Find(kind) is { MimeTypes.Length: > 0 } k ? k.MimeTypes[0] : "application/octet-stream";
    }

    /// <summary>Takes avamux's entries off the system's recent list. Gives what it did, for the user.</summary>
    public string RemoveFromSystem()
    {
        if (SystemList is not { } system) return "avamux does not add to a recent list on this system.";
        var n = system.RemoveOurs();
        return n switch { 0 => $"{system.Name} had nothing avamux added.", 1 => $"Took 1 entry avamux added off {system.Name}.", _ => $"Took {n} entries avamux added off {system.Name}." };
    }

    private static string Full(string path) => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path)) is { Length: > 0 } p ? p : path;

    private static RecentItem Copy(RecentItem i) => new()
    {
        Path = i.Path, Group = i.Group, Kind = i.Kind, Action = i.Action, Opened = i.Opened, Count = i.Count, Pinned = i.Pinned,
    };

    private void SaveAndTell()
    {
        try { lock (_gate) JsonUtil.SaveFile(_file, _data); }
        catch (Exception ex) { Log.Warn("recent", "Could not save recent.json: " + ex.Message); }
        Changed?.Invoke();
    }
}
