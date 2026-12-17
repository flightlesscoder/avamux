using System.Reflection;
using System.Text.Json.Nodes;
using Avamux.Core.Commands;
using Avamux.Core.Config;
using Avamux.Core.Logging;
using Avamux.Core.Nav;
using Avamux.Plugins;

namespace Avamux.Core.Plugins;

public enum PluginSource { BuiltIn, Folder, Page }

/// <summary>A plugin as Settings → Plugins and <c>avamux plugin list</c> show it.</summary>
public sealed class PluginEntry
{
    public string Id { get; init; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Version { get; set; } = "";
    public PluginSource Source { get; init; }
    /// <summary>The DLL (or for a folder plugin, the folder) it comes from; empty for built-in plugins.</summary>
    public string Location { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>Starts switched off until switched on (<c>"enabledByDefault": false</c> in its plugin.json; the plugins that ship with avamux).</summary>
    public bool StartsOff { get; init; }
    /// <summary>Whether its code has been loaded. A plugin whose plugin.json names it is loaded only once it is switched on.</summary>
    public bool Loaded => Factory is not null || WatchOnly.Count > 0 || Source == PluginSource.Page;
    /// <summary>Why it could not be loaded or switched on, if it could not.</summary>
    public string? Error { get; set; }
    /// <summary>What it adds, in words: "menu items", "watch kinds: http-status", "a page in the navigation" …</summary>
    public List<string> Adds { get; } = [];
    public bool CanUninstall => Source != PluginSource.BuiltIn;
    public bool CanReload => Source != PluginSource.BuiltIn;
    /// <summary>Its code stays loaded until avamux restarts (.NET cannot unload it), though it is switched off or deleted.</summary>
    public bool RestartToFinish { get; set; }
    /// <summary>Panels of its own settings (Avalonia controls, made on the UI thread).</summary>
    public IReadOnlyList<Func<object>> SettingsViews => Context?.SettingsViews ?? [];
    /// <summary>Sections of its settings at the top level of Settings.</summary>
    public IReadOnlyList<PluginSettingsSection> SettingsSections => Context?.SettingsSections ?? [];
    /// <summary>Its questions before quitting or being switched off.</summary>
    public IReadOnlyList<Func<Task<PluginQuitCheck?>>> QuitChecks => Context?.QuitChecks ?? [];

    internal Func<IAvamuxPlugin>? Factory { get; set; }
    /// <summary>The DLL to load when it is switched on, for a plugin listed from its plugin.json and not loaded yet.</summary>
    internal string? Dll { get; set; }
    internal IAvamuxPlugin? Instance { get; set; }
    internal PluginContext? Context { get; set; }
    internal List<IWatchProvider> WatchOnly { get; } = [];
    internal string? PageId { get; init; }
    internal bool WatchesRegistered { get; set; }
}

/// <summary>What plugins need from the window: theme, dialogs, windows. The default does nothing (tests, headless).</summary>
public interface IPluginUi
{
    string ThemeColor(string token);
    event Action? ThemeChanged;
    void Post(Action action);
    void Toast(string title, string message);
    Task<string?> PromptAsync(string title, string label, string initial);
    Task<bool> ConfirmAsync(string title, string message, string action);
    IPluginWindow ShowWindow(string title, object content, double width, double height);
    IPluginWindow ShowWindow(string title, object content, PluginWindowOptions options);
    Task SpeakAsync(string text);
    /// <summary>A web page as a control (see <see cref="IPluginContext.CreateWebView"/>).</summary>
    object CreateWebView(string url, string? title);
}

public sealed class NullPluginUi : IPluginUi
{
    public string ThemeColor(string token) => "#888888";
    public event Action? ThemeChanged { add { } remove { } }
    public void Post(Action action) => action();
    public void Toast(string title, string message) { }
    public Task<string?> PromptAsync(string title, string label, string initial) => Task.FromResult<string?>(null);
    public Task<bool> ConfirmAsync(string title, string message, string action) => Task.FromResult(false);
    public IPluginWindow ShowWindow(string title, object content, double width, double height) => throw new NotSupportedException("There is no window to show it in.");
    public IPluginWindow ShowWindow(string title, object content, PluginWindowOptions options) => throw new NotSupportedException("There is no window to show it in.");
    public Task SpeakAsync(string text) => Task.CompletedTask;
    public object CreateWebView(string url, string? title) => throw new NotSupportedException("There is no window to show it in.");
}

/// <summary>
/// Every plugin avamux knows: built-in ones (AI Actions), plugins in the plugins folder (each in a folder of its own,
/// or a single DLL; <see cref="IAvamuxPlugin"/>s and watch kinds), and page plugins added under Custom pages. Keeps
/// which are switched off in plugins.json, switches them on and off without a restart, installs and uninstalls them.
/// </summary>
public sealed class PluginService
{
    private readonly AppServices _app;
    private readonly string _stateFile;
    private readonly object _gate = new();
    private readonly List<PluginEntry> _entries = [];
    private readonly List<(Func<IAvamuxPlugin> Factory, bool StartsOff)> _builtIn = [];
    private PluginState _state;
    private bool _started;

    public PluginService(AppServices app)
    {
        _app = app;
        _stateFile = app.Paths.StateFile("plugins");
        _state = JsonUtil.LoadFile<PluginState>(_stateFile);
        app.Nav.Changed += () => { if (_started) { SyncPages(); Changed?.Invoke(); } };
    }

    public IPluginUi Ui { get; set; } = new NullPluginUi();

    /// <summary>
    /// List the plugins but switch none on, for this run only: chosen in the crash dialog when the last run ended soon
    /// after it started, in case a plugin did it. Each one can still be switched on by hand.
    /// </summary>
    public bool SkipThisRun { get; set; }

    /// <summary>Raised when plugins are added, removed, switched on or off, or their menus or providers change.</summary>
    public event Action? Changed;

    public IReadOnlyList<PluginEntry> Entries { get { lock (_gate) return _entries.ToList(); } }

    public PluginEntry? Find(string idOrName)
    {
        lock (_gate)
            return _entries.FirstOrDefault(e => e.Id == idOrName) ?? _entries.FirstOrDefault(e => string.Equals(e.Name, idOrName, StringComparison.OrdinalIgnoreCase));
    }

    public PluginEntry Get(string idOrName) => Find(idOrName) ?? throw new KeyNotFoundException($"No plugin '{idOrName}'. See `avamux plugin list`.");

    /// <summary>A plugin that comes with avamux (registered before <see cref="Start"/>).</summary>
    /// <param name="startsOff">Off until the user switches it on (Settings → Plugins, <c>avamux plugin enable</c>).</param>
    public void AddBuiltIn(Func<IAvamuxPlugin> factory, bool startsOff = false) { lock (_gate) _builtIn.Add((factory, startsOff)); }

    /// <summary>Finds every plugin and switches on those not switched off.</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        foreach (var (factory, startsOff) in _builtIn)
        {
            try
            {
                var probe = factory();
                Add(new PluginEntry { Id = probe.Id, Name = probe.Name, Description = probe.Description, Version = VersionOf(probe.GetType().Assembly), Source = PluginSource.BuiltIn, StartsOff = startsOff, Factory = factory, Instance = probe });
            }
            catch (Exception ex) { Log.Error("plugin", "A built-in plugin could not be created", ex); }
        }
        ScanFolder();
        SyncPages();
        foreach (var e in Entries.Where(e => e.Enabled))
        {
            if (SkipThisRun && e.Source != PluginSource.Page) { e.Error = "Not switched on: avamux started without plugins this time, after a crash. Switch it off and on again to load it."; continue; }
            Activate(e);
        }
        if (SkipThisRun) Log.Warn("plugin", "Started without plugins this time (chosen in the crash dialog).");
        Diagnostics.Timeline.Note("watch plugins loaded", Entries.Count(e => e.WatchOnly.Count > 0).ToString());
        Diagnostics.Timeline.Note("plugins loaded", Entries.Count.ToString());
        Changed?.Invoke();
    }

    private void Add(PluginEntry entry)
    {
        lock (_gate)
        {
            if (_entries.Any(e => e.Id == entry.Id)) { Log.Warn("plugin", $"Two plugins have the id '{entry.Id}'; only the first is used ({entry.Location})."); return; }
            entry.Enabled = entry.StartsOff ? _state.Enabled.Contains(entry.Id) : !_state.Disabled.Contains(entry.Id);
            _entries.Add(entry);
        }
    }

    private static string VersionOf(Assembly a) => a.GetName().Version?.ToString(3) ?? "";

    // ---- the plugins folder ----

    private void ScanFolder()
    {
        var dir = _app.Paths.PluginsDir;
        RefreshShipped();
        foreach (var dll in Directory.EnumerateFiles(dir, "*.dll")) LoadDll(dll, dll);
        foreach (var sub in Directory.EnumerateDirectories(dir).Where(d => !Path.GetFileName(d).StartsWith('.')))
            LoadFolder(sub);
    }

    /// <summary>
    /// A plugin folder's entries. One whose plugin.json gives its id and name (and its DLL as "assembly") is listed from
    /// that alone, and its DLL is loaded only when it is switched on: a plugin that is off costs nothing. Otherwise its
    /// DLLs are loaded to find the plugins in them.
    /// </summary>
    private List<PluginEntry> LoadFolder(string folder, bool quiet = true)
    {
        if (Manifest(folder) is { } m)
        {
            var dll = Path.Combine(folder, m.Assembly);
            if (!File.Exists(dll))
            {
                if (!quiet) throw new FileNotFoundException($"{folder}/plugin.json names {m.Assembly}, which is not there.");
                Log.Warn("plugin", $"{folder}/plugin.json names {m.Assembly}, which is not there.");
                return [];
            }
            string version;
            try { version = AssemblyName.GetAssemblyName(dll).Version?.ToString(3) ?? ""; } // reads the file's metadata, loads nothing
            catch { version = ""; }
            var entry = new PluginEntry { Id = m.Id, Name = m.Name, Description = m.Description, Version = version, Source = PluginSource.Folder, Location = folder, StartsOff = m.StartsOff, Dll = dll };
            Add(entry);
            Log.Info("plugin", $"Found {m.Id} in {folder} (plugin.json)");
            return [entry];
        }
        var added = new List<PluginEntry>();
        foreach (var dll in Candidates(folder)) added.AddRange(LoadDll(dll, folder, quiet));
        return added;
    }

    private sealed record PluginManifest(string Id, string Name, string Description, string Assembly, bool StartsOff);

    /// <summary>A plugin folder's plugin.json, when it says enough to list the plugin without loading it.</summary>
    private static PluginManifest? Manifest(string folder)
    {
        var file = Path.Combine(folder, "plugin.json");
        if (!File.Exists(file)) return null;
        try
        {
            if (JsonUtil.Parse(File.ReadAllText(file)) is not JsonObject o) return null;
            string? Str(string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var x) && x.Length > 0 ? x : null;
            if (Str("id") is not { } id || Str("name") is not { } name || Str("assembly") is not { } assembly) return null;
            var off = o["enabledByDefault"] is JsonValue d && d.TryGetValue<bool>(out var on) && !on;
            return new PluginManifest(id, name, Str("description") ?? "", assembly, off);
        }
        catch (Exception ex) { Log.Warn("plugin", $"{file}: {ex.Message}"); return null; }
    }

    /// <summary>Loads the DLL of a plugin listed from its plugin.json, the first time it is switched on.</summary>
    private void LoadCode(PluginEntry e)
    {
        var types = PluginLoader.Types(PluginLoader.Load(e.Dll!));
        var plugins = PluginLoader.Implementing<IAvamuxPlugin>(types);
        foreach (var t in plugins)
        {
            var probe = (IAvamuxPlugin)Activator.CreateInstance(t)!;
            if (probe.Id != e.Id) continue;
            e.Factory = () => (IAvamuxPlugin)Activator.CreateInstance(t)!;
            e.Instance = probe;
            e.Version = VersionOf(t.Assembly);
            e.Dll = null;
            return;
        }
        throw new InvalidOperationException(plugins.Count == 0
            ? $"{Path.GetFileName(e.Dll)} has no class that implements Avamux.Plugins.IAvamuxPlugin."
            : $"{Path.GetFileName(e.Dll)} has no plugin with the id '{e.Id}' that its plugin.json gives.");
    }

    /// <summary>
    /// The DLLs of a plugin folder that may hold plugins: the one named in plugin.json ({"assembly": "x.dll"}), else
    /// the one named after the folder, else every DLL in it (and below, as watch plugins were found before) that
    /// avamux does not have itself.
    /// </summary>
    private static IEnumerable<string> Candidates(string folder)
    {
        var manifest = Path.Combine(folder, "plugin.json");
        if (File.Exists(manifest))
        {
            try
            {
                if (JsonUtil.Parse(File.ReadAllText(manifest))?["assembly"]?.GetValue<string>() is { Length: > 0 } name) return [Path.Combine(folder, name)];
            }
            catch (Exception ex) { Log.Warn("plugin", $"{manifest}: {ex.Message}"); }
        }
        var named = Path.Combine(folder, Path.GetFileName(folder) + ".dll");
        if (File.Exists(named)) return [named];
        return Directory.EnumerateFiles(folder, "*.dll", SearchOption.AllDirectories).Where(f => !ProvidedByAvamux(Path.GetFileNameWithoutExtension(f))).ToList();
    }

    private static bool ProvidedByAvamux(string assemblyName) =>
        System.Runtime.Loader.AssemblyLoadContext.Default.Assemblies.Any(a => a.GetName().Name == assemblyName)
        || File.Exists(Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll"));

    /// <summary>Loads one DLL and adds an entry for each plugin in it (and one for its watch kinds, if any stand alone).</summary>
    private List<PluginEntry> LoadDll(string dll, string location, bool quiet = true)
    {
        var added = new List<PluginEntry>();
        Assembly assembly;
        Type[] types;
        try { assembly = PluginLoader.Load(dll); types = PluginLoader.Types(assembly); }
        catch (Exception ex)
        {
            if (!quiet) throw;
            Log.Warn("plugin", $"{dll} not loaded: {ex.Message}");
            return added;
        }
        foreach (var type in PluginLoader.Implementing<IAvamuxPlugin>(types))
        {
            var t = type;
            IAvamuxPlugin probe;
            try { probe = (IAvamuxPlugin)Activator.CreateInstance(t)!; }
            catch (Exception ex) { Log.Error("plugin", $"{t.FullName} in {dll} could not be created", ex); if (!quiet) throw; continue; }
            var entry = new PluginEntry
            {
                Id = probe.Id, Name = probe.Name, Description = probe.Description, Version = VersionOf(assembly), Source = PluginSource.Folder,
                Location = location, Factory = () => (IAvamuxPlugin)Activator.CreateInstance(t)!, Instance = probe,
            };
            Add(entry);
            added.Add(entry);
        }
        // Watch kinds on their own (a watch plugin). In a DLL that has an IAvamuxPlugin, the plugin registers its own.
        var watches = added.Count == 0 ? PluginLoader.Implementing<IWatchProvider>(types) : [];
        if (watches.Count > 0)
        {
            var entry = new PluginEntry
            {
                Id = "watch:" + Path.GetFileNameWithoutExtension(dll).ToLowerInvariant(), Name = Path.GetFileNameWithoutExtension(dll), Version = VersionOf(assembly),
                Source = PluginSource.Folder, Location = location,
            };
            foreach (var w in watches)
            {
                try { entry.WatchOnly.Add((IWatchProvider)Activator.CreateInstance(w)!); }
                catch (Exception ex) { Log.Error("plugin", $"{w.FullName} in {dll} could not be created", ex); }
            }
            entry.Description = "Watch kinds: " + string.Join(", ", entry.WatchOnly.Select(p => $"{p.Kind} ({p.Description})"));
            entry.Adds.Add("watch kinds: " + string.Join(", ", entry.WatchOnly.Select(p => p.Kind)));
            Add(entry);
            added.Add(entry);
        }
        if (added.Count > 0) Log.Info("plugin", $"Found {string.Join(", ", added.Select(a => a.Id))} in {dll}");
        return added;
    }

    // ---- page plugins (Custom pages of kind "plugin") ----

    private void SyncPages()
    {
        var pages = _app.Nav.Pages.Where(p => p.Kind == CustomPage.Plugin).ToList();
        lock (_gate)
        {
            _entries.RemoveAll(e => e.Source == PluginSource.Page && pages.All(p => "page:" + p.Id != e.Id));
            foreach (var p in pages)
            {
                var id = "page:" + p.Id;
                var entry = _entries.FirstOrDefault(e => e.Id == id);
                if (entry is null)
                {
                    entry = new PluginEntry { Id = id, Source = PluginSource.Page, PageId = p.Id };
                    entry.Adds.Add("a page in the navigation");
                    _entries.Add(entry);
                }
                entry.Name = p.Name;
                entry.Location = p.Assembly;
                entry.Enabled = p.Enabled;
                entry.Description = $"A page plugin, shown in the navigation as \"{p.Name}\" (Settings → Custom pages)." + (p.Type.Length > 0 ? $" Class {p.Type}." : "");
            }
        }
    }

    // ---- on and off ----

    private void Activate(PluginEntry e)
    {
        e.Error = null;
        if (e.Source == PluginSource.Page) return;
        if (e.WatchOnly.Count > 0)
        {
            foreach (var w in e.WatchOnly) _app.Watches.AddProvider(w);
            e.WatchesRegistered = true;
            return;
        }
        try
        {
            if (e.Factory is null && e.Dll is not null) LoadCode(e);
            e.Instance ??= e.Factory!();
            e.Context = new PluginContext(_app, this, e);
            e.Instance.Activate(e.Context);
            e.Adds.Clear();
            e.Adds.AddRange(e.Context.Describe());
            Log.Info("plugin", $"Switched on {e.Name} ({e.Id})");
        }
        catch (Exception ex)
        {
            var problem = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            e.Error = problem.Message;
            Log.Error("plugin", $"{e.Name} could not be switched on", problem);
            e.Context?.StopProcesses();
            e.Context?.RemoveAll();
            e.Context = null;
        }
    }

    private void Deactivate(PluginEntry e)
    {
        if (e.WatchesRegistered)
        {
            foreach (var w in e.WatchOnly) _app.Watches.RemoveProvider(w);
            e.WatchesRegistered = false;
        }
        if (e.Instance is null || e.Context is null) return;
        try { e.Instance.Deactivate(); }
        catch (Exception ex) { Log.Warn("plugin", $"{e.Name} failed while switching off: {ex.Message}"); }
        try { e.Context.StopProcesses(); }
        catch (Exception ex) { Log.Warn("plugin", $"{e.Name}'s programs could not all be ended: {ex.Message}"); }
        e.Context.RemoveAll();
        e.Context = null;
        e.Instance = null; // a new instance next time it is switched on
        if (e.Source == PluginSource.Folder) e.RestartToFinish = true;
    }

    public void SetEnabled(string idOrName, bool enabled)
    {
        var e = Get(idOrName);
        if (e.Source == PluginSource.Page) { _app.Nav.SetEnabled(e.PageId!, enabled); return; }
        if (e.Enabled == enabled && (enabled ? e.Context is not null || e.WatchesRegistered : true)) return;
        e.Enabled = enabled;
        lock (_gate)
        {
            _state.Disabled.Remove(e.Id);
            _state.Enabled.Remove(e.Id);
            if (!enabled) _state.Disabled.Add(e.Id);
            else if (e.StartsOff) _state.Enabled.Add(e.Id);
            Save();
        }
        if (enabled) Activate(e); else Deactivate(e);
        Changed?.Invoke();
    }

    /// <summary>Loads a folder plugin's DLL again from disk (after a rebuild) and switches it on again.</summary>
    public void Reload(string idOrName)
    {
        var e = Get(idOrName);
        if (e.Source == PluginSource.Page) { _app.Nav.Reload(e.PageId!); return; }
        if (e.Source == PluginSource.BuiltIn) throw new InvalidOperationException($"{e.Name} comes with avamux and cannot be reloaded.");
        var siblings = Entries.Where(x => x.Location == e.Location).ToList();
        foreach (var s in siblings) Deactivate(s);
        lock (_gate) _entries.RemoveAll(x => x.Location == e.Location);
        var found = File.Exists(e.Location) ? LoadDll(e.Location, e.Location, quiet: false) : LoadFolder(e.Location, quiet: false);
        foreach (var added in found) if (added.Enabled) Activate(added);
        Changed?.Invoke();
    }

    /// <summary>
    /// Copies a plugin (its DLL and what it needs, or a whole folder) into the plugins folder and switches it on.
    /// Returns the plugins it holds.
    /// </summary>
    /// <summary>A plugin that ships with avamux but is not installed until asked for (in plugins-available beside avamux).</summary>
    public sealed record AvailablePlugin(string Id, string Name, string Description, string Folder);

    /// <summary>Where the plugins that ship with avamux, ready to install, are. Tests point it elsewhere.</summary>
    public string AvailableDir { get; set; } = Path.Combine(AppContext.BaseDirectory, "plugins-available");

    /// <summary>The plugins that ship with avamux and are not installed (a plugin.json with id, name and description in each folder).</summary>
    public List<AvailablePlugin> Available()
    {
        if (!Directory.Exists(AvailableDir)) return [];
        var list = new List<AvailablePlugin>();
        foreach (var dir in Directory.EnumerateDirectories(AvailableDir))
        {
            try
            {
                if (JsonUtil.Parse(File.ReadAllText(Path.Combine(dir, "plugin.json"))) is not JsonObject o || o["id"]?.GetValue<string>() is not { Length: > 0 } id) continue;
                if (Find(id) is not null) continue;
                list.Add(new AvailablePlugin(id, o["name"]?.GetValue<string>() ?? id, o["description"]?.GetValue<string>() ?? "", dir));
            }
            catch { /* not a plugin folder */ }
        }
        return list.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Installs a plugin from a DLL or folder, or one that ships with avamux by its id (see <see cref="Available"/>).</summary>
    public List<PluginEntry> Install(string path)
    {
        if (!path.Contains('/') && !path.Contains('\\') && !File.Exists(path) && !Directory.Exists(path)
            && Available().FirstOrDefault(p => string.Equals(p.Id, path, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Name, path, StringComparison.OrdinalIgnoreCase)) is { } shipped)
            path = shipped.Folder;
        var full = Path.GetFullPath(CustomPagesPath(path));
        string dll;
        string sourceDir;
        if (Directory.Exists(full))
        {
            sourceDir = full;
            dll = Candidates(full).FirstOrDefault() ?? throw new InvalidOperationException($"{full} holds no plugin DLL.");
        }
        else if (File.Exists(full) && full.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) { dll = full; sourceDir = Path.GetDirectoryName(full)!; }
        else throw new FileNotFoundException($"No plugin DLL or folder at {full}.");

        // Look inside before copying anything: a DLL without plugins is refused. A folder whose plugin.json names the
        // plugin is taken at its word, so a plugin that starts off is not loaded by installing it either.
        string id;
        var described = Directory.Exists(full) ? Manifest(full) : null;
        var hasPlugin = described is not null;
        if (described is not null) id = described.Id;
        else
        {
            var types = PluginLoader.Types(PluginLoader.Load(dll));
            var plugins = PluginLoader.Implementing<IAvamuxPlugin>(types);
            if (plugins.Count == 0 && PluginLoader.Implementing<IWatchProvider>(types).Count == 0)
                throw new InvalidOperationException($"{Path.GetFileName(dll)} has no class that implements Avamux.Plugins.IAvamuxPlugin or IWatchProvider. (Page plugins are added under Settings → Custom pages.)");
            hasPlugin = plugins.Count > 0;
            id = hasPlugin ? ((IAvamuxPlugin)Activator.CreateInstance(plugins[0])!).Id : Path.GetFileNameWithoutExtension(dll);
        }
        var folderName = string.Concat(id.Split(Path.GetInvalidFileNameChars())).Replace(':', '-');
        var target = Path.Combine(_app.Paths.PluginsDir, folderName);
        if (Entries.Any(e => e.Source == PluginSource.Folder && (e.Location == target || hasPlugin && e.Id == id)))
            throw new InvalidOperationException($"A plugin '{id}' is installed already. Uninstall it first, or reload it after copying the new build over it.");
        Directory.CreateDirectory(target);
        if (Directory.Exists(full)) CopyFolder(full, target);
        else
        {
            // The DLL, its symbols and dependency list, and the DLLs beside it that avamux does not have itself.
            foreach (var f in Directory.EnumerateFiles(sourceDir))
            {
                var name = Path.GetFileName(f);
                var stem = Path.GetFileNameWithoutExtension(dll);
                var keep = name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase)
                           || f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !ProvidedByAvamux(Path.GetFileNameWithoutExtension(f));
                if (keep) File.Copy(f, Path.Combine(target, name), true);
            }
            File.WriteAllText(Path.Combine(target, "plugin.json"), new JsonObject { ["assembly"] = Path.GetFileName(dll) }.ToJsonString());
        }
        var added = LoadFolder(target, quiet: false);
        foreach (var e in added) if (e.Enabled) Activate(e);
        Changed?.Invoke();
        return added;
    }

    private static string CustomPagesPath(string path) =>
        path.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]) : path;

