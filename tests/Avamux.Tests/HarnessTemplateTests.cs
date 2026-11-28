using Avamux.Core;
using Avamux.Core.Ai;
using Avamux.Plugins;

namespace Avamux.Tests;

/// <summary>Prompt templates in the avamux harness: pi's format, folders and argument rules.</summary>
public class HarnessTemplateTests
{
    [Fact]
    public void Arguments_go_in_by_pis_rules()
    {
        string S(string template, params string[] args) => HarnessTemplates.Substitute(template, args);
        Assert.Equal("a b | a | b | ", S("$@ | $1 | $2 | $3", "a", "b"));
        Assert.Equal("a b", S("$ARGUMENTS", "a", "b"));
        Assert.Equal("x / a b", S("${3:-x} / ${@:-none}", "a", "b"));
        Assert.Equal("none", S("${ARGUMENTS:-none}"));
        Assert.Equal("b c | b", S("${@:2} | ${@:2:1}", "a", "b", "c"));
        Assert.Equal(["Button", "click handler", "x"], HarnessTemplates.ParseArgs("Button \"click handler\" 'x'"));
    }

    [Fact]
    public void Templates_come_from_the_usual_folders_with_nearer_ones_winning()
    {
        using var box = new Sandbox();
        var project = Directory.CreateDirectory(Path.Combine(box.Root, "work", "project")).FullName;
        var ai = Directory.CreateDirectory(Path.Combine(box.Root, "ai", "prompts")).FullName;
        File.WriteAllText(Path.Combine(ai, "review.md"), "---\ndescription: Review staged changes\nargument-hint: \"[focus]\"\n---\nReview `git diff --cached`. Focus: ${@:-everything}");
        File.WriteAllText(Path.Combine(ai, "plain.md"), "\nSay hello to $1.\n");
        var near = Directory.CreateDirectory(Path.Combine(project, ".pi", "prompts")).FullName;
        File.WriteAllText(Path.Combine(near, "plain.md"), "Wave at $1.");
        var claude = Directory.CreateDirectory(Path.Combine(box.Root, "work", ".claude", "commands")).FullName;
        File.WriteAllText(Path.Combine(claude, "fix.md"), "Fix issue $ARGUMENTS");

        var list = HarnessTemplates.Load(project, Path.Combine(box.Root, "ai")).Where(t => t.Path.StartsWith(box.Root)).ToList();
        var review = list.Single(t => t.Name == "review");
        Assert.Equal(("Review staged changes", "[focus]"), (review.Description, review.Hint));
        Assert.Equal("Wave at $1.", list.Single(t => t.Name == "plain").Content); // the project's replaces avamux's
        Assert.Equal("Wave at $1.", list.Single(t => t.Name == "plain").Description);

        Assert.Equal("Review `git diff --cached`. Focus: security", HarnessTemplates.Expand("/review security", list));
        Assert.Equal("Review `git diff --cached`. Focus: everything", HarnessTemplates.Expand("/review", list));
        Assert.Equal("Fix issue 42 now", HarnessTemplates.Expand("/fix 42 now", list));
        Assert.Equal("/unknown thing", HarnessTemplates.Expand("/unknown thing", list));
    }

    [Fact]
    public async Task The_model_gets_the_template_and_the_chat_keeps_what_was_typed()
    {
        await using var server = new HarnessTests.FakeServer();
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Ai.Put(new AiProviderConfig { Id = "h", Kind = HarnessProvider.KindId, Name = "Harness", Model = $"url:{server.Url}|m" });
        var prompts = Directory.CreateDirectory(Path.Combine(app.Ai.Dir, "prompts")).FullName;
        File.WriteAllText(Path.Combine(prompts, "explain.md"), "Explain $1 like I am five.");
        var chat = app.Ai.Chats.Create(new AiChatRequest { ProviderId = "h", WorkingDirectory = box.Root });
        await app.Ai.Chats.SendAsync(chat.Id, "/explain recursion");
        Assert.Equal("Explain recursion like I am five.", server.LastMessages[^1]!["content"]!.ToString());
        Assert.Equal("/explain recursion", ChatService.Thread(chat)[0].Text);

        // A session started again (after a restart) sends it the same way.
        await app.Ai.Chats.DisposeAsync();
        var again = new ChatService(app, app.Ai);
        await again.SendAsync(chat.Id, "thanks");
        Assert.Equal("Explain recursion like I am five.", server.LastMessages[0]!["content"]!.ToString());
        await again.DisposeAsync();
    }
}
