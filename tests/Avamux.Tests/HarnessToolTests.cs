using System.Text.Json.Nodes;
using Avamux.Core;
using Avamux.Core.Ai;
using Avamux.Plugins;

namespace Avamux.Tests;

/// <summary>The avamux harness running tools: the loop, asking before risky ones, the system prompt, and history.</summary>
public class HarnessToolTests
{
    /// <summary>Stands in for the MCP plugin: hands out a fixed set of tools.</summary>
    private sealed class Host(params AiToolPack[] packs) : IAiToolHost
    {
        public IReadOnlyList<AiOfferedTool> ToolsFor(AiToolScope scope) => packs.SelectMany(p => p.Tools.Select(t => new AiOfferedTool(t, p))).ToList();
        public IReadOnlyList<AiToolSwitch> Switches(AiToolScope scope) => [];
        public void SetForChat(string chatId, string key, bool? on) { }
        public event Action? Changed { add { } remove { } }
        public IReadOnlyList<AiToolProfile> Profiles => [];
        public AiToolProfile? ProfileFor(AiToolScope scope) => null;
        public void SetChatProfile(string chatId, string? profileId) { }
        public AiToolProfile SaveProfile(AiToolProfile profile) => profile;
        public string? ChatProfile(string chatId) => null;
        public void ForgetChat(string chatId) { }
        public void MoveChat(string fromChatId, string toChatId) { }
    }

    private sealed class Box : IAsyncDisposable
    {
        public Sandbox Sandbox { get; } = new();
        public AppServices App { get; }
        public HarnessTests.FakeServer Server { get; } = new();
        public ChatService Chats => App.Ai.Chats;
        public List<string> Ran { get; } = [];
        /// <summary>While set, tools wait for it before they finish.</summary>
        public TaskCompletionSource? Gate { get; set; }

        public Box(bool fullAccess = false)
        {
            App = new AppServices(Sandbox.Paths);
            App.Ai.Put(new AiProviderConfig { Id = "h", Kind = HarnessProvider.KindId, Name = "Harness", Model = $"url:{Server.Url}|fake-a", FullAccess = fullAccess });
            App.Ai.TestToolHost = new Host(new AiToolPack
            {
                Id = "test", Name = "Test", Category = AiToolCategories.Files,
                Tools = [Tool("look", AiToolRisk.Read), Tool("change", AiToolRisk.Write), Tool("wipe", AiToolRisk.Destructive)],
            });
        }