    /// <summary>
    /// Brings plugins that ship with avamux (installed from plugins-available) up to date with this avamux, before
    /// anything is loaded: installing copies them once, and an avamux update would otherwise leave the old copy running
    /// against the new avamux. A copy whose DLL, dependency list or plugin.json differ from the shipped ones is replaced.
    /// Its settings and data are in plugin-data/, so they stay.
    /// </summary>
    internal void RefreshShipped()
    {
        if (!Directory.Exists(AvailableDir) || !Directory.Exists(_app.Paths.PluginsDir)) return;
        foreach (var shipped in Directory.EnumerateDirectories(AvailableDir))
        {
            try
            {
                if (JsonUtil.Parse(File.ReadAllText(Path.Combine(shipped, "plugin.json"))) is not JsonObject o
                    || o["id"]?.GetValue<string>() is not { Length: > 0 } id || o["assembly"]?.GetValue<string>() is not { Length: > 0 } assembly) continue;
                var target = Path.Combine(_app.Paths.PluginsDir, string.Concat(id.Split(Path.GetInvalidFileNameChars())).Replace(':', '-'));
                var installed = Path.Combine(target, "plugin.json");
                if (!File.Exists(installed) || JsonUtil.Parse(File.ReadAllText(installed)) is not JsonObject mine || mine["id"]?.GetValue<string>() != id) continue;
                var stem = Path.GetFileNameWithoutExtension(assembly);
                if (new[] { assembly, stem + ".deps.json", "plugin.json" }.All(f => SameFile(Path.Combine(shipped, f), Path.Combine(target, f)))) continue;
                var fresh = target + ".updating";
                if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
                Directory.CreateDirectory(fresh);
                CopyFolder(shipped, fresh);
                Directory.Delete(target, true);
                Directory.Move(fresh, target);
                Log.Info("plugin", $"Updated {o["name"]?.GetValue<string>() ?? id} to the one this avamux ships.");
            }
            catch (Exception ex) { Log.Warn("plugin", $"Could not update the plugin in {Path.GetFileName(shipped)} from plugins-available: {ex.Message}"); }
        }
    }

