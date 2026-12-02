using System.Text.Json;
using System.Text.Json.Serialization;
using Avamux.Plugins;

namespace Avamux.Plugins.Mcp;

/// <summary>
/// Hands tools to models, as the settings say. A setting is a key ("category:shell", "pack:files", "tool:bash") set to
/// on (used freely), ask (the user is asked before each use) or off, at one of three levels: avamux-wide, for a
/// provider, or for a chat; or a profile stands in for the provider and avamux-wide levels. For each tool the narrowest
/// level that says anything decides (chat, then profile or provider, then avamux-wide), and within a level the most
/// specific key (tool, then pack, then category). Nobody chose: reads are on, everything else asks. Kept in
/// config.json in the plugin's data folder.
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
        public Dictionary<string, AiToolMode> Switches { get; set; } = [];
        /// <summary>Per provider id.</summary>
        public Dictionary<string, Dictionary<string, AiToolMode>> Providers { get; set; } = [];
        /// <summary>Per chat id.</summary>
        public Dictionary<string, Dictionary<string, AiToolMode>> Chats { get; set; } = [];
        /// <summary>The profiles, by id. Null until first loaded: then the starter ones are written.</summary>
        public Dictionary<string, ProfileData>? Profiles { get; set; }
        /// <summary>The profile new chats and providers without one use; null: none (the switches alone decide).</summary>
        public string? DefaultProfile { get; set; }
        /// <summary>Profile per provider id.</summary>
        public Dictionary<string, string> ProviderProfiles { get; set; } = [];
        /// <summary>Profile per chat id. "" means none, even when the provider or avamux has one.</summary>
        public Dictionary<string, string> ChatProfiles { get; set; } = [];
        /// <summary>What the tools themselves are set up with (<see cref="KnownOptions"/>): a search server's address …</summary>
        public Dictionary<string, string> Options { get; set; } = [];
        /// <summary>External MCP servers, by id, with the tools each listed when last asked.</summary>
        public Dictionary<string, External.ServerConfig> Servers { get; set; } = [];
        /// <summary>Whether other agents get avamux's tools through <c>avamux mcp serve</c> (Claude Code chats with "Use avamux tools" among them).</summary>
        public bool Clients { get; set; }
    }

    /// <summary>Changes the external servers' settings and saves them.</summary>
    public void EditServers(Action<Dictionary<string, External.ServerConfig>> edit)
    {
        lock (_gate) { edit(_settings.Servers); Save(); }
        RaiseChanged();
    }

    public bool ClientsAllowed { get { lock (_gate) return _settings.Clients; } }

    /// <summary>
    /// Lets other agents have avamux's tools (or not). The first time, files, the shell and the conversation tools are
    /// switched off for them (they have their own files and shell, and cannot be asked through avamux).
    /// </summary>
    public void SetClientsAllowed(bool on)
    {
        if (on) SeedClients();
        lock (_gate) { _settings.Clients = on; Save(); }
        RaiseChanged();
    }

    /// <summary>Other agents' switches, the first time they are needed: no files, shell or conversation (they have their own, and cannot be asked through avamux).</summary>
    public void SeedClients()
    {
        lock (_gate)
        {
            if (_settings.Providers.ContainsKey(ClientsScope)) return;
            _settings.Providers[ClientsScope] = new()
            {
                ["category:" + AiToolCategories.Files] = AiToolMode.Off, ["category:" + AiToolCategories.Shell] = AiToolMode.Off,
                ["category:" + AiToolCategories.Conversation] = AiToolMode.Off,
            };
            Save();
        }
    }

    /// <summary>The provider id other agents' tools are switched under (<c>avamux mcp set … --provider mcp-clients</c>).</summary>
    public const string ClientsScope = "mcp-clients";

    /// <summary>The options the tools read, and what each is for.</summary>
    public static readonly IReadOnlyDictionary<string, string> KnownOptions = new Dictionary<string, string>
    {
        [Packs.WebPack.SearxngOption] = "A SearXNG server for web_search (http://host:8888), with JSON output on. Empty: DuckDuckGo.",
    };

    public string? Option(string key) { lock (_gate) return _settings.Options.GetValueOrDefault(key) is { Length: > 0 } v ? v : null; }

    /// <summary>Sets one of <see cref="KnownOptions"/>; null or empty removes it.</summary>
    public void SetOption(string key, string? value)
    {
        var known = KnownOptions.Keys.FirstOrDefault(k => k.Equals(key, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"There is no option '{key}'. There are: {string.Join(", ", KnownOptions.Keys)}.");
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(value)) _settings.Options.Remove(known); else _settings.Options[known] = value.Trim();
            Save();
        }
        RaiseChanged();
    }

    public sealed class ProfileData
    {
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        /// <summary>What it names, each with on, ask, off, or null for the tool's own default.</summary>
        public Dictionary<string, AiToolMode?> Tools { get; set; } = [];
        /// <summary>Written before profiles had modes: keys with the tool's own default. Read once into <see cref="Tools"/>.</summary>
        public List<string>? On { get; set; }
    }

    private static Dictionary<string, AiToolMode?> Defaults(params string[] keys) => keys.ToDictionary(k => k, _ => (AiToolMode?)null);

    /// <summary>The profiles a fresh setup starts with (they can be changed or removed).</summary>
    public static readonly IReadOnlyList<AiToolProfile> Starters =
    [
        new("read-only", "Read only", "Look, don't touch: read, list and search files and the wiki, fetch and search the web, ask you.",
            Defaults("tool:read", "tool:ls", "tool:find", "tool:grep", "category:web", "tool:wiki_search", "tool:wiki_read", "tool:wiki_list", "tool:ask_user")),
        new("coding", "Coding", "Files and a shell, as pi has them, and questions to you.", Defaults("category:files", "category:shell", "tool:ask_user")),
        new("no-tools", "No tools", "A plain conversation.", Defaults()),
    ];

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Converters = { new ModeConverter() },
    };

    /// <summary>Modes as "on", "ask" and "off"; true and false (switches written before there was ask) read as on and off.</summary>
    private sealed class ModeConverter : JsonConverter<AiToolMode>
    {
        public override AiToolMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
        {
            JsonTokenType.True => AiToolMode.On,
            JsonTokenType.False => AiToolMode.Off,
            JsonTokenType.String => Parse(reader.GetString()) ?? throw new JsonException($"'{reader.GetString()}' is not on, ask or off."),
            _ => throw new JsonException("A tool mode is on, ask or off."),
        };

        public override void Write(Utf8JsonWriter writer, AiToolMode value, JsonSerializerOptions options) => writer.WriteStringValue(Name(value));
    }

    public static string Name(AiToolMode mode) => mode switch { AiToolMode.On => "on", AiToolMode.Ask => "ask", _ => "off" };

    public static AiToolMode? Parse(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "on" or "true" or "yes" or "allow" => AiToolMode.On,
        "ask" => AiToolMode.Ask,
        "off" or "false" or "no" => AiToolMode.Off,
        _ => null,
    };

    /// <summary>A tool's mode when nobody chose one: reads are on, everything else asks.</summary>
    public static AiToolMode DefaultMode(AiToolRisk risk) => risk == AiToolRisk.Read ? AiToolMode.On : AiToolMode.Ask;

    private Settings Load()
    {
        Settings s;
        try { s = File.Exists(_file) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(_file), Json) ?? new() : new(); }
        catch (JsonException) { s = new(); }
        var save = false;
        if (s.Profiles is null)
        {
            s.Profiles = Starters.ToDictionary(p => p.Id, p => new ProfileData { Name = p.Name, Description = p.Description, Tools = new(p.Tools) });
            save = true;
        }
        foreach (var p in s.Profiles.Values.Where(p => p.On is not null))
        {
            foreach (var key in p.On!) p.Tools.TryAdd(key, null);
            p.On = null;
            save = true;
        }
        if (save) { _settings = s; try { Save(); } catch (IOException) { } }
        return s;
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_settings, Json));
        // It may hold servers' environment and headers (tokens): for the user alone.
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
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

    private void Set(Func<Settings, Dictionary<string, AiToolMode>?> level, Func<Settings, Dictionary<string, AiToolMode>> create, string key, AiToolMode? mode)
    {
        var under = Under(key);
        lock (_gate)
        {
            // Setting a category or pack sets all of it: what was set for its packs and tools at this level goes.
            if (level(_settings) is { } here) foreach (var k in under) here.Remove(k);
            if (mode is { } v) create(_settings)[key] = v;
            else level(_settings)?.Remove(key);
            _settings.Providers = _settings.Providers.Where(p => p.Value.Count > 0).ToDictionary();
            _settings.Chats = _settings.Chats.Where(p => p.Value.Count > 0).ToDictionary();
            Save();
        }
        RaiseChanged();
    }

    public void SetGlobal(string key, AiToolMode? mode) => Set(s => s.Switches, s => s.Switches, CheckKey(key), mode);
    public void SetForProvider(string providerId, string key, AiToolMode? mode) =>
        Set(s => s.Providers.GetValueOrDefault(providerId), s => s.Providers.TryGetValue(providerId, out var d) ? d : s.Providers[providerId] = [], CheckKey(key), mode);
    public void SetForChat(string chatId, string key, AiToolMode? mode) =>
        Set(s => s.Chats.GetValueOrDefault(chatId), s => s.Chats.TryGetValue(chatId, out var d) ? d : s.Chats[chatId] = [], CheckKey(key), mode);

    /// <summary>The pack and tool keys inside a category or pack key (nothing for a tool).</summary>
    public List<string> Under(string key)
    {
        var packs = _packs();
        var named = Named(packs);
        if (key.StartsWith("category:", StringComparison.Ordinal))
        {
            var category = key[9..];
            return [.. packs.Where(p => p.Category == category).Select(p => "pack:" + p.Id), .. named.Where(n => n.Pack.Category == category).Select(n => "tool:" + n.Name)];
        }
        if (key.StartsWith("pack:", StringComparison.Ordinal)) return named.Where(n => n.Pack.Id == key[5..]).Select(n => "tool:" + n.Name).ToList();
        return [];
    }

    /// <summary>
    /// A tool's mode within a profile alone: the most specific key it names (a null mode is the tool's own default),
    /// or off. For the profile editor.
    /// </summary>
    public static AiToolMode InProfile(IReadOnlyDictionary<string, AiToolMode?> tools, AiToolRisk risk, params string[] keys)
    {
        foreach (var key in keys)
            if (tools.TryGetValue(key, out var mode)) return mode ?? DefaultMode(risk);
        return AiToolMode.Off;
    }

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
        get { lock (_gate) return (_settings.Profiles ?? []).Select(p => new AiToolProfile(p.Key, p.Value.Name, p.Value.Description, new Dictionary<string, AiToolMode?>(p.Value.Tools))).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList(); }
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
        foreach (var key in profile.Tools.Keys) CheckKey(key, allowUnused: true);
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
            _settings.Profiles[id] = new ProfileData { Name = profile.Name.Trim(), Description = profile.Description.Trim(), Tools = new(profile.Tools) };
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
    /// A tool's mode: the chat's own setting, then the profile in force (a key it names, else off) or, without one, the
    /// provider's settings and avamux-wide ones; nobody chose: on for reads, ask for the rest.
    /// </summary>
    private AiToolMode Resolve(AiToolScope scope, AiToolRisk risk, params string[] keys)
    {
        var profile = ProfileFor(scope);
        lock (_gate)
        {
            if (scope.ChatId is { } c && _settings.Chats.TryGetValue(c, out var chat))
                foreach (var key in keys)
                    if (chat.TryGetValue(key, out var mode)) return mode;
            if (profile is not null)
            {
                foreach (var key in keys)
                    if (profile.Tools.TryGetValue(key, out var mode)) return mode ?? DefaultMode(risk);
                return AiToolMode.Off;
            }
            foreach (var level in new[] { _settings.Providers.GetValueOrDefault(scope.ProviderId), _settings.Switches })
                if (level is not null)
                    foreach (var key in keys)
                        if (level.TryGetValue(key, out var mode)) return mode;
        }
        return DefaultMode(risk);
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

    /// <summary>Every tool, by the name it is offered under, whatever its switches say.</summary>
    public IReadOnlyList<(string Name, AiTool Tool, AiToolPack Pack)> Every() => Named().Select(n => (n.Name, n.Tool, n.Pack)).ToList();

    private AiToolMode ModeOf(AiToolScope scope, AiToolPack pack, AiTool tool, string name) =>
        Resolve(scope, tool.Risk, "tool:" + name, "pack:" + pack.Id, "category:" + pack.Category);

    public IReadOnlyList<AiOfferedTool> ToolsFor(AiToolScope scope) =>
        Named().Select(n => (n, Mode: ModeOf(scope, n.Pack, n.Tool, n.Name))).Where(x => x.Mode != AiToolMode.Off)
            .Select(x => new AiOfferedTool(x.n.Name == x.n.Tool.Name ? x.n.Tool : new AiTool
            {
                Name = x.n.Name, Description = x.n.Tool.Description, Snippet = x.n.Tool.Snippet, Guidelines = x.n.Tool.Guidelines,
                InputSchema = x.n.Tool.InputSchema, Risk = x.n.Tool.Risk, Run = x.n.Tool.Run,
            }, x.n.Pack, x.Mode == AiToolMode.Ask)).ToList();

    public IReadOnlyList<AiToolSwitch> Switches(AiToolScope scope)
    {
        Dictionary<string, AiToolMode>? chat = null;
        lock (_gate) if (scope.ChatId is { } c) _settings.Chats.TryGetValue(c, out chat);
        bool Over(string key) => chat?.ContainsKey(key) == true;
        // A category or pack is what all its tools are; when they differ it is mixed.
        static (AiToolMode Mode, bool Mixed) Of(List<AiToolMode> modes) =>
            modes.Distinct().Count() == 1 ? (modes[0], false) : (modes.Max(), true);
        var list = new List<AiToolSwitch>();
        var packs = _packs();
        var named = Named(packs);
        var order = CategoryNames.Keys.ToList();
        foreach (var category in packs.Select(p => p.Category).Distinct().OrderBy(c => order.IndexOf(c) is var i and >= 0 ? i : 99))
        {
            var (name, description) = CategoryNames.TryGetValue(category, out var n) ? n : (category, "");
            var ck = "category:" + category;
            var inCategory = packs.Where(p => p.Category == category).ToList();
            var (cm, cmixed) = Of(named.Where(x => x.Pack.Category == category).Select(x => ModeOf(scope, x.Pack, x.Tool, x.Name)).ToList());
            list.Add(new AiToolSwitch(ck, name, description, 0, cm, Over(ck), Mixed: cmixed));
            foreach (var pack in inCategory)
            {
                var pk = "pack:" + pack.Id;
                var tools = named.Where(x => x.Pack == pack).Select(x => (x.Tool, x.Name, Mode: ModeOf(scope, pack, x.Tool, x.Name))).ToList();
                var (pm, pmixed) = tools.Count == 0 ? (AiToolMode.Off, false) : Of(tools.Select(t => t.Mode).ToList());
                list.Add(new AiToolSwitch(pk, pack.Name, pack.Description, 1, pm, Over(pk), Mixed: pmixed));
                foreach (var (tool, toolName, mode) in tools)
                    list.Add(new AiToolSwitch("tool:" + toolName, toolName, tool.Description, 2, mode, Over("tool:" + toolName), tool.Risk));
            }
        }
        return list;
    }
}
