using System.Text.Json;
using System.Text.Json.Serialization;
using Avamux.Plugins;

namespace Avamux.Plugins.Mcp;

/// <summary>
/// Hands tools to models, as the switches say. A switch is a key ("category:shell", "pack:files", "tool:bash") set on
/// or off at one of three levels: avamux-wide, for a provider, or for a chat. For each tool the narrowest level that
/// says anything decides (chat, then provider, then avamux-wide), and within a level the most specific key (tool, then
/// pack, then category). Anything nobody switched is on. Kept in config.json in the plugin's data folder.
/// </summary>
public sealed class ToolHost : IAiToolHost
{
    private readonly string _file;
    private readonly Func<IReadOnlyList<AiToolPack>> _packs;
    private readonly object _gate = new();
    private Settings _settings;

    public ToolHost(string dataDirectory, Func<IReadOnlyList<AiToolPack>> packs)
    {
        _file = Path.Combine(dataDirectory, "config.json");
        _packs = packs;
        _settings = Load();
    }

    public event Action? Changed;
    public void RaiseChanged() { try { Changed?.Invoke(); } catch { /* a listener's problem */ } }

    public static readonly IReadOnlyDictionary<string, (string Name, string Description)> CategoryNames = new Dictionary<string, (string, string)>
    {
        [AiToolCategories.Files] = ("Files", "Read, write, edit, list and search files."),
        [AiToolCategories.Shell] = ("Shell", "Run commands."),
        [AiToolCategories.Web] = ("Web", "Fetch pages and search the web."),
        [AiToolCategories.Media] = ("Media", "Make pictures, video, speech and music; transcribe; describe pictures."),
        [AiToolCategories.Workloads] = ("Workloads", "See, start and stop model servers and queue work."),
        [AiToolCategories.Avamux] = ("avamux", "Terminals, the wiki and browser panes."),
        [AiToolCategories.Conversation] = ("Conversation", "Ask the user, or hand a request to a personality."),
        [AiToolCategories.Network] = ("Network", "Routers, gateways and the devices on the network."),
        [AiToolCategories.External] = ("External servers", "Tools from MCP servers outside avamux."),
    };

    public sealed class Settings
    {
        /// <summary>avamux-wide.</summary>
        public Dictionary<string, bool> Switches { get; set; } = [];
        /// <summary>Per provider id.</summary>
        public Dictionary<string, Dictionary<string, bool>> Providers { get; set; } = [];
        /// <summary>Per chat id.</summary>
        public Dictionary<string, Dictionary<string, bool>> Chats { get; set; } = [];
        /// <summary>The profiles, by id. Null until first loaded: then the starter ones are written.</summary>
        public Dictionary<string, ProfileData>? Profiles { get; set; }
        /// <summary>The profile new chats and providers without one use; null: none (the switches alone decide).</summary>
        public string? DefaultProfile { get; set; }
        /// <summary>Profile per provider id.</summary>
        public Dictionary<string, string> ProviderProfiles { get; set; } = [];
        /// <summary>Profile per chat id. "" means none, even when the provider or avamux has one.</summary>
        public Dictionary<string, string> ChatProfiles { get; set; } = [];
    }

    public sealed class ProfileData
    {
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public List<string> On { get; set; } = [];
    }

