extern alias mcp;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avamux.Core;
using Avamux.Core.Ai;
using Avamux.Core.Ipc;
using Avamux.Plugins;
using mcp::Avamux.Plugins.Mcp;
using mcp::Avamux.Plugins.Mcp.External;

namespace Avamux.Tests;

/// <summary>External MCP servers (the client), `avamux mcp serve` (the server), and Claude Code chats with avamux's tools.</summary>
public class McpServerTests
{
    private static string FakeServer => Path.Combine(AppRun.RepoRoot, "tests", "Shared", "fake-mcp-server.py");

    private sealed class App : IAsyncDisposable
    {
        public Sandbox Box { get; } = new();
        public AppServices Services { get; }
        public App()
        {
            Services = new AppServices(Box.Paths);
            Services.Plugins.AddBuiltIn(() => new McpPlugin());
            Services.Plugins.Start();
        }
        public ToolHost Host => (ToolHost)Services.Ai.ToolHost!;
        public async Task<JsonNode?> Run(string command, JsonObject args)
        {
            var r = await Services.Commands.ExecuteAsync(command, args);
            if (r["ok"]?.GetValue<bool>() != true) throw new InvalidOperationException(r["error"]?.ToString());
            return r["result"];
        }
        public async ValueTask DisposeAsync() { await Services.DisposeAsync(); Box.Dispose(); }
    }

    private static AiToolCall Call(string cwd, string json) =>
        new() { Input = JsonNode.Parse(json)!.AsObject(), WorkingDirectory = cwd, StateDirectory = Path.Combine(cwd, ".state") };

    [Fact]
    public async Task An_external_stdio_server_lists_its_tools_once_then_starts_only_when_a_tool_is_called()
    {
        await using var app = new App();
        var log = Path.Combine(app.Box.Root, "mcp.log");
        var said = await app.Run("mcp server add", new JsonObject
        {
            ["name"] = "Fake Things", ["command"] = $"python3 '{FakeServer}'", ["env"] = new JsonArray($"FAKE_MCP_LOG={log}", "FAKE_MCP_GREETING=hi "),
        });
        Assert.Contains("4 tools (echo, picture, fail, Slow-Thing)", said!.ToString()); // both pages of the list
        Assert.Equal(["initialize", "notifications/initialized", "tools/list", "tools/list"], File.ReadAllLines(log));

        // Offered under External, with names models may use and risks from the server's hints.
        var tools = app.Host.ToolsFor(new AiToolScope("p", null, app.Box.Root)).Where(t => t.Pack.Id == "server-fake-things").ToList();
        Assert.Equal(["echo", "picture", "fail", "slow_thing"], tools.Select(t => t.Tool.Name));
        Assert.Equal([AiToolRisk.Read, AiToolRisk.Execute, AiToolRisk.Destructive, AiToolRisk.Execute], tools.Select(t => t.Tool.Risk));
        Assert.Equal("Says the text back.", tools[0].Tool.Snippet);
        Assert.Equal([false, true, true, true], tools.Select(t => t.Ask));

        // Stopped, it starts again for a call; environment values are never listed.
        await app.Run("mcp server stop", new JsonObject { ["server"] = "fake-things" });
        var listed = (JsonArray)(await app.Run("mcp servers", new JsonObject()))!;
        Assert.Equal("FAKE_MCP_LOG, FAKE_MCP_GREETING", listed[0]!["env"]!.ToString());
        Assert.DoesNotContain("hi ", listed.ToJsonString());
        Assert.False(listed[0]!["running"]!.GetValue<bool>());
        var echo = await tools[0].Tool.Run(Call(app.Box.Root, """{"text":"there"}"""));
        Assert.Equal("hi there", echo.Text);
        Assert.True(app.Host.Snapshot().Servers.ContainsKey("fake-things"));
        Assert.Contains("tools/call", File.ReadAllLines(log));

        var picture = await tools[1].Tool.Run(Call(app.Box.Root, "{}"));
        var file = Assert.Single(picture.Files);
        Assert.Equal("image/png", file.MimeType);
        Assert.Equal([0x89, 0x50, 0x4e, 0x47], File.ReadAllBytes(file.Path).Take(4));
        var fail = await tools[2].Tool.Run(Call(app.Box.Root, "{}"));
        Assert.True(fail.IsError);
        Assert.Equal("it broke", fail.Text);

        // The command line runs any tool too.
        Assert.Equal("hi you", (await app.Run("mcp call", new JsonObject { ["tool"] = "echo", ["input"] = """{"text":"you"}""" }))!.ToString());

        // Off: not offered, and stopped. Removed: gone.
        await app.Run("mcp server set", new JsonObject { ["server"] = "Fake Things", ["value"] = "off" });
        Assert.DoesNotContain(app.Host.ToolsFor(new AiToolScope("p", null, "")), t => t.Pack.Id == "server-fake-things");
        await app.Run("mcp server remove", new JsonObject { ["server"] = "fake-things" });
        Assert.Empty(app.Host.Snapshot().Servers);
    }

