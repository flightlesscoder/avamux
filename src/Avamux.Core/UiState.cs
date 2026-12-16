namespace Avamux.Core;

/// <summary>Where a wiki file was last scrolled to, in the editor and in the preview.</summary>
public sealed class WikiPosition
{
    public string Path { get; set; } = "";
    public double Editor { get; set; }
    public double Preview { get; set; }
    public int Caret { get; set; }
}

/// <summary>
/// How the Wiki page's tabs were laid out: a leaf is a group of tabs; a split puts <see cref="A"/> left of (or
/// above, when <see cref="Down"/>) <see cref="B"/>, <see cref="Ratio"/> of the way across.
/// </summary>
public sealed class WikiLayoutNode
{
    public List<string> Tabs { get; set; } = [];
    public int Selected { get; set; }
    /// <summary>The group the sidebar opens pages in.</summary>
    public bool Active { get; set; }
    public bool Down { get; set; }
    public double Ratio { get; set; } = 0.5;
    public WikiLayoutNode? A { get; set; }
    public WikiLayoutNode? B { get; set; }
}

public sealed class UiStateData
{
    /// <summary>Whether the event dialog shows the rendered description. Applies to the dialog, not to one event.</summary>
    public bool EventDescriptionPreview { get; set; } = true;
    /// <summary>Which calendar the Events page shows: month, week or day.</summary>
    public string EventsView { get; set; } = "month";
    /// <summary>Width of the browser dock beside the terminals, in pixels.</summary>
    public double BrowserDockWidth { get; set; } = 560;
    public bool PullRequestsMineOnly { get; set; }
    public bool PullRequestsActiveOnly { get; set; } = true;
    /// <summary>Search sources that are switched off. Empty means everything is searched.</summary>
    public List<string> SearchExcluded { get; set; } = [];
    /// <summary>Repository ids whose commits are folded away in the History tab.</summary>
    public List<string> HistoryCollapsed { get; set; } = [];
    /// <summary>Repositories folded away in the Changes tab of the Repositories page.</summary>
    public List<string> ChangesCollapsed { get; set; } = [];
    /// <summary>Whether the three panes of the merge tool scroll together.</summary>
    public bool MergeSyncScroll { get; set; } = true;
    /// <summary>What the wiki's left pane shows: "explorer" (the folder tree), "tags" or "recent".</summary>
    public string WikiPane { get; set; } = "explorer";
    /// <summary>The section the Settings page shows ("all": every one).</summary>
    public string SettingsSection { get; set; } = "all";
    /// <summary>The wiki's Edit, Split or Preview choice for files that can be edited: "edit", "split" or "preview".</summary>
    public string WikiMode { get; set; } = "split";
    /// <summary>Width of the wiki's left pane (the folder tree and tags), in pixels.</summary>
    public double WikiSidebarWidth { get; set; } = 250;
    /// <summary>Whether the wiki's left pane is folded away.</summary>
    public bool WikiSidebarHidden { get; set; }
    /// <summary>The Wiki page's tabs and splits, as last left (null: one tab, the start page).</summary>
    public WikiLayoutNode? WikiLayout { get; set; }
    /// <summary>The which-key letters given to custom pages, plugin pages and plugin commands: command id → path, so they stay put.</summary>
    public Dictionary<string, string> WhichKeyAuto { get; set; } = new();
    /// <summary>Wiki folders the user closed in the tree (folders start open).</summary>
    public List<string> WikiCollapsed { get; set; } = [];
    /// <summary>Big wiki folders the user opened in the tree (they start closed).</summary>
    public List<string> WikiOpened { get; set; } = [];
    /// <summary>Whether the Tags view lists the pages of nested tags too.</summary>
    public bool WikiTagsNested { get; set; } = true;
    /// <summary>Whether the Tags view sorts a tag's pages newest first rather than by name.</summary>
    public bool WikiTagsByModified { get; set; }
    /// <summary>Most recently used last.</summary>
    public List<WikiPosition> WikiPositions { get; set; } = [];
    /// <summary>Windows that keep their place (a plugin's, by the name it gives): position in pixels, size in window units.</summary>
    public Dictionary<string, WindowPlace> Windows { get; set; } = [];
}