    private static bool SameFile(string a, string b)
    {
        var ea = File.Exists(a);
        if (ea != File.Exists(b)) return false;
        if (!ea) return true;
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
        return File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
    }

    private static void CopyFolder(string from, string to)
    {
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)), true);
    }

    /// <summary>
    /// Switches a plugin off and deletes it from the plugins folder (a page plugin: removes the page). Its code stays
    /// in memory until avamux restarts.
    /// </summary>
    public void Uninstall(string idOrName)
    {
        var e = Get(idOrName);
        switch (e.Source)
        {
            case PluginSource.BuiltIn: throw new InvalidOperationException($"{e.Name} comes with avamux; switch it off instead.");
            case PluginSource.Page: _app.Nav.Remove(e.PageId!); return;
        }
        var siblings = Entries.Where(x => x.Location == e.Location).ToList();
        foreach (var s in siblings) Deactivate(s);
        var root = Path.GetFullPath(_app.Paths.PluginsDir) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(e.Location);
        if (!full.StartsWith(root, StringComparison.Ordinal)) throw new InvalidOperationException($"{full} is outside the plugins folder; it was not deleted.");
        if (Directory.Exists(full)) Directory.Delete(full, true);
        else
        {
            foreach (var f in new[] { full, Path.ChangeExtension(full, ".pdb"), Path.ChangeExtension(full, ".deps.json") })
                if (File.Exists(f)) File.Delete(f);
        }
        lock (_gate)
        {
            _entries.RemoveAll(x => x.Location == e.Location);
            foreach (var s in siblings) { _state.Disabled.Remove(s.Id); _state.Enabled.Remove(s.Id); }
            Save();
        }
        Log.Info("plugin", $"Uninstalled {e.Name} ({full})");
        Changed?.Invoke();
    }

    /// <summary>Switches every plugin off (avamux is quitting).</summary>
    public void Stop()
    {
        foreach (var e in Entries) if (e.Context is not null || e.WatchesRegistered) Deactivate(e);
    }

    // ---- what plugins add ----

    /// <summary>The items plugins add to a menu, in plugin order, with a separator between plugins.</summary>
    public List<PluginMenuItem> MenuItems(MenuContext context)
    {
        var items = new List<PluginMenuItem>();
        foreach (var e in Entries)
        {
            if (e.Context is not { } c) continue;
            foreach (var contributor in c.MenuContributors)
            {
                List<PluginMenuItem> part;
                try { part = contributor.Items(context)?.ToList() ?? []; }
                catch (Exception ex) { Log.Warn("plugin", $"{e.Name} failed to add menu items: {ex.Message}"); continue; }
                if (part.Count == 0) continue;
                if (items.Count > 0) items.Add(PluginMenuItem.Separator());
                items.AddRange(part);
            }
        }
        return items;
    }

    /// <summary>AI provider kinds added by switched-on plugins.</summary>
    public List<IAiProvider> AiProviders() => Entries.Where(e => e.Context is not null).SelectMany(e => e.Context!.AiProviders).ToList();

    /// <summary>Tool packs added by switched-on plugins.</summary>
    public List<AiToolPack> ToolPacks() => Entries.Where(e => e.Context is not null).SelectMany(e => e.Context!.Packs).ToList();

    /// <summary>What hands tools to models (the MCP plugin), when a switched-on plugin is one.</summary>
    public IAiToolHost? ToolHost() => Entries.Where(e => e.Context is not null).Select(e => e.Context!.Host).FirstOrDefault(h => h is not null);

    /// <summary>Raised when tool packs or the tool host came or went.</summary>
    public event Action? ToolsChanged;
    internal void RaiseToolsChanged() { try { ToolsChanged?.Invoke(); } catch (Exception ex) { Log.Warn("plugin", "A tools handler failed: " + ex.Message); } }

    /// <summary>Workload sources added by switched-on plugins.</summary>
    public List<IWorkloadSource> WorkloadSources() => Entries.Where(e => e.Context is not null).SelectMany(e => e.Context!.WorkloadSources).ToList();

    /// <summary>Lease providers added by switched-on plugins.</summary>
    public List<IWorkloadLeaseProvider> LeaseProviders() => Entries.Where(e => e.Context is not null).SelectMany(e => e.Context!.LeaseProviders).ToList();

    /// <summary>The pages switched-on plugins add to the navigation, in the order the plugins were found.</summary>
    /// <summary>The palette and which-key actions of the plugins that are on.</summary>
    public List<(PluginEntry Plugin, PluginAction Action)> Actions() =>
        Entries.Where(e => e.Context is not null).SelectMany(e => e.Context!.Actions.Select(a => (e, a))).ToList();

    /// <summary>The ways to open files that switched-on plugins add (Settings → Open with avamux).</summary>
    /// <summary>The editors switched-on plugins add (Settings → Editors).</summary>
    public List<IEditorProvider> EditorProviders() =>
        Entries.Where(e => e.Context is not null).SelectMany(e => e.Context!.EditorProviders).ToList();

    public List<(PluginEntry Plugin, PluginFileHandler Handler)> FileHandlers() =>
        Entries.Where(e => e.Context is not null).SelectMany(e => e.Context!.FileHandlers.Select(h => (e, h))).ToList();

    /// <summary>The top-level settings sections of the plugins that are on, in the order the plugins were found.</summary>
    public List<(PluginEntry Plugin, PluginSettingsSection Section)> SettingsSections() =>
        Entries.Where(e => e.Context is not null).SelectMany(e => e.Context!.SettingsSections.Select(x => (e, x))).ToList();

    /// <summary>
    /// Asks the plugins that are on (or one of them) what would be lost by quitting: their answers, each given up to
    /// <paramref name="timeout"/> (3 s). A check that fails or is too slow counts as nothing to lose, and is logged.
    /// </summary>
    public async Task<List<(PluginEntry Plugin, PluginQuitCheck Check)>> QuitChecksAsync(string? only = null, TimeSpan? timeout = null)
    {
        var found = new List<(PluginEntry, PluginQuitCheck)>();
        foreach (var e in Entries.Where(e => e.Context is not null && (only is null || e.Id == only)).ToList())
            foreach (var check in e.Context!.QuitChecks.ToList())
            {
                try
                {
                    if (await check().WaitAsync(timeout ?? TimeSpan.FromSeconds(3)) is { } answer) found.Add((e, answer));
                }
                catch (Exception ex) { Log.Warn("plugin", $"{e.Name}'s quit check failed: {ex.Message}"); }
            }
        return found;
    }

    public List<(PluginEntry Plugin, PluginPage Page)> Pages() =>
        Entries.Where(e => e.Context is not null).SelectMany(e => e.Context!.Pages.Select(p => (e, p))).ToList();

    /// <summary>The key the window knows a plugin page by.</summary>
    public const string PageKeyPrefix = "plugin:";

    /// <summary>A plugin page by its key, id or name (case ignored).</summary>
    public PluginPage? FindPage(string keyIdOrName)
    {
        var id = keyIdOrName.StartsWith(PageKeyPrefix, StringComparison.Ordinal) ? keyIdOrName[PageKeyPrefix.Length..] : keyIdOrName;
        var pages = Pages();
        return pages.FirstOrDefault(p => p.Page.Id == id).Page ?? pages.FirstOrDefault(p => string.Equals(p.Page.Name, keyIdOrName, StringComparison.OrdinalIgnoreCase)).Page;
    }

    internal void ContributionsChanged() => Changed?.Invoke();

    private void Save()
    {
        try { JsonUtil.SaveFile(_stateFile, _state); }
        catch (Exception ex) { Log.Warn("plugin", "Could not save plugins.json: " + ex.Message); }
    }

    private sealed class PluginState
    {
        public List<string> Disabled { get; set; } = [];
        /// <summary>Plugins that start off (see <see cref="PluginEntry.StartsOff"/>) and were switched on.</summary>
        public List<string> Enabled { get; set; } = [];
    }
}

