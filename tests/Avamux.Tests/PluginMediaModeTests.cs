using System.Text.Json.Nodes;
using Avamux.Core;
using Avamux.Core.Ai;
using Avamux.Core.Media;
using Avamux.Plugins;

namespace Avamux.Tests;

/// <summary>Media modes a plugin adds, whose chats are conversations it runs; and request fields a harness provider adds.</summary>
[Collection("MediaModes")]
public class PluginMediaModeTests
{
    [Fact]
    public async Task A_plugins_conversation_mode_gets_its_chats_with_their_history_and_its_replies_can_be_edited()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        await using var server = new HarnessTests.FakeServer();
        var harness = app.Ai.Kind(HarnessProvider.KindId)!;
        var started = new List<AiSessionOptions>();
        // The plugin's sessions talk to its model through the harness, with its own prompt.
        using var mode = MediaModes.Added.Add(new MediaMode("tales", "Tales", "chat", "Stories.", "Tell me…", [new MediaSetting("tone", "Tone", "")])
        {
            Plain = false, Icon = "book-open-variant", From = "a plugin",
            Converse = o =>
            {
                lock (started) started.Add(o);
                return harness.StartSession(new AiSessionOptions
                {
                    Provider = new AiProviderConfig { Id = o.Provider.Id, Kind = HarnessProvider.KindId, Model = $"url:{server.Url}|teller" }, WorkingDirectory = o.WorkingDirectory,
                    SystemPrompt = "Tell tales.", NoTools = true, History = o.History, ChatId = o.ChatId,
                });
            },
        });
        using var presets = app.Media.PresetSources.Add(() => [new MediaPreset { Id = "tales-short", Name = "Short tales", Mode = "tales", Group = "Tales" }]);

        Assert.NotNull(MediaModes.Find("tales"));
        Assert.Null(app.Media.Preset("tales")); // not a preset of its own (Plain is off)
        Assert.Equal("Tales", ModelCatalog.DescribePreset(app, app.Media.GetPreset("tales-short"), null, []).Group);

        var chat = app.Ai.Chats.Create(new AiChatRequest { ProviderId = MediaProvider.ProviderId, Model = "tales-short" });
        Assert.True(app.Ai.Chats.CanEditReplies(chat.Id));
        await app.Ai.Chats.SendAsync(chat.Id, "one").WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("Echo: one", ChatService.Thread(chat)[1].Text);
        await app.Ai.Chats.SendAsync(chat.Id, "two").WaitAsync(TimeSpan.FromSeconds(20));
        var sent = server.LastMessages.Select(m => m!["content"]!.ToString()).ToList();
        Assert.Equal(["Tell tales.", "one", "Echo: one", "two"], sent);
        Assert.Empty(started[0].History);

        // An image preset in the same chat would be a job, not a conversation: the chat starts a session of the other kind.
        Assert.False(app.Ai.CapabilitiesOf(app.Ai.GetConfig(MediaProvider.ProviderId), "image")!.History);
        Assert.True(app.Ai.CapabilitiesOf(app.Ai.GetConfig(MediaProvider.ProviderId), "tales-short")!.History);
    }

    [Fact]
    public void Without_the_plugin_its_mode_is_not_there_and_does_not_break_anything()
    {
        Assert.Null(MediaModes.Find("nonesuch"));
        Assert.Throws<ArgumentException>(() => MediaModes.Get("nonesuch"));
        Assert.Equal(MediaModes.Builtin.Count, MediaModes.All.Count(m => m.From is null));
    }

    [Fact]
    public async Task A_harness_providers_body_option_adds_fields_to_every_request_but_not_over_the_messages()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        await using var server = new HarnessTests.FakeServer();
        var session = app.Ai.Harness.StartSession(new AiSessionOptions
        {
            Provider = new AiProviderConfig
            {
                Id = "h", Kind = HarnessProvider.KindId, Model = $"url:{server.Url}|fake",
                Options = { ["body"] = """{"temperature": 0.3, "max_tokens": 77, "min_p": 0.05, "messages": "no", "stream": false}""" },
            },
            WorkingDirectory = box.Root,
        });
        await session.SendAsync(new AiUserMessage { Text = "hi" }).WaitAsync(TimeSpan.FromSeconds(20));
        var body = server.Requests[^1];
        Assert.Equal(0.3, body["temperature"]!.GetValue<double>());
        Assert.Equal(77, body["max_tokens"]!.GetValue<int>());
        Assert.Equal(0.05, body["min_p"]!.GetValue<double>());
        Assert.IsType<JsonArray>(body["messages"]);
        Assert.True(body["stream"]!.GetValue<bool>());
        await session.DisposeAsync();
    }
}