public sealed class WindowPlace
{
    public int X { get; set; }
    public int Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
}

/// <summary>
/// Small things the window remembers between runs, kept in ui-state.json in the data folder rather than in the
/// settings files: they are not choices worth sharing or overriding per folder.
/// </summary>
public sealed class UiStateStore
{
    private readonly string _file;
    private readonly Func<int> _positionLimit;
    private readonly object _gate = new();
    private Timer? _flush;

    public UiStateStore(AppPaths paths, Func<int>? positionLimit = null)
    {
        _file = paths.StateFile("ui-state");
        _positionLimit = positionLimit ?? (() => 500);
        Data = JsonUtil.LoadFile<UiStateData>(_file);
    }

    public UiStateData Data { get; }

    public WindowPlace? Window(string key) { lock (_gate) return Data.Windows.TryGetValue(key, out var p) ? p : null; }

    public void RememberWindow(string key, WindowPlace place) { lock (_gate) Data.Windows[key] = place; SaveSoon(); }

    public WikiPosition? WikiPosition(string path)
    {
        lock (_gate) return Data.WikiPositions.FirstOrDefault(p => p.Path == path);
    }

    /// <summary>Records a file's position as the most recent, dropping the oldest entries beyond the limit.</summary>
    public void RememberWiki(string path, double? editor = null, double? preview = null, int? caret = null)
    {
        lock (_gate)
        {
            var list = Data.WikiPositions;
            var p = list.FirstOrDefault(x => x.Path == path) ?? new WikiPosition { Path = path };
            list.Remove(p);
            if (editor is { } e) p.Editor = e;
            if (preview is { } v) p.Preview = v;
            if (caret is { } c) p.Caret = c;
            list.Add(p);
            var limit = Math.Max(0, _positionLimit());
            if (list.Count > limit) list.RemoveRange(0, list.Count - limit);
        }
        SaveSoon();
    }

    public void ForgetWiki(string path)
    {
        static bool Under(string p, string path) => p == path || p.StartsWith(path + "/", StringComparison.Ordinal);
        lock (_gate)
        {
            Data.WikiPositions.RemoveAll(p => Under(p.Path, path));
            Data.WikiCollapsed.RemoveAll(p => Under(p, path));
            Data.WikiOpened.RemoveAll(p => Under(p, path));
        }
        SaveSoon();
    }

    /// <summary>Whether the user closed this wiki folder in the tree (<paramref name="big"/>: whether they opened this big folder).</summary>
    public bool WikiFolderMarked(string path, bool big)
    {
        lock (_gate) return (big ? Data.WikiOpened : Data.WikiCollapsed).Contains(path);
    }

    /// <summary>Remembers a folder the user opened or closed in the wiki tree.</summary>
    public void WikiFolderOpen(string path, bool open)
    {
        lock (_gate)
        {
            Data.WikiCollapsed.Remove(path);
            Data.WikiOpened.Remove(path);
            (open ? Data.WikiOpened : Data.WikiCollapsed).Add(path);
        }
        SaveSoon();
    }

    public void RenameWiki(string from, string to)
    {
        string Moved(string p) => p == from ? to : p.StartsWith(from + "/", StringComparison.Ordinal) ? to + p[from.Length..] : p;
        lock (_gate)
        {
            foreach (var p in Data.WikiPositions) p.Path = Moved(p.Path);
            foreach (var list in new[] { Data.WikiCollapsed, Data.WikiOpened })
                for (var i = 0; i < list.Count; i++) list[i] = Moved(list[i]);
        }
        SaveSoon();
    }

    /// <summary>Scrolling produces many updates; write at most about once a second.</summary>
    public void SaveSoon()
    {
        lock (_gate) (_flush ??= new Timer(_ => Save())).Change(900, Timeout.Infinite);
    }

    public void Save()
    {
        try { lock (_gate) JsonUtil.SaveFile(_file, Data); }
        catch (Exception ex) { Logging.Log.Warn("state", "Could not save ui-state.json: " + ex.Message); }
    }
}
