using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Avamux.Core;
using Avamux.Core.Ai;
using Avamux.Core.Workloads;
using Avamux.Plugins;

namespace Avamux.Tests;

/// <summary>The avamux harness: avamux holds the conversation and talks to an OpenAI-compatible server itself.</summary>
public class HarnessTests
{
    /// <summary>
    /// A stand-in for llama-server's chat API: records every request, and streams back thinking, "Echo: " plus the last
    /// user message, and usage. FAKE_SLOW makes it wait between pieces (to be stopped mid-reply).
    /// </summary>
    public sealed class FakeServer : IAsyncDisposable
    {
        // A plain socket server (not HttpListener, whose managed version can fail to close when tests run side by side):
        // one request per connection, answered and closed.
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        public int Port { get; }
        public string Url => $"http://127.0.0.1:{Port}";
        public List<JsonObject> Requests { get; } = [];
        public int DelayMs { get; set; }
        /// <summary>Replies to give instead of the echo, in order: text, or a call of a tool with its arguments.</summary>
        public Queue<(string? Text, string? Tool, string? Args)> Script { get; } = new();
        public int Status { get; set; } = 200;
        /// <summary>The next chat request is refused as too big for the context window (once).</summary>
        public bool OverflowOnce { get; set; }
        /// <summary>Say how far the prompt is read first, as llama-server does when asked (return_progress).</summary>
        public bool PromptProgress { get; set; }
        /// <summary>Summaries asked for (requests with stream false).</summary>
        public List<JsonObject> Summaries { get; } = [];

        public FakeServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(LoopAsync);
        }

        public JsonArray LastMessages => (JsonArray)Requests[^1]["messages"]!;

