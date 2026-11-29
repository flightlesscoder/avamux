using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Avamux.Core.Logging;
using Avamux.Core.Workloads;
using Avamux.Plugins;

namespace Avamux.Core.Ai;

/// <summary>
/// avamux as the harness: it holds the conversation itself and talks to a model server directly, over the
/// OpenAI-compatible chat API that llama.cpp, Ollama, LM Studio, vLLM and hosted APIs share. Because avamux owns the
/// conversation, every turn is given all of it as it is now: edited replies, branches and retries need nothing from
/// the server, and an unchanged prefix keeps llama-server's prompt cache warm.
/// <para>
/// Models are named by where they run: <c>profile:&lt;id&gt;</c> for an AI Workloads profile (its server, started from
/// the bar AI Chat shows when it is not running), <c>url:&lt;base&gt;|&lt;model&gt;</c> for any server,
/// <c>remote:&lt;machine&gt;|&lt;model&gt;</c> for another machine's (see <see cref="IRemoteChatServer"/>), or a bare model
/// name on the provider's own <c>url</c> option.
/// </para>
/// </summary>
public sealed class HarnessProvider(AppServices app) : IAiProvider
{
    public const string KindId = "avamux";
    public const string DefaultUrl = "http://127.0.0.1:8080";

    /// <summary>Whether chats of a provider kind run on the harness: its own, and Help chats.</summary>
    public static bool Runs(string kind) => kind is KindId or HelpProvider.KindId;
    public string Kind => KindId;
    public string DisplayName => "avamux";
    public string Description => "avamux runs the conversation itself, with a model server of yours (llama.cpp or any OpenAI-compatible API).";

    public AiCapabilities Capabilities { get; } = new()
    {
        Thinking = true, Images = true, Fork = true, EditReplies = true, History = true, ContextUsage = true, Questions = true,
        EffortLevels = ["off", "low", "medium", "high"],
    };

    private (DateTime At, IReadOnlyList<AiModel> Models)? _cache;
    /// <summary>What other machines serve, asked again after a minute (they keep queues of their own; asking is not free).</summary>
    private readonly Dictionary<string, (DateTime At, IReadOnlyList<RemoteChatModel> Models)> _remote = [];
    private readonly SemaphoreSlim _listing = new(1, 1);

