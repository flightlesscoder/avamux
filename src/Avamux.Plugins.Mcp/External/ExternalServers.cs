using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avamux.Plugins;

namespace Avamux.Plugins.Mcp.External;

/// <summary>An external MCP server as set up: a program to run (stdio) or an address (HTTP), and the tools it listed.</summary>
public sealed class ServerConfig
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>A program (stdio).</summary>
    public string? Command { get; set; }
    public List<string> Args { get; set; } = [];
    /// <summary>Added to its environment; ${VAR} takes avamux's.</summary>
    public Dictionary<string, string> Env { get; set; } = [];
    public string? Cwd { get; set; }
    /// <summary>An address (streamable HTTP), instead of a program.</summary>
    public string? Url { get; set; }
    public Dictionary<string, string> Headers { get; set; } = [];
    /// <summary>What it offered when last asked (its tools are offered from this, without starting it).</summary>
    public List<CachedTool> Tools { get; set; } = [];
    public DateTime? ListedAt { get; set; }
}

public sealed class CachedTool
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public JsonObject Schema { get; set; } = new() { ["type"] = "object" };
    public bool ReadOnly { get; set; }
    public bool Destructive { get; set; }
}

/// <summary>
/// The external MCP servers: their tools, offered as a pack each (category External) from what they listed last, and
/// their connections. A server starts the first time one of its tools is called, and stops after it has been idle for a
/// while, when it is removed, and when the plugin is switched off.
/// </summary>
internal sealed partial class ExternalServers : IAsyncDisposable
{
    public static readonly TimeSpan IdleAfter = TimeSpan.FromMinutes(10);
    private readonly ToolHost _host;
    private readonly Func<ProcessStartInfo, Process> _start;
    private readonly string _version;
    private readonly Dictionary<string, Connection> _connections = [];
    private readonly Dictionary<string, string> _errors = [];
    private readonly Timer _idle;
    private IReadOnlyList<AiToolPack>? _packs;

    private sealed class Connection(McpClient client)
    {
        public McpClient Client { get; } = client;
        public DateTime LastUsed { get; set; } = DateTime.UtcNow;
        public int Busy;
    }

