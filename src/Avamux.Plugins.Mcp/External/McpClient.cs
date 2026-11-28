using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Avamux.Plugins.Mcp.External;

/// <summary>A way to an MCP server: JSON-RPC requests and notifications, whatever carries them.</summary>
internal interface IMcpTransport : IAsyncDisposable
{
    /// <summary>Sends a request and gives back its result; a JSON-RPC error throws <see cref="McpException"/>.</summary>
    Task<JsonNode?> RequestAsync(string method, JsonObject? parameters, CancellationToken ct);
    Task NotifyAsync(string method, JsonObject? parameters, CancellationToken ct);
    /// <summary>Whether it can still be used (a stdio server that exited cannot).</summary>
    bool Alive { get; }
    /// <summary>What the server last wrote about itself (a stdio server's stderr), for error messages.</summary>
    string Diagnostics { get; }
}

internal sealed class McpException(string message, int code = 0) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>A tool as an MCP server lists it.</summary>
internal sealed record McpToolInfo(string Name, string Description, JsonObject InputSchema, bool ReadOnly, bool Destructive);

/// <summary>What a tool call gave back, in MCP's shape: content parts and whether it is an error.</summary>
internal sealed record McpCallResult(IReadOnlyList<JsonObject> Content, bool IsError, JsonNode? Structured);

/// <summary>
/// An MCP client, as much of one as tools need: initialize, list the tools (all pages), call one. Requests from the
/// server (ping, roots) are answered by the transport.
/// </summary>
internal sealed class McpClient(IMcpTransport transport) : IAsyncDisposable
{
    public const string ProtocolVersion = "2025-06-18";
    public IMcpTransport Transport => transport;
    public string ServerName { get; private set; } = "";
    public string? Instructions { get; private set; }

    public async Task InitializeAsync(string clientVersion, CancellationToken ct)
    {
        var result = await transport.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "avamux", ["version"] = clientVersion },
        }, ct) as JsonObject;
        ServerName = result?["serverInfo"]?["name"]?.ToString() ?? "";
        Instructions = result?["instructions"]?.ToString();
        if (transport is HttpTransport http && result?["protocolVersion"]?.ToString() is { Length: > 0 } version) http.ProtocolVersion = version;
        await transport.NotifyAsync("notifications/initialized", null, ct);
    }

    public async Task<List<McpToolInfo>> ListToolsAsync(CancellationToken ct)
    {
        var tools = new List<McpToolInfo>();
        string? cursor = null;
        for (var page = 0; page < 50; page++)
        {
            var result = await transport.RequestAsync("tools/list", cursor is null ? null : new JsonObject { ["cursor"] = cursor }, ct) as JsonObject;
            foreach (var t in (result?["tools"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (t["name"]?.ToString() is not { Length: > 0 } name) continue;
                var annotations = t["annotations"] as JsonObject;
                tools.Add(new McpToolInfo(name, t["description"]?.ToString() ?? "",
                    t["inputSchema"] is JsonObject schema ? (JsonObject)schema.DeepClone() : new JsonObject { ["type"] = "object" },
                    annotations?["readOnlyHint"]?.GetValueKind() == System.Text.Json.JsonValueKind.True,
                    annotations?["destructiveHint"]?.GetValueKind() == System.Text.Json.JsonValueKind.True));
            }
            cursor = result?["nextCursor"]?.ToString();
            if (string.IsNullOrEmpty(cursor)) break;
        }
        return tools;
    }

    public async Task<McpCallResult> CallToolAsync(string name, JsonObject arguments, CancellationToken ct)
    {
        var result = await transport.RequestAsync("tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments.DeepClone() }, ct) as JsonObject;
        var content = (result?["content"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        return new McpCallResult(content, result?["isError"]?.GetValueKind() == System.Text.Json.JsonValueKind.True, result?["structuredContent"]);
    }

    public ValueTask DisposeAsync() => transport.DisposeAsync();
}

/// <summary>JSON-RPC ids and waiting for answers, shared by the transports.</summary>
internal abstract class RpcTransport : IMcpTransport
{
    private long _next;
    protected readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> Pending = new();

    public abstract bool Alive { get; }
    public virtual string Diagnostics => "";

    protected JsonObject Request(string method, JsonObject? parameters, out long id)
    {
        id = Interlocked.Increment(ref _next);
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (parameters is not null) message["params"] = parameters;
        return message;
    }

    protected static JsonObject Notification(string method, JsonObject? parameters)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (parameters is not null) message["params"] = parameters;
        return message;
    }

    /// <summary>An answer to a request of ours, or a request from the server (which gets <see cref="Answer"/>).</summary>
    protected JsonObject? Receive(JsonObject message)
    {
        if (message["method"] is not null)
            return message["id"] is { } id ? Answer(id, message["method"]!.ToString()) : null; // a notification: nothing to say
        if (message["id"] is JsonValue v && v.TryGetValue<long>(out var n) && Pending.TryRemove(n, out var waiting)) waiting.TrySetResult(message);
        return null;
    }

    /// <summary>What the server asked of us: ping, the roots (none), and nothing else.</summary>
    private static JsonObject Answer(JsonNode id, string method) => method switch
    {
        "ping" => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = new JsonObject() },
        "roots/list" => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = new JsonObject { ["roots"] = new JsonArray() } },
        _ => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"avamux does not offer {method}." } },
    };

    protected static JsonNode? Result(JsonObject response)
    {
        if (response["error"] is JsonObject error)
            throw new McpException(error["message"]?.ToString() ?? "The server answered with an error.", error["code"] is JsonValue c && c.TryGetValue<int>(out var code) ? code : 0);
        return response["result"];
    }

    protected void FailAll(string why)
    {
        foreach (var id in Pending.Keys.ToList())
            if (Pending.TryRemove(id, out var waiting)) waiting.TrySetException(new McpException(why));
    }

    public abstract Task<JsonNode?> RequestAsync(string method, JsonObject? parameters, CancellationToken ct);
    public abstract Task NotifyAsync(string method, JsonObject? parameters, CancellationToken ct);
    public abstract ValueTask DisposeAsync();
}