/// <summary>What one plugin sees of avamux, and what it registered (taken back when it is switched off).</summary>
internal sealed class PluginContext : IPluginContext
{
    private readonly AppServices _app;
    private readonly PluginService _owner;
    private readonly PluginEntry _entry;
    private readonly Action _settingsChanged, _themeChanged;

    public PluginContext(AppServices app, PluginService owner, PluginEntry entry)
    {
        _app = app; _owner = owner; _entry = entry;
        DataDirectory = Path.Combine(app.Paths.DataDir, "plugin-data", string.Concat(entry.Id.Split(Path.GetInvalidFileNameChars())).Replace(':', '-'));
        Directory.CreateDirectory(DataDirectory);
        _settingsChanged = () => owner.Ui.Post(() => SettingsChanged?.Invoke());
        _themeChanged = () => ThemeChanged?.Invoke();
        app.Config.Changed += _settingsChanged;
        owner.Ui.ThemeChanged += _themeChanged;
    }

    public List<IMenuContributor> MenuContributors { get; } = [];
    public List<IAiProvider> AiProviders { get; } = [];
    public List<IWorkloadSource> WorkloadSources { get; } = [];
    public List<IWorkloadLeaseProvider> LeaseProviders { get; } = [];
    public List<IWatchProvider> WatchProviders { get; } = [];
    public List<Func<object>> SettingsViews { get; } = [];
    public List<PluginSettingsSection> SettingsSections { get; } = [];
    public List<Func<Task<PluginQuitCheck?>>> QuitChecks { get; } = [];
    public List<PluginPage> Pages { get; } = [];
    public List<PluginCommand> Commands { get; } = [];
    public List<PluginAction> Actions { get; } = [];
    public List<PluginFileHandler> FileHandlers { get; } = [];
    public List<IEditorProvider> EditorProviders { get; } = [];
    public List<AiToolPack> Packs { get; } = [];
    public IAiToolHost? Host { get; private set; }