    [Fact]
    public async Task A_server_that_cannot_start_says_why_and_import_reads_an_mcp_json()
    {
        await using var app = new App();
        var said = await app.Run("mcp server add", new JsonObject { ["name"] = "broken", ["command"] = "sh -c 'echo nope >&2; exit 3'" });
        Assert.Contains("did not answer", said!.ToString());
        Assert.Contains("nope", said.ToString());

        var file = Path.Combine(app.Box.Root, "mcp.json");
        File.WriteAllText(file, $$"""
            { "mcpServers": {
                "fake": { "command": "python3", "args": ["{{FakeServer}}"], "env": { "FAKE_MCP_GREETING": "${HOME_NOT_SET:-yo} " } },
                "remote": { "type": "http", "url": "http://127.0.0.1:9/mcp", "headers": { "Authorization": "Bearer x" } },
                "old": { "type": "sse", "url": "http://127.0.0.1:9/sse" } } }
            """);
        var report = (JsonArray)(await app.Run("mcp server import", new JsonObject { ["file"] = file }))!;
        Assert.Equal(2, report.Count);
        Assert.Equal("fake (fake): 4 tools", report[0]!.ToString());
        Assert.StartsWith("remote (remote): did not answer", report[1]!.ToString());
        var echo = app.Host.ToolsFor(new AiToolScope("p", null, "")).First(t => t.Pack.Id == "server-fake" && t.Tool.Name == "echo");
        Assert.Equal("yo x", (await echo.Tool.Run(Call(app.Box.Root, """{"text":"x"}"""))).Text);
    }