        private async Task LoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); } catch { return; }
                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.UTF8, false, 1, leaveOpen: true);
                var first = await reader.ReadLineAsync() ?? "";
                var path = first.Split(' ') is { Length: > 1 } parts ? parts[1].Split('?')[0] : "/";
                var length = 0;
                while (await reader.ReadLineAsync() is { Length: > 0 } header)
                    if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(header[15..].Trim());
                var buffer = new char[length];
                var read = 0;
                while (read < length) { var n = await reader.ReadAsync(buffer, read, length - read); if (n == 0) break; read += n; }
                var w = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\r\n" };
                async Task Json(int status, string json)
                {
                    var bytes = Encoding.UTF8.GetByteCount(json);
                    await w.WriteAsync($"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {bytes}\r\nConnection: close\r\n\r\n{json}");
                }
                if (path == "/health") { await Json(200, """{"status":"ok"}"""); return; }
                if (path == "/props") { await Json(200, """{"default_generation_settings":{"n_ctx":8192},"model_alias":"fake"}"""); return; }
                if (path == "/v1/models") { await Json(200, """{"data":[{"id":"fake-a"},{"id":"fake-b"}]}"""); return; }
                if (path != "/v1/chat/completions") { await Json(404, "{}"); return; }
                var body = JsonNode.Parse(new string(buffer, 0, read))!.AsObject();
                if (body["stream"]?.GetValue<bool>() == false)
                {
                    lock (Summaries) Summaries.Add(body);
                    await Json(200, System.Text.Json.JsonSerializer.Serialize(new { choices = new[] { new { message = new { role = "assistant", content = $"<think>hm</think>SUMMARY {Summaries.Count}" } } } }));
                    return;
                }
                if (OverflowOnce)
                {
                    OverflowOnce = false;
                    await Json(400, "{\"error\":{\"message\":\"the request exceeds the available context size, try increasing it\"}}");
                    return;
                }
                lock (Requests) Requests.Add(body);
                if (Status != 200) { await Json(Status, """{"error":{"message":"Loading model"}}"""); return; }
                var last = ((JsonArray)body["messages"]!).Last()!;
                var text = last["content"] is JsonArray parts2 ? parts2[0]!["text"]!.ToString() : last["content"]?.ToString() ?? "";
                await w.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n");
                async Task Send(object chunk) { await w.WriteAsync("data: " + System.Text.Json.JsonSerializer.Serialize(chunk) + "\n\n"); if (DelayMs > 0) await Task.Delay(DelayMs); }
                if (PromptProgress && body["return_progress"]?.GetValue<bool>() == true)
                {
                    await Send(new { choices = Array.Empty<object>(), prompt_progress = new { total = 1000, cache = 200, processed = 600, time_ms = 2000 } });
                    await Send(new { choices = Array.Empty<object>(), prompt_progress = new { total = 1000, cache = 200, processed = 1000, time_ms = 4000 } });
                }
                (string? Text, string? Tool, string? Args) next = (null, null, null);
                lock (Script) if (Script.Count > 0) next = Script.Dequeue();
                if (next.Tool is { } tool)
                {
                    var id = "call_" + Requests.Count;
                    await Send(new { choices = new[] { new { delta = new { tool_calls = new[] { new { index = 0, id, type = "function", function = new { name = tool, arguments = "" } } } } } } });
                    await Send(new { choices = new[] { new { delta = new { tool_calls = new[] { new { index = 0, function = new { arguments = next.Args ?? "{}" } } } } } } });
                    await Send(new { choices = new[] { new { delta = new { }, finish_reason = "tool_calls" } } });
                }
                else
                {
                    await Send(new { choices = new[] { new { delta = new { reasoning_content = "Hmm." } } } });
                    foreach (var piece in next.Text is { } said ? new[] { said } : new[] { "Echo: ", text })
                        await Send(new { choices = new[] { new { delta = new { content = piece } } } });
                    await Send(new { choices = new[] { new { delta = new { }, finish_reason = "stop" } } });
                }
                await Send(new { choices = Array.Empty<object>(), usage = new { prompt_tokens = 100, completion_tokens = 20 } });
                await w.WriteAsync("data: [DONE]\n\n");
            }
            catch { /* the client went away (a stopped reply) */ }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await _loop; } catch { }
        }
    }

    private sealed class Box : IAsyncDisposable
    {
        public Sandbox Sandbox { get; } = new();
        public AppServices App { get; }
        public FakeServer Server { get; } = new();
        public ChatService Chats => App.Ai.Chats;

        public Box()
        {
            App = new AppServices(Sandbox.Paths);
            App.Ai.Put(new AiProviderConfig { Id = "h", Kind = HarnessProvider.KindId, Name = "Harness", Model = $"url:{Server.Url}|fake-a" });
        }

        public async ValueTask DisposeAsync() { await App.DisposeAsync(); await Server.DisposeAsync(); Sandbox.Dispose(); }
    }

    private static string Content(JsonNode m) => m["content"] is JsonArray parts ? parts[0]!["text"]!.ToString() : m["content"]!.ToString();
    private static List<string> Roles(JsonArray messages) => messages.Select(m => m!["role"]!.ToString()).ToList();

    [Fact]
    public async Task A_harness_chat_streams_thinking_and_text_and_gives_the_whole_conversation_each_turn()
    {
        await using var b = new Box();
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h", SystemPrompt = "Be brief." });
        await b.Chats.SendAsync(chat.Id, "one").WaitAsync(TimeSpan.FromSeconds(20));
        var thread = ChatService.Thread(chat);
        Assert.Equal("Echo: one", thread[1].Text);
        Assert.Equal("Hmm.", thread[1].Thinking);
        Assert.Equal(120, chat.ContextTokens);
        Assert.Equal(8192, chat.ContextWindow);

        await b.Chats.SendAsync(chat.Id, "two").WaitAsync(TimeSpan.FromSeconds(20));
        var sent = b.Server.LastMessages;
        Assert.Equal(["system", "user", "assistant", "user"], Roles(sent));
        Assert.Equal(["Be brief.", "one", "Echo: one", "two"], sent.Select(m => Content(m!)));
        var body = b.Server.Requests[^1];
        Assert.Equal("fake-a", body["model"]!.ToString());
        Assert.True(body["stream"]!.GetValue<bool>());
        Assert.True(body["cache_prompt"]!.GetValue<bool>()); // a local llama.cpp server keeps its prompt cache
    }

    [Fact]
    public async Task A_long_prompt_says_how_far_it_has_been_read_until_the_reply_begins()
    {
        await using var b = new Box();
        b.Server.PromptProgress = true;
        var session = b.App.Ai.Harness.StartSession(new AiSessionOptions { Provider = b.App.Ai.GetConfig("h"), WorkingDirectory = b.Sandbox.Root });
        var said = new List<AiProgress>();
        session.Event += e => { if (e is AiProgress p) lock (said) said.Add(p); };
        await session.SendAsync(new AiUserMessage { Text = "hello" }).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("Reading the conversation: 400 of 800 new tokens (200 kept from before), 200 a second", said[0].Text);
        Assert.Equal(0.5, said[0].Fraction);
        Assert.Null(said[^1].Text); // gone once it is read
        await session.DisposeAsync();
    }

    [Fact]
    public async Task An_edited_reply_is_what_the_model_sees_next()
    {
        await using var b = new Box();
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h" });
        await b.Chats.SendAsync(chat.Id, "one");
        Assert.True(b.Chats.CanEditReplies(chat.Id));
        b.Chats.EditReply(chat.Id, ChatService.Thread(chat)[1].Id, "Something else entirely.");
        await b.Chats.SendAsync(chat.Id, "two");
        Assert.Equal(["one", "Something else entirely.", "two"], b.Server.LastMessages.Select(m => Content(m!)));
    }

    [Fact]
    public async Task Editing_a_message_branches_and_each_branch_continues_with_its_own_history()
    {
        await using var b = new Box();
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h" });
        await b.Chats.SendAsync(chat.Id, "one");
        await b.Chats.SendAsync(chat.Id, "two");
        var second = ChatService.Thread(chat)[2];
        await b.Chats.EditAndResendAsync(chat.Id, second.Id, "TWO");
        Assert.Equal(["one", "Echo: one", "TWO"], b.Server.LastMessages.Select(m => Content(m!)));
        Assert.Equal(2, ChatService.Versions(chat, ChatService.Thread(chat)[2]).Count);

        // Back on the first version, the conversation goes on from "two", not "TWO".
        b.Chats.SelectVersion(chat.Id, second.Id);
        await b.Chats.SendAsync(chat.Id, "three");
        Assert.Equal(["one", "Echo: one", "two", "Echo: two", "three"], b.Server.LastMessages.Select(m => Content(m!)));

        // Retry writes the last reply again from the same history.
        await b.Chats.RetryAsync(chat.Id, ChatService.Thread(chat)[^1].Id);
        Assert.Equal(["one", "Echo: one", "two", "Echo: two", "three"], b.Server.LastMessages.Select(m => Content(m!)));
    }

    [Fact]
    public async Task A_chat_continues_after_a_restart_with_the_history_avamux_kept()
    {
        await using var b = new Box();
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h" });
        await b.Chats.SendAsync(chat.Id, "one");
        await b.App.Ai.Chats.DisposeAsync();
        var again = new ChatService(b.App, b.App.Ai);
        await again.SendAsync(chat.Id, "two");
        Assert.Equal(["one", "Echo: one", "two"], b.Server.LastMessages.Select(m => Content(m!)));
        await again.DisposeAsync();
    }

    [Fact]
    public async Task Pictures_go_as_pictures_and_thinking_can_be_switched_off()
    {
        await using var b = new Box();
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h", Effort = "off" });
        var png = Path.Combine(b.Sandbox.Root, "dot.png");
        await File.WriteAllBytesAsync(png, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="));
        var att = b.Chats.Attach(chat.Id, png);
        await b.Chats.SendAsync(chat.Id, "what is this", [att]);
        var parts = (JsonArray)b.Server.LastMessages[^1]!["content"]!;
        Assert.Equal("image_url", parts[1]!["type"]!.ToString());
        Assert.StartsWith("data:image/png;base64,", parts[1]!["image_url"]!["url"]!.ToString());
        Assert.False(b.Server.Requests[^1]["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());

        // Later turns still carry the picture: the model sees the conversation as it was.
        await b.Chats.SendAsync(chat.Id, "and now?");
        Assert.IsType<JsonArray>(b.Server.LastMessages[0]!["content"]);
    }

    [Fact]
    public async Task Stopping_a_reply_leaves_it_out_of_what_the_next_turn_sends()
    {
        await using var b = new Box();
        b.Server.DelayMs = 400;
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h" });
        var sending = b.Chats.SendAsync(chat.Id, "long one");
        var until = DateTime.UtcNow.AddSeconds(10);
        while (ChatService.Thread(chat).LastOrDefault()?.Thinking is null && DateTime.UtcNow < until) await Task.Delay(20);
        await b.Chats.StopAsync(chat.Id);
        await sending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(ChatService.Thread(chat)[1].Stopped);

        b.Server.DelayMs = 0;
        await b.Chats.SendAsync(chat.Id, "short");
        Assert.Equal(["short"], b.Server.LastMessages.Select(m => Content(m!)));
    }

    [Fact]
    public async Task A_server_that_is_not_running_or_still_loading_says_so()
    {
        await using var b = new Box();
        b.App.Workloads.PutProfile(new WorkloadProfile { Id = "nobody", Name = "Nobody home", Kind = WorkloadProfile.LlamaCpp, Binary = "/bin/true", Port = 1, Group = "" });
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h", Model = "profile:nobody" });
        await b.Chats.SendAsync(chat.Id, "hello");
        Assert.Contains("Nobody home is not running", ChatService.Thread(chat)[1].Error);
        // The chat page offers to start it: the harness names the port the profile serves on.
        var check = await b.App.Workloads.CheckEndpointAsync(b.App.Ai.GetConfig("h"), "profile:nobody");
        Assert.Equal(1, check!.Port);

        b.Server.Status = 503;
        var other = b.Chats.Create(new AiChatRequest { ProviderId = "h" });
        await b.Chats.SendAsync(other.Id, "hello");
        Assert.Contains("Loading model", ChatService.Thread(other)[1].Error);
    }

    [Fact]
    public async Task The_model_list_has_profiles_and_the_models_of_listed_endpoints()
    {
        await using var b = new Box();
        b.App.Workloads.PutProfile(new WorkloadProfile { Id = "mine", Name = "My model", Kind = WorkloadProfile.LlamaCpp, Binary = "/bin/true", Port = 1, Context = 32768, Group = "" });
        b.App.Workloads.PutProfile(new WorkloadProfile { Id = "talk", Name = "Speech", Kind = WorkloadProfile.LlamaCpp, Binary = "/opt/whisper.cpp/whisper-server", Port = 2, Group = "" });
        var config = b.App.Ai.GetConfig("h");
        config.Options["endpoints"] = b.Server.Url + "/v1";
        b.App.Ai.Put(config);
        var models = await b.App.Ai.ModelsAsync("h");
        var mine = Assert.Single(models, m => m.Id == "profile:mine");
        Assert.Equal(32768, mine.ContextWindow);
        Assert.Equal("not running", mine.Note);
        Assert.DoesNotContain(models, m => m.Id == "profile:talk"); // whisper is not a chat model
        Assert.Contains(models, m => m.Id == $"url:{b.Server.Url}|fake-b");
    }

    /// <summary>Another machine's chat models, reached through its own client (as a plugin's gateway would, with its token).</summary>
    private sealed class FakeMachine(string url) : IRemoteChatServer, IDisposable
    {
        private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
        public int Sent;
        public int Listed;
        public string Id => "box";
        public string Name => "Fake box";
        public string BaseUrl => url;
        public Task<IReadOnlyList<RemoteChatModel>> ListAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref Listed);
            return Task.FromResult<IReadOnlyList<RemoteChatModel>>([new("big", "Big", 4096, Heavy: true), new("small", "Small")]);
        }
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Sent);
            request.Headers.Add("X-Token", "secret");
            return _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        public void Dispose() => _http.Dispose();
    }

    [Fact]
    public async Task Another_machines_chat_models_are_listed_and_talked_to_through_it()
    {
        await using var b = new Box();
        using var machine = new FakeMachine(b.Server.Url);
        using var hook = b.App.Ai.RemoteChats.Add(machine);
        var models = await b.App.Ai.ModelsAsync("h");
        var big = Assert.Single(models, m => m.Id == "remote:box|big");
        Assert.Equal("Big (Fake box)", big.Name);
        Assert.Equal(4096, big.ContextWindow);
        Assert.Contains("whole machine", big.Note);
        Assert.Contains(models, m => m.Id == "remote:box|small");
        Assert.Equal("Big (Fake box)", b.App.Ai.ModelLabel("h", "remote:box|big"));
        await b.App.Ai.ModelsAsync("h");
        Assert.Equal(1, machine.Listed); // asked once a minute, not each time the list is shown

        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h", Model = "remote:box|big" });
        await b.Chats.SendAsync(chat.Id, "hello").WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("Echo: hello", ChatService.Thread(chat)[1].Text);
        Assert.Equal(1, machine.Sent);
        Assert.Equal("big", b.Server.Requests[^1]["model"]!.ToString());
        Assert.Equal(4096, chat.ContextWindow); // what the machine said, not this machine's /props
    }

    [Fact]
    public async Task A_chat_on_a_machine_that_is_gone_says_so()
    {
        await using var b = new Box();
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h", Model = "remote:nowhere|big" });
        await b.Chats.SendAsync(chat.Id, "hello").WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Contains("cannot reach 'nowhere'", ChatService.Thread(chat)[1].Error);
    }

    [Fact]
    public async Task A_profile_whose_port_serves_another_model_is_not_running()
    {
        await using var b = new Box();
        // Two profiles on the fake server's port: it answers as "fake" (its /props alias), so only that one is running.
        b.App.Workloads.PutProfile(new WorkloadProfile { Id = "fake", Name = "Fake", Kind = WorkloadProfile.LlamaCpp, Binary = "/bin/true", Alias = "fake", Port = b.Server.Port, Group = "" });
        b.App.Workloads.PutProfile(new WorkloadProfile { Id = "other", Name = "Other model", Kind = WorkloadProfile.LlamaCpp, Binary = "/bin/true", Model = "/m/Other-Q4_K_M.gguf", Port = b.Server.Port, Group = "" });

        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h", Model = "profile:other" });
        await b.Chats.SendAsync(chat.Id, "hello");
        Assert.Contains("Other model is not running", ChatService.Thread(chat)[1].Error);
        Assert.Contains("serving fake", ChatService.Thread(chat)[1].Error);
        Assert.Empty(b.Server.Requests); // nothing was sent to the wrong model

        var check = await b.App.Workloads.CheckEndpointAsync(b.App.Ai.GetConfig("h"), "profile:other");
        Assert.False(check!.Answering);
        Assert.Equal("fake", check.Serving);
        Assert.True((await b.App.Workloads.CheckEndpointAsync(b.App.Ai.GetConfig("h"), "profile:fake"))!.Answering);

        var right = b.Chats.Create(new AiChatRequest { ProviderId = "h", Model = "profile:fake" });
        await b.Chats.SendAsync(right.Id, "hello");
        Assert.Equal("Echo: hello", ChatService.Thread(right)[1].Text);
    }

    [Fact]
    public void The_avamux_provider_is_offered_once_to_existing_setups()
    {
        using var sandbox = new Sandbox();
        File.WriteAllText(sandbox.Paths.StateFile("ai-providers"), """{"Providers":[{"Id":"claude-code","Kind":"claude-code","Name":"Claude Code"}]}""");
        var app = new AppServices(sandbox.Paths);
        Assert.Contains(app.Ai.Configs, c => c.Kind == HarnessProvider.KindId);
        app.Ai.Remove("avamux");
        app.DisposeAsync().AsTask().Wait();
        var again = new AppServices(sandbox.Paths);
        Assert.DoesNotContain(again.Ai.Configs, c => c.Kind == HarnessProvider.KindId); // removing it sticks
        again.DisposeAsync().AsTask().Wait();
    }
}