    public IEnumerable<string> Describe()
    {
        if (Pages.Count > 0) yield return (Pages.Count == 1 ? "a page: " : "pages: ") + string.Join(", ", Pages.Select(p => p.Name));
        if (Commands.Count > 0) yield return "commands: " + string.Join(", ", Commands.Select(c => c.Name.Split(' ')[0]).Distinct().Select(g => "avamux " + g));
        if (Actions.Count > 0) yield return "palette actions";
        if (EditorProviders.Count > 0) yield return "editors: " + string.Join(", ", EditorProviders.Select(p => p.Title));
        if (FileHandlers.Count > 0) yield return "ways to open files: " + string.Join(", ", FileHandlers.Select(h => h.Title));
        if (MenuContributors.Count > 0) yield return "menu items";
        if (WatchProviders.Count > 0) yield return "watch kinds: " + string.Join(", ", WatchProviders.Select(w => w.Kind));
        if (AiProviders.Count > 0) yield return "AI providers: " + string.Join(", ", AiProviders.Select(p => p.DisplayName));
        if (AiSetups.Count > 0) yield return "AI set-ups of its own: " + string.Join(", ", AiSetups);
        if (WorkloadSources.Count > 0) yield return "workload sources: " + string.Join(", ", WorkloadSources.Select(w => w.Name));
        if (LeaseProviders.Count > 0) yield return "leases: " + string.Join(", ", LeaseProviders.Select(w => w.Name));
        if (Packs.Count > 0) yield return "tools: " + string.Join(", ", Packs.Select(p => p.Name));
        if (Host is not null) yield return "hands tools to models";
        if (SettingsViews.Count > 0) yield return "settings";
        if (SettingsSections.Count > 0) yield return "settings sections: " + string.Join(", ", SettingsSections.Select(x => x.Title));
    }

