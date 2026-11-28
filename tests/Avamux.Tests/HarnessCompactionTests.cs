using System.Text.Json.Nodes;
using Avamux.Core;
using Avamux.Core.Ai;
using Avamux.Plugins;

namespace Avamux.Tests;

/// <summary>Compaction in the avamux harness: automatic near the window, /compact, after an overflow, and after a restart.</summary>
public class HarnessCompactionTests
{
    private sealed class Box : IAsyncDisposable
    {
        public Sandbox Sandbox { get; } = new();
        public AppServices App { get; }
        public HarnessTests.FakeServer Server { get; } = new();
        public ChatService Chats => App.Ai.Chats;

        public Box(Dictionary<string, string>? options = null)
        {
            App = new AppServices(Sandbox.Paths);
            var config = new AiProviderConfig { Id = "h", Kind = HarnessProvider.KindId, Name = "Harness", Model = $"url:{Server.Url}|fake-a" };
            foreach (var (k, v) in options ?? []) config.Options[k] = v;
            App.Ai.Put(config);
        }

        public async ValueTask DisposeAsync() { await App.DisposeAsync(); await Server.DisposeAsync(); Sandbox.Dispose(); }
    }

    private static List<string> Contents(JsonArray messages) => messages.Select(m => HarnessCompaction.Text(m!["content"])).ToList();

    [Fact]
    public async Task Near_the_window_the_older_part_becomes_a_summary_and_a_restart_goes_on_from_it()
    {
        // The fake's window is 8192: keeping 8100 of it free makes the second turn too big, and only the newest message is kept.
        await using var b = new Box(new() { ["compactReserve"] = "8100", ["compactKeep"] = "1" });
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h" });
        await b.Chats.SendAsync(chat.Id, "one");
        Assert.Empty(b.Server.Summaries);
        await b.Chats.SendAsync(chat.Id, "two");

        var asked = Assert.Single(b.Server.Summaries);
        var request = HarnessCompaction.Text(asked["messages"]![1]!["content"]);
        Assert.Contains("[User]: one", request);
        Assert.Contains("[Assistant]: Echo: one", request);
        Assert.Contains("## Goal", request);
        Assert.Equal([HarnessCompaction.SummaryPrefix + "SUMMARY 1" + HarnessCompaction.SummarySuffix, "two"], Contents(b.Server.LastMessages));
        var thread = ChatService.Thread(chat);
        Assert.Equal("SUMMARY 1", thread[2].CompactedSummary); // kept with "two", where what is kept begins
        Assert.Contains(thread[3].Notes, n => n.StartsWith("Compacted the conversation: 2 earlier messages"));

        // A new session (avamux restarted) starts from the summary, not from "one".
        await b.App.Ai.Chats.DisposeAsync();
        var again = new ChatService(b.App, b.App.Ai);
        b.App.Ai.Put(b.App.Ai.GetConfig("h").Clone() is var c && c.Options.Remove("compactReserve") ? c : c); // no more compacting
        await again.SendAsync(chat.Id, "three");
        Assert.Equal([HarnessCompaction.SummaryPrefix + "SUMMARY 1" + HarnessCompaction.SummarySuffix, "two", "Echo: two", "three"], Contents(b.Server.LastMessages));
        await again.DisposeAsync();
    }

    [Fact]
    public async Task Compact_summarizes_everything_with_the_focus_asked_for_and_is_not_part_of_the_conversation()
    {
        await using var b = new Box();
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h" });
        await b.Chats.SendAsync(chat.Id, "one");
        await b.Chats.SendAsync(chat.Id, "/compact the file names");
        var reply = ChatService.Thread(chat)[3];
        Assert.StartsWith("Compacted 2 messages. The conversation goes on from this summary:", reply.Text);
        Assert.Contains("Additional focus: the file names", HarnessCompaction.Text(Assert.Single(b.Server.Summaries)["messages"]![1]!["content"]));
        Assert.Single(b.Server.Requests); // no turn was sent for it

        await b.Chats.SendAsync(chat.Id, "after");
        Assert.Equal([HarnessCompaction.SummaryPrefix + "SUMMARY 1" + HarnessCompaction.SummarySuffix, "after"], Contents(b.Server.LastMessages));

        // Again: the summary so far is updated, not started over.
        await b.Chats.SendAsync(chat.Id, "/compact");
        Assert.Contains("<previous-summary>\nSUMMARY 1\n</previous-summary>", HarnessCompaction.Text(b.Server.Summaries[1]["messages"]![1]!["content"]));

        // After a restart the /compact exchanges stay out, and the latest summary is where it goes on from.
        await b.App.Ai.Chats.DisposeAsync();
        var again = new ChatService(b.App, b.App.Ai);
        await again.SendAsync(chat.Id, "next");
        Assert.Equal([HarnessCompaction.SummaryPrefix + "SUMMARY 2" + HarnessCompaction.SummarySuffix, "next"], Contents(b.Server.LastMessages));
        await again.DisposeAsync();
    }

    [Fact]
    public async Task When_the_server_says_it_does_not_fit_the_conversation_is_compacted_and_asked_again()
    {
        await using var b = new Box(new() { ["compactKeep"] = "1" });
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h" });
        await b.Chats.SendAsync(chat.Id, "one");
        b.Server.OverflowOnce = true;
        await b.Chats.SendAsync(chat.Id, "two");
        var reply = ChatService.Thread(chat)[3];
        Assert.True(reply.Error is null, $"{reply.Error} | notes: {string.Join(" / ", reply.Notes)} | summaries: {b.Server.Summaries.Count} | requests: {b.Server.Requests.Count} | overflow: {b.Server.OverflowOnce}");
        Assert.Equal("Echo: two", reply.Text);
        Assert.Single(b.Server.Summaries);
        Assert.Equal([HarnessCompaction.SummaryPrefix + "SUMMARY 1" + HarnessCompaction.SummarySuffix, "two"], Contents(b.Server.LastMessages));
    }

    [Fact]
    public async Task With_compaction_off_an_overflow_is_an_error()
    {
        await using var b = new Box(new() { ["compaction"] = "off" });
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = "h" });
        b.Server.OverflowOnce = true;
        await b.Chats.SendAsync(chat.Id, "one");
        Assert.Contains("exceeds the available context size", ChatService.Thread(chat)[1].Error);
        Assert.Empty(b.Server.Summaries);
    }

    [Fact]
    public void The_conversation_is_written_out_for_the_summarizer_as_pi_does()
    {
        var text = HarnessCompaction.Serialize(
        [
            new JsonObject { ["role"] = "user", ["content"] = "fix it" },
            new JsonObject { ["role"] = "assistant", ["content"] = "", ["tool_calls"] = new JsonArray(new JsonObject { ["id"] = "1", ["function"] = new JsonObject { ["name"] = "read", ["arguments"] = """{"path":"a.cs"}""" } }) },
            new JsonObject { ["role"] = "tool", ["tool_call_id"] = "1", ["content"] = new string('x', 2500) },
        ]);
        Assert.StartsWith("[User]: fix it\n\n[Assistant tool calls]: read(path=\"a.cs\")\n\n[Tool result]: xxx", text);
        Assert.EndsWith("[... 500 more characters]", text);
    }
}
