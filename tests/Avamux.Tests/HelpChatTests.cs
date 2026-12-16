using System.Text.Json.Nodes;
using Avamux.Core;
using Avamux.Core.Ai;
using Avamux.Core.Media;
using Avamux.Core.Workloads;
using Avamux.Plugins;
using Xunit.Abstractions;

namespace Avamux.Tests;

/// <summary>Help chats: a chat model given what avamux knows of itself, without tools.</summary>
public class HelpChatTests(ITestOutputHelper output)
{
    [Fact]
    public void The_documentation_is_built_in_in_sections_that_say_where_they_are_from()
    {
        var docs = AvamuxKnowledge.Docs();
        Assert.Contains(docs, s => s.Source == "avamux" && s.Title == "Overview"); // the README
        var retention = Assert.Single(docs, s => s.Source == "Logs" && s.Title == "Retention");
        Assert.StartsWith("[Logs, logs.md]\n## Retention", retention.Text);
        Assert.Contains("logs.maxAgeDays", retention.Text);
        Assert.DoesNotContain(docs, s => s.Text.Contains("](docs/screenshots/", StringComparison.Ordinal)); // pictures left out
        // Long sections come in parts, each with its heading.
        Assert.All(docs, s => Assert.True(s.Text.Length < 12000, s.Id));
    }

    [Fact]
    public async Task Settings_say_what_they_do_and_commands_their_arguments()
    {
        var settings = AvamuxKnowledge.SettingsReference();
        var logs = Assert.Single(settings, s => s.Title == "logs");
        Assert.Contains("`logs.maxAgeDays` = 30", logs.Text);
        var ai = Assert.Single(settings, s => s.Title == "ai");
        Assert.Contains("`ai.helpModel` = \"\": The chat model Help chats", ai.Text);
        var speech = Assert.Single(settings, s => s.Title == "speech");
        Assert.Contains("`speech.engine` = \"kokoro\"", speech.Text);
        Assert.Contains("`speech.kokoro.idleMinutes` = 10", speech.Text);

        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        var cli = AvamuxKnowledge.Cli(app.Commands);
        var logCommands = Assert.Single(cli, s => s.Title == "avamux logs");
        Assert.Contains("`avamux logs tail`", logCommands.Text);
        Assert.Contains("--category", logCommands.Text);
        Assert.Contains(cli, s => s.Text.Contains("`avamux ai ask <question>`", StringComparison.Ordinal));
        var edit = Assert.Single(AvamuxKnowledge.MediaSettingsReference(), s => s.Title == "Edit settings");
        Assert.Contains("`expand` (Make larger)", edit.Text);
    }

