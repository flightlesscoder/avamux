using System.Text.Json.Nodes;
using Avamux.Core;
using Avamux.Core.Ai;
using Avamux.Core.Media;
using Avamux.Core.Workloads;
using Avamux.Plugins;
using Avamux.TestSupport;

namespace Avamux.Tests;

/// <summary>Private chats and presets: not titled from what is in them, kept out of `ai chat`, a prompt helper only on one's own machines.</summary>
public class PrivateChatTests
{
    [Fact]
    public async Task A_private_presets_chats_are_private_and_not_titled_from_what_is_in_them()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        var mine = app.Media.SavePreset(new MediaPreset { Name = "Mine", Mode = MediaModes.Edit, Private = true });
        Assert.True(app.Media.GetPreset("mine").Private);

        var chat = app.Ai.Chats.Create(new AiChatRequest { ProviderId = MediaProvider.ProviderId, Model = mine.Id, History = [("user", "something only I should see")] });
        Assert.True(chat.Private);
        Assert.Equal(ChatService.PrivateTitle, chat.Title);

        // An ordinary chat made private loses the title its first message gave it.
        var other = app.Ai.Chats.Create(new AiChatRequest { ProviderId = MediaProvider.ProviderId, Model = MediaModes.Image, History = [("user", "a cat on a sofa")] });
        Assert.Equal("a cat on a sofa", other.Title);
        app.Ai.Chats.SetPrivate(other.Id, true);
        Assert.Equal(ChatService.PrivateTitle, app.Ai.Chats.Get(other.Id).Title);
        // … and a chat moved onto a private preset becomes private.
        var third = app.Ai.Chats.Create(new AiChatRequest { ProviderId = MediaProvider.ProviderId, Model = MediaModes.Image });
        await app.Ai.Chats.ConfigureAsync(third.Id, model: mine.Id);
        Assert.True(app.Ai.Chats.Get(third.Id).Private);
    }

    [Fact]
    public async Task The_command_line_leaves_private_chats_out_unless_asked()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        var open = app.Ai.Chats.Create(new AiChatRequest { ProviderId = MediaProvider.ProviderId, Model = MediaModes.Image, Title = "Open" });
        var hidden = app.Ai.Chats.Create(new AiChatRequest { ProviderId = MediaProvider.ProviderId, Model = MediaModes.Image, Title = "Hidden", Private = true });

        var listed = await app.Commands.ExecuteAsync("ai chat list", new JsonObject());
        Assert.Equal(["Open"], listed["result"]!.AsArray().Select(c => c!["title"]!.ToString()));
        var all = await app.Commands.ExecuteAsync("ai chat list", new JsonObject { ["private"] = true });
        Assert.Equal(2, all["result"]!.AsArray().Count);

        var refused = await app.Commands.ExecuteAsync("ai chat show", new JsonObject { ["chat"] = hidden.Id });
        Assert.False(refused["ok"]!.GetValue<bool>());
        Assert.Contains("private", refused.ToJsonString());
        var shown = await app.Commands.ExecuteAsync("ai chat show", new JsonObject { ["chat"] = hidden.Id, ["private"] = true });
        Assert.True(shown["ok"]!.GetValue<bool>(), shown.ToJsonString());

        await app.Commands.ExecuteAsync("ai chat private", new JsonObject { ["chat"] = open.Id });
        Assert.True(app.Ai.Chats.Get(open.Id).Private);
        await app.Commands.ExecuteAsync("ai chat private", new JsonObject { ["chat"] = open.Id, ["state"] = "off" });
        Assert.False(app.Ai.Chats.Get(open.Id).Private);
    }

    [Fact]
    public async Task Only_a_helper_on_ones_own_machines_counts_as_ones_own()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Workloads.PutProfile(new WorkloadProfile { Id = "local", Name = "Local", Kind = WorkloadProfile.LlamaCpp, Binary = "/bin/true", Port = 8080, Group = "" });
        app.Workloads.PutProfile(new WorkloadProfile { Id = "api", Name = "Hosted", Kind = WorkloadProfile.Api, Url = "https://api.example.com/v1", Model = "big", Group = "" });
        app.Ai.Put(new AiProviderConfig { Id = "here", Kind = HarnessProvider.KindId, Name = "here", Model = "profile:local" });
        app.Ai.Put(new AiProviderConfig { Id = "there", Kind = HarnessProvider.KindId, Name = "there", Model = "profile:api" });
        app.Ai.Put(new AiProviderConfig { Id = "lan", Kind = HarnessProvider.KindId, Name = "lan", Model = "url:http://192.168.1.20:8080/v1|qwen" });
        app.Ai.Put(new AiProviderConfig { Id = "web", Kind = HarnessProvider.KindId, Name = "web", Model = "url:https://llm.example.org/v1|qwen" });
        Assert.True(app.Ai.RunsOnOwnMachines("here"));
        Assert.True(app.Ai.RunsOnOwnMachines("lan"));
        Assert.False(app.Ai.RunsOnOwnMachines("there"));
        Assert.False(app.Ai.RunsOnOwnMachines("web"));
        Assert.False(app.Ai.RunsOnOwnMachines("nobody"));
        Assert.True(AiService.OwnHost("100.101.102.103")); // a tailnet
        Assert.False(AiService.OwnHost("8.8.8.8"));
    }
}
