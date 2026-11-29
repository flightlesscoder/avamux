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
internal sealed class HarnessSession : IAiSession, IAiSteerableSession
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
    /// <summary>The user sent something meanwhile: end the turn once the tools running now are done.</summary>
    private volatile bool _yield;

    public void YieldSoon() { if (IsBusy) _yield = true; }

    /// <summary>A Help chat: the model is given what avamux knows of itself (see <see cref="HelpProvider"/>).</summary>
    internal HelpContext? Help { get; init; }
    private CancellationTokenSource? _cts;
    private TaskCompletionSource? _turn;
    private bool _announced;
    private long? _window;
    private string? _windowFor;
    /// <summary>The heavy model on another machine the chat was last told about (each reply waits its turn there).</summary>
    private string? _toldHeavy;
    private (string Key, string Prompt)? _system;
    private (List<HarnessPrompt.ContextFile> Context, List<HarnessPrompt.Skill> Skills)? _project;
    /// <summary>The summary the conversation goes on from, once it was compacted (it is the first message then).</summary>
    private string? _summary;
    /// <summary>Tokens per character of what was last sent, from the server's count: to tell when it is getting full.</summary>
    private double _tokensPerChar = 0.3;
    private long _lastSentChars;

    public HarnessSession(HarnessProvider provider, AiSessionOptions options)
    {
        _provider = provider;
        _options = options;
        _model = options.Model;
        _effort = options.Effort;
        // Compacted before: go on from the last summary, as the session that made it did.
        var history = Answered(options.History).ToList();
        var from = history.FindLastIndex(m => m.CompactedBefore is not null);
        if (from >= 0)
        {
            _summary = history[from].CompactedBefore;
            _messages.Add(Tagged(HarnessCompaction.SummaryMessage(_summary!), kind: "summary"));
            history = history.Skip(from).ToList();
        }
        for (var i = 0; i < history.Count; i++)
        {
            // A /compact and what it said are not part of the conversation.
            if (history[i].Role == "user" && IsCompact(history[i].Text, out _)) { if (i + 1 < history.Count && history[i + 1].Role == "assistant") i++; continue; }
            _messages.AddRange(FromHistory(history[i] with { Text = Expand(history[i].Text) }));
        }
    }

    private List<HarnessTemplates.Template>? _templates;

    /// <summary>A "/name …" message as the template it names (read once per session, so the prompt cache keeps its prefix).</summary>
    private string Expand(string text) =>
        text.StartsWith('/') ? HarnessTemplates.Expand(text, _templates ??= HarnessTemplates.Load(_options.WorkingDirectory, _provider.App.Ai.Dir)) : text;

    /// <summary>Marks a message for the session's own use (taken off before it is sent): avamux's id, or what kind of message it is.</summary>
    private static JsonObject Tagged(JsonObject m, string? id = null, string? kind = null)
    {
        if (id is not null) m["_id"] = id;
        if (kind is not null) m["_kind"] = kind;
        return m;
    }

    /// <summary>A message the user wrote (not a summary, not pictures a tool returned).</summary>
    private static bool IsUserTurn(JsonObject m) => m["role"]?.ToString() == "user" && m["_kind"] is null;

    /// <summary>"/compact" or "/compact what to focus on".</summary>
    internal static bool IsCompact(string text, out string? focus)
    {
        var t = text.Trim();
        focus = null;
        if (!t.StartsWith("/compact", StringComparison.Ordinal) || t.Length > 8 && !char.IsWhiteSpace(t[8])) return false;
        focus = t[8..].Trim() is { Length: > 0 } f ? f : null;
        return true;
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
            yield return Tagged(UserMessage(m.Text, m.Attachments.Where(a => File.Exists(a.Path)).ToList()), id: m.Id);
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
        if (Help is { } help) return help.System(_options.SystemPrompt);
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
        _yield = false;
        var start = _messages.Count;
        var produced = false; // said something or ran a tool: the turn then stays in the conversation, even stopped
        var partial = new StringBuilder();
        try
        {
            var target = await _provider.ResolveAsync(_options.Provider, _model, cts.Token);
            if (!_announced) { _announced = true; Emit(new AiSessionStarted(_id, _model)); }
            if (IsCompact(message.Text, out var focus))
            {
                produced = true;
                var before = _messages.Count(m => m["_kind"]?.ToString() != "summary");
                if (before == 0) Emit(new AiTextDelta("There is nothing to compact yet."));
                else
                {
                    await CompactAsync(target, focus, keepFrom: _messages.Count, keptFromId: message.Id, cts.Token);
                    Emit(new AiTextDelta($"Compacted {before} messages. The conversation goes on from this summary:\n\n{_summary}"));
                }
                Emit(new AiTurnFinished(true, "compacted"));
                return;
            }
            var asked = Expand(message.Text);
            if (Help is { } help)
            {
                if (!help.Ready) Emit(new AiProgress("Reading what avamux knows of itself…"));
                await LearnWindowAsync(target, cts.Token);
                await help.PrepareAsync(target, _window, cts.Token);
                asked = help.Ask(asked, Estimate(""));
                Emit(new AiProgress(null));
            }
            _messages.Add(Tagged(UserMessage(asked, message.Attachments), id: message.Id));
            for (var step = 0; ; step++)
            {
                if (step >= MaxSteps) { Emit(new AiStatus($"Stopped after {MaxSteps} steps.")); break; }
                var tools = ToolsNow();
                partial.Clear();
                var system = SystemFor(tools);
                if (NearlyFull(system)) await AutoCompactAsync(target, cts.Token);
                Reply reply;
                try { reply = await StreamAsync(target, tools, system, partial, cts.Token); }
                catch (ContextOverflowException) when (partial.Length == 0 && Compacting)
                {
                    // The server says it does not fit: compact, and ask again once.
                    if (!await AutoCompactAsync(target, cts.Token)) throw;
                    reply = await StreamAsync(target, tools, system, partial, cts.Token);
                }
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
                // Steering: the calls answered, the turn ends here, and the user's new message goes next.
                // A tool message carries text only: pictures a tool returned follow as a message of their own.
                if (pictures.Count > 0)
                {
                    var parts = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "[Pictures the tools returned]" } };
                    foreach (var p in pictures) parts.Add(ImagePart(p));
                    _messages.Add(Tagged(new JsonObject { ["role"] = "user", ["content"] = parts }, kind: "pictures"));
                }
                if (_yield) { Emit(new AiTurnFinished(true, "steered")); return; }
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
                AskUser = _options.ChatId is null ? null : (questions, cancel) => AskUserAsync(questions, cancel, ct),
            });
            return Done(result.Text, result.IsError, result.Files);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { Done("Stopped.", true); throw; }
        catch (Exception ex) { return Done($"{call.Name} failed: {ex.Message}", true); }
    }

    /// <summary>
    /// Whether a tool may run: freely when its mode is on (the user's settings: on, ask or off), when the provider has
    /// full access, or when the user allowed it for this chat; otherwise when the user allows it now. Null when it may.
    /// </summary>
    private async Task<string?> PermitAsync(ToolCallRequest call, AiOfferedTool offered, JsonObject input, CancellationToken ct)
    {
        var risk = offered.Tool.Risk;
        if (!offered.Ask || _options.Provider.FullAccess || _allowed.Contains(call.Name)) return null;
        var id = "ask-" + Guid.NewGuid().ToString("N")[..8];
        var answer = new TaskCompletionSource<AiAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_asks) _asks[id] = (answer, call.Name);
        var summary = AiService.ToolSummary(call.Name, input);
        Emit(new AiPermissionRequest(id, call.Name, risk == AiToolRisk.Destructive ? summary + " (cannot be undone)" : summary, call.Arguments));
        AiAnswer a;
        try { a = await answer.Task.WaitAsync(ct); }
        finally { lock (_asks) _asks.Remove(id); }
        if (a.Decision == AiDecision.Deny) return $"The user did not allow {call.Name}{(string.IsNullOrWhiteSpace(a.Reason) ? "." : ": " + a.Reason)}";
        if (a.Decision == AiDecision.AllowForSession)
        {
            _allowed.Add(call.Name);
            // Kept with the chat: its Tools list shows the tool as on from now.
            if (_options.ChatId is { } chat && _provider.App.Ai.ToolHost is { } host)
                try { host.SetForChat(chat, "tool:" + call.Name, AiToolMode.On); }
                catch (Exception ex) { Log.Warn("ai", $"Could not keep {call.Name} allowed for the chat: {ex.Message}"); }
        }
        return null;
    }

    /// <summary>Questions from a tool (ask_user), as question cards in the chat; the answers once the user gives them.</summary>
    private async Task<IReadOnlyDictionary<string, string>> AskUserAsync(IReadOnlyList<AiQuestion> questions, CancellationToken cancel, CancellationToken turn)
    {
        if (questions.Count == 0) return new Dictionary<string, string>();
        var id = "ask-" + Guid.NewGuid().ToString("N")[..8];
        var answer = new TaskCompletionSource<AiAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_asks) _asks[id] = (answer, "question");
        Emit(new AiQuestionRequest(id, questions));
        using var both = CancellationTokenSource.CreateLinkedTokenSource(cancel, turn);
        try { return (await answer.Task.WaitAsync(both.Token)).Answers; }
        finally
        {
            bool open;
            lock (_asks) open = _asks.Remove(id);
            if (open && !answer.Task.IsCompleted) Emit(new AiRequestClosed(id));
        }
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
        foreach (var m in _messages)
        {
            var copy = m.DeepClone().AsObject();
            copy.Remove("_id");
            copy.Remove("_kind");
            messages.Add(copy);
        }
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
            // It says how far it has read a long prompt (a slow model takes minutes): shown until the reply begins.
            body["return_progress"] = true;
            if (_effort == "off") body["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false };
        }
        if (_effort is "low" or "medium" or "high") body["reasoning_effort"] = _effort;
        // The provider's own fields for the server (samplers: temperature, min_p, max_tokens …), over avamux's.
        if (RequestExtra() is { } extra)
            foreach (var (k, v) in extra)
                if (k is not ("messages" or "tools" or "stream")) body[k] = v?.DeepClone();
        return body;
    }

    private JsonObject? _extra;
    private string? _extraText;

    /// <summary>The provider option "body": a JSON object whose fields are added to every request (kept parsed until it changes).</summary>
    private JsonObject? RequestExtra()
    {
        var text = _options.Provider.Option("body");
        if (text.Length == 0) return null;
        if (text == _extraText) return _extra;
        _extraText = text;
        try { _extra = JsonNode.Parse(text) as JsonObject; }
        catch (System.Text.Json.JsonException ex) { _extra = null; Log.Warn("harness", "The provider's \"body\" option is not JSON: " + ex.Message); }
        return _extra;
    }

    /// <summary>A local llama.cpp server takes fields of its own that hosted APIs would refuse.</summary>
    private static bool IsLlamaCpp(HarnessProvider.Target t) =>
        t.RemoteModel is { } remote ? remote.LlamaCpp : t.Profile is { Kind: WorkloadProfile.LlamaCpp or WorkloadProfile.ScriptKind }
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
        var body = Body(target, tools, system);
        var json = body.ToJsonString();
        // What the model reads (the messages and the tools), not the request's own settings, sets tokens per character.
        _lastSentChars = (body["messages"]?.ToJsonString().Length ?? 0) + (body["tools"]?.ToJsonString().Length ?? 0);
        using var request = new HttpRequestMessage(HttpMethod.Post, target.BaseUrl + "/v1/chat/completions")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (target is { Remote: { } machine, RemoteModel.Heavy: true } && _toldHeavy != target.Model)
        {
            _toldHeavy = target.Model;
            Emit(new AiStatus($"{target.Name}: it takes the whole machine while it answers, so each reply waits its turn in {machine.Name}'s queue."));
        }

        HttpResponseMessage response;
        try { response = await SendAsync(target, request, streamed: true, ct); }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(target.Remote is { } r ? $"{r.Name} is not answering: {ex.Message}"
                : target.Profile is { } p && p.Kind != WorkloadProfile.Api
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
                if ((int)response.StatusCode is 400 or 413 && HarnessCompaction.IsOverflow(message ?? text)) throw new ContextOverflowException($"{target.Name}: {message ?? Short(text)}");
                throw new InvalidOperationException($"{target.Name}: {message ?? $"HTTP {(int)response.StatusCode} {Short(text)}"}");
            }
            string? finish = null;
            var thinking = false;
            var reading_ = false;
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
                if (chunk["prompt_progress"] is JsonObject pp && ServerProbe.Long(pp["total"]) is > 0 and var total)
                {
                    var cached = ServerProbe.Long(pp["cache"]) ?? 0;
                    var done = ServerProbe.Long(pp["processed"]) ?? 0;
                    var reading = Math.Max(1, total - cached);
                    var read = Math.Clamp(done - cached, 0, reading);
                    var ms = ServerProbe.Long(pp["time_ms"]) ?? 0;
                    var rate = ms > 0 && read > 0 ? $", {read * 1000.0 / ms:0} a second" : "";
                    reading_ = read < reading;
                    Emit(read < reading
                        ? new AiProgress($"Reading the conversation: {read:N0} of {reading:N0} new tokens{(cached > 0 ? $" ({cached:N0} kept from before)" : "")}{rate}", (double)read / reading)
                        : new AiProgress(null));
                }
                if (chunk["choices"] is JsonArray { Count: > 0 } choices && choices[0] is JsonObject choice)
                {
                    if (reading_) { reading_ = false; Emit(new AiProgress(null)); }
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
                    if (input is > 0 && _lastSentChars > 0) _tokensPerChar = Math.Clamp((double)input.Value / _lastSentChars, 0.05, 1.5);
                    Emit(new AiUsage(input + output ?? input, _window, input, output, null));
                }
            }
            if (finish == "length") Emit(new AiStatus("The reply was cut off: it reached the server's token limit."));
            var list = calls.Values.Where(c => c.Name.Length > 0)
                .Select((c, i) => new ToolCallRequest(c.Id.Length > 0 ? c.Id : $"call_{Guid.NewGuid().ToString("N")[..8]}_{i}", c.Name, c.Args.ToString())).ToList();
            return new Reply(reply.ToString(), list, finish);
        }
    }

    /// <summary>
    /// Sends a request to the model's server: another machine's sends it itself (with what it needs added); a server of
    /// this machine's or an API gets the provider's or the profile's key.
    /// </summary>
    private Task<HttpResponseMessage> SendAsync(HarnessProvider.Target target, HttpRequestMessage request, bool streamed, CancellationToken ct)
    {
        if (target.Remote is { } remote) return remote.SendAsync(request, ct);
        var keyEnv = target.Profile?.ApiKeyEnv is { Length: > 0 } pe ? pe : _options.Provider.Option("apiKeyEnv");
        var key = keyEnv.Length > 0 ? _options.Provider.Env.GetValueOrDefault(keyEnv) ?? Environment.GetEnvironmentVariable(keyEnv) : null;
        if (!string.IsNullOrEmpty(key)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return Http.SendAsync(request, streamed ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct);
    }

    /// <summary>How big the context window is: the profile says, or a llama.cpp server's /props does.</summary>
    private async Task LearnWindowAsync(HarnessProvider.Target target, CancellationToken ct)
    {
        if (_windowFor == target.BaseUrl) return;
        _windowFor = target.BaseUrl;
        _window = target.Profile is { Context: > 0 } p ? p.Context : target.RemoteModel?.Context;
        if (target.Remote is not null) return; // not this machine's to ask
        if (_window is null && IsLlamaCpp(target))
        {
            var props = await ServerProbe.GetJsonAsync(target.BaseUrl + "/props", ct);
            _window = ServerProbe.Long(props?["default_generation_settings"]?["n_ctx"]) ?? ServerProbe.Long(props?["n_ctx"]);
        }
    }

    private static string Short(string s) => s.Length > 300 ? s[..300] + "…" : s;

    // ---- compaction ----

    private sealed class ContextOverflowException(string message) : InvalidOperationException(message);

    /// <summary>Compaction is on unless the provider's <c>compaction</c> option says off.</summary>
    private bool Compacting => _options.Provider.Option("compaction") != "off";
    /// <summary>Room kept free for the reply: the provider's setting, else pi's 16k, but at most a quarter of a small window.</summary>
    private int Reserve => int.TryParse(_options.Provider.Option("compactReserve"), out var r) && r > 0 ? r
        : _window is > 0 ? (int)Math.Min(HarnessCompaction.ReserveTokens, _window.Value / 4) : HarnessCompaction.ReserveTokens;
    private int KeepRecent => int.TryParse(_options.Provider.Option("compactKeep"), out var k) && k > 0 ? k : HarnessCompaction.KeepRecentTokens;

    /// <summary>How many tokens the next request would take, going by what the server counted last time.</summary>
    private long Estimate(string system) => (long)((system.Length + _messages.Sum(m => m.ToJsonString().Length)) * _tokensPerChar);

    private bool NearlyFull(string system) => Compacting && _window is > 0 && Estimate(system) > _window.Value - Reserve;

    /// <summary>Compacts all but the most recent part (about <see cref="KeepRecent"/> tokens, starting at a message the user wrote).</summary>
    private async Task<bool> AutoCompactAsync(HarnessProvider.Target target, CancellationToken ct)
    {
        var keepChars = KeepRecent / _tokensPerChar;
        var cut = _messages.Count;
        double kept = 0;
        for (var i = _messages.Count - 1; i >= 0 && kept < keepChars; i--) { kept += _messages[i].ToJsonString().Length; cut = i; }
        // Start what is kept at a message the user wrote, so calls and their results stay together.
        while (cut < _messages.Count && !IsUserTurn(_messages[cut])) cut++;
        if (cut >= _messages.Count) cut = _messages.FindLastIndex(IsUserTurn);
        var start = _summary is null ? 0 : 1;
        if (cut <= start) return false;
        await CompactAsync(target, null, cut, _messages[cut]["_id"]?.ToString(), ct);
        return true;
    }

    /// <summary>Summarizes the messages before <paramref name="keepFrom"/> (with the summary so far) and goes on from the summary.</summary>
    private async Task CompactAsync(HarnessProvider.Target target, string? focus, int keepFrom, string? keptFromId, CancellationToken ct)
    {
        var start = _summary is null ? 0 : 1;
        var old = _messages.Skip(start).Take(keepFrom - start).ToList();
        if (old.Count == 0) return;
        Emit(new AiStatus($"Compacting the conversation ({old.Count} messages)…"));
        var summary = await SummarizeAsync(target, HarnessCompaction.Request(HarnessCompaction.Serialize(old), _summary, focus), ct);
        var rest = _messages.Skip(keepFrom).ToList();
        _messages.Clear();
        _messages.Add(Tagged(HarnessCompaction.SummaryMessage(summary), kind: "summary"));
        _messages.AddRange(rest);
        _summary = summary;
        // A Help chat's reference went with what was compacted: it can be given again.
        Help?.Forget();
        Emit(new AiCompacted(summary, keptFromId, old.Count));
    }

    private async Task<string> SummarizeAsync(HarnessProvider.Target target, string request, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = HarnessCompaction.SystemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = request },
            },
            ["stream"] = false,
            ["max_tokens"] = (int)(Reserve * 0.8),
        };
        if (target.Model.Length > 0) body["model"] = target.Model;
        if (IsLlamaCpp(target)) body["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false };
        using var message = new HttpRequestMessage(HttpMethod.Post, target.BaseUrl + "/v1/chat/completions") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        using var response = await SendAsync(target, message, streamed: false, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Could not compact the conversation: HTTP {(int)response.StatusCode} {Short(text)}");
        var reply = JsonNode.Parse(text)?["choices"]?[0]?["message"];
        var summary = HarnessCompaction.Clean(HarnessCompaction.Text(reply?["content"]));
        if (summary.Length == 0) throw new InvalidOperationException("Could not compact the conversation: the model wrote no summary.");
        return summary;
    }

    public Task AbortAsync() { try { _cts?.Cancel(); } catch (ObjectDisposedException) { } return Task.CompletedTask; }
    public Task SetModelAsync(string model) { _model = model; _windowFor = null; return Task.CompletedTask; }
    public Task SetEffortAsync(string effort) { _effort = effort; return Task.CompletedTask; }
    public ValueTask DisposeAsync() { _ = AbortAsync(); return ValueTask.CompletedTask; }
}
