using System.Text;
using System.Text.Json.Nodes;
using Avamux.Core.Logging;
using Avamux.Plugins;

namespace Avamux.Core.Ai;

/// <summary>What the window does for AI: open a conversation in AI Chat (set by the app; nothing in tests).</summary>
public interface IAiChatHost
{
    Task<string> OpenChatAsync(AiChatRequest request);
    /// <summary>Shows an existing conversation in AI Chat.</summary>
    Task ShowChatAsync(string chatId);
    /// <summary>Shows one conversation in a window of its own.</summary>
    Task<IPluginWindow> ShowChatWindowAsync(string chatId, string title, PluginWindowOptions options);
    /// <summary>One conversation as a control (UI thread).</summary>
    object CreateChatView(string chatId, bool overlay);
}

/// <summary>
/// avamux's AI providers: the kinds it knows (Claude Code, pi, other command lines, and kinds plugins add), the
/// providers configured from them (ai-providers.json in the data folder, edited in Settings → AI Chat), one-off runs
/// for AI Actions, and the conversations of AI Chat (<see cref="Chats"/>).
/// </summary>
public sealed class AiService : IAiService, IAsyncDisposable
{
    private readonly AppServices _app;
    private readonly string _file;
    private readonly object _gate = new();
    private readonly List<IAiProvider> _builtIn;
    private readonly List<IAiProvider> _extra = [];
    private ProviderFile _state;

    public AiService(AppServices app)
    {
        _app = app;
        _file = app.Paths.StateFile("ai-providers");
        Directory.CreateDirectory(Dir);
        PiExtensionPath = WritePiExtension();
        Harness = new HarnessProvider(app);
        _builtIn = [new ClaudeCodeProvider(), new PiProvider(PiExtensionPath), Harness, new CommandProvider(), new Media.MediaProvider(app), new HelpProvider(app)];
        _state = Load();
        // Media chats' one setup: not listed among providers, never saved.
        _provided.Add(("avamux", new AiProviderConfig { Id = Media.MediaProvider.ProviderId, Kind = Media.MediaProvider.KindId, Name = "Media" }));
        // Help chats' one setup, the same way.
        _provided.Add(("avamux", new AiProviderConfig { Id = HelpProvider.ProviderId, Kind = HelpProvider.KindId, Name = "Help" }));
        Chats = new ChatService(app, this);
        app.Plugins.Changed += () => KindsChanged?.Invoke();
    }

    /// <summary>The folder avamux keeps AI things in: chats, the pi extension, one-off runs.</summary>
    public string Dir => Path.Combine(_app.Paths.DataDir, "ai");
    public string PiExtensionPath { get; }

    /// <summary>What hands tools to models: the MCP plugin while it is installed and on; null otherwise (no tools).</summary>
    public IAiToolHost? ToolHost => TestToolHost ?? _app.Plugins.ToolHost();
    internal IAiToolHost? TestToolHost { get; set; }

    /// <summary>The avamux harness kind (avamux holds the conversation and talks to a model server itself).</summary>
    public HarnessProvider Harness { get; }

    /// <summary>AI Chat's conversations.</summary>
    public ChatService Chats { get; }

    /// <summary>Set by the window, to open AI Chat on a conversation.</summary>
    public IAiChatHost? ChatHost { get; set; }

    /// <summary>Raised when providers are added, changed or removed.</summary>
    public event Action? Changed;
    /// <summary>Raised when the kinds change (a plugin that adds one was switched on or off).</summary>
    public event Action? KindsChanged;

    // ---- kinds ----

    /// <summary>Every kind of provider: built in, then those plugins add (and tests).</summary>
    public IReadOnlyList<IAiProvider> Kinds
    {
        get
        {
            List<IAiProvider> extra;
            lock (_gate) extra = [.. _extra];
            return [.. _builtIn, .. _app.Plugins.AiProviders(), .. extra];
        }
    }

    public IAiProvider? Kind(string kind) => Kinds.FirstOrDefault(k => k.Kind == kind);

    /// <summary>What a provider can do with a given model (or preset): its kind's own capabilities, unless it says per model (<see cref="IAiModelCapabilities"/>).</summary>
    public AiCapabilities? CapabilitiesOf(AiProviderConfig config, string? model)
    {
        var kind = Kind(config.Kind);
        if (kind is IAiModelCapabilities perModel)
            try { return perModel.CapabilitiesFor(config, model); }
            catch (Exception ex) { Log.Warn("ai", $"{kind.DisplayName} could not say what it can do: {ex.Message}"); }
        return kind?.Capabilities;
    }

