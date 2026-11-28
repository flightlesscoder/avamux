using System.Text;
using System.Text.Json.Nodes;

namespace Avamux.Core.Ipc;

/// <summary>
/// <c>avamux mcp serve</c>: an MCP server on stdin and stdout for another agent (Claude Code, say), which starts it.
/// It offers the tools the running avamux lets other agents have (the MCP tools plugin's <c>mcp clients</c>) and runs
/// them there, over avamux's socket. avamux itself listens for nothing new. Messages are JSON-RPC, one per line.
/// </summary>
public static class McpServe
{
    public const string ProtocolVersion = "2025-06-18";
    private static readonly string[] Versions = ["2025-06-18", "2025-03-26", "2024-11-05"];

    /// <param name="send">Sends a command to the running avamux (null when it is not running).</param>
    public static async Task RunAsync(TextReader input, TextWriter output, Func<string, JsonObject, TimeSpan, Task<JsonObject?>> send, string? chat, string cwd, string version)
    {
        var writing = new SemaphoreSlim(1, 1);
        async Task Write(JsonObject message)
        {
            await writing.WaitAsync();
            try { await output.WriteLineAsync(message.ToJsonString()); await output.FlushAsync(); }
            finally { writing.Release(); }
        }
        var running = new List<Task>();
        while (await input.ReadLineAsync() is { } line)
        {
            if (line.Trim().Length == 0) continue;
            JsonObject? message;
            try { message = JsonNode.Parse(line) as JsonObject; }
            catch (System.Text.Json.JsonException) { await Write(Error(null, -32700, "Not JSON.")); continue; }
            if (message?["method"]?.ToString() is not { } method || message["id"] is not { } id) continue; // answers and notifications
            // Calls run side by side (a long one does not hold up a listing); answers go out as they are ready.
            running.Add(Task.Run(async () =>
            {
                JsonObject reply;
                try { reply = await HandleAsync(id, method, message["params"] as JsonObject, send, chat, cwd, version); }
                catch (Exception ex) { reply = Error(id, -32603, ex.Message); }
                await Write(reply);
            }));
            running.RemoveAll(t => t.IsCompleted);
        }
        await Task.WhenAll(running);
    }

    private static JsonObject Ok(JsonNode id, JsonNode result) => new() { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };
    private static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    private static async Task<JsonObject> HandleAsync(JsonNode id, string method, JsonObject? p, Func<string, JsonObject, TimeSpan, Task<JsonObject?>> send, string? chat, string cwd, string version)
    {
        switch (method)
        {
            case "initialize":
            {
                var asked = p?["protocolVersion"]?.ToString();
                return Ok(id, new JsonObject
                {
                    ["protocolVersion"] = asked is not null && Versions.Contains(asked) ? asked : ProtocolVersion,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = "avamux", ["version"] = version },
                    ["instructions"] = "Tools of the avamux app the user runs: its terminals, wiki, browser panes, AI workloads, the web, and whatever the user's avamux plugins add.",
                });
            }
            case "ping": return Ok(id, new JsonObject());
            case "tools/list":
            {
                var args = new JsonObject();
                if (chat is not null) args["chat"] = chat;
                var listed = Result(await send("mcp client tools", args, TimeSpan.FromSeconds(20)));
                var tools = new JsonArray();
                foreach (var t in (listed as JsonArray ?? []).OfType<JsonObject>())
                {
                    var risk = t["risk"]?.ToString();
                    tools.Add((JsonNode)new JsonObject
                    {
                        ["name"] = t["name"]?.ToString(), ["description"] = t["description"]?.ToString(), ["inputSchema"] = t["inputSchema"]?.DeepClone(),
                        ["annotations"] = new JsonObject
                        {
                            ["title"] = t["name"]?.ToString(), ["readOnlyHint"] = risk == "read", ["destructiveHint"] = risk == "destructive",
                            ["openWorldHint"] = risk == "network",
                        },
                    });
                }
                return Ok(id, new JsonObject { ["tools"] = tools });
            }
            case "tools/call":
            {
                var name = p?["name"]?.ToString() ?? "";
                var args = new JsonObject { ["tool"] = name, ["input"] = p?["arguments"]?.DeepClone() ?? new JsonObject(), ["cwd"] = cwd };
                if (chat is not null) args["chat"] = chat;
                JsonNode? result;
                try { result = Result(await send("mcp client call", args, TimeSpan.FromHours(2))); }
                catch (InvalidOperationException ex) { return Ok(id, Content(ex.Message, true, null)); }
                return Ok(id, Content(result?["text"]?.ToString() ?? "", result?["isError"]?.GetValue<bool>() == true, result?["files"] as JsonArray));
            }
            default: return Error(id, -32601, $"avamux does not offer {method}.");
        }
    }

    private static JsonNode? Result(JsonObject? response)
    {
        if (response is null) throw new InvalidOperationException("avamux is not running. Start it, then try again.");
        if (response["ok"]?.GetValue<bool>() != true)
        {
            var error = response["error"]?.ToString() ?? "avamux could not do it.";
            if (error.Contains("Unknown command", StringComparison.OrdinalIgnoreCase) || error.Contains("No such command", StringComparison.OrdinalIgnoreCase))
                error = "avamux's MCP tools plugin is not installed or is off (avamux plugin install mcp).";
            throw new InvalidOperationException(error);
        }
        return response["result"];
    }

    /// <summary>A tool's result as MCP content: its text, and the pictures it made (others by path).</summary>
    private static JsonObject Content(string text, bool error, JsonArray? files)
    {
        var content = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } };
        foreach (var f in (files ?? []).OfType<JsonObject>())
        {
            var path = f["path"]?.ToString();
            var mime = f["mimeType"]?.ToString() ?? "";
            if (path is null || !File.Exists(path)) continue;
            if (mime.StartsWith("image/", StringComparison.Ordinal) && new FileInfo(path).Length < 8 * 1024 * 1024)
                content.Add((JsonNode)new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(File.ReadAllBytes(path)), ["mimeType"] = mime });
            else content.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = $"[file: {path}]" });
        }
        return new JsonObject { ["content"] = content, ["isError"] = error };
    }

    /// <summary>Runs it on the process's own stdin and stdout, talking to the avamux at <paramref name="socketPath"/>.</summary>
    public static Task RunConsoleAsync(string socketPath, string? chat, string version)
    {
        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = false };
        return RunAsync(input, output, (command, args, timeout) => IpcClient.SendAsync(socketPath, command, args, timeout), chat, Environment.CurrentDirectory, version);
    }
}
