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
        private readonly HttpListener _listener = new();
        private readonly Task _loop;
        public int Port { get; }
        public string Url => $"http://127.0.0.1:{Port}";
        public List<JsonObject> Requests { get; } = [];
        public int DelayMs { get; set; }
        public int Status { get; set; } = 200;

        public FakeServer()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            _listener.Prefixes.Add(Url + "/");
            _listener.Start();
            _loop = Task.Run(LoopAsync);
        }

        public JsonArray LastMessages => (JsonArray)Requests[^1]["messages"]!;

        private async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); } catch { return; }
                _ = Task.Run(() => HandleAsync(ctx));
            }
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            var res = ctx.Response;
            try
            {
                var path = ctx.Request.Url!.AbsolutePath;
                if (path == "/health") { await Json(res, """{"status":"ok"}"""); return; }
                if (path == "/props") { await Json(res, """{"default_generation_settings":{"n_ctx":8192},"model_alias":"fake"}"""); return; }
                if (path == "/v1/models") { await Json(res, """{"data":[{"id":"fake-a"},{"id":"fake-b"}]}"""); return; }
                if (path != "/v1/chat/completions") { res.StatusCode = 404; res.Close(); return; }
                var body = JsonNode.Parse(await new StreamReader(ctx.Request.InputStream).ReadToEndAsync())!.AsObject();
                lock (Requests) Requests.Add(body);
                if (Status != 200) { res.StatusCode = Status; await Json(res, """{"error":{"message":"Loading model"}}"""); return; }
                var last = ((JsonArray)body["messages"]!).Last()!;
                var text = last["content"] is JsonArray parts ? parts[0]!["text"]!.ToString() : last["content"]!.ToString();
                res.ContentType = "text/event-stream";
                res.SendChunked = true;
                var w = new StreamWriter(res.OutputStream) { AutoFlush = true };
                async Task Send(object chunk) { await w.WriteAsync("data: " + System.Text.Json.JsonSerializer.Serialize(chunk) + "\n\n"); if (DelayMs > 0) await Task.Delay(DelayMs); }
                await Send(new { choices = new[] { new { delta = new { reasoning_content = "Hmm." } } } });
                foreach (var piece in new[] { "Echo: ", text })
                    await Send(new { choices = new[] { new { delta = new { content = piece } } } });
                await Send(new { choices = new[] { new { delta = new { }, finish_reason = "stop" } } });
                await Send(new { choices = Array.Empty<object>(), usage = new { prompt_tokens = 100, completion_tokens = 20 } });
                await w.WriteAsync("data: [DONE]\n\n");
                res.Close();
            }
            catch { try { res.Abort(); } catch { } }
        }

        private static async Task Json(HttpListenerResponse res, string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            res.ContentType = "application/json";
            await res.OutputStream.WriteAsync(bytes);
            res.Close();
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            _listener.Close();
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
