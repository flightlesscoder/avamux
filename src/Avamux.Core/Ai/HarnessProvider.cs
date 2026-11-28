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
/// the bar AI Chat shows when it is not running), <c>url:&lt;base&gt;|&lt;model&gt;</c> for any server, or a bare model
/// name on the provider's own <c>url</c> option.
/// </para>
/// </summary>
public sealed class HarnessProvider(AppServices app) : IAiProvider
{
    public const string KindId = "avamux";
    public const string DefaultUrl = "http://127.0.0.1:8080";
    public string Kind => KindId;
    public string DisplayName => "avamux";
    public string Description => "avamux runs the conversation itself, with a model server of yours (llama.cpp or any OpenAI-compatible API).";

    public AiCapabilities Capabilities { get; } = new()
    {
        Thinking = true, Images = true, Fork = true, EditReplies = true, History = true, ContextUsage = true,
        EffortLevels = ["off", "low", "medium", "high"],
    };

    private (DateTime At, IReadOnlyList<AiModel> Models)? _cache;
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
                if (!urls.Add(url) || LooksLikeNonChat(e.Info.Type) || LooksLikeNonChat(e.Info.Name)) continue;
                var model = e.Info.Model ?? "";
                models.Add(new AiModel($"url:{url}|{model}", $"{(model.Length > 0 ? model : e.Info.Name)} ({PortOf(url)})",
                    e.Info.Context is > 0 ? (int)Math.Min(e.Info.Context.Value, int.MaxValue) : null, Note: "running"));
            }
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
            models = [.. models.OrderBy(m => m.Note == "running" ? 0 : m.Note == "API" ? 2 : 1)];
            _cache = (DateTime.UtcNow, models);
            return models;
        }
        finally { _listing.Release(); }
    }

    /// <summary>Profiles that serve a chat model: llama.cpp, scripts, commands and APIs; not RPC servers, whisper or image servers.</summary>
    public static bool IsChatProfile(WorkloadProfile p) =>
        !p.Hidden && p.BaseUrl is not null && p.Kind is WorkloadProfile.LlamaCpp or WorkloadProfile.ScriptKind or WorkloadProfile.CommandKind or WorkloadProfile.Api
        && !LooksLikeNonChat(p.Binary) && !LooksLikeNonChat(p.ServerType) && !LooksLikeNonChat(p.Command);

    /// <summary>The name a profile's server answers with: its alias, else its model file's name; null when unknown (a script that says neither).</summary>
    public static string? ServedName(WorkloadProfile p) =>
        p.Alias.Length > 0 ? p.Alias : p.Model.Length > 0 ? Path.GetFileNameWithoutExtension(p.Model) : null;

    private static bool LooksLikeNonChat(string? s) =>
        s is { Length: > 0 } && (s.Contains("whisper", StringComparison.OrdinalIgnoreCase) || s.Contains("sd-server", StringComparison.OrdinalIgnoreCase)
            || s.Contains("rpc-server", StringComparison.OrdinalIgnoreCase) || s.Contains("kokoro", StringComparison.OrdinalIgnoreCase));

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
    public sealed record Target(string BaseUrl, string Model, WorkloadProfile? Profile, string Name);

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

    /// <summary>A model id as people read it: a profile's name, or the model and server of a <c>url:</c> id.</summary>
    public string Label(string model)
    {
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
        if (config.Kind != KindId) return null;
        try
        {
            var t = Resolve(config, model);
            if (t.Profile is { Kind: WorkloadProfile.Api }) return null;
            var uri = new Uri(t.BaseUrl);
            if (uri.Host is not ("127.0.0.1" or "localhost" or "::1" or "[::1]")) return null;
            return new LocalEndpoint(uri.Port, t.Profile?.Name, t.Profile is { } p ? ServedName(p) : null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UriFormatException) { return null; }
    }

    public IAiSession StartSession(AiSessionOptions options) => new HarnessSession(this, options);
}