    /// <summary>
    /// The chat models avamux can reach: AI Workloads profiles (running or not), other servers that are running, and
    /// what the provider's <c>endpoints</c> option lists. Asked again after a few seconds, since servers come and go.
    /// </summary>
    public async Task<IReadOnlyList<AiModel>> ListModelsAsync(AiProviderConfig config, CancellationToken ct = default)
    {
        await _listing.WaitAsync(ct);
        try
        {
            if (_cache is { } c && DateTime.UtcNow - c.At < TimeSpan.FromSeconds(5) && config.Option("endpoints").Length == 0) return c.Models;
            var models = new List<AiModel>();
            var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            WorkloadOverview? overview = null;
            try { overview = await app.Workloads.RecentAsync(TimeSpan.FromSeconds(10), ct); }
            catch (Exception ex) { Log.Warn("ai", "The avamux provider could not list workloads: " + ex.Message); }
            var running = overview?.Items.Where(e => e.Info.Kind == WorkloadKind.Server && e.Info.Endpoint is not null && e.Info.State is WorkloadState.Running or WorkloadState.Busy)
                .ToList() ?? [];

            foreach (var p in app.Workloads.Profiles.Where(IsChatProfile).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
            {
                var url = p.BaseUrl!;
                // Several profiles can share a port (start scripts often do): only the one whose model is loaded there is running.
                var up = running.FirstOrDefault(e => e.Info.ProfileId == p.Id)
                    ?? running.FirstOrDefault(e => SameServer(e.Info.Endpoint!, url) && (p.Kind == WorkloadProfile.Api || ServedName(p) is { } served && LocalEndpoint.Serves(e.Info.Model, served)
                        || e.Info.Model is null && app.Workloads.Profiles.Count(o => IsChatProfile(o) && o.BaseUrl is { } ou && SameServer(ou, url)) == 1));
                urls.Add(url.TrimEnd('/'));
                var ctx = p.Context > 0 ? p.Context : up?.Info.Context;
                models.Add(new AiModel("profile:" + p.Id, p.Name, ctx is > 0 ? (int)Math.Min(ctx.Value, int.MaxValue) : null,
                    Note: up is not null ? "running" : p.Kind == WorkloadProfile.Api ? "API" : "not running"));
            }
            foreach (var e in running)
            {
                var url = Trim(e.Info.Endpoint!);
                // Not what a profile that serves something else (images, transcription) runs, nor something that looks like it.
                if (!urls.Add(url) || app.Workloads.Profiles.Any(o => o.BaseUrl is { } ou && SameServer(ou, url) && !WorkloadCapabilities.Serves(o, WorkloadCapabilities.Chat))
                    || !WorkloadCapabilities.Serves(new WorkloadProfile { ServerType = e.Info.Type ?? "", Name = e.Info.Name }, WorkloadCapabilities.Chat)) continue;
                var model = e.Info.Model ?? "";
                models.Add(new AiModel($"url:{url}|{model}", $"{(model.Length > 0 ? model : e.Info.Name)} ({PortOf(url)})",
                    e.Info.Context is > 0 ? (int)Math.Min(e.Info.Context.Value, int.MaxValue) : null, Note: "running"));
            }
            foreach (var server in app.Ai.RemoteChats.Items)
                foreach (var m in await RemoteModelsAsync(server, ct))
                    models.Add(new AiModel($"remote:{server.Id}|{m.Id}", $"{m.Name} ({server.Name})", m.Context, Images: m.Images,
                        Note: m.Heavy ? $"{server.Name}, takes the whole machine" : server.Name));
            foreach (var endpoint in config.Option("endpoints").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var url = Trim(endpoint);
                var list = await ServerProbe.GetJsonAsync(url + "/v1/models", ct);
                if (list?["data"] is not JsonArray data) continue;
                foreach (var m in data.OfType<JsonObject>())
                    if (m["id"]?.ToString() is { Length: > 0 } id && urls.Add(url + "|" + id))
                        models.Add(new AiModel($"url:{url}|{id}", $"{id} ({new Uri(url).Host})"));
            }
            // Running servers first: with no model chosen, a chat uses the first one (see Resolve), as the list shows.
            models = [.. models.OrderBy(m => m.Note == "running" ? 0 : m.Note == "API" ? 3 : m.Id.StartsWith("remote:", StringComparison.Ordinal) ? 2 : 1)];
            _cache = (DateTime.UtcNow, models);
            return models;
        }
        finally { _listing.Release(); }
    }

    /// <summary>What another machine serves (from the last minute); nothing when it does not answer.</summary>
    private async Task<IReadOnlyList<RemoteChatModel>> RemoteModelsAsync(IRemoteChatServer server, CancellationToken ct)
    {
        lock (_remote)
            if (_remote.TryGetValue(server.Id, out var known) && DateTime.UtcNow - known.At < TimeSpan.FromMinutes(1)) return known.Models;
        IReadOnlyList<RemoteChatModel> models;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            models = await server.ListAsync(cts.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warn("ai", $"{server.Name} did not say what chat models it has: {ex.Message}");
            models = [];
        }
        lock (_remote) _remote[server.Id] = (DateTime.UtcNow, models);
        return models;
    }

    /// <summary>Profiles that serve a chat model: llama.cpp, scripts, commands and APIs; not RPC servers, whisper or image servers.</summary>
    public static bool IsChatProfile(WorkloadProfile p) =>
        !p.Hidden && p.BaseUrl is not null && p.Kind is WorkloadProfile.LlamaCpp or WorkloadProfile.ScriptKind or WorkloadProfile.CommandKind or WorkloadProfile.Api
        && WorkloadCapabilities.Serves(p, WorkloadCapabilities.Chat);

    /// <summary>The name a profile's server answers with: its alias, else its model file's name; null when unknown (a script that says neither).</summary>
    public static string? ServedName(WorkloadProfile p) =>
        p.Alias.Length > 0 ? p.Alias : p.Model.Length > 0 ? Path.GetFileNameWithoutExtension(p.Model) : null;

    private static string Trim(string url)
    {
        url = url.Trim().TrimEnd('/');
        return url.EndsWith("/v1", StringComparison.Ordinal) ? url[..^3] : url;
    }

    private static bool SameServer(string a, string b)
    {
        try
        {
            Uri ua = new(Trim(a)), ub = new(Trim(b));
            static string Host(Uri u) => u.Host is "localhost" or "0.0.0.0" or "::1" ? "127.0.0.1" : u.Host;
            return ua.Port == ub.Port && Host(ua) == Host(ub);
        }
        catch (UriFormatException) { return false; }
    }

    private static string PortOf(string url) { try { return ":" + new Uri(url).Port; } catch (UriFormatException) { return url; } }

    /// <summary>Where a model id points: the server's base URL, the model name to send, and the profile it comes from.</summary>
    /// <param name="Remote">Another machine's server, which sends the requests itself; <paramref name="RemoteModel"/> is what it says of the model.</param>
    public sealed record Target(string BaseUrl, string Model, WorkloadProfile? Profile, string Name, IRemoteChatServer? Remote = null, RemoteChatModel? RemoteModel = null);

    public Target Resolve(AiProviderConfig config, string? model)
    {
        model = string.IsNullOrWhiteSpace(model) ? config.Model : model.Trim();
        // No model chosen and no server of the provider's own: the first in the list (a running one when there is one).
        if (model.Length == 0 && config.Option("url").Length == 0 && _cache?.Models is { Count: > 0 } known) model = known[0].Id;
        if (model.StartsWith("profile:", StringComparison.Ordinal))
        {
            var p = app.Workloads.Profile(model["profile:".Length..]) ?? throw new InvalidOperationException($"There is no AI Workloads profile '{model["profile:".Length..]}' any more. Choose another model.");
            var url = p.BaseUrl ?? throw new InvalidOperationException($"{p.Name} is not a server avamux can talk to.");
            // A hosted API is told the model by name; a local server answers with whatever it has loaded.
            var name = p.Kind == WorkloadProfile.Api ? p.Model : p.EffectiveAlias;
            return new Target(Trim(url), name, p, p.Name);
        }
        if (model.StartsWith("remote:", StringComparison.Ordinal))
        {
            var (machine, name) = SplitRemote(model);
            var server = app.Ai.RemoteChats.Items.FirstOrDefault(r => r.Id == machine)
                ?? throw new InvalidOperationException($"avamux cannot reach '{machine}' any more (was the plugin that adds it switched off?). Choose another model.");
            RemoteChatModel? said;
            lock (_remote) said = _remote.TryGetValue(server.Id, out var r) ? r.Models.FirstOrDefault(m => m.Id == name) : null;
            return new Target(server.BaseUrl.TrimEnd('/'), name, null, $"{said?.Name ?? name} on {server.Name}", server, said ?? new RemoteChatModel(name, name));
        }
        if (model.StartsWith("url:", StringComparison.Ordinal))
        {
            var rest = model["url:".Length..];
            var bar = rest.IndexOf('|');
            var url = Trim(bar < 0 ? rest : rest[..bar]);
            var name = bar < 0 ? "" : rest[(bar + 1)..];
            return new Target(url, name, null, name.Length > 0 ? name : url);
        }
        var baseUrl = Trim(config.Option("url", DefaultUrl));
        return new Target(baseUrl, model, null, model.Length > 0 ? model : baseUrl);
    }

    private static (string Machine, string Model) SplitRemote(string id)
    {
        var rest = id["remote:".Length..];
        var bar = rest.IndexOf('|');
        return bar < 0 ? (rest, "") : (rest[..bar], rest[(bar + 1)..]);
    }

    /// <summary>As <see cref="Resolve"/>, asking another machine what it has first when that is not known yet (avamux just started).</summary>
    public async Task<Target> ResolveAsync(AiProviderConfig config, string? model, CancellationToken ct = default)
    {
        var t = Resolve(config, model);
        if (t.Remote is not { } server) return t;
        bool known;
        lock (_remote) known = _remote.ContainsKey(server.Id);
        if (!known) await RemoteModelsAsync(server, ct);
        return known ? t : Resolve(config, model);
    }

    /// <summary>A model id as people read it: a profile's name, the model and server of a <c>url:</c> id, or the model and machine of a <c>remote:</c> one.</summary>
    public string Label(string model)
    {
        if (model.StartsWith("remote:", StringComparison.Ordinal))
        {
            var (machine, name) = SplitRemote(model);
            var server = app.Ai.RemoteChats.Items.FirstOrDefault(r => r.Id == machine);
            RemoteChatModel? known;
            lock (_remote) known = _remote.TryGetValue(machine, out var r) ? r.Models.FirstOrDefault(m => m.Id == name) : null;
            return $"{known?.Name ?? name} ({server?.Name ?? machine})";
        }
        if (model.StartsWith("profile:", StringComparison.Ordinal))
            return app.Workloads.Profile(model["profile:".Length..])?.Name ?? model["profile:".Length..];
        if (model.StartsWith("url:", StringComparison.Ordinal))
        {
            var rest = model["url:".Length..];
            var bar = rest.IndexOf('|');
            var url = bar < 0 ? rest : rest[..bar];
            var name = bar < 0 ? "" : rest[(bar + 1)..];
            var where = Uri.TryCreate(url, UriKind.Absolute, out var u) ? (u.Host is "127.0.0.1" or "localhost" ? ":" + u.Port : u.Host + ":" + u.Port) : url;
            return name.Length > 0 ? $"{name} ({where})" : where;
        }
        return model;
    }

    /// <summary>For the bar AI Chat shows when a chat's server is not answering: the local port a model id needs.</summary>
    public LocalEndpoint? EndpointOf(AiProviderConfig config, string? model)
    {
        if (!Runs(config.Kind)) return null;
        try
        {
            var t = Resolve(config, model);
            if (t.Profile is { Kind: WorkloadProfile.Api } || t.Remote is not null) return null;
            var uri = new Uri(t.BaseUrl);
            if (uri.Host is not ("127.0.0.1" or "localhost" or "::1" or "[::1]")) return null;
            return new LocalEndpoint(uri.Port, t.Profile?.Name, t.Profile is { } p ? ServedName(p) : null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UriFormatException) { return null; }
    }

    internal AppServices App => app;

    public IAiSession StartSession(AiSessionOptions options) => new HarnessSession(this, options);
}