/// <summary>A server that runs as a program: messages are lines of JSON on its stdin and stdout.</summary>
internal sealed class StdioTransport : RpcTransport
{
    private readonly Process _process;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly Queue<string> _stderr = new();
    private readonly Task _reading;

    public StdioTransport(Process process)
    {
        _process = process;
        _reading = Task.Run(ReadAsync);
        _ = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                    lock (_stderr) { _stderr.Enqueue(line); while (_stderr.Count > 40) _stderr.Dequeue(); }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        });
    }

    public override bool Alive { get { try { return !_process.HasExited; } catch (InvalidOperationException) { return false; } } }
    public override string Diagnostics { get { lock (_stderr) return string.Join('\n', _stderr.TakeLast(12)); } }

    private async Task ReadAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (line.Trim().Length == 0) continue;
                JsonObject? message;
                try { message = JsonNode.Parse(line) as JsonObject; } catch (System.Text.Json.JsonException) { continue; } // a server that prints other things
                if (message is not null && Receive(message) is { } reply) await SendAsync(reply, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        FailAll("The server stopped." + (Diagnostics.Length > 0 ? "\n" + Diagnostics : ""));
    }

    private async Task SendAsync(JsonObject message, CancellationToken ct)
    {
        await _write.WaitAsync(ct);
        try
        {
            await _process.StandardInput.WriteLineAsync(message.ToJsonString().AsMemory(), ct);
            await _process.StandardInput.FlushAsync(ct);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw new McpException("The server stopped." + (Diagnostics.Length > 0 ? "\n" + Diagnostics : ""));
        }
        finally { _write.Release(); }
    }

    public override async Task<JsonNode?> RequestAsync(string method, JsonObject? parameters, CancellationToken ct)
    {
        if (!Alive) throw new McpException("The server is not running." + (Diagnostics.Length > 0 ? "\n" + Diagnostics : ""));
        var message = Request(method, parameters, out var id);
        var answer = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending[id] = answer;
        try
        {
            await SendAsync(message, ct);
            return Result(await answer.Task.WaitAsync(ct));
        }
        catch (OperationCanceledException)
        {
            Pending.TryRemove(id, out _);
            try { await SendAsync(Notification("notifications/cancelled", new JsonObject { ["requestId"] = id, ["reason"] = "Stopped." }), CancellationToken.None); } catch (McpException) { }
            throw;
        }
    }

    public override Task NotifyAsync(string method, JsonObject? parameters, CancellationToken ct) => SendAsync(Notification(method, parameters), ct);

    public override async ValueTask DisposeAsync()
    {
        try { _process.StandardInput.Close(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        if (!await Task.Run(() => _process.WaitForExit(2000)))
            try { _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        await Task.WhenAny(_reading, Task.Delay(1000));
        _process.Dispose();
    }
}

/// <summary>
/// A server reached over HTTP (MCP's streamable HTTP): each message is POSTed; the answer comes back as JSON or as a
/// stream of server-sent events. The session id the server hands out goes with every later request.
/// </summary>
internal sealed class HttpTransport(Uri url, IReadOnlyDictionary<string, string> headers, HttpMessageHandler? handler = null) : RpcTransport
{
    private readonly HttpClient _http = new(handler ?? new SocketsHttpHandler()) { Timeout = Timeout.InfiniteTimeSpan };
    private string? _session;
    private bool _closed;
    public string ProtocolVersion { get; set; } = McpClient.ProtocolVersion;

    public override bool Alive => !_closed;

    private HttpRequestMessage Post(JsonObject message)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (_session is not null) request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _session);
        if (message["method"]?.ToString() != "initialize") request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", ProtocolVersion);
        foreach (var (k, v) in headers) request.Headers.TryAddWithoutValidation(k, v);
        return request;
    }

    public override async Task<JsonNode?> RequestAsync(string method, JsonObject? parameters, CancellationToken ct)
    {
        var message = Request(method, parameters, out var id);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMinutes(10));
        using var response = await _http.SendAsync(Post(message), HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if (response.Headers.TryGetValues("Mcp-Session-Id", out var ids)) _session = ids.FirstOrDefault() ?? _session;
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cts.Token);
            throw new McpException($"{(int)response.StatusCode} {response.ReasonPhrase} from {url}" + (body.Length > 0 ? ": " + (body.Length > 300 ? body[..300] + "…" : body) : ""));
        }
        var type = response.Content.Headers.ContentType?.MediaType ?? "";
        if (type == "text/event-stream")
        {
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
            var data = new StringBuilder();
            while (await reader.ReadLineAsync(cts.Token) is { } line)
            {
                if (line.StartsWith("data:", StringComparison.Ordinal)) { data.Append(line.AsSpan(5).TrimStart()); continue; }
                if (line.Length > 0 || data.Length == 0) continue;
                var text = data.ToString();
                data.Clear();
                if (JsonNode.Parse(text) is not JsonObject evt) continue;
                if (evt["id"] is JsonValue v && v.TryGetValue<long>(out var n) && n == id && evt["method"] is null) return Result(evt);
                if (Receive(evt) is { } reply) await NotifyRawAsync(reply, cts.Token);
            }
            throw new McpException($"{url} ended the stream without answering {method}.");
        }
        var json = await response.Content.ReadAsStringAsync(cts.Token);
        var parsed = JsonNode.Parse(json);
        var answer = parsed as JsonObject ?? (parsed as JsonArray)?.OfType<JsonObject>().FirstOrDefault(o => o["id"] is JsonValue v && v.TryGetValue<long>(out var n) && n == id)
            ?? throw new McpException($"{url} answered {method} with something that is not JSON-RPC.");
        return Result(answer);
    }

    private async Task NotifyRawAsync(JsonObject message, CancellationToken ct)
    {
        using var response = await _http.SendAsync(Post(message), ct);
    }

    public override Task NotifyAsync(string method, JsonObject? parameters, CancellationToken ct) => NotifyRawAsync(Notification(method, parameters), ct);

    public override async ValueTask DisposeAsync()
    {
        _closed = true;
        if (_session is not null)
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Delete, url);
                request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _session);
                foreach (var (k, v) in headers) request.Headers.TryAddWithoutValidation(k, v);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var _ = await _http.SendAsync(request, cts.Token);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
        _http.Dispose();
    }
}