/// <summary>One conversation of the avamux harness: the messages as they are sent, and the turn being written.</summary>
internal sealed class HarnessSession : IAiSession
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HarnessProvider _provider;
    private readonly AiSessionOptions _options;
    private readonly List<JsonObject> _messages = [];
    private readonly string _id = "avamux-" + Guid.NewGuid().ToString("N")[..12];
    private string? _model;
    private string? _effort;
    private CancellationTokenSource? _cts;
    private TaskCompletionSource? _turn;
    private bool _announced;
    private long? _window;
    private string? _windowFor;

    public HarnessSession(HarnessProvider provider, AiSessionOptions options)
    {
        _provider = provider;
        _options = options;
        _model = options.Model;
        _effort = options.Effort;
        foreach (var m in options.History) _messages.AddRange(FromHistory(m));
    }

    public string? ProviderSessionId => _id;
    public bool IsBusy => _turn is { Task.IsCompleted: false };
    public event Action<AiEvent>? Event;
    private void Emit(AiEvent e) { try { Event?.Invoke(e); } catch (Exception ex) { Log.Error("ai", "A chat event handler failed", ex); } }

    /// <summary>What avamux kept of a message, as the chat API wants it. Pictures still on disk go with user messages.</summary>
    internal static IEnumerable<JsonObject> FromHistory(AiHistoryMessage m)
    {
        if (m.Role == "user")
        {
            yield return UserMessage(m.Text, m.Attachments.Where(a => File.Exists(a.Path)).ToList());
            yield break;
        }
        yield return new JsonObject { ["role"] = "assistant", ["content"] = m.Text };
    }

    internal static JsonObject UserMessage(string text, IReadOnlyList<AiAttachment> attachments)
    {
        var images = attachments.Where(a => a.IsImage).ToList();
        var notes = attachments.Where(a => !a.IsImage).Select(a => $"[Attached file: {a.Path}]").ToList();
        if (notes.Count > 0) text = text + "\n\n" + string.Join("\n", notes);
        if (images.Count == 0) return new JsonObject { ["role"] = "user", ["content"] = text };
        var parts = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } };
        foreach (var img in images)
            parts.Add(new JsonObject
            {
                ["type"] = "image_url",
                ["image_url"] = new JsonObject { ["url"] = $"data:{img.MimeType};base64,{Convert.ToBase64String(File.ReadAllBytes(img.Path))}" },
            });
        return new JsonObject { ["role"] = "user", ["content"] = parts };
    }

    public async Task SendAsync(AiUserMessage message, CancellationToken ct = default)
    {
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _turn = turn;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _cts = cts;
        // Branching needs nothing from the server, so every message can be sent again differently.
        Emit(new AiTurnStarted(""));
        var user = UserMessage(message.Text, message.Attachments);
        try
        {
            var target = _provider.Resolve(_options.Provider, _model);
            if (!_announced) { _announced = true; Emit(new AiSessionStarted(_id, _model)); }
            _messages.Add(user);
            var reply = await StreamAsync(target, cts.Token);
            _messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = reply.Text });
            Emit(new AiTurnFinished(true, reply.FinishReason ?? "stop"));
        }
        catch (Exception ex)
        {
            // What was not answered is not part of the conversation: the next message starts from before it.
            _messages.Remove(user);
            var stopped = ex is OperationCanceledException && cts.IsCancellationRequested;
            Emit(new AiError(stopped ? "Stopped." : ex.Message));
            Emit(new AiTurnFinished(false, stopped ? "stopped" : "failed"));
        }
        finally { _cts = null; turn.TrySetResult(); }
    }

    private sealed record Reply(string Text, string? FinishReason);

    private JsonObject Body(HarnessProvider.Target target)
    {
        var messages = new JsonArray();
        if (!string.IsNullOrWhiteSpace(_options.SystemPrompt)) messages.Add(new JsonObject { ["role"] = "system", ["content"] = _options.SystemPrompt });
        foreach (var m in _messages) messages.Add(m.DeepClone());
        var body = new JsonObject { ["messages"] = messages, ["stream"] = true, ["stream_options"] = new JsonObject { ["include_usage"] = true } };
        if (target.Model.Length > 0) body["model"] = target.Model;
        if (IsLlamaCpp(target))
        {
            // Keep what the server already computed for the unchanged start of the conversation.
            body["cache_prompt"] = true;
            if (_effort == "off") body["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false };
        }
        if (_effort is "low" or "medium" or "high") body["reasoning_effort"] = _effort;
        return body;
    }

    /// <summary>A local llama.cpp server takes fields of its own that hosted APIs would refuse.</summary>
    private static bool IsLlamaCpp(HarnessProvider.Target t) =>
        t.Profile is { Kind: WorkloadProfile.LlamaCpp or WorkloadProfile.ScriptKind }
        || t.Profile is null && Uri.TryCreate(t.BaseUrl, UriKind.Absolute, out var u) && u.Host is "127.0.0.1" or "localhost";

    private async Task<Reply> StreamAsync(HarnessProvider.Target target, CancellationToken ct)
    {
        // A local server answers with whatever it has loaded, whatever the request names: make sure it is this profile's model.
        if (target.Profile is { Kind: not WorkloadProfile.Api } profile)
        {
            var props = await ServerProbe.GetJsonAsync(target.BaseUrl + "/props", ct);
            var serving = props?["_status"] is null ? props?["model_alias"]?.ToString() is { Length: > 0 } a ? a : props?["model_path"]?.ToString() : null;
            if (serving is { Length: > 0 } && HarnessProvider.ServedName(profile) is { } wanted && !LocalEndpoint.Serves(serving, wanted))
                throw new InvalidOperationException($"{profile.Name} is not running: {target.BaseUrl} is serving {Path.GetFileName(serving)}. Start {profile.Name} from the bar above the message box (it stops what is there), or choose that model.");
        }
        await LearnWindowAsync(target, ct);
        using var request = new HttpRequestMessage(HttpMethod.Post, target.BaseUrl + "/v1/chat/completions")
        {
            Content = new StringContent(Body(target).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        var keyEnv = target.Profile?.ApiKeyEnv is { Length: > 0 } pe ? pe : _options.Provider.Option("apiKeyEnv");
        var key = keyEnv.Length > 0 ? _options.Provider.Env.GetValueOrDefault(keyEnv) ?? Environment.GetEnvironmentVariable(keyEnv) : null;
        if (!string.IsNullOrEmpty(key)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        HttpResponseMessage response;
        try { response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(target.Profile is { } p && p.Kind != WorkloadProfile.Api
                ? $"{p.Name} is not running (nothing answers on {target.BaseUrl}). Start it from the bar above the message box, or from AI Workloads."
                : $"Nothing answers on {target.BaseUrl}: {ex.Message}");
        }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var text = await response.Content.ReadAsStringAsync(ct);
                string? message = null;
                try { message = JsonNode.Parse(text)?["error"]?["message"]?.ToString(); } catch { /* not JSON */ }
                if (response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable && message is null) message = "The server is still loading its model. Try again in a moment.";
                throw new InvalidOperationException($"{target.Name}: {message ?? $"HTTP {(int)response.StatusCode} {Short(text)}"}");
            }
            var reply = new StringBuilder();
            string? finish = null;
            var thinking = false;
            using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var data = line[5..].Trim();
                if (data == "[DONE]") break;
                JsonObject? chunk;
                try { chunk = JsonNode.Parse(data) as JsonObject; }
                catch (System.Text.Json.JsonException) { continue; }
                if (chunk is null) continue;
                if (chunk["error"] is JsonObject err) throw new InvalidOperationException($"{target.Name}: {err["message"]}");
                if (chunk["choices"] is JsonArray { Count: > 0 } choices && choices[0] is JsonObject choice)
                {
                    var delta = choice["delta"] as JsonObject;
                    if ((delta?["reasoning_content"] ?? delta?["reasoning"])?.ToString() is { Length: > 0 } r)
                    {
                        if (!thinking) { thinking = true; Emit(new AiThinkingStarted()); }
                        Emit(new AiThinkingDelta(r));
                    }
                    if (delta?["content"]?.ToString() is { Length: > 0 } t)
                    {
                        reply.Append(t);
                        Emit(new AiTextDelta(t));
                    }
                    if (choice["finish_reason"]?.ToString() is { Length: > 0 } f) finish = f;
                }
                if (chunk["usage"] is JsonObject usage)
                {
                    var input = ServerProbe.Long(usage["prompt_tokens"]);
                    var output = ServerProbe.Long(usage["completion_tokens"]);
                    Emit(new AiUsage(input + output ?? input, _window, input, output, null));
                }
            }
            if (finish == "length") Emit(new AiStatus("The reply was cut off: it reached the server's token limit."));
            return new Reply(reply.ToString(), finish);
        }
    }

    /// <summary>How big the context window is: the profile says, or a llama.cpp server's /props does.</summary>
    private async Task LearnWindowAsync(HarnessProvider.Target target, CancellationToken ct)
    {
        if (_windowFor == target.BaseUrl) return;
        _windowFor = target.BaseUrl;
        _window = target.Profile is { Context: > 0 } p ? p.Context : null;
        if (_window is null && IsLlamaCpp(target))
        {
            var props = await ServerProbe.GetJsonAsync(target.BaseUrl + "/props", ct);
            _window = ServerProbe.Long(props?["default_generation_settings"]?["n_ctx"]) ?? ServerProbe.Long(props?["n_ctx"]);
        }
    }

    private static string Short(string s) => s.Length > 300 ? s[..300] + "…" : s;

    public Task AbortAsync() { try { _cts?.Cancel(); } catch (ObjectDisposedException) { } return Task.CompletedTask; }
    public Task SetModelAsync(string model) { _model = model; _windowFor = null; return Task.CompletedTask; }
    public Task SetEffortAsync(string effort) { _effort = effort; return Task.CompletedTask; }
    public Task AnswerAsync(string requestId, AiAnswer answer) => Task.CompletedTask;
    public ValueTask DisposeAsync() { _ = AbortAsync(); return ValueTask.CompletedTask; }
}