    /// <param name="start">Starts a server's program (the plugin's processes, so they end with it).</param>
    public ExternalServers(ToolHost host, Func<ProcessStartInfo, Process> start, string version)
    {
        _host = host;
        _start = start;
        _version = version;
        host.Changed += () => _packs = null;
        _idle = new Timer(_ => _ = StopIdleAsync(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>An id from a name: "GitHub tools" → "github-tools".</summary>
    public static string Slug(string name)
    {
        var slug = NonWord().Replace(name.Trim().ToLowerInvariant(), "-").Trim('-');
        return slug.Length > 0 ? slug : "server";
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonWord();

    /// <summary>A tool name as models may call it: lower case letters, digits and underscores.</summary>
    public static string ToolName(string name)
    {
        var clean = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9_]+", "_").Trim('_');
        return clean.Length > 0 ? clean : "tool";
    }

    /// <summary>The servers' packs, from the tools they listed last.</summary>
    public IReadOnlyList<AiToolPack> Packs()
    {
        if (_packs is { } packs) return packs;
        var list = new List<AiToolPack>();
        foreach (var (id, server) in _host.Snapshot().Servers.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            if (!server.Enabled || server.Tools.Count == 0) continue;
            list.Add(new AiToolPack
            {
                Id = "server-" + id, Name = server.Name.Length > 0 ? server.Name : id, Category = AiToolCategories.External,
                Description = server.Url is { Length: > 0 } url ? $"MCP server at {url}" : $"MCP server: {server.Command} {string.Join(' ', server.Args)}".TrimEnd(),
                Tools = server.Tools.Select(t => Tool(id, t)).ToList(),
            });
        }
        return _packs = list;
    }

    private AiTool Tool(string server, CachedTool t) => new()
    {
        Name = ToolName(t.Name),
        Description = t.Description.Length > 0 ? t.Description : t.Name,
        Snippet = t.Description.Length > 0 ? FirstSentence(t.Description) : null,
        InputSchema = (JsonObject)t.Schema.DeepClone(),
        Risk = t.Destructive ? AiToolRisk.Destructive : t.ReadOnly ? AiToolRisk.Read : AiToolRisk.Execute,
        Run = call => CallAsync(server, t.Name, call),
    };

    private static string FirstSentence(string text)
    {
        var line = text.Split('\n')[0].Trim();
        var dot = line.IndexOf(". ", StringComparison.Ordinal);
        line = dot > 0 ? line[..(dot + 1)] : line;
        return line.Length > 140 ? line[..140] + "…" : line;
    }

    public bool Running(string id) { lock (_connections) return _connections.TryGetValue(id, out var c) && c.Client.Transport.Alive; }
    public string? Error(string id) { lock (_errors) return _errors.GetValueOrDefault(id); }

    private async Task<McpClient> ConnectAsync(string id, CancellationToken ct)
    {
        lock (_connections)
            if (_connections.TryGetValue(id, out var open))
            {
                if (open.Client.Transport.Alive) { open.LastUsed = DateTime.UtcNow; return open.Client; }
                _connections.Remove(id);
            }
        var server = _host.Snapshot().Servers.GetValueOrDefault(id) ?? throw new McpException($"There is no MCP server '{id}'.");
        IMcpTransport transport;
        if (server.Url is { Length: > 0 } url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) throw new McpException($"'{url}' is not an address.");
            transport = new HttpTransport(uri, server.Headers.ToDictionary(h => h.Key, h => Expand(h.Value)));
        }
        else if (server.Command is { Length: > 0 } command)
        {
            var psi = new ProcessStartInfo(Expand(command))
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = server.Cwd is { Length: > 0 } cwd ? Expand(cwd) : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            foreach (var a in server.Args) psi.ArgumentList.Add(Expand(a));
            foreach (var (k, v) in server.Env) psi.Environment[k] = Expand(v);
            Process process;
            try { process = _start(psi); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                throw new McpException($"Could not start {command}: {ex.Message}");
            }
            transport = new StdioTransport(process);
        }
        else throw new McpException($"The MCP server '{id}' has neither a command nor an address.");

        var client = new McpClient(transport);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMinutes(2)); // npx may fetch the package first
            await client.InitializeAsync(_version, cts.Token);
        }
        catch (Exception ex)
        {
            var why = transport.Diagnostics;
            await client.DisposeAsync();
            var message = ex is OperationCanceledException && !ct.IsCancellationRequested ? "It did not answer within two minutes." : ex.Message;
            Remember(id, message + (why.Length > 0 && !message.Contains(why, StringComparison.Ordinal) ? "\n" + why : ""));
            throw new McpException($"The MCP server '{id}' did not start: {_errors[id]}");
        }
        lock (_connections)
        {
            if (_connections.TryGetValue(id, out var raced) && raced.Client.Transport.Alive) { _ = client.DisposeAsync().AsTask(); return raced.Client; }
            _connections[id] = new Connection(client);
        }
        Remember(id, null);
        return client;
    }

    private void Remember(string id, string? error) { lock (_errors) { if (error is null) _errors.Remove(id); else _errors[id] = error; } }

