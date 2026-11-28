using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Avamux.Core.Logging;
using Avamux.Core.Workloads;
using Avamux.Plugins;

namespace Avamux.Core.Ai;

/// <summary>
/// One conversation of the avamux harness: the messages as they are sent, and the turn being written. A turn is a
/// loop: the model answers, and while it asks for tools, they run (after asking the user where their risk says to) and
/// their results go back to it.
/// </summary>
internal sealed class HarnessSession : IAiSession
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    /// <summary>Steps (model answers) in one turn before the harness stops it, so a model in a loop cannot run forever.</summary>
    internal const int MaxSteps = 100;
    /// <summary>The most of a tool's output a model is given (tools trim their own output first, as pi's do).</summary>
    internal const int OutputLimit = 60 * 1024;

    private readonly HarnessProvider _provider;
    private readonly AiSessionOptions _options;
    private readonly List<JsonObject> _messages = [];
    private readonly string _id = "avamux-" + Guid.NewGuid().ToString("N")[..12];
    private readonly Dictionary<string, (TaskCompletionSource<AiAnswer> Answer, string Tool)> _asks = [];
    private readonly HashSet<string> _allowed = [];
    private string? _model;
    private string? _effort;
    private CancellationTokenSource? _cts;
    private TaskCompletionSource? _turn;
    private bool _announced;
    private long? _window;
    private string? _windowFor;
    private (string Key, string Prompt)? _system;
    private (List<HarnessPrompt.ContextFile> Context, List<HarnessPrompt.Skill> Skills)? _project;

    public HarnessSession(HarnessProvider provider, AiSessionOptions options)
    {
        _provider = provider;
        _options = options;
        _model = options.Model;
        _effort = options.Effort;
        foreach (var m in Answered(options.History)) _messages.AddRange(FromHistory(m));
    }

    public string? ProviderSessionId => _id;
    public bool IsBusy => _turn is { Task.IsCompleted: false };
    public event Action<AiEvent>? Event;
    private void Emit(AiEvent e) { try { Event?.Invoke(e); } catch (Exception ex) { Log.Error("ai", "A chat event handler failed", ex); } }

    // ---- the conversation as the chat API wants it ----

    /// <summary>
    /// What avamux kept of a message. Pictures still on disk go with user messages. A reply that used tools becomes the
    /// calls, their results, then its text. A reply that failed before saying or doing anything is left out, with the
    /// message it answered (as the session itself leaves them out).
    /// </summary>
    internal static IEnumerable<JsonObject> FromHistory(AiHistoryMessage m)
    {
        if (m.Role == "user")
        {
            yield return UserMessage(m.Text, m.Attachments.Where(a => File.Exists(a.Path)).ToList());
            yield break;
        }
        if (m.Tools.Count > 0)
        {
            var calls = new JsonArray();
            for (var i = 0; i < m.Tools.Count; i++)
                calls.Add(Call(ToolId(m.Tools[i].Id, i), m.Tools[i].Name, m.Tools[i].InputJson ?? "{}"));
            yield return new JsonObject { ["role"] = "assistant", ["content"] = "", ["tool_calls"] = calls };
            for (var i = 0; i < m.Tools.Count; i++)
                yield return new JsonObject { ["role"] = "tool", ["tool_call_id"] = ToolId(m.Tools[i].Id, i), ["content"] = m.Tools[i].Output ?? "" };
            if (m.Text.Length == 0) yield break;
        }
        yield return new JsonObject { ["role"] = "assistant", ["content"] = m.Text };
    }

    /// <summary>Drops each user message whose reply failed before it said or did anything (and that reply).</summary>
    internal static IEnumerable<AiHistoryMessage> Answered(IReadOnlyList<AiHistoryMessage> history)
    {
        for (var i = 0; i < history.Count; i++)
        {
            if (history[i].Role == "user" && i + 1 < history.Count && history[i + 1] is { Role: "assistant", Incomplete: true }) { i++; continue; }
            if (history[i] is { Role: "assistant", Incomplete: true }) continue;
            yield return history[i];
        }
    }

    private static string ToolId(string id, int i) => id.Length > 0 ? id : $"call_{i}";

    private static JsonObject Call(string id, string name, string arguments) =>
        new() { ["id"] = id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = name, ["arguments"] = arguments } };

    internal static JsonObject UserMessage(string text, IReadOnlyList<AiAttachment> attachments)
    {
        var images = attachments.Where(a => a.IsImage).ToList();
        var notes = attachments.Where(a => !a.IsImage).Select(a => $"[Attached file: {a.Path}]").ToList();
        if (notes.Count > 0) text = text + "\n\n" + string.Join("\n", notes);
        if (images.Count == 0) return new JsonObject { ["role"] = "user", ["content"] = text };
        var parts = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } };
        foreach (var img in images) parts.Add(ImagePart(img));
        return new JsonObject { ["role"] = "user", ["content"] = parts };
    }

    private static JsonObject ImagePart(AiAttachment img) => new()
    {
        ["type"] = "image_url",
        ["image_url"] = new JsonObject { ["url"] = $"data:{img.MimeType};base64,{Convert.ToBase64String(File.ReadAllBytes(img.Path))}" },
    };

    // ---- tools and the system prompt ----

    private IReadOnlyList<AiOfferedTool> ToolsNow()
    {
        if (_options.NoTools || _provider.App.Ai.ToolHost is not { } host) return [];
        try { return host.ToolsFor(new AiToolScope(_options.Provider.Id, _options.ChatId, _options.WorkingDirectory)); }
        catch (Exception ex) { Log.Warn("ai", "The tool host failed to list tools: " + ex.Message); return []; }
    }

    /// <summary>The system prompt, built again only when the tools change, so the prompt cache keeps its prefix.</summary>
    private string SystemFor(IReadOnlyList<AiOfferedTool> tools)
    {
        var key = string.Join(",", tools.Select(t => t.Tool.Name));
        if (_system is { } s && s.Key == key) return s.Prompt;
        if (tools.Count > 0)
            _project ??= (HarnessPrompt.ContextFiles(_options.WorkingDirectory, HarnessPrompt.GlobalContextFiles(_provider.App.Ai.Dir)), HarnessPrompt.Skills(_options.WorkingDirectory));
        var prompt = HarnessPrompt.Build(tools, _options.WorkingDirectory, _options.SystemPrompt, _project?.Context ?? [], _project?.Skills ?? []);
        _system = (key, prompt);
        return prompt;
    }

    // ---- a turn ----

    public async Task SendAsync(AiUserMessage message, CancellationToken ct = default)
    {
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _turn = turn;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _cts = cts;
        // Branching needs nothing from the server, so every message can be sent again differently.
        Emit(new AiTurnStarted(""));
        var start = _messages.Count;
        var produced = false; // said something or ran a tool: the turn then stays in the conversation, even stopped
        var partial = new StringBuilder();
        try
        {
            var target = _provider.Resolve(_options.Provider, _model);
            if (!_announced) { _announced = true; Emit(new AiSessionStarted(_id, _model)); }
            _messages.Add(UserMessage(message.Text, message.Attachments));
            for (var step = 0; ; step++)
            {
                if (step >= MaxSteps) { Emit(new AiStatus($"Stopped after {MaxSteps} steps.")); break; }
                var tools = ToolsNow();
                partial.Clear();
                var reply = await StreamAsync(target, tools, SystemFor(tools), partial, cts.Token);
                if (reply.Text.Length > 0 || reply.Calls.Count > 0) produced = true;
                var assistant = new JsonObject { ["role"] = "assistant", ["content"] = reply.Text };
                if (reply.Calls.Count > 0) assistant["tool_calls"] = new JsonArray(reply.Calls.Select(c => (JsonNode)Call(c.Id, c.Name, c.Arguments)).ToArray());
                _messages.Add(assistant);
                partial.Clear();
                if (reply.Calls.Count == 0) { Emit(new AiTurnFinished(true, reply.FinishReason ?? "stop")); return; }
                var pictures = new List<AiAttachment>();
                foreach (var call in reply.Calls)
                {
                    var (text, files) = await RunToolAsync(call, tools, cts.Token);
                    _messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = call.Id, ["content"] = text });
                    pictures.AddRange(files.Where(f => f.IsImage && File.Exists(f.Path)));
                }
                // A tool message carries text only: pictures a tool returned follow as a message of their own.
                if (pictures.Count > 0)
                {
                    var parts = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "[Pictures the tools returned]" } };
                    foreach (var p in pictures) parts.Add(ImagePart(p));
                    _messages.Add(new JsonObject { ["role"] = "user", ["content"] = parts });
                }
            }
            Emit(new AiTurnFinished(true, "max_steps"));
        }
        catch (Exception ex)
        {
            var stopped = ex is OperationCanceledException && cts.IsCancellationRequested;
            if (!produced && partial.Length == 0)
                // What was not answered at all is not part of the conversation: the next message starts from before it.
                _messages.RemoveRange(start, _messages.Count - start);
            else
            {
                // Keep what happened: the calls that ran with their results, and what it had written.
                if (_messages.Count > start && _messages[^1]["tool_calls"] is JsonArray calls)
                {
                    var answered = _messages.Skip(start).Where(m => m["role"]?.ToString() == "tool").Select(m => m["tool_call_id"]?.ToString()).ToHashSet();
                    foreach (var c in calls.OfType<JsonObject>().Where(c => !answered.Contains(c["id"]?.ToString())))
                        _messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = c["id"]?.ToString(), ["content"] = "Not run: the user stopped the reply." });
                }
                if (partial.Length > 0) _messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = partial.ToString() });
            }
            Emit(new AiError(stopped ? "Stopped." : ex.Message));
            Emit(new AiTurnFinished(false, stopped ? "stopped" : "failed"));
        }
        finally
        {
            CloseAsks();
            _cts = null;
            turn.TrySetResult();
        }
    }

    private sealed record ToolCallRequest(string Id, string Name, string Arguments);
    private sealed record Reply(string Text, List<ToolCallRequest> Calls, string? FinishReason);

    private async Task<(string Text, IReadOnlyList<AiAttachment> Files)> RunToolAsync(ToolCallRequest call, IReadOnlyList<AiOfferedTool> tools, CancellationToken ct)
    {
        JsonObject input;
        try { input = (call.Arguments.Trim().Length == 0 ? new JsonObject() : JsonNode.Parse(call.Arguments) as JsonObject) ?? new JsonObject(); }
        catch (System.Text.Json.JsonException) { input = new JsonObject(); }
        Emit(new AiToolStarted(call.Id, call.Name, AiService.ToolSummary(call.Name, input), call.Arguments));
        (string, IReadOnlyList<AiAttachment>) Done(string text, bool error, IReadOnlyList<AiAttachment>? files = null)
        {
            if (text.Length > OutputLimit) text = text[..OutputLimit] + "\n[Output cut off here.]";
            Emit(new AiToolFinished(call.Id, text, error));
            return (text, files ?? []);
        }
        if (tools.FirstOrDefault(t => t.Tool.Name == call.Name) is not { } offered)
            return Done($"There is no tool '{call.Name}'. Use only the tools you were given.", true);
        if (call.Arguments.Trim().Length > 0 && input.Count == 0 && call.Arguments.Trim() != "{}")
            return Done($"The arguments for {call.Name} were not valid JSON: {call.Arguments}", true);
        if (await PermitAsync(call, offered, input, ct) is { } refusal) return Done(refusal, true);
        try
        {
            var result = await offered.Tool.Run(new AiToolCall
            {
                Input = input, WorkingDirectory = _options.WorkingDirectory, ChatId = _options.ChatId, StateDirectory = _options.StateDirectory,
                Cancel = ct, Progress = line => Emit(new AiStatus($"{call.Name}: {line}")),
            });
            return Done(result.Text, result.IsError, result.Files);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { Done("Stopped.", true); throw; }
        catch (Exception ex) { return Done($"{call.Name} failed: {ex.Message}", true); }
    }

    /// <summary>
    /// Whether a tool may run: reads always; destructive tools only when the user says so each time; the rest when the
    /// provider has full access, the user allowed the tool for this chat, or allows it now. Null when it may.
    /// </summary>
    private async Task<string?> PermitAsync(ToolCallRequest call, AiOfferedTool offered, JsonObject input, CancellationToken ct)
    {
        var risk = offered.Tool.Risk;
        if (risk == AiToolRisk.Read) return null;
        if (risk != AiToolRisk.Destructive && (_options.Provider.FullAccess || _allowed.Contains(call.Name))) return null;
        var id = "ask-" + Guid.NewGuid().ToString("N")[..8];
        var answer = new TaskCompletionSource<AiAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_asks) _asks[id] = (answer, call.Name);
        var summary = AiService.ToolSummary(call.Name, input);
        Emit(new AiPermissionRequest(id, call.Name, risk == AiToolRisk.Destructive ? summary + " (cannot be undone)" : summary, call.Arguments));
        AiAnswer a;
        try { a = await answer.Task.WaitAsync(ct); }
        finally { lock (_asks) _asks.Remove(id); }
        if (a.Decision == AiDecision.Deny) return $"The user did not allow {call.Name}{(string.IsNullOrWhiteSpace(a.Reason) ? "." : ": " + a.Reason)}";
        if (a.Decision == AiDecision.AllowForSession && risk != AiToolRisk.Destructive) _allowed.Add(call.Name);
        return null;
    }

    private void CloseAsks()
    {
        List<string> ids;
        lock (_asks) { ids = [.. _asks.Keys]; foreach (var (_, ask) in _asks) ask.Answer.TrySetCanceled(); _asks.Clear(); }
        foreach (var id in ids) Emit(new AiRequestClosed(id));
    }

    public Task AnswerAsync(string requestId, AiAnswer answer)
    {
        lock (_asks) if (_asks.TryGetValue(requestId, out var ask)) ask.Answer.TrySetResult(answer);
        return Task.CompletedTask;
    }

    // ---- the request ----

    private JsonObject Body(HarnessProvider.Target target, IReadOnlyList<AiOfferedTool> tools, string system)
    {
        var messages = new JsonArray();
        if (system.Length > 0) messages.Add(new JsonObject { ["role"] = "system", ["content"] = system });
        foreach (var m in _messages) messages.Add(m.DeepClone());
        var body = new JsonObject { ["messages"] = messages, ["stream"] = true, ["stream_options"] = new JsonObject { ["include_usage"] = true } };
        if (target.Model.Length > 0) body["model"] = target.Model;
        if (tools.Count > 0)
            body["tools"] = new JsonArray(tools.Select(t => (JsonNode)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = t.Tool.Name, ["description"] = t.Tool.Description, ["parameters"] = t.Tool.InputSchema.DeepClone() },
            }).ToArray());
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

    private async Task<Reply> StreamAsync(HarnessProvider.Target target, IReadOnlyList<AiOfferedTool> tools, string system, StringBuilder reply, CancellationToken ct)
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
            Content = new StringContent(Body(target, tools, system).ToJsonString(), Encoding.UTF8, "application/json"),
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
            string? finish = null;
            var thinking = false;
            var calls = new SortedDictionary<int, (string Id, string Name, StringBuilder Args)>();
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
                    if (delta?["tool_calls"] is JsonArray toolCalls)
                        foreach (var tc in toolCalls.OfType<JsonObject>())
                        {
                            var index = (int)(ServerProbe.Long(tc["index"]) ?? calls.Count);
                            var c = calls.TryGetValue(index, out var have) ? have : (Id: "", Name: "", Args: new StringBuilder());
                            if (tc["id"]?.ToString() is { Length: > 0 } id) c.Id = id;
                            if (tc["function"]?["name"]?.ToString() is { Length: > 0 } name) c.Name += name;
                            if (tc["function"]?["arguments"]?.ToString() is { Length: > 0 } args) c.Args.Append(args);
                            calls[index] = c;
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
            var list = calls.Values.Where(c => c.Name.Length > 0)
                .Select((c, i) => new ToolCallRequest(c.Id.Length > 0 ? c.Id : $"call_{Guid.NewGuid().ToString("N")[..8]}_{i}", c.Name, c.Args.ToString())).ToList();
            return new Reply(reply.ToString(), list, finish);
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
    public ValueTask DisposeAsync() { _ = AbortAsync(); return ValueTask.CompletedTask; }
}