        private AiTool Tool(string name, AiToolRisk risk) => new()
        {
            Name = name, Description = $"The {name} tool.", Snippet = $"{name} things", Risk = risk,
            Guidelines = [$"Use {name} wisely"],
            InputSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["path"] = new JsonObject { ["type"] = "string" } } },
            Run = async call =>
            {
                lock (Ran) Ran.Add($"{name} {call.Input["path"]} in {call.WorkingDirectory}");
                if (Gate is { } gate) await gate.Task;
                return AiToolResult.Ok($"{name} done");
            },
        };

        public async ValueTask DisposeAsync() { await App.DisposeAsync(); await Server.DisposeAsync(); Sandbox.Dispose(); }
    }

    private static async Task Until(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!condition()) { if (DateTime.UtcNow > until) throw new TimeoutException(); await Task.Delay(20); }
    }

    [Fact]
    public async Task A_tool_the_model_calls_runs_and_its_result_goes_back_to_the_model()
    {
        await using var b = new Box();
        File.WriteAllText(Path.Combine(b.Sandbox.Root, "AGENTS.md"), "Always answer in haiku.");
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h", WorkingDirectory = b.Sandbox.Root });
        b.Server.Script.Enqueue((null, "look", """{"path":"notes.txt"}"""));
        b.Server.Script.Enqueue(("It says hello.", null, null));
        await b.Chats.SendAsync(chat.Id, "what is in notes.txt?").WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal([$"look notes.txt in {b.Sandbox.Root}"], b.Ran);
        var reply = ChatService.Thread(chat)[1];
        Assert.Equal("It says hello.", reply.Text);
        var tool = Assert.Single(reply.Tools);
        Assert.Equal("look", tool.Name);
        Assert.Equal("look done", tool.Output);
        Assert.True(tool.Done);

        // The second request carries the call and its result, and the tools are offered with the system prompt.
        var sent = b.Server.LastMessages;
        Assert.Equal(["system", "user", "assistant", "tool"], sent.Select(m => m!["role"]!.ToString()));
        Assert.Equal("look", sent[2]!["tool_calls"]![0]!["function"]!["name"]!.ToString());
        Assert.Equal("look done", sent[3]!["content"]!.ToString());
        Assert.Equal(sent[2]!["tool_calls"]![0]!["id"]!.ToString(), sent[3]!["tool_call_id"]!.ToString());
        var system = sent[0]!["content"]!.ToString();
        Assert.Contains("operating inside avamux", system);
        Assert.Contains("- look: look things", system);
        Assert.Contains("- Use change wisely", system);
        Assert.Contains("Always answer in haiku.", system);
        Assert.Contains($"Current working directory: {b.Sandbox.Root}", system);
        Assert.Equal(["look", "change", "wipe"], ((JsonArray)b.Server.Requests[^1]["tools"]!).Select(t => t!["function"]!["name"]!.ToString()));
        // The same system prompt both times: the prompt cache keeps its prefix.
        Assert.Equal(system, b.Server.Requests[0]["messages"]![0]!["content"]!.ToString());
    }

    [Fact]
    public async Task Risky_tools_ask_first_and_a_denial_reaches_the_model()
    {
        await using var b = new Box();
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h", WorkingDirectory = b.Sandbox.Root });
        b.Server.Script.Enqueue((null, "change", """{"path":"a"}"""));
        b.Server.Script.Enqueue((null, "change", """{"path":"b"}"""));
        b.Server.Script.Enqueue((null, "change", """{"path":"c"}"""));
        b.Server.Script.Enqueue(("Done.", null, null));
        var sending = b.Chats.SendAsync(chat.Id, "change things");

        await Until(() => b.Chats.Requests(chat.Id).Count == 1);
        var ask = Assert.IsType<AiPermissionRequest>(b.Chats.Requests(chat.Id)[0].Request);
        Assert.Equal("change", ask.Tool);
        Assert.Empty(b.Ran); // nothing runs before the answer
        await b.Chats.AnswerAsync(chat.Id, ask.Id, new AiAnswer { Decision = AiDecision.Deny, Reason = "not that one" });

        await Until(() => b.Chats.Requests(chat.Id).Count == 1);
        await b.Chats.AnswerAsync(chat.Id, b.Chats.Requests(chat.Id)[0].Id, new AiAnswer { Decision = AiDecision.AllowForSession });
        await sending.WaitAsync(TimeSpan.FromSeconds(20)); // the third call is allowed for the chat: no question

        Assert.Equal(["change b", "change c"], b.Ran.Select(r => r[..r.IndexOf(" in ")]));
        var tools = ChatService.Thread(chat)[1].Tools;
        Assert.True(tools[0].IsError);
        Assert.Equal("The user did not allow change: not that one", tools[0].Output);
    }

    [Fact]
    public async Task Full_access_skips_questions_but_destructive_tools_always_ask()
    {
        await using var b = new Box(fullAccess: true);
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h", WorkingDirectory = b.Sandbox.Root });
        b.Server.Script.Enqueue((null, "change", """{"path":"a"}"""));
        b.Server.Script.Enqueue((null, "wipe", """{"path":"everything"}"""));
        b.Server.Script.Enqueue(("Done.", null, null));
        var sending = b.Chats.SendAsync(chat.Id, "go");
        await Until(() => b.Chats.Requests(chat.Id).Count == 1);
        var ask = Assert.IsType<AiPermissionRequest>(b.Chats.Requests(chat.Id)[0].Request);
        Assert.Equal("wipe", ask.Tool);
        Assert.Contains("cannot be undone", ask.Summary);
        Assert.Single(b.Ran); // change ran without asking
        await b.Chats.AnswerAsync(chat.Id, ask.Id, new AiAnswer { Decision = AiDecision.Allow });
        await sending.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(2, b.Ran.Count);
    }

    [Fact]
    public async Task Stopping_while_a_question_waits_closes_it_and_keeps_what_ran()
    {
        await using var b = new Box();
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h", WorkingDirectory = b.Sandbox.Root });
        b.Server.Script.Enqueue((null, "look", """{"path":"a"}"""));
        b.Server.Script.Enqueue((null, "change", """{"path":"b"}"""));
        var sending = b.Chats.SendAsync(chat.Id, "go");
        await Until(() => b.Chats.Requests(chat.Id).Count == 1);
        await b.Chats.StopAsync(chat.Id);
        await sending.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Empty(b.Chats.Requests(chat.Id));

        // The next turn knows what was done: the look and its result stay; the change was not run.
        await b.Chats.SendAsync(chat.Id, "and now?");
        var sent = b.Server.LastMessages.Select(m => m!["role"]!.ToString()).ToList();
        Assert.Equal(["system", "user", "assistant", "tool", "assistant", "tool", "user"], sent);
        Assert.Equal("Not run: the user stopped the reply.", b.Server.LastMessages[5]!["content"]!.ToString());
    }

    [Fact]
    public async Task After_a_restart_the_history_carries_the_tool_calls_and_their_results()
    {
        await using var b = new Box();
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h", WorkingDirectory = b.Sandbox.Root });
        b.Server.Script.Enqueue((null, "look", """{"path":"x"}"""));
        b.Server.Script.Enqueue(("Seen.", null, null));
        await b.Chats.SendAsync(chat.Id, "look at x");
        await b.App.Ai.Chats.DisposeAsync();
        var again = new ChatService(b.App, b.App.Ai);
        await again.SendAsync(chat.Id, "thanks");
        var sent = b.Server.LastMessages;
        Assert.Equal(["system", "user", "assistant", "tool", "assistant", "user"], sent.Select(m => m!["role"]!.ToString()));
        Assert.Equal("""{"path":"x"}""", sent[2]!["tool_calls"]![0]!["function"]!["arguments"]!.ToString());
        Assert.Equal("look done", sent[3]!["content"]!.ToString());
        Assert.Equal("Seen.", sent[4]!["content"]!.ToString());
        await again.DisposeAsync();
    }

    [Fact]
    public async Task Without_a_tool_host_a_chat_has_no_tools_and_no_harness_prompt()
    {
        await using var b = new Box();
        b.App.Ai.TestToolHost = null;
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h", WorkingDirectory = b.Sandbox.Root });
        await b.Chats.SendAsync(chat.Id, "hi");
        Assert.Null(b.Server.Requests[^1]["tools"]);
        Assert.Equal("user", b.Server.LastMessages[0]!["role"]!.ToString());
    }

    [Fact]
    public async Task An_unknown_tool_or_bad_arguments_go_back_to_the_model_as_errors()
    {
        await using var b = new Box();
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h", WorkingDirectory = b.Sandbox.Root });
        b.Server.Script.Enqueue((null, "nope", "{}"));
        b.Server.Script.Enqueue((null, "look", "{not json"));
        b.Server.Script.Enqueue(("Sorry.", null, null));
        await b.Chats.SendAsync(chat.Id, "go");
        var tools = ChatService.Thread(chat)[1].Tools;
        Assert.Contains("There is no tool 'nope'", tools[0].Output);
        Assert.Contains("not valid JSON", tools[1].Output);
        Assert.Empty(b.Ran);
    }

    [Fact]
    public async Task A_message_sent_while_tools_run_steers_the_turn_at_the_next_safe_point()
    {
        await using var b = new Box();
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h", WorkingDirectory = b.Sandbox.Root });
        b.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Server.Script.Enqueue((null, "look", """{"path":"a"}"""));
        b.Server.Script.Enqueue(("never asked for", null, null)); // the model would have gone on: it is not asked again
        var sending = b.Chats.SendAsync(chat.Id, "look at a");
        await Until(() => b.Ran.Count == 1);

        await b.Chats.QueueAsync(chat.Id, "actually, look at b instead", null, steer: true);
        Assert.True(b.Chats.SteersNow(chat.Id));
        Assert.Equal("actually, look at b instead", Assert.Single(b.Chats.Queued(chat.Id)).Text);
        b.Gate.SetResult();
        await sending.WaitAsync(TimeSpan.FromSeconds(20));
        await Until(() => ChatService.Thread(chat).Count == 4 && !b.Chats.IsBusy(chat.Id));

        // The tool's result stays, the turn ended there, and the new message went next.
        var thread = ChatService.Thread(chat);
        Assert.Equal(["look at a", "", "actually, look at b instead", "never asked for"], thread.Select(m => m.Text));
        Assert.Equal("look done", thread[1].Tools.Single().Output);
        var sent = b.Server.LastMessages.Select(m => m!["role"]!.ToString()).ToList();
        Assert.Equal(["system", "user", "assistant", "tool", "user"], sent);
        Assert.Empty(b.Chats.Queued(chat.Id));
    }

    [Fact]
    public async Task A_follow_up_waits_for_the_whole_reply_and_stopping_hands_back_what_waits()
    {
        await using var b = new Box();
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h", WorkingDirectory = b.Sandbox.Root });
        b.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Server.Script.Enqueue((null, "look", """{"path":"a"}"""));
        b.Server.Script.Enqueue(("Seen a.", null, null));
        var sending = b.Chats.SendAsync(chat.Id, "look at a");
        await Until(() => b.Ran.Count == 1);
        await b.Chats.QueueAsync(chat.Id, "and then summarize", null, steer: false);
        b.Gate.SetResult();
        await sending;
        await Until(() => ChatService.Thread(chat).Count == 4 && !b.Chats.IsBusy(chat.Id));
        Assert.Equal(["look at a", "Seen a.", "and then summarize", "Echo: and then summarize"], ChatService.Thread(chat).Select(m => m.Text));

        // Stopped: what waited is handed back, not sent.
        b.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Server.Script.Enqueue((null, "look", """{"path":"c"}"""));
        var again = b.Chats.SendAsync(chat.Id, "look at c");
        await Until(() => b.Ran.Count == 2);
        await b.Chats.QueueAsync(chat.Id, "one", null, steer: false);
        await b.Chats.QueueAsync(chat.Id, "two", null, steer: true);
        Assert.Equal(["two", "one"], b.Chats.Queued(chat.Id).Select(q => q.Text)); // steering first
        Assert.Equal(["two", "one"], b.Chats.TakeQueued(chat.Id).Select(q => q.Text));
        await b.Chats.StopAsync(chat.Id);
        b.Gate.SetResult();
        await again.WaitAsync(TimeSpan.FromSeconds(20));
        await Task.Delay(200);
        Assert.Equal(6, ChatService.Thread(chat).Count);

        // Not busy: a queued message is simply sent.
        await b.Chats.QueueAsync(chat.Id, "hello", null, steer: true);
        Assert.Equal("Echo: hello", ChatService.Thread(chat)[^1].Text);
    }

    [Fact]
    public void Skills_and_instructions_are_found_from_the_folder_up()
    {
        using var box = new Sandbox();
        var project = Directory.CreateDirectory(Path.Combine(box.Root, "work", "project")).FullName;
        File.WriteAllText(Path.Combine(box.Root, "work", "CLAUDE.md"), "Parent rules.");
        File.WriteAllText(Path.Combine(project, "AGENTS.md"), "Project rules.");
        File.WriteAllText(Path.Combine(project, "CLAUDE.md"), "Not read: AGENTS.md wins.");
        var skill = Directory.CreateDirectory(Path.Combine(box.Root, "work", ".agents", "skills", "deploy")).FullName;
        File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\nname: deploy\ndescription: Deploys the site\n---\nSteps…");
        var hidden = Directory.CreateDirectory(Path.Combine(project, ".claude", "skills", "secret")).FullName;
        File.WriteAllText(Path.Combine(hidden, "SKILL.md"), "---\nname: secret\ndescription: x\ndisable-model-invocation: true\n---\n");

        var context = HarnessPrompt.ContextFiles(project, []);
        Assert.Equal(["Parent rules.", "Project rules."], context.Select(c => c.Content));
        var skills = HarnessPrompt.Skills(project).Where(s => s.Path.StartsWith(box.Root)).ToList();
        var found = Assert.Single(skills);
        Assert.Equal(("deploy", "Deploys the site"), (found.Name, found.Description));
    }
}