    /// <summary>The profiles a fresh setup starts with (they can be changed or removed).</summary>
    public static readonly IReadOnlyList<AiToolProfile> Starters =
    [
        new("read-only", "Read only", "Look, don't touch: read, list and search files, fetch and search the web.",
            ["tool:read", "tool:ls", "tool:find", "tool:grep", "category:web"]),
        new("coding", "Coding", "Files and a shell, as pi has them.", ["category:files", "category:shell"]),
        new("no-tools", "No tools", "A plain conversation.", []),
    ];

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private Settings Load()
    {
        Settings s;
        try { s = File.Exists(_file) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(_file), Json) ?? new() : new(); }
        catch (JsonException) { s = new(); }
        if (s.Profiles is null)
        {
            s.Profiles = Starters.ToDictionary(p => p.Id, p => new ProfileData { Name = p.Name, Description = p.Description, On = [.. p.On] });
            _settings = s;
            try { Save(); } catch (IOException) { }
        }
        return s;
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_settings, Json));
        File.Move(tmp, _file, overwrite: true);
    }

    public Settings Snapshot() { lock (_gate) return JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(_settings, Json), Json)!; }

    /// <summary>Checks a key names something that exists ("category:…", "pack:…", "tool:…").</summary>
    public string CheckKey(string key) => CheckKey(key, allowUnused: false);

    /// <param name="allowUnused">A known category with no packs yet is fine (a profile may name one ahead of its tools).</param>
    public string CheckKey(string key, bool allowUnused)
    {
        var colon = key.IndexOf(':');
        var (kind, name) = colon > 0 ? (key[..colon], key[(colon + 1)..]) : ("", key);
        var packs = _packs();
        var known = kind switch
        {
            "category" => CategoryNames.ContainsKey(name) || packs.Any(p => p.Category == name) || allowUnused && name.Length > 0,
            "pack" => packs.Any(p => p.Id == name) || allowUnused && name.Length > 0,
            "tool" => Named().Any(n => n.Name == name) || allowUnused && name.Length > 0,
            _ => false,
        };
        if (!known) throw new ArgumentException($"'{key}' is not a category, pack or tool (write category:<id>, pack:<id> or tool:<name>; see `avamux mcp tools`).");
        return key;
    }

    private void Set(Func<Settings, Dictionary<string, bool>?> level, Func<Settings, Dictionary<string, bool>> create, string key, bool? on)
    {
        lock (_gate)
        {
            if (on is { } v) create(_settings)[key] = v;
            else level(_settings)?.Remove(key);
            _settings.Providers = _settings.Providers.Where(p => p.Value.Count > 0).ToDictionary();
            _settings.Chats = _settings.Chats.Where(p => p.Value.Count > 0).ToDictionary();
            Save();
        }
        RaiseChanged();
    }

    public void SetGlobal(string key, bool? on) => Set(s => s.Switches, s => s.Switches, CheckKey(key), on);
    public void SetForProvider(string providerId, string key, bool? on) =>
        Set(s => s.Providers.GetValueOrDefault(providerId), s => s.Providers.TryGetValue(providerId, out var d) ? d : s.Providers[providerId] = [], CheckKey(key), on);
    public void SetForChat(string chatId, string key, bool? on) =>
        Set(s => s.Chats.GetValueOrDefault(chatId), s => s.Chats.TryGetValue(chatId, out var d) ? d : s.Chats[chatId] = [], CheckKey(key), on);

    /// <summary>Forgets a chat's switches (when it is deleted).</summary>
    public void ForgetChat(string chatId) { lock (_gate) if (_settings.Chats.Remove(chatId) | _settings.ChatProfiles.Remove(chatId)) Save(); }

    public void MoveChat(string fromChatId, string toChatId)
    {
        lock (_gate)
        {
            var moved = false;
            if (_settings.Chats.Remove(fromChatId, out var switches)) { _settings.Chats[toChatId] = switches; moved = true; }
            if (_settings.ChatProfiles.Remove(fromChatId, out var profile)) { _settings.ChatProfiles[toChatId] = profile; moved = true; }
            if (!moved) return;
            Save();
        }
        RaiseChanged();
    }

    // ---- profiles ----

    public IReadOnlyList<AiToolProfile> Profiles
    {
        get { lock (_gate) return (_settings.Profiles ?? []).Select(p => new AiToolProfile(p.Key, p.Value.Name, p.Value.Description, [.. p.Value.On])).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList(); }
    }

    public AiToolProfile? Profile(string idOrName)
    {
        var all = Profiles;
        return all.FirstOrDefault(p => p.Id == idOrName) ?? all.FirstOrDefault(p => string.Equals(p.Name, idOrName, StringComparison.OrdinalIgnoreCase));
    }

    private AiToolProfile GetProfile(string idOrName) => Profile(idOrName) ?? throw new KeyNotFoundException($"No tool profile '{idOrName}'. See `avamux mcp profiles`.");

    public AiToolProfile SaveProfile(AiToolProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Name)) throw new ArgumentException("A profile needs a name.");
        foreach (var key in profile.On) CheckKey(key, allowUnused: true);
        var id = profile.Id;
        lock (_gate)
        {
            _settings.Profiles ??= [];
            if (string.IsNullOrWhiteSpace(id))
            {
                var stem = string.Concat(profile.Name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-'));
                stem = System.Text.RegularExpressions.Regex.Replace(stem, "-+", "-").Trim('-');
                if (stem.Length == 0) stem = "profile";
                id = stem;
                for (var n = 2; _settings.Profiles.ContainsKey(id); n++) id = $"{stem}-{n}";
            }
            _settings.Profiles[id] = new ProfileData { Name = profile.Name.Trim(), Description = profile.Description.Trim(), On = profile.On.Distinct().ToList() };
            Save();
        }
        RaiseChanged();
        return GetProfile(id);
    }

    public void RemoveProfile(string idOrName)
    {
        var id = GetProfile(idOrName).Id;
        lock (_gate)
        {
            _settings.Profiles?.Remove(id);
            if (_settings.DefaultProfile == id) _settings.DefaultProfile = null;
            foreach (var k in _settings.ProviderProfiles.Where(p => p.Value == id).Select(p => p.Key).ToList()) _settings.ProviderProfiles.Remove(k);
            foreach (var k in _settings.ChatProfiles.Where(p => p.Value == id).Select(p => p.Key).ToList()) _settings.ChatProfiles.Remove(k);
            Save();
        }
        RaiseChanged();
    }

    private void SetProfile(Action<Settings, string?> set, string? idOrName)
    {
        var id = idOrName is null or "" ? idOrName : GetProfile(idOrName).Id;
        lock (_gate) { set(_settings, id); Save(); }
        RaiseChanged();
    }

    /// <summary>The profile new chats use when neither they nor their provider has one; null for none.</summary>
    public void SetDefaultProfile(string? idOrName) => SetProfile((s, id) => s.DefaultProfile = string.IsNullOrEmpty(id) ? null : id, idOrName);
    public void SetProviderProfile(string providerId, string? idOrName) =>
        SetProfile((s, id) => { if (id is null) s.ProviderProfiles.Remove(providerId); else s.ProviderProfiles[providerId] = id; }, idOrName);
    /// <summary>"" gives the chat no profile even when its provider or avamux has one; null follows them again.</summary>
    public void SetChatProfile(string chatId, string? profileId) =>
        SetProfile((s, id) => { if (id is null) s.ChatProfiles.Remove(chatId); else s.ChatProfiles[chatId] = id; }, profileId);

    public AiToolProfile? ProfileFor(AiToolScope scope)
    {
        string? id;
        lock (_gate)
        {
            id = scope.ChatId is { } c && _settings.ChatProfiles.TryGetValue(c, out var cp) ? cp
                : _settings.ProviderProfiles.TryGetValue(scope.ProviderId, out var pp) ? pp
                : _settings.DefaultProfile;
        }
        return string.IsNullOrEmpty(id) ? null : Profile(id);
    }

    /// <summary>The chat's own choice: a profile id, "" for none, or null when it follows its provider and avamux.</summary>
    public string? ChatProfile(string chatId) { lock (_gate) return _settings.ChatProfiles.GetValueOrDefault(chatId); }

    /// <summary>
    /// The chat's own switches, then: with a profile in force, the profile (a key it names is on, anything else off);
    /// without one, the provider's switches and avamux-wide ones (anything not switched is on).
    /// </summary>
    private bool Resolve(AiToolScope scope, params string[] keys)
    {
        var profile = ProfileFor(scope);
        lock (_gate)
        {
            if (scope.ChatId is { } c && _settings.Chats.TryGetValue(c, out var chat))
                foreach (var key in keys)
                    if (chat.TryGetValue(key, out var on)) return on;
            if (profile is not null) return keys.Any(profile.On.Contains);
            foreach (var level in new[] { _settings.Providers.GetValueOrDefault(scope.ProviderId), _settings.Switches })
                if (level is not null)
                    foreach (var key in keys)
                        if (level.TryGetValue(key, out var on)) return on;
        }
        return true;
    }

    /// <summary>
    /// Every tool with the name it is offered and switched by: its own, or <c>&lt;pack&gt;_&lt;name&gt;</c> when an earlier
    /// pack has a tool of that name (decided over all packs, so a name never depends on what is switched on).
    /// </summary>
    private List<(AiToolPack Pack, AiTool Tool, string Name)> Named(IReadOnlyList<AiToolPack>? packs = null)
    {
        var list = new List<(AiToolPack, AiTool, string)>();
        var names = new HashSet<string>();
        foreach (var pack in packs ?? _packs())
            foreach (var tool in pack.Tools)
            {
                var name = tool.Name;
                if (!names.Add(name) && !names.Add(name = $"{pack.Id.Replace('-', '_')}_{tool.Name}")) continue;
                list.Add((pack, tool, name));
            }
        return list;
    }

    private bool IsOn(AiToolScope scope, AiToolPack pack, string name) => Resolve(scope, "tool:" + name, "pack:" + pack.Id, "category:" + pack.Category);

    public IReadOnlyList<AiOfferedTool> ToolsFor(AiToolScope scope) =>
        Named().Where(n => IsOn(scope, n.Pack, n.Name))
            .Select(n => new AiOfferedTool(n.Name == n.Tool.Name ? n.Tool : new AiTool
            {
                Name = n.Name, Description = n.Tool.Description, Snippet = n.Tool.Snippet, Guidelines = n.Tool.Guidelines,
                InputSchema = n.Tool.InputSchema, Risk = n.Tool.Risk, Run = n.Tool.Run,
            }, n.Pack)).ToList();

    public IReadOnlyList<AiToolSwitch> Switches(AiToolScope scope)
    {
        Dictionary<string, bool>? chat = null;
        lock (_gate) if (scope.ChatId is { } c) _settings.Chats.TryGetValue(c, out chat);
        bool Over(string key) => chat?.ContainsKey(key) == true;
        var list = new List<AiToolSwitch>();
        var packs = _packs();
        var named = Named(packs);
        var order = CategoryNames.Keys.ToList();
        foreach (var category in packs.Select(p => p.Category).Distinct().OrderBy(c => order.IndexOf(c) is var i and >= 0 ? i : 99))
        {
            var (name, description) = CategoryNames.TryGetValue(category, out var n) ? n : (category, "");
            var ck = "category:" + category;
            var inCategory = packs.Where(p => p.Category == category).ToList();
            var categoryTools = named.Where(n => n.Pack.Category == category).Select(n => IsOn(scope, n.Pack, n.Name)).ToList();
            list.Add(new AiToolSwitch(ck, name, description, 0, categoryTools.Any(x => x), Over(ck), Partial: categoryTools.Distinct().Count() > 1));
            foreach (var pack in inCategory)
            {
                var pk = "pack:" + pack.Id;
                var tools = named.Where(n => n.Pack == pack).Select(n => (n.Tool, n.Name, On: IsOn(scope, pack, n.Name))).ToList();
                list.Add(new AiToolSwitch(pk, pack.Name, pack.Description, 1, tools.Any(x => x.On), Over(pk), Partial: tools.Select(x => x.On).Distinct().Count() > 1));
                foreach (var (tool, toolName, on) in tools)
                    list.Add(new AiToolSwitch("tool:" + toolName, toolName, tool.Description, 2, on, Over("tool:" + toolName), tool.Risk));
            }
        }
        return list;
    }
}