    public void RemoveAll()
    {
        foreach (var w in WatchProviders) _app.Watches.RemoveProvider(w);
        foreach (var c in Commands) _app.Commands.RemovePlugin(c.Name);
        Commands.Clear(); Pages.Clear(); Actions.Clear(); FileHandlers.Clear(); EditorProviders.Clear();
        MenuContributors.Clear(); AiProviders.Clear(); WorkloadSources.Clear(); LeaseProviders.Clear(); WatchProviders.Clear(); SettingsViews.Clear(); SettingsSections.Clear(); QuitChecks.Clear();
        if (AiSetups.Count > 0) { _app.Ai.Unprovide("plugin:" + _entry.Id); AiSetups.Clear(); }
        var tools = Packs.Count > 0 || Host is not null;
        Packs.Clear(); Host = null;
        _owner.ToolsChanged -= RaisePacks;
        if (tools) _owner.RaiseToolsChanged();
        _app.Config.Changed -= _settingsChanged;
        _owner.Ui.ThemeChanged -= _themeChanged;
        SettingsChanged = null; ThemeChanged = null;
        _owner.ContributionsChanged();
    }

    public string PluginId => _entry.Id;
    public string Version => typeof(AppServices).Assembly.GetName().Version?.ToString(3) ?? "";
    public string DataDirectory { get; }
    public string WikiDirectory => _app.Wiki.Root;
    public object Services => _app;
    public IAiService Ai => _app.Ai;
    private PluginProcesses? _processes;
    public IPluginProcesses Processes { get { lock (this) return _processes ??= new PluginProcesses(_entry.Id, DataDirectory); } }
    /// <summary>Ends the programs the plugin started (after its Deactivate, which may stop them more gently first).</summary>
    public void StopProcesses() { PluginProcesses? p; lock (this) { p = _processes; _processes = null; } p?.StopAll(); }