    /// <summary>Adds a kind directly (tests, and code that is not a plugin).</summary>
    public void AddKind(IAiProvider kind) { lock (_gate) _extra.Add(kind); KindsChanged?.Invoke(); }

    // ---- configured providers ----

    private sealed class ProviderFile
    {
        public List<AiProviderConfig> Providers { get; set; } = [];
        /// <summary>The avamux harness was offered once (added to files written before it existed); removing it then sticks.</summary>
        public bool HarnessOffered { get; set; }
    }

    private ProviderFile Load()
    {
        if (File.Exists(_file))
        {
            var file = JsonUtil.LoadFile<ProviderFile>(_file);
            if (!file.HarnessOffered)
            {
                file.HarnessOffered = true;
                if (file.Providers.All(p => p.Kind != HarnessProvider.KindId && p.Id != "avamux"))
                    file.Providers.Add(new AiProviderConfig { Id = "avamux", Kind = HarnessProvider.KindId, Name = "avamux" });
                try { JsonUtil.SaveFile(_file, file); } catch (Exception ex) { Log.Warn("ai", "Could not save ai-providers.json: " + ex.Message); }
            }
            return file;
        }
        // First run: one of each tested kind, with nothing restricted (Settings → AI Chat restricts them).
        return new ProviderFile
        {
            HarnessOffered = true,
            Providers =
            [
                new AiProviderConfig { Id = "claude-code", Kind = ClaudeCodeProvider.KindId, Name = "Claude Code" },
                new AiProviderConfig { Id = "pi", Kind = PiProvider.KindId, Name = "pi" },
                new AiProviderConfig { Id = "avamux", Kind = HarnessProvider.KindId, Name = "avamux" },
            ],
        };
    }

    private void Save()
    {
        try { JsonUtil.SaveFile(_file, _state); }
        catch (Exception ex) { Log.Warn("ai", "Could not save ai-providers.json: " + ex.Message); }
    }

    public IReadOnlyList<AiProviderConfig> Configs { get { lock (_gate) return _state.Providers.Select(p => p.Clone()).ToList(); } }