    [Theory]
    [InlineData("where are the logs stored?", "Logs")]
    [InlineData("avamux crashed, how can I find out why?", "Troubleshooting")]
    [InlineData("how do I make a picture larger, filling in the background?", "Media")]
    [InlineData("I want to put a person from one picture into another scene, using reference pictures", "Media")]
    [InlineData("how do I start a model server?", "AI Workloads")]
    [InlineData("what keyboard shortcut splits a terminal?", "Keyboard shortcuts")]
    public async Task A_question_finds_the_sections_that_answer_it(string question, string source)
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        var k = new AvamuxKnowledge("", [.. AvamuxKnowledge.Docs(), .. AvamuxKnowledge.Cli(app.Commands), .. AvamuxKnowledge.SettingsReference(), .. AvamuxKnowledge.MediaSettingsReference()]);
        var found = k.Search(question, 6000);
        output.WriteLine(string.Join("\n", found.Select(f => $"{f.Id} ({f.Tokens})")));
        Assert.Contains(found, f => f.Source == source);
        Assert.True(found.Sum(f => f.Tokens) <= 6000);
    }

    [Fact]
    public async Task How_big_it_is()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        var k = new AvamuxKnowledge("", [.. AvamuxKnowledge.Docs(), .. AvamuxKnowledge.Cli(app.Commands), .. AvamuxKnowledge.SettingsReference(), .. AvamuxKnowledge.MediaSettingsReference()]);
        foreach (var g in k.Sections.GroupBy(s => s.Source)) output.WriteLine($"{g.Key}: {g.Count()} sections, {g.Sum(s => s.Tokens)} tokens");
        output.WriteLine($"All: {k.Sections.Count} sections, {k.SectionTokens} tokens; contents {AvamuxKnowledge.TokensOf(k.Contents())} tokens");
        // A sanity bound that grows with the docs (about 121k at the end of 2026); help chats search the sections
        // when the whole reference does not fit a model's context.
        Assert.InRange(k.SectionTokens, 20_000, 140_000);
    }

    [Fact]
    public async Task The_setup_names_what_this_user_has_and_keeps_private_prompts_from_models_elsewhere()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Workloads.PutProfile(new WorkloadProfile { Id = "pics", Name = "Picture server", Kind = WorkloadProfile.CommandKind, Command = "sleep infinity", Url = "http://127.0.0.1:1", Model = "/m/sdxl-pony-v6.safetensors", Capabilities = ["image"], Group = "" });
        app.Media.SavePreset(new MediaPreset { Id = "secret", Name = "Secret repaint", Mode = MediaModes.Edit, Profile = "pics", Private = true, Settings = { ["prefix"] = "score_9, hidden words", ["steps"] = "30" } });
        var (own, writing) = await AvamuxKnowledge.SetupAsync(app, ownMachines: true, CancellationToken.None);
        output.WriteLine(own);
        Assert.Contains("Picture server (`pics`)", own);
        Assert.Contains("Secret repaint (`secret`)", own);
        Assert.Contains("hidden words", own);
        Assert.Contains("Crash reports", own);
        Assert.Contains(box.Paths.CrashDir.Replace(box.Paths.HomeDir, "~"), own);
        Assert.Contains(writing, w => w.Text.Contains("Secret repaint", StringComparison.Ordinal));

        var (elsewhere, writing2) = await AvamuxKnowledge.SetupAsync(app, ownMachines: false, CancellationToken.None);
        Assert.Contains("Secret repaint (`secret`): private", elsewhere);
        Assert.Contains("steps=30", elsewhere);
        Assert.DoesNotContain("hidden words", elsewhere);
        Assert.DoesNotContain(writing2, w => w.Text.Contains("hidden words", StringComparison.Ordinal));
    }

    [Fact]
    public void Plugins_can_bring_help_of_their_own()
    {
        using var box = new Sandbox();
        var dir = Path.Combine(box.Root, "plug");
        Directory.CreateDirectory(Path.Combine(dir, "docs"));
        File.WriteAllText(Path.Combine(dir, "help.md"), "# Gizmo\n\nGizmo does things.\n\n## Starting it\n\nRun `avamux gizmo start`.\n");
        File.WriteAllText(Path.Combine(dir, "docs", "more.md"), "## Its settings\n\nNone.\n");
        var sections = AvamuxKnowledge.PluginHelp([("Gizmo", dir)]);
        Assert.Equal(["Overview", "Starting it", "Its settings"], sections.Select(s => s.Title));
        Assert.All(sections, s => Assert.Equal("Plugin: Gizmo", s.Source));
    }

    private sealed class Box : IAsyncDisposable
    {
        public Sandbox Sandbox { get; } = new();
        public AppServices App { get; }
        public HarnessTests.FakeServer Server { get; } = new();
        public ChatService Chats => App.Ai.Chats;
        public Box() { App = new AppServices(Sandbox.Paths); }
        public async ValueTask DisposeAsync() { await App.DisposeAsync(); await Server.DisposeAsync(); Sandbox.Dispose(); }
    }

    private static string Content(JsonNode m) => m["content"] is JsonArray parts ? parts[0]!["text"]!.ToString() : m["content"]!.ToString();

    [Fact]
    public async Task A_help_chat_gives_a_small_model_the_setup_and_with_each_question_what_answers_it()
    {
        await using var b = new Box();
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = HelpProvider.ProviderId, Model = $"url:{b.Server.Url}|fake-a" });
        await b.Chats.SendAsync(chat.Id, "Where are crash reports kept?").WaitAsync(TimeSpan.FromSeconds(30));
        var body = b.Server.Requests[^1];
        Assert.Null(body["tools"]); // it answers; it does not act
        var sent = (JsonArray)body["messages"]!;
        var system = Content(sent[0]!);
        Assert.StartsWith("You are avamux Help", system);
        Assert.Contains("<this_avamux>", system);
        Assert.Contains("## Contents of the reference", system);
        Assert.DoesNotContain("<reference>\n", system); // 8192 tokens: too small for all of it
        var question = Content(sent[^1]!);
        Assert.StartsWith("Where are crash reports kept?\n\n<reference>", question);
        Assert.Contains("Crash reports", question);
        // What the user wrote is what the chat shows.
        Assert.Equal("Where are crash reports kept?", ChatService.Thread(chat)[0].Text);
        Assert.StartsWith("Echo: Where are crash reports kept?", ChatService.Thread(chat)[1].Text);

        // A follow-up gets what it adds, and the first question goes again as it was sent (the prompt cache keeps it).
        await b.Chats.SendAsync(chat.Id, "And how long are they kept?").WaitAsync(TimeSpan.FromSeconds(30));
        var again = (JsonArray)b.Server.Requests[^1]["messages"]!;
        Assert.Equal(system, Content(again[0]!));
        Assert.Equal(question, Content(again[1]!));
        Assert.StartsWith("And how long are they kept?", Content(again[^1]!));
    }

    [Fact]
    public async Task A_model_with_room_for_everything_gets_it_all_at_once()
    {
        await using var b = new Box();
        b.App.Workloads.PutProfile(new WorkloadProfile { Id = "big", Name = "Big", Kind = WorkloadProfile.CommandKind, Command = "sleep infinity", Url = b.Server.Url, Context = 400_000, Capabilities = ["chat"], Group = "" });
        var chat = b.Chats.Create(new AiChatRequest { ProviderId = HelpProvider.ProviderId, Model = "profile:big" });
        await b.Chats.SendAsync(chat.Id, "What is avamux?").WaitAsync(TimeSpan.FromSeconds(30));
        var sent = (JsonArray)b.Server.Requests[^1]["messages"]!;
        var system = Content(sent[0]!);
        Assert.Contains("<reference>\n", system);
        Assert.Contains("logs.maxAgeDays", system);
        Assert.Equal("What is avamux?", Content(sent[^1]!));
        Assert.Equal("Help", b.App.Ai.Config(HelpProvider.ProviderId)!.Name);
    }
}