    public void AddMenuItems(IMenuContributor contributor) { MenuContributors.Add(contributor); _owner.ContributionsChanged(); }
    public void AddWatchProvider(IWatchProvider provider) { WatchProviders.Add(provider); _app.Watches.AddProvider(provider); }
    public void AddAiProvider(IAiProvider provider) { AiProviders.Add(provider); _owner.ContributionsChanged(); }
    public List<string> AiSetups { get; } = [];
    public void AddAiProviderSetup(AiProviderConfig config) { _app.Ai.Provide("plugin:" + _entry.Id, config); AiSetups.Add(config.Name.Length > 0 ? config.Name : config.Id); }
    public void AddWorkloadSource(IWorkloadSource source) { WorkloadSources.Add(source); _owner.ContributionsChanged(); }
    public void AddLeaseProvider(IWorkloadLeaseProvider provider) { LeaseProviders.Add(provider); _owner.ContributionsChanged(); }
    public void AddSettingsView(Func<object> createView) => SettingsViews.Add(createView);

    public void AddSettingsSection(PluginSettingsSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        var id = section.Id.Trim().ToLowerInvariant();
        if (id.Length == 0 || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))) throw new ArgumentException($"A settings section id is lower case letters, digits and dashes, not '{section.Id}'.");
        if (SettingsSections.Any(x => x.Id == id)) throw new InvalidOperationException($"The plugin already has a settings section '{id}'.");
        SettingsSections.Add(new PluginSettingsSection { Id = id, Title = section.Title, Icon = section.Icon, Words = section.Words, CreateView = section.CreateView });
        _owner.ContributionsChanged();
    }

    public void AddQuitCheck(Func<Task<PluginQuitCheck?>> check)
    {
        ArgumentNullException.ThrowIfNull(check);
        QuitChecks.Add(check);
    }

    public void AddEditorProvider(IEditorProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var id = provider.Id.Trim().ToLowerInvariant();
        if (id.Length == 0 || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))) throw new ArgumentException($"An editor id is lower case letters, digits and dashes, not '{provider.Id}'.");
        if (id == Editing.EditorService.BuiltInId || _owner.EditorProviders().Any(p => p.Id == id)) throw new InvalidOperationException($"There is already an editor '{id}'.");
        EditorProviders.Add(provider);
        _owner.ContributionsChanged();
    }

    public IEmbeddedEditor CreateEditor(EditorRequest request) => _app.Editors.Create(request);

    public string ChosenEditor(string place) => _app.Editors.For(place)?.Id ?? Editing.EditorService.BuiltInId;

    public void AddToolPack(AiToolPack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (_owner.ToolPacks().Any(p => p.Id == pack.Id)) throw new InvalidOperationException($"There is already a tool pack '{pack.Id}'.");
        Packs.Add(pack);
        _owner.RaiseToolsChanged();
    }

    public void SetToolHost(IAiToolHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (_owner.ToolHost() is { } other && !ReferenceEquals(other, Host)) throw new InvalidOperationException("Another plugin already hands tools to models.");
        Host = host;
        _owner.RaiseToolsChanged();
    }

    public IReadOnlyList<AiToolPack> ToolPacks => _owner.ToolPacks();
    private event Action? PacksChanged;
    private void RaisePacks() => PacksChanged?.Invoke();
    private bool _watchingPacks;
    public event Action? ToolPacksChanged
    {
        add { PacksChanged += value; if (!_watchingPacks) { _watchingPacks = true; _owner.ToolsChanged += RaisePacks; } }
        remove { PacksChanged -= value; }
    }

    public void AddPage(PluginPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        var id = page.Id.Trim().ToLowerInvariant();
        if (id.Length == 0 || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))) throw new ArgumentException($"A page id is lower case letters, digits and dashes, not '{page.Id}'.");
        if (_owner.Pages().Any(p => p.Page.Id == id)) throw new InvalidOperationException($"Another plugin already has a page '{id}'.");
        Pages.Add(new PluginPage { Id = id, Name = page.Name, Icon = page.Icon, Tip = page.Tip, CreateView = page.CreateView });
        _owner.ContributionsChanged();
    }

    public void AddAction(PluginAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var id = action.Id.Trim().ToLowerInvariant();
        if (id.Length == 0 || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.'))) throw new ArgumentException($"An action id is lower case letters, digits, dashes and dots, not '{action.Id}'.");
        if (Actions.Any(a => a.Id == id)) throw new InvalidOperationException($"The plugin already has an action '{id}'.");
        Actions.Add(new PluginAction { Id = id, Title = action.Title, Topic = action.Topic, Icon = action.Icon, Keys = action.Keys, Page = action.Page, Words = action.Words, Run = action.Run });
        _owner.ContributionsChanged();
    }

    public void AddFileHandler(PluginFileHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var id = handler.Id.Trim().ToLowerInvariant();
        if (id.Length == 0 || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))) throw new ArgumentException($"A file handler id is lower case letters, digits and dashes, not '{handler.Id}'.");
        if (OpenWith.FileKinds.Find(handler.Kind) is not { } kind) throw new ArgumentException($"No kind of file '{handler.Kind}'. Kinds: {string.Join(", ", OpenWith.FileKinds.All.Select(k => k.Id))}.");
        if (kind.Actions.Any(a => a.Id == id) || id == OpenWith.FileKinds.Choose) throw new ArgumentException($"'{id}' is one of avamux's own ways to open {kind.InText}.");
        if (_owner.FileHandlers().Any(h => h.Handler.Kind == kind.Id && h.Handler.Id == id)) throw new InvalidOperationException($"Another plugin already opens {kind.InText} as '{id}'.");
        FileHandlers.Add(new PluginFileHandler { Id = id, Kind = kind.Id, Title = handler.Title, Help = handler.Help, Open = handler.Open });
        _owner.ContributionsChanged();
    }

    public void AddCommand(PluginCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var run = command.Run;
        var def = new CommandDef(command.Name, command.Help,
            command.Params.Select(p => new CommandParam(p.Name, p.Help, p.Required, p.Positional, p.Rest, p.Flag, p.Multi)).ToArray(),
            a => Task.Run(() => run(new PluginArgs(a.Raw))));
        _app.Commands.AddPlugin(def);
        Commands.Add(command);
    }

    public async Task<JsonNode?> CommandAsync(string name, JsonObject? args = null)
    {
        var response = await _app.Commands.ExecuteAsync(name, args ?? new JsonObject());
        if (response["ok"]?.GetValue<bool>() != true) throw new InvalidOperationException(response["error"]?.GetValue<string>() ?? $"'{name}' failed.");
        return response["result"]?.DeepClone();
    }

    public Task<JsonNode?> RunAsync(params string[] argv)
    {
        var parsed = CliParser.Parse(_app.Commands, argv);
        // `/?`, `--help` and the like: the help text, as the command line prints it, rather than running anything.
        if (parsed.Help) return Task.FromResult<JsonNode?>(JsonValue.Create(CliParser.Help(_app.Commands, parsed.HelpTopic)));
        if (parsed.Error is not null) throw new InvalidOperationException(parsed.Error);
        if (parsed.Command is null) throw new InvalidOperationException("No command given.");
        return CommandAsync(parsed.Command.Name, parsed.Args);
    }

    public void Notify(string title, string message = "") => _app.Host.Notify(title, message);
    public void Toast(string title, string message = "") => _owner.Ui.Toast(title, message);
    public void Navigate(string page) => _app.Host.Navigate(page);

    public string? GetSetting(string path)
    {
        if (ConfigService.Canonical(path) is not { } key) return null;
        var value = _app.Config.Get(key);
        return value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value?.ToJsonString();
    }

    public void SetSetting(string path, string value)
    {
        var key = ConfigService.Canonical(path) ?? throw new ArgumentException($"Unknown setting '{path}'.");
        _app.Config.Set(key, ConfigService.Coerce(key, value));
    }

    public event Action? SettingsChanged;
    public event Action? ThemeChanged;
    public string ThemeColor(string token) => _owner.Ui.ThemeColor(token);
    public void Log(string message) => Logging.Log.Info("plugin", $"{_entry.Name}: {message}");
    public void Post(Action action) => _owner.Ui.Post(action);
    public Task<string?> PromptAsync(string title, string label, string initial = "") => _owner.Ui.PromptAsync(title, label, initial);
    public Task<bool> ConfirmAsync(string title, string message, string action = "OK") => _owner.Ui.ConfirmAsync(title, message, action);
    public IPluginWindow ShowWindow(string title, object content, double width = 760, double height = 560) => _owner.Ui.ShowWindow(title, content, width, height);
    public IPluginWindow ShowWindow(string title, object content, PluginWindowOptions options) => _owner.Ui.ShowWindow(title, content, options);
    public Task SpeakAsync(string text) => _owner.Ui.SpeakAsync(text);

    public object CreateWebView(string url, string? title = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) throw new ArgumentException($"'{url}' is not a web address (http or https).");
        return _owner.Ui.CreateWebView(u.ToString(), title);
    }
}