    /// <summary>
    /// Whether a provider's model runs on the user's own machines: avamux's harness on a local workload, another
    /// machine a plugin adds, or a server at a local or private address. Hosted APIs and agents (whose models may be
    /// anywhere) do not.
    /// </summary>
    public bool RunsOnOwnMachines(string providerId)
    {
        if (Config(providerId) is not { } config || !HarnessProvider.Runs(config.Kind)) return false;
        try
        {
            var target = Harness.Resolve(config, null);
            if (target.Remote is not null) return true;
            if (target.Profile is { Kind: Workloads.WorkloadProfile.Api }) return false;
            return Uri.TryCreate(target.BaseUrl, UriKind.Absolute, out var uri) && OwnHost(uri.Host);
        }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>This machine, or one on the local or a private network.</summary>
    public static bool OwnHost(string host)
    {
        host = host.Trim('[', ']').ToLowerInvariant();
        if (host is "localhost" || host.EndsWith(".local", StringComparison.Ordinal) || host.EndsWith(".lan", StringComparison.Ordinal) || host.EndsWith(".home.arpa", StringComparison.Ordinal)) return true;
        if (!System.Net.IPAddress.TryParse(host, out var ip)) return false;
        if (System.Net.IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6) return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6SiteLocal;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 || b[0] == 100 && b[1] is >= 64 and <= 127 || b[0] == 169 && b[1] == 254;
    }

    public AiProviderConfig? Config(string idOrName)
    {
        lock (_gate)
            return (_state.Providers.FirstOrDefault(p => p.Id == idOrName) ?? _provided.FirstOrDefault(p => p.Config.Id == idOrName).Config
                    ?? _state.Providers.FirstOrDefault(p => string.Equals(p.Name, idOrName, StringComparison.OrdinalIgnoreCase)))?.Clone();
    }

    private readonly List<(string Owner, AiProviderConfig Config)> _provided = [];

    /// <summary>
    /// A provider set up by a plugin for its own conversations (its own command line, prompt, tools): usable by its id
    /// like any other, but not saved, not listed under Settings → AI Chat or offered for other chats, and gone when the
    /// plugin is switched off.
    /// </summary>
    public void Provide(string owner, AiProviderConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Id)) throw new ArgumentException("A provider a plugin sets up needs an id.");
        if (Kind(config.Kind) is null) throw new ArgumentException($"Unknown provider kind '{config.Kind}'.");
        lock (_gate)
        {
            if (_state.Providers.Any(p => p.Id == config.Id) || _provided.Any(p => p.Config.Id == config.Id && p.Owner != owner))
                throw new InvalidOperationException($"There is already an AI provider '{config.Id}'.");
            _provided.RemoveAll(p => p.Config.Id == config.Id);
            _provided.Add((owner, config.Clone()));
            _models.Remove(config.Id);
        }
    }

    /// <summary>Takes back the providers a plugin set up.</summary>
    public void Unprovide(string owner) { lock (_gate) _provided.RemoveAll(p => p.Owner == owner); }

    /// <summary>Whether a provider id is one a plugin set up (and so not to be changed in Settings).</summary>
    public bool IsProvided(string id) { lock (_gate) return _provided.Any(p => p.Config.Id == id); }

    public AiProviderConfig GetConfig(string idOrName) => Config(idOrName) ?? throw new KeyNotFoundException($"No AI provider '{idOrName}'. See `avamux ai providers`.");

    /// <summary>Adds a provider, or replaces the one with the same id.</summary>
    public AiProviderConfig Put(AiProviderConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Name)) throw new ArgumentException("A provider needs a name.");
        if (Kind(config.Kind) is null) throw new ArgumentException($"Unknown provider kind '{config.Kind}'. Known: {string.Join(", ", Kinds.Select(k => k.Kind))}.");
        if (IsProvided(config.Id)) throw new InvalidOperationException($"'{config.Id}' is set up by a plugin; it cannot be changed here.");
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(config.Id))
            {
                var stem = string.Concat(config.Name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-')).Trim('-');
                if (stem.Length == 0) stem = config.Kind;
                var id = stem;
                for (var n = 2; _state.Providers.Any(p => p.Id == id); n++) id = $"{stem}-{n}";
                config.Id = id;
            }
            var i = _state.Providers.FindIndex(p => p.Id == config.Id);
            if (i >= 0) _state.Providers[i] = config.Clone(); else _state.Providers.Add(config.Clone());
            _models.Remove(config.Id);
            Save();
        }
        Changed?.Invoke();
        return config;
    }

    public void Remove(string idOrName)
    {
        var c = GetConfig(idOrName);
        lock (_gate) { _state.Providers.RemoveAll(p => p.Id == c.Id); _models.Remove(c.Id); Save(); }
        Changed?.Invoke();
    }

    private readonly Dictionary<string, Task<IReadOnlyList<AiModel>>> _models = [];

    /// <summary>
    /// The models a configured provider offers, asked of its kind once and remembered until the provider is changed
    /// (pi runs <c>pi --list-models</c>, so the chat header and Settings share one answer). Empty when it is not set up.
    /// </summary>
    public async Task<IReadOnlyList<AiModel>> ModelsAsync(string idOrName)
    {
        if (Config(idOrName) is not { } config || Kind(config.Kind) is not { } kind) return [];
        // The harness's models are what is running and set up now; it keeps its own short cache.
        if (kind is HarnessProvider harness)
        {
            try { return await harness.ListModelsAsync(config); }
            catch (Exception ex) { Log.Warn("ai", $"Could not list the models of {config.Name}: {ex.Message}"); return []; }
        }
        Task<IReadOnlyList<AiModel>> task;
        lock (_gate)
            if (!_models.TryGetValue(config.Id, out task!))
                _models[config.Id] = task = kind.ListModelsAsync(config);
        try { return await task; }
        catch (Exception ex)
        {
            lock (_gate) if (_models.TryGetValue(config.Id, out var t) && t == task) _models.Remove(config.Id);
            Log.Warn("ai", $"Could not list the models of {config.Name}: {ex.Message}");
            return [];
        }
    }

    /// <summary>A model as people should read it: the harness names its models by where they run (<c>profile:…</c>), so those get their profile's name.</summary>
    public string ModelLabel(string? providerId, string model)
    {
        if (model.Length == 0 || providerId is null) return model;
        if (providerId == Media.MediaProvider.ProviderId) return _app.Media.Preset(model)?.Name ?? model;
        if (Config(providerId) is not { } c || !HarnessProvider.Runs(c.Kind)) return model;
        return Harness.Label(model);
    }

    // ---- IAiService ----

    public IReadOnlyList<AiProviderInfo> Providers =>
        Configs.Where(c => c.Enabled).Select(c => (c, k: Kind(c.Kind))).Where(x => x.k is not null)
            .Select(x => new AiProviderInfo(x.c.Id, x.c.Name, x.c.Kind, x.c.Model, x.c.Effort, x.k!.Capabilities)).ToList();

    public string? DefaultProviderId
    {
        get
        {
            var wanted = _app.Config.Settings.Ai.ActionsProvider;
            var list = Providers;
            return list.FirstOrDefault(p => p.Id == wanted)?.Id ?? list.FirstOrDefault()?.Id;
        }
    }

    /// <summary>The working folder for AI: the setting, else the wiki.</summary>
    public string DefaultFolder => _app.Config.Settings.Ai.ChatFolder is { Length: > 0 } f ? ExpandHome(f) : _app.Wiki.Root;

    /// <summary>
    /// More environment variables for a session a provider starts, added by plugins (a provider's own setting of the
    /// same variable wins). Each gets the provider and the model.
    /// </summary>
    public HookList<Func<AiProviderConfig, string?, IReadOnlyDictionary<string, string>?>> SessionEnvironment { get; } = new();

    /// <summary>Other machines whose chat models the avamux harness can talk to, added by plugins.</summary>
    public HookList<IRemoteChatServer> RemoteChats { get; } = new();

    /// <summary>Starts a conversation with a configured provider.</summary>
    public IAiSession Start(string providerId, string? model, string? effort, string? folder, string? systemPrompt = null,
        string? resume = null, bool fork = false, string? forkAt = null, bool noTools = false, bool ephemeral = false, string? stateDirectory = null,
        IReadOnlyList<AiHistoryMessage>? history = null, string? chatId = null)
    {
        var config = GetConfig(providerId);
        if (!config.Enabled) throw new InvalidOperationException($"{config.Name} is switched off (Settings → AI Chat).");
        var kind = Kind(config.Kind) ?? throw new InvalidOperationException($"{config.Name} is a '{config.Kind}' provider, and nothing provides that kind (was its plugin switched off?).");
        // Plugins may add variables a session needs (one that depends on the local server it talks to, say).
        foreach (var env in SessionEnvironment.Each(h => h(config, string.IsNullOrWhiteSpace(model) ? config.Model : model), "ai"))
            if (env is not null)
                foreach (var (k, v) in env) config.Env.TryAdd(k, v);
        return kind.StartSession(new AiSessionOptions
        {
            Provider = config, Model = string.IsNullOrWhiteSpace(model) ? config.Model : model, Effort = string.IsNullOrWhiteSpace(effort) ? config.Effort : effort,
            WorkingDirectory = folder ?? DefaultFolder, SystemPrompt = systemPrompt, Resume = resume, ForkOnResume = fork, ForkAt = forkAt,
            NoTools = noTools, Ephemeral = ephemeral, StateDirectory = stateDirectory, History = history ?? [], ChatId = chatId,
        });
    }

    /// <summary>A one-off run (an AI Action, `avamux ai run`) in progress or recently finished, for AI Workloads.</summary>
    public sealed class Run
    {
        public required string Id { get; init; }
        public required string Label { get; init; }
        public required string ProviderId { get; init; }
        public string? Model { get; init; }
        public DateTime Started { get; } = DateTime.Now;
        public DateTime? Finished { get; set; }
        public bool Ok { get; set; }
        public string? Error { get; set; }
        public StringBuilder Text { get; } = new();
        public StringBuilder Thinking { get; } = new();
        public string? Tool { get; set; }
        /// <summary>What it was asked.</summary>
        public string Prompt { get; init; } = "";
        /// <summary>The options it runs with ("Model: …", "Effort: …", one per line), once they are known.</summary>
        public string? Options { get; set; }
        public CancellationTokenSource Cts { get; init; } = new();
    }

    private readonly List<Run> _runs = [];
    private int _runSeq;

    /// <summary>Runs in progress, then the last few that finished (newest first).</summary>
    public IReadOnlyList<Run> Runs { get { lock (_runs) return _runs.OrderBy(r => r.Finished is not null).ThenByDescending(r => r.Started).ToList(); } }

    /// <summary>A run's options for AI Workloads, one "Name: value" per line, with what the provider fills in for the ones left out.</summary>
    private string RunOptions(string providerId, string? model, string? effort, string folder, AiRunRequest request)
    {
        var config = Config(providerId);
        var lines = new List<string>
        {
            "Provider: " + (config?.Name is { } name ? $"{name} ({providerId})" : providerId),
            "Model: " + (model ?? (config is { Model.Length: > 0 } ? config.Model + " (the provider's)" : "the provider's default")),
            "Effort: " + (effort ?? (config is { Effort.Length: > 0 } ? config.Effort + " (the provider's)" : "the provider's default")),
            "Tools: " + (request.AllowTools ? "allowed" : "off (text in, text out)"),
            "Folder: " + folder,
        };
        if (request.Attachments.Count > 0) lines.Add($"Attachments: {request.Attachments.Count}");
        if (request.SystemPrompt is { Length: > 0 } sp) lines.Add("System prompt: " + (sp.Length > 600 ? sp[..600] + "…" : sp).Replace("\n", "\n  "));
        return string.Join('\n', lines);
    }

    /// <summary>Stops a run in progress.</summary>
    public bool CancelRun(string id)
    {
        Run? run;
        lock (_runs) run = _runs.FirstOrDefault(r => r.Id == id && r.Finished is null);
        run?.Cts.Cancel();
        return run is not null;
    }

    public async Task<AiRunResult> RunAsync(AiRunRequest request, Action<AiEvent>? onEvent = null, CancellationToken ct = default)
    {
        var label = request.Label ?? (request.Prompt.Split('\n', 2)[0] is var first && first.Length > 60 ? first[..60] + "…" : first);
        var run = new Run { Id = "run-" + Interlocked.Increment(ref _runSeq), Label = label, ProviderId = request.ProviderId ?? DefaultProviderId ?? "", Model = request.Model, Prompt = request.Prompt, Cts = CancellationTokenSource.CreateLinkedTokenSource(ct) };
        lock (_runs) { _runs.Add(run); var done = _runs.Where(r => r.Finished is not null).OrderBy(r => r.Finished).ToList(); for (var i = 0; i < done.Count - 20; i++) _runs.Remove(done[i]); }
        try
        {
            var result = await RunCoreAsync(request, run, e =>
            {
                switch (e)
                {
                    case AiTextDelta d: lock (run.Text) run.Text.Append(d.Text); break;
                    case AiThinkingDelta t: lock (run.Thinking) run.Thinking.Append(t.Text); break;
                    case AiToolStarted ts: run.Tool = ts.Summary; break;
                    case AiToolFinished: run.Tool = null; break;
                }
                onEvent?.Invoke(e);
            }, run.Cts.Token);
            run.Ok = result.Ok;
            run.Error = run.Cts.IsCancellationRequested && !ct.IsCancellationRequested ? "Stopped from AI Workloads." : result.Error;
            return result;
        }
        catch (Exception ex) { run.Error = ex.Message; throw; }
        finally { run.Finished = DateTime.Now; }
    }

    private async Task<AiRunResult> RunCoreAsync(AiRunRequest request, Run? run, Action<AiEvent>? onEvent, CancellationToken ct)
    {
        var providerId = request.ProviderId ?? DefaultProviderId;
        if (providerId is null) return new AiRunResult { Ok = false, Error = "No AI provider is set up. Add one under Settings → AI Chat." };
        var actions = _app.Config.Settings.Ai;
        var usingDefault = request.ProviderId is null || request.ProviderId == actions.ActionsProvider;
        var model = request.Model ?? (usingDefault && actions.ActionsModel.Length > 0 ? actions.ActionsModel : null);
        var effort = request.Effort ?? (usingDefault && actions.ActionsEffort.Length > 0 ? actions.ActionsEffort : null);
        var folder = request.WorkingDirectory ?? DefaultFolder;
        var state = Path.Combine(Dir, "runs");
        Directory.CreateDirectory(state);
        if (run is not null) run.Options = RunOptions(providerId, model, effort, folder, request);
        IAiSession session;
        try { session = Start(providerId, model, effort, folder, request.SystemPrompt, noTools: !request.AllowTools, stateDirectory: state); }
        catch (Exception ex) { return new AiRunResult { Ok = false, Error = ex.Message, ProviderId = providerId }; }
        var text = new StringBuilder();
        string? error = null;
        var ok = false;
        session.Event += e =>
        {
            switch (e)
            {
                case AiTextDelta d: lock (text) text.Append(d.Text); break;
                case AiError err: error = error is null ? err.Message : error + "\n" + err.Message; break;
                case AiTurnFinished f: ok = f.Ok; break;
                // Nobody is there to answer in a one-off run.
                case AiPermissionRequest p: _ = session.AnswerAsync(p.Id, new AiAnswer { Decision = AiDecision.Deny, Reason = "Not available in this action; answer in AI Chat instead." }); break;
                case AiQuestionRequest q: _ = session.AnswerAsync(q.Id, new AiAnswer { Decision = AiDecision.Deny, Reason = "Nobody can answer here; make your best judgement." }); break;
            }
            onEvent?.Invoke(e);
        };
        await using (session)
        {
            try { await session.SendAsync(new AiUserMessage { Text = request.Prompt, Attachments = request.Attachments }, ct); }
            catch (Exception ex) { error ??= ex.Message; }
            string reply;
            lock (text) reply = text.ToString().Trim();
            return new AiRunResult
            {
                Ok = ok && error is null, Text = reply, Error = error, ProviderId = providerId, Model = model, Effort = effort,
                ProviderSessionId = session.ProviderSessionId, WorkingDirectory = folder,
            };
        }
    }

    public Task<IPluginWindow> ShowChatWindowAsync(string chatId, string title, PluginWindowOptions? options = null)
    {
        Chats.Get(chatId);
        return ChatHost?.ShowChatWindowAsync(chatId, title, options ?? new PluginWindowOptions()) ?? throw new InvalidOperationException("There is no window to show it in.");
    }

    public object CreateChatView(string chatId, bool overlay = false)
    {
        Chats.Get(chatId);
        return ChatHost?.CreateChatView(chatId, overlay) ?? throw new InvalidOperationException("There is no window to show it in.");
    }

    public Task<string> OpenChatAsync(AiChatRequest request) =>
        ChatHost?.OpenChatAsync(request) ?? Task.FromResult(Chats.Create(request).Id);

    // ---- helpers for providers ----

    public static string ExpandHome(string path) =>
        path == "~" ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        : path.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]) : path;

    /// <summary>A short description of a tool call: its name and the argument that says what it does.</summary>
    /// <summary>A Claude Code provider option: "true" gives its chats avamux's tools, through <c>avamux mcp serve</c>.</summary>
    public const string AvamuxToolsOption = "avamuxTools";

    /// <summary>How agents start avamux (for <c>avamux mcp serve</c>): this program, unless it is a test host.</summary>
    public static string AvamuxCommand { get; set; } =
        Environment.ProcessPath is { } exe && !Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && !Path.GetFileName(exe).StartsWith("testhost", StringComparison.OrdinalIgnoreCase) ? exe : "avamux";

    /// <summary>Claude Code's --mcp-config for avamux's tools, for the chat it runs in.</summary>
    public static string AvamuxMcpConfig(string? chatId)
    {
        var args = new JsonArray("mcp", "serve");
        if (chatId is { Length: > 0 }) { args.Add("--chat"); args.Add(chatId); }
        return new JsonObject
        {
            ["mcpServers"] = new JsonObject { ["avamux"] = new JsonObject { ["type"] = "stdio", ["command"] = AvamuxCommand, ["args"] = args } },
        }.ToJsonString();
    }

    public static string ToolSummary(string tool, JsonObject input)
    {
        foreach (var key in new[] { "file_path", "path", "command", "pattern", "url", "query", "description", "prompt", "notebook_path", "skill", "profile", "workload", "target", "text", "question", "title" })
            if (input[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0)
            {
                s = s.Replace('\n', ' ');
                return $"{tool} {(s.Length > 140 ? s[..140] + "…" : s)}";
            }
        return tool;
    }

    /// <summary>The message text, with a line naming each attached file the provider does not receive as a picture.</summary>
    public static string WithAttachmentNotes(AiUserMessage message, bool images)
    {
        var notes = message.Attachments.Where(a => !images || !a.IsImage).Select(a => $"[Attached file: {a.Path}]").ToList();
        return notes.Count == 0 ? message.Text : message.Text + "\n\n" + string.Join("\n", notes);
    }

    private string WritePiExtension()
    {
        var path = Path.Combine(Dir, "pi-avamux-extension.ts");
        try
        {
            using var stream = typeof(AiService).Assembly.GetManifestResourceStream("Avamux.Core.Ai.pi-extension.ts");
            if (stream is null) return path;
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd();
            if (!File.Exists(path) || File.ReadAllText(path) != text) File.WriteAllText(path, text);
        }
        catch (Exception ex) { Log.Warn("ai", "Could not write the pi extension: " + ex.Message); }
        return path;
    }

    public async ValueTask DisposeAsync() => await Chats.DisposeAsync();
}