    /// <summary>${NAME} and $NAME from avamux's environment, and ~ at the start.</summary>
    internal static string Expand(string text)
    {
        if (text.StartsWith("~/", StringComparison.Ordinal)) text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), text[2..]);
        return Regex.Replace(text, @"\$\{([A-Za-z_][A-Za-z0-9_]*)(?::-([^}]*))?\}", m => Environment.GetEnvironmentVariable(m.Groups[1].Value) is { Length: > 0 } v ? v : m.Groups[2].Value);
    }

    /// <summary>Starts the server if it is not running, asks for its tools, and keeps them.</summary>
    public async Task<List<McpToolInfo>> RefreshAsync(string id, CancellationToken ct = default)
    {
        var client = await ConnectAsync(id, ct);
        List<McpToolInfo> tools;
        try { tools = await client.ListToolsAsync(ct); }
        catch (McpException ex) { Remember(id, ex.Message); throw; }
        _host.EditServers(all =>
        {
            if (!all.TryGetValue(id, out var server)) return;
            server.Tools = tools.Select(t => new CachedTool { Name = t.Name, Description = t.Description, Schema = t.InputSchema, ReadOnly = t.ReadOnly, Destructive = t.Destructive }).ToList();
            server.ListedAt = DateTime.UtcNow;
        });
        return tools;
    }

    public async Task<AiToolResult> CallAsync(string id, string tool, AiToolCall call)
    {
        Connection? connection = null;
        try
        {
            var client = await ConnectAsync(id, call.Cancel);
            lock (_connections) if (_connections.TryGetValue(id, out connection)) Interlocked.Increment(ref connection.Busy);
            var result = await client.CallToolAsync(tool, call.Input, call.Cancel);
            return Convert(result, call);
        }
        catch (McpException ex) { return AiToolResult.Error(ex.Message); }
        catch (HttpRequestException ex) { return AiToolResult.Error($"Could not reach the MCP server '{id}': {ex.Message}"); }
        finally
        {
            if (connection is not null) { Interlocked.Decrement(ref connection.Busy); connection.LastUsed = DateTime.UtcNow; }
        }
    }

    /// <summary>An MCP result as a tool result: the text parts, pictures as pictures, other files saved for the model to use.</summary>
    internal static AiToolResult Convert(McpCallResult result, AiToolCall call)
    {
        var text = new StringBuilder();
        var files = new List<AiAttachment>();
        string Save(string base64, string mime, string? name)
        {
            var dir = Path.Combine(call.StateDirectory ?? Path.GetTempPath(), "tool-output");
            Directory.CreateDirectory(dir);
            var ext = mime.Split('/') is [_, var e] ? "." + e.Split('+', ';')[0] : "";
            var file = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}{(name is { Length: > 0 } ? "-" + Path.GetFileName(name) : ext)}");
            File.WriteAllBytes(file, System.Convert.FromBase64String(base64));
            return file;
        }
        void Line(string s) { if (text.Length > 0) text.Append('\n'); text.Append(s); }
        foreach (var part in result.Content)
        {
            switch (part["type"]?.ToString())
            {
                case "text": Line(part["text"]?.ToString() ?? ""); break;
                case "image" when part["data"]?.ToString() is { Length: > 0 } data:
                {
                    var mime = part["mimeType"]?.ToString() ?? "image/png";
                    var file = Save(data, mime, null);
                    files.Add(new AiAttachment(file, mime, Path.GetFileName(file)));
                    Line($"[picture: {file}]");
                    break;
                }
                case "audio" when part["data"]?.ToString() is { Length: > 0 } data:
                    Line($"[audio saved to {Save(data, part["mimeType"]?.ToString() ?? "audio/wav", null)}]");
                    break;
                case "resource" when part["resource"] is JsonObject r:
                    if (r["text"]?.ToString() is { } rt) Line($"[{r["uri"]}]\n{rt}");
                    else if (r["blob"]?.ToString() is { Length: > 0 } blob) Line($"[{r["uri"]} saved to {Save(blob, r["mimeType"]?.ToString() ?? "application/octet-stream", r["uri"]?.ToString())}]");
                    break;
                case "resource_link": Line($"[link: {part["name"] ?? part["uri"]} {part["uri"]}]"); break;
            }
        }
        if (text.Length == 0 && result.Structured is { } structured) text.Append(structured.ToJsonString());
        if (text.Length == 0) text.Append(result.IsError ? "The tool failed and said nothing." : "(no output)");
        return new AiToolResult { Text = text.ToString(), IsError = result.IsError, Files = files };
    }

    public async Task StopAsync(string id)
    {
        Connection? connection;
        lock (_connections) { if (!_connections.Remove(id, out connection)) return; }
        await connection.Client.DisposeAsync();
    }

    private async Task StopIdleAsync()
    {
        List<string> idle;
        lock (_connections)
            idle = _connections.Where(c => c.Value.Busy == 0 && DateTime.UtcNow - c.Value.LastUsed > IdleAfter || !c.Value.Client.Transport.Alive).Select(c => c.Key).ToList();
        foreach (var id in idle) await StopAsync(id);
    }

    public async ValueTask DisposeAsync()
    {
        await _idle.DisposeAsync();
        List<string> ids;
        lock (_connections) ids = [.. _connections.Keys];
        foreach (var id in ids) await StopAsync(id);
    }
}
