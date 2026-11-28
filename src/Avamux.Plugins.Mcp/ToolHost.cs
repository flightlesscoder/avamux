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
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private Settings Load()
    {
        try { return File.Exists(_file) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(_file), Json) ?? new() : new(); }
        catch (JsonException) { return new(); }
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
    public string CheckKey(string key)
    {
        var colon = key.IndexOf(':');
        var (kind, name) = colon > 0 ? (key[..colon], key[(colon + 1)..]) : ("", key);
        var packs = _packs();
        var known = kind switch
        {
            "category" => CategoryNames.ContainsKey(name) || packs.Any(p => p.Category == name),
            "pack" => packs.Any(p => p.Id == name),
            "tool" => packs.Any(p => p.Tools.Any(t => t.Name == name)),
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
    public void ForgetChat(string chatId) { lock (_gate) if (_settings.Chats.Remove(chatId)) Save(); }

    private IEnumerable<Dictionary<string, bool>> Levels(AiToolScope scope)
    {
        if (scope.ChatId is { } c && _settings.Chats.TryGetValue(c, out var chat)) yield return chat;
        if (_settings.Providers.TryGetValue(scope.ProviderId, out var provider)) yield return provider;
        yield return _settings.Switches;
    }

    private bool Resolve(AiToolScope scope, params string[] keys)
    {
        lock (_gate)
            foreach (var level in Levels(scope))
                foreach (var key in keys)
                    if (level.TryGetValue(key, out var on)) return on;
        return true;
    }

    private bool IsOn(AiToolScope scope, AiToolPack pack, AiTool tool) => Resolve(scope, "tool:" + tool.Name, "pack:" + pack.Id, "category:" + pack.Category);

    public IReadOnlyList<AiOfferedTool> ToolsFor(AiToolScope scope)
    {
        var offered = new List<AiOfferedTool>();
        var names = new HashSet<string>();
        foreach (var pack in _packs())
            foreach (var tool in pack.Tools)
            {
                if (!IsOn(scope, pack, tool)) continue;
                var t = tool;
                // Two packs with a tool of the same name: the later one is offered as <pack>_<name>.
                if (!names.Add(t.Name))
                {
                    var renamed = $"{pack.Id.Replace('-', '_')}_{t.Name}";
                    if (!names.Add(renamed)) continue;
                    t = new AiTool { Name = renamed, Description = t.Description, Snippet = t.Snippet, Guidelines = t.Guidelines, InputSchema = t.InputSchema, Risk = t.Risk, Run = t.Run };
                }
                offered.Add(new AiOfferedTool(t, pack));
            }
        return offered;
    }

    public IReadOnlyList<AiToolSwitch> Switches(AiToolScope scope)
    {
        Dictionary<string, bool>? chat = null;
        lock (_gate) if (scope.ChatId is { } c) _settings.Chats.TryGetValue(c, out chat);
        bool Over(string key) => chat?.ContainsKey(key) == true;
        var list = new List<AiToolSwitch>();
        var packs = _packs();
        foreach (var category in packs.Select(p => p.Category).Distinct().OrderBy(c => CategoryNames.Keys.ToList().IndexOf(c) is var i and >= 0 ? i : 99))
        {
            var (name, description) = CategoryNames.TryGetValue(category, out var n) ? n : (category, "");
            var ck = "category:" + category;
            list.Add(new AiToolSwitch(ck, name, description, 0, Resolve(scope, ck), Over(ck)));
            foreach (var pack in packs.Where(p => p.Category == category))
            {
                var pk = "pack:" + pack.Id;
                list.Add(new AiToolSwitch(pk, pack.Name, pack.Description, 1, Resolve(scope, pk, ck), Over(pk)));
                foreach (var tool in pack.Tools)
                {
                    var tk = "tool:" + tool.Name;
                    list.Add(new AiToolSwitch(tk, tool.Name, tool.Description, 2, IsOn(scope, pack, tool), Over(tk), tool.Risk));
                }
            }
        }
        return list;
    }
}