    /// <summary>An MCP server over HTTP that answers with server-sent events and hands out a session.</summary>
    private sealed class HttpServer : HttpMessageHandler
    {
        public List<(string Method, string? Session, string? Version)> Seen { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var session = request.Headers.TryGetValues("Mcp-Session-Id", out var s) ? s.First() : null;
            var version = request.Headers.TryGetValues("MCP-Protocol-Version", out var v) ? v.First() : null;
            if (request.Method == HttpMethod.Delete) { Seen.Add(("DELETE", session, version)); return new HttpResponseMessage(HttpStatusCode.OK); }
            var message = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            var method = message["method"]?.ToString() ?? $"answer to {message["id"]}";
            Seen.Add((method, session, version));
            if (message["id"] is null || message["method"] is null) return new HttpResponseMessage(HttpStatusCode.Accepted);
            var id = message["id"]!.GetValue<long>();
            JsonObject result = method switch
            {
                "initialize" => new() { ["protocolVersion"] = "2025-03-26", ["serverInfo"] = new JsonObject { ["name"] = "web" } },
                "tools/list" => new() { ["tools"] = new JsonArray(new JsonObject { ["name"] = "lookup", ["description"] = "Looks up.", ["inputSchema"] = new JsonObject { ["type"] = "object" } }) },
                _ => new() { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "found " + message["params"]!["arguments"]!["q"] }) },
            };
            var answer = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString();
            HttpResponseMessage response;
            if (method == "tools/call")
            {
                // A ping from the server first, then the answer, as events.
                var ping = """{"jsonrpc":"2.0","id":"s1","method":"ping"}""";
                response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"event: message\ndata: {ping}\n\ndata: {answer}\n\n", Encoding.UTF8, "text/event-stream") };
            }
            else response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
            if (method == "initialize") response.Headers.Add("Mcp-Session-Id", "sess-1");
            return response;
        }
    }

    [Fact]
    public async Task Over_http_the_client_keeps_the_session_answers_pings_and_reads_event_streams()
    {
        var server = new HttpServer();
        var transport = new HttpTransport(new Uri("http://mcp.test/mcp"), new Dictionary<string, string> { ["Authorization"] = "Bearer t" }, server);
        var client = new McpClient(transport);
        await client.InitializeAsync("1.0", CancellationToken.None);
        Assert.Equal("web", client.ServerName);
        Assert.Equal("lookup", Assert.Single(await client.ListToolsAsync(CancellationToken.None)).Name);
        var result = await client.CallToolAsync("lookup", new JsonObject { ["q"] = "cats" }, CancellationToken.None);
        Assert.Equal("found cats", result.Content.Single()["text"]!.ToString());
        await client.DisposeAsync();

        Assert.Equal(["initialize", "notifications/initialized", "tools/list", "tools/call", "answer to s1", "DELETE"], server.Seen.Select(s => s.Method));
        Assert.Null(server.Seen[0].Session);
        Assert.All(server.Seen.Skip(1), s => Assert.Equal("sess-1", s.Session));
        Assert.Equal("2025-03-26", server.Seen[2].Version); // the version the server chose
    }

    /// <summary>`avamux mcp serve` against the app, as an agent would use it: stdin and stdout lines.</summary>
    private static async Task<List<JsonObject>> Serve(App app, string? chat, params JsonObject[] messages)
    {
        var input = new StringReader(string.Join('\n', messages.Select(m => m.ToJsonString())) + "\n");
        var output = new StringWriter();
        await McpServe.RunAsync(input, output, (command, args, _) => app.Services.Commands.ExecuteAsync(command, args)!, chat, app.Box.Root, "9.9");
        return output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject()).OrderBy(o => o["id"]!.GetValue<int>()).ToList();
    }

    private static JsonObject Rpc(int id, string method, JsonObject? p = null) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = p ?? new JsonObject() };

    [Fact]
    public async Task Mcp_serve_offers_other_agents_what_avamux_lets_them_have_and_runs_it_in_the_app()
    {
        await using var app = new App();
        File.WriteAllText(Path.Combine(app.Box.Paths.WikiDir, "Plans.md"), "# Plans\n\nPaint the shed.\n");

        // Off: nothing is offered and calls are refused.
        var off = await Serve(app, null, Rpc(1, "initialize", new JsonObject { ["protocolVersion"] = "2025-03-26" }), Rpc(2, "tools/list"), Rpc(3, "tools/call", new JsonObject { ["name"] = "wiki_read" }));
        Assert.Equal("2025-03-26", off[0]["result"]!["protocolVersion"]!.ToString());
        Assert.Equal("avamux", off[0]["result"]!["serverInfo"]!["name"]!.ToString());
        Assert.Empty(off[1]["result"]!["tools"]!.AsArray());
        Assert.True(off[2]["result"]!["isError"]!.GetValue<bool>());

        await app.Run("mcp clients", new JsonObject { ["value"] = "on" });
        var on = await Serve(app, null, Rpc(1, "tools/list"), Rpc(2, "tools/call", new JsonObject { ["name"] = "wiki_read", ["arguments"] = new JsonObject { ["path"] = "Plans" } }),
            Rpc(3, "resources/list"));
        var names = on[0]["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.ToString()).ToList();
        Assert.Contains("wiki_read", names);
        Assert.Contains("workloads", names);
        Assert.DoesNotContain("bash", names); // they have their own shell and files
        Assert.DoesNotContain("read", names);
        Assert.DoesNotContain("ask_user", names);
        var wikiRead = on[0]["result"]!["tools"]!.AsArray().First(t => t!["name"]!.ToString() == "wiki_read")!;
        Assert.True(wikiRead["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.Equal("object", wikiRead["inputSchema"]!["type"]!.ToString());
        Assert.Contains("Paint the shed.", on[1]["result"]!["content"]![0]!["text"]!.ToString());
        Assert.False(on[1]["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(-32601, on[2]["error"]!["code"]!.GetValue<int>());

        // Which tools is the user's choice, like a provider's.
        await app.Run("mcp set", new JsonObject { ["key"] = "pack:wiki", ["value"] = "off", ["provider"] = ToolHost.ClientsScope });
        var fewer = await Serve(app, null, Rpc(1, "tools/list"));
        Assert.DoesNotContain("wiki_read", fewer[0]["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.ToString()));
    }

    [Fact]
    public async Task A_claude_code_chat_with_avamux_tools_gets_them_through_mcp_serve_even_with_other_agents_off()
    {
        await using var app = new App();
        var config = JsonNode.Parse(AiService.AvamuxMcpConfig("chat-1"))!;
        var server = config["mcpServers"]!["avamux"]!;
        Assert.Equal("stdio", server["type"]!.ToString());
        Assert.Equal(["mcp", "serve", "--chat", "chat-1"], server["args"]!.AsArray().Select(a => a!.ToString()));

        Assert.False(app.Host.ClientsAllowed);
        var listed = await Serve(app, "chat-1", Rpc(1, "tools/list"));
        Assert.Contains("wiki_read", listed[0]["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.ToString()));

        // The provider setting, from the command line.
        app.Services.Ai.Put(new AiProviderConfig { Id = "cc", Kind = ClaudeCodeProvider.KindId, Name = "CC" });
        await app.Run("ai provider set", new JsonObject { ["provider"] = "cc", ["avamux-tools"] = "true" });
        Assert.Equal("true", app.Services.Ai.GetConfig("cc").Option(AiService.AvamuxToolsOption));
        await app.Run("ai provider set", new JsonObject { ["provider"] = "cc", ["avamux-tools"] = "false" });
        Assert.Equal("", app.Services.Ai.GetConfig("cc").Option(AiService.AvamuxToolsOption));
    }

    [Fact]
    public async Task A_claude_code_session_with_the_option_is_started_with_avamux_as_an_mcp_server()
    {
        using var box = new Sandbox();
        var log = Path.Combine(box.Root, "args.log");
        await using var app = new AppServices(box.Paths);
        app.Ai.Put(new AiProviderConfig
        {
            Id = "cc", Kind = ClaudeCodeProvider.KindId, Name = "CC", Command = AiTests.Fake("fake-claude.py"), Env = { ["FAKE_AGENT_LOG"] = log },
            Options = { [AiService.AvamuxToolsOption] = "true" },
        });
        var chat = app.Ai.Chats.Create(new AiChatRequest { ProviderId = "cc", WorkingDirectory = box.Root });
        await app.Ai.Chats.SendAsync(chat.Id, "hello").WaitAsync(TimeSpan.FromSeconds(30));
        var args = JsonNode.Parse(File.ReadAllLines(log)[0])!.AsArray().Select(a => a!.ToString()).ToList();
        var at = args.IndexOf("--mcp-config");
        Assert.True(at >= 0, string.Join(' ', args));
        Assert.Contains($"\"--chat\",\"{chat.Id}\"", args[at + 1]);
    }
}
