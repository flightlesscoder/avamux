extern alias mcp;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avamux.Core;
using Avamux.Core.Ai;
using Avamux.Plugins;
using mcp::Avamux.Plugins.Mcp;
using mcp::Avamux.Plugins.Mcp.Packs;

namespace Avamux.Tests;

/// <summary>The MCP plugin's packs beyond files and the shell: the web, workloads, avamux itself, and asking the user.</summary>
public class McpPackTests
{
    private static AiToolCall Call(string cwd, string json, string? chat = null, Func<IReadOnlyList<AiQuestion>, CancellationToken, Task<IReadOnlyDictionary<string, string>>>? ask = null) =>
        new() { Input = JsonNode.Parse(json)!.AsObject(), WorkingDirectory = cwd, StateDirectory = Path.Combine(cwd, ".state"), ChatId = chat, AskUser = ask };

    /// <summary>avamux with the plugin installed and on.</summary>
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

        public AiTool Tool(string name) => Services.Plugins.ToolPacks().SelectMany(p => p.Tools).Single(t => t.Name == name);
        public Task<AiToolResult> Run(string name, string json, string? chat = null) => Tool(name).Run(Call(Box.Root, json, chat));

        public async ValueTask DisposeAsync() { await Services.DisposeAsync(); Box.Dispose(); }
    }

    private sealed class Pages(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Asked { get; } = [];
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            Asked.Add(request);
            var response = answer(request);
            response.RequestMessage ??= request;
            return response;
        }
    }

    private static HttpResponseMessage Html(string html) => new(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    [Fact]
    public async Task Fetch_gives_a_pages_main_part_as_markdown_in_parts_and_pictures_as_pictures()
    {
        using var box = new Sandbox();
        var body = string.Join("\n", Enumerable.Range(1, 2400).Select(i => $"<p>Paragraph {i}</p>"));
        var handler = new Pages(r => r.RequestUri!.AbsolutePath switch
        {
            "/article" => Html($$"""
                <html><head><title>The Title</title><style>p { color: red }</style><script>alert(1)</script></head>
                <body><nav><a href="/">Home</a> <a href="/about">About</a></nav>
                <main><h1>The Title</h1><p>Read the <a href="/docs/guide">guide</a> first.</p><ul><li>one</li><li>two</li></ul>
                <pre><code>let x = 1;</code></pre>{{body}}</main><footer>© someone</footer></body></html>
                """),
            "/cat.png" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0x89, 0x50, 0x4e, 0x47, 0, 1, 2]) { Headers = { ContentType = new("image/png") } } },
            "/data.json" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"a":1}""", Encoding.UTF8, "application/json") },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("no such page", Encoding.UTF8, "text/plain") },
        });
        var fetch = WebPack.Create(_ => null, handler).Tools.Single(t => t.Name == "fetch");

        var first = await fetch.Run(Call(box.Root, """{"url":"example.test/article"}"""));
        Assert.False(first.IsError);
        Assert.StartsWith("URL: https://example.test/article\n\n# The Title", first.Text);
        Assert.Contains("Read the [guide](https://example.test/docs/guide) first.", first.Text);
        Assert.Contains("- one", first.Text);
        Assert.Contains("let x = 1;", first.Text);
        Assert.DoesNotContain("alert(1)", first.Text);
        Assert.DoesNotContain("color: red", first.Text);
        Assert.DoesNotContain("About", first.Text); // the menu
        Assert.DoesNotContain("someone", first.Text); // the footer
        Assert.Matches(@"\[Lines 1–2000 of \d+\. Use offset=2001 to read on\.\]$", first.Text);

        // Reading on does not fetch again.
        var rest = first;
        for (var offset = 2001; rest.Text.Contains("Use offset=", StringComparison.Ordinal); offset += 2000)
            rest = await fetch.Run(Call(box.Root, $$"""{"url":"https://example.test/article","offset":{{offset}}}"""));
        Assert.EndsWith("Paragraph 2400", rest.Text);
        Assert.Single(handler.Asked, r => r.RequestUri!.AbsolutePath == "/article");

        var picture = await fetch.Run(Call(box.Root, """{"url":"https://example.test/cat.png"}"""));
        var file = Assert.Single(picture.Files);
        Assert.Equal("image/png", file.MimeType);
        Assert.True(File.Exists(file.Path));

        Assert.EndsWith("""{"a":1}""", (await fetch.Run(Call(box.Root, """{"url":"https://example.test/data.json"}"""))).Text);
        var missing = await fetch.Run(Call(box.Root, """{"url":"https://example.test/gone"}"""));
        Assert.True(missing.IsError);
        Assert.Contains("404", missing.Text);
        Assert.True((await fetch.Run(Call(box.Root, """{"url":"file:///etc/passwd"}"""))).IsError);
    }

    [Fact]
    public async Task Web_search_reads_duckduckgo_and_a_searxng_server_when_one_is_set()
    {
        using var box = new Sandbox();
        const string ddg = """
            <div class="result results_links result--ad"><a class="result__a" href="https://ads.example/">An ad</a></div>
            <div class="result results_links"><h2><a class="result__a" href="//duckduckgo.com/l/?uddg=https%3A%2F%2Favalonia.example%2Fdocs%3Fa%3D1&amp;rut=x">Avalonia <b>docs</b></a></h2>
              <a class="result__snippet">Cross-platform   UI for .NET.</a></div>
            <div class="result results_links"><a class="result__a" href="https://second.example/">Second</a></div>
            """;
        string? searxng = null;
        var handler = new Pages(r => r.RequestUri!.Host switch
        {
            "html.duckduckgo.com" => Html(ddg),
            "searx.test" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"results":[{"title":"From SearXNG","url":"https://s.example/","content":"A snippet."}]}""", Encoding.UTF8, "application/json"),
            },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var search = WebPack.Create(key => key == WebPack.SearxngOption ? searxng : null, handler).Tools.Single(t => t.Name == "web_search");

        var hits = await search.Run(Call(box.Root, """{"query":"avalonia docs"}"""));
        Assert.Equal("1. Avalonia docs\n   https://avalonia.example/docs?a=1\n   Cross-platform UI for .NET.\n\n2. Second\n   https://second.example/", hits.Text);
        Assert.Equal("q=avalonia+docs&kl=wt-wt", handler.Bodies[0]);

        searxng = "http://searx.test:8888/";
        hits = await search.Run(Call(box.Root, """{"query":"x y","count":3}"""));
        Assert.Equal("1. From SearXNG\n   https://s.example/\n   A snippet.", hits.Text);
        Assert.Equal("http://searx.test:8888/search?format=json&q=x%20y", handler.Asked[^1].RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task The_plugin_option_for_searxng_is_kept_and_shown()
    {
        await using var app = new App();
        await app.Services.Commands.ExecuteAsync("mcp option", new JsonObject { ["key"] = "searxngurl", ["value"] = "http://localhost:8888" });
        var host = Assert.IsType<ToolHost>(app.Services.Ai.ToolHost);
        Assert.Equal("http://localhost:8888", host.Option(WebPack.SearxngOption));
        var shown = await app.Services.Commands.ExecuteAsync("mcp option", new JsonObject());
        Assert.Equal("http://localhost:8888", shown["result"]![0]!["value"]!.ToString());
        Assert.Equal("http://localhost:8888", new ToolHost(Path.Combine(app.Box.Paths.DataDir, "plugin-data", "mcp"), () => []).Option(WebPack.SearxngOption));
        await app.Services.Commands.ExecuteAsync("mcp option", new JsonObject { ["key"] = "searxngUrl", ["value"] = "" });
        Assert.Null(host.Option(WebPack.SearxngOption));
        Assert.False((await app.Services.Commands.ExecuteAsync("mcp option", new JsonObject { ["key"] = "nope", ["value"] = "1" }))["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Wiki_tools_write_read_and_search_pages_exactly_as_written()
    {
        await using var app = new App();
        var write = await app.Run("wiki_write", """{"path":"Notes/Router","content":"# Router\n\nThe admin page is C:\\new\\thing, not \\n.\n"}""");
        Assert.False(write.IsError, write.Text);
        var read = await app.Run("wiki_read", """{"path":"Notes/Router"}""");
        Assert.Equal("# Router\n\nThe admin page is C:\\new\\thing, not \\n.", read.Text);
        await app.Run("wiki_write", """{"path":"Notes/Router.md","content":"More.","append":true}""");
        Assert.EndsWith("not \\n.\nMore.", (await app.Run("wiki_read", """{"path":"Notes/Router"}""")).Text);
        Assert.Contains("Notes/Router.md", (await app.Run("wiki_search", """{"query":"admin page"}""")).Text);
        Assert.Contains("Notes/Router.md", (await app.Run("wiki_list", "{}")).Text);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(app.Box.Root, ".state", "tool-input")));
        var missing = await app.Run("wiki_read", """{"path":"Nope"}""");
        Assert.True(missing.IsError);
    }

    [Fact]
    public async Task Terminal_tools_open_a_tab_run_a_command_in_it_and_read_it()
    {
        await using var app = new App();
        var opened = await app.Run("terminal_new", """{"command":"echo made-by-the-model","name":"model tab"}""");
        Assert.False(opened.IsError, opened.Text);
        Assert.Contains("Running: echo made-by-the-model", opened.Text);
        var id = opened.Text.Split('\n').First(l => l.StartsWith("id: "))[4..];
        Assert.Contains(id, (await app.Run("terminal_list", "{}")).Text);
        var until = DateTime.UtcNow.AddSeconds(15);
        string text;
        do
        {
            await Task.Delay(100);
            text = (await app.Run("terminal_read", $$"""{"id":"{{id}}"}""")).Text;
        }
        while (text.Split('\n').Count(l => l.Contains("made-by-the-model")) < 2 && DateTime.UtcNow < until);
        Assert.True(text.Split('\n').Count(l => l.Contains("made-by-the-model")) >= 2, text); // the command line and what it printed
        Assert.True((await app.Run("terminal_send", """{"id":"no-such-tab","text":"x"}""")).IsError);
    }

    [Fact]
    public async Task Workload_tools_read_freely_and_changing_what_runs_asks_first()
    {
        await using var app = new App();
        Assert.False((await app.Run("model_profiles", "{}")).IsError);
        Assert.False((await app.Run("workloads", "{}")).IsError);
        Assert.True((await app.Run("workload_start", """{"profile":"no-such-profile"}""")).IsError);
        var offered = app.Services.Ai.ToolHost!.ToolsFor(new AiToolScope("p", null, app.Box.Root));
        Assert.Equal(["workload_start", "workload_stop"], offered.Where(t => t.Pack.Id == "workloads" && t.Ask).Select(t => t.Tool.Name));
        Assert.Equal(["browser_open", "browser_goto", "browser_click", "browser_fill", "browser_type", "browser_press"], offered.Where(t => t.Pack.Id == "browser" && t.Ask).Select(t => t.Tool.Name));
        Assert.Contains(offered, t => t.Tool.Name == "ask_user" && !t.Ask);
        Assert.Contains(offered, t => t.Tool.Name == "fetch" && t.Ask);
    }

    [Fact]
    public async Task Ask_user_takes_a_question_or_several_and_says_when_nobody_can_be_asked()
    {
        using var box = new Sandbox();
        var ask = ConversationPack.Create(null!).Tools.Single(t => t.Name == "ask_user");
        IReadOnlyList<AiQuestion>? asked = null;
        var one = await ask.Run(Call(box.Root, """{"question":"Which port?","options":["8080",{"label":"9090","description":"the other one"}]}""", "c",
            (q, _) => { asked = q; return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["Which port?"] = "9090" }); }));
        Assert.Equal("The user answered: 9090", one.Text);
        var question = Assert.Single(asked!);
        Assert.Equal(["8080", "9090"], question.Options.Select(o => o.Label));
        Assert.Equal("the other one", question.Options[1].Description);

        var many = await ask.Run(Call(box.Root, """{"questions":[{"question":"A?"},{"question":"B?","options":"x, y","multi_select":true}]}""", "c",
            (q, _) => { asked = q; return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["A?"] = "yes" }); }));
        Assert.Equal("The user answered:\n\nA?\n→ yes\n\nB?\n→ (no answer)", many.Text);
        Assert.True(asked![1].MultiSelect);
        Assert.Equal(["x", "y"], asked[1].Options.Select(o => o.Label));

        Assert.True((await ask.Run(Call(box.Root, """{"question":"Anyone?"}"""))).IsError);
        Assert.True((await ask.Run(Call(box.Root, "{}", "c", (_, _) => throw new InvalidOperationException()))).IsError);
    }

    [Fact]
    public async Task In_a_chat_ask_user_shows_a_question_answered_from_the_command_line_and_the_model_gets_the_answer()
    {
        await using var server = new HarnessTests.FakeServer();
        await using var app = new App();
        app.Services.Ai.Put(new AiProviderConfig { Id = "h", Kind = HarnessProvider.KindId, Name = "Harness", Model = $"url:{server.Url}|m" });
        var chat = app.Services.Ai.Chats.Create(new AiChatRequest { ProviderId = "h", WorkingDirectory = app.Box.Root });
        server.Script.Enqueue((null, "ask_user", """{"question":"Which router?","options":["the gateway","the access point"]}"""));
        server.Script.Enqueue(("Looking at the access point.", null, null));
        var sending = app.Services.Ai.Chats.SendAsync(chat.Id, "check the router");

        var until = DateTime.UtcNow.AddSeconds(15);
        while (app.Services.Ai.Chats.Requests(chat.Id).Count == 0 && DateTime.UtcNow < until) await Task.Delay(20);
        var request = Assert.IsType<AiQuestionRequest>(Assert.Single(app.Services.Ai.Chats.Requests(chat.Id)).Request);
        Assert.Equal("Which router?", request.Questions.Single().Question);
        var listed = await app.Services.Commands.ExecuteAsync("ai chat requests", new JsonObject { ["chat"] = chat.Id });
        Assert.Equal("question", listed["result"]![0]!["kind"]!.ToString());
        var answered = await app.Services.Commands.ExecuteAsync("ai chat answer", new JsonObject { ["chat"] = chat.Id, ["request"] = request.Id, ["decision"] = "the access point" });
        Assert.True(answered["ok"]!.GetValue<bool>(), answered.ToJsonString());
        await sending.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal("The user answered: the access point", ChatService.Thread(chat)[1].Tools.Single().Output);
        Assert.Equal("The user answered: the access point", server.LastMessages[^1]!["content"]!.ToString());
        Assert.Empty(app.Services.Ai.Chats.Requests(chat.Id));
    }

    [Fact]
    public async Task Stopping_while_ask_user_waits_withdraws_the_question()
    {
        await using var server = new HarnessTests.FakeServer();
        await using var app = new App();
        app.Services.Ai.Put(new AiProviderConfig { Id = "h", Kind = HarnessProvider.KindId, Name = "Harness", Model = $"url:{server.Url}|m" });
        var chat = app.Services.Ai.Chats.Create(new AiChatRequest { ProviderId = "h", WorkingDirectory = app.Box.Root });
        server.Script.Enqueue((null, "ask_user", """{"question":"Well?"}"""));
        var sending = app.Services.Ai.Chats.SendAsync(chat.Id, "go");
        var until = DateTime.UtcNow.AddSeconds(15);
        while (app.Services.Ai.Chats.Requests(chat.Id).Count == 0 && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.Single(app.Services.Ai.Chats.Requests(chat.Id));
        await app.Services.Ai.Chats.StopAsync(chat.Id);
        await sending.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Empty(app.Services.Ai.Chats.Requests(chat.Id));
    }
}
