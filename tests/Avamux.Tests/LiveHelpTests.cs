using Avamux.Core;
using Avamux.Core.Ai;
using Avamux.Core.Media;
using Avamux.Core.Workloads;
using Avamux.Plugins;
using Xunit.Abstractions;

namespace Avamux.Tests;

/// <summary>
/// Help chats on a real chat model, when AVAMUX_LIVE_HELP is its server (http://127.0.0.1:18096). The questions are
/// AVAMUX_LIVE_HELP_QUESTIONS (separated by |), else a set of everyday ones; the answers are written to
/// AVAMUX_LIVE_HELP_OUT (or the temp folder) to read.
/// </summary>
public sealed class LiveHelpFactAttribute : FactAttribute
{
    public static string? Url => Environment.GetEnvironmentVariable("AVAMUX_LIVE_HELP") is { Length: > 0 } u ? u : null;
    public LiveHelpFactAttribute() { if (Url is null) Skip = "Set AVAMUX_LIVE_HELP to a running chat model's server to run it."; Timeout = 3_600_000; }
}

public class LiveHelpTests(ITestOutputHelper output)
{
    private static readonly string[] Everyday =
    [
        "Where are avamux's logs stored?",
        "If avamux crashed, how can I find out the cause?",
        "Which of my models and settings should I use to remove a horse from a photo?",
        "I want a picture of a cozy log cabin in a snowy forest at night, warm light in the windows. What prompt should I write, and with which preset?",
        "How do I take reference pictures and add them to a scene?",
        "How do I make a picture larger, filling in the background around it?",
        "How do I split a terminal into two panes?",
    ];

    [LiveHelpFact]
    public async Task Everyday_questions_get_answers_from_the_reference()
    {
        var outFile = Path.Combine(Environment.GetEnvironmentVariable("AVAMUX_LIVE_HELP_OUT") is { Length: > 0 } o ? o : Path.GetTempPath(), "help-answers.md");
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        // A setup like a real one: an edit model, a picture model, whisper.
        app.Workloads.PutProfile(new WorkloadProfile { Id = "klein", Name = "FLUX.2 klein 4B (edit)", Kind = WorkloadProfile.CommandKind, Command = "sleep infinity", Url = "http://127.0.0.1:1", Model = "/m/flux-2-klein-4b-Q8_0.gguf", Capabilities = ["image"], Group = "gpu" });
        app.Workloads.PutProfile(new WorkloadProfile { Id = "qwen-edit", Name = "Qwen-Image-Edit 2511", Kind = WorkloadProfile.CommandKind, Command = "sleep infinity", Url = "http://127.0.0.1:2", Model = "/m/qwen-image-edit-2511-Q4_K_M.gguf", Capabilities = ["image"], Group = "gpu" });
        app.Workloads.PutProfile(new WorkloadProfile { Id = "chroma", Name = "Chroma", Kind = WorkloadProfile.CommandKind, Command = "sleep infinity", Url = "http://127.0.0.1:3", Model = "/m/chroma-unlocked-v50-Q8_0.gguf", Capabilities = ["image"], Group = "gpu" });
        app.Workloads.PutProfile(new WorkloadProfile { Id = "whisper", Name = "Whisper large-v3", Kind = WorkloadProfile.CommandKind, Command = "sleep infinity", Url = "http://127.0.0.1:4", Model = "/m/ggml-large-v3.bin", Capabilities = ["transcription"], Group = "" });
        app.Media.SavePreset(new MediaPreset { Name = "Edit (FLUX.2 klein)", Mode = MediaModes.Edit, Profile = "klein", Settings = { ["steps"] = "4" } });
        app.Media.SavePreset(new MediaPreset { Name = "Edit (Qwen-Image-Edit)", Mode = MediaModes.Edit, Profile = "qwen-edit", Settings = { ["steps"] = "8", ["cfg"] = "1" } });
        app.Media.SavePreset(new MediaPreset { Name = "Chroma Fine", Mode = MediaModes.Image, Profile = "chroma", Settings = { ["steps"] = "30", ["cfg"] = "3.5" } });
        var model = $"url:{LiveHelpFactAttribute.Url!.TrimEnd('/')}|";
        var questions = Environment.GetEnvironmentVariable("AVAMUX_LIVE_HELP_QUESTIONS") is { Length: > 0 } q ? q.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : Everyday;
        using var writer = new StreamWriter(outFile);
        foreach (var question in questions)
        {
            var chat = app.Ai.Chats.Create(new AiChatRequest { ProviderId = HelpProvider.ProviderId, Model = model, Effort = "off" });
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await app.Ai.Chats.SendAsync(chat.Id, question);
            var reply = ChatService.Thread(chat)[^1];
            var line = $"## {question}\n\n_{watch.Elapsed.TotalSeconds:0} s, context {chat.ContextTokens} of {chat.ContextWindow}_\n\n{(reply.Error is { } e ? "ERROR: " + e + "\n\n" : "")}{reply.Text}\n";
            output.WriteLine(line);
            await writer.WriteLineAsync(line);
            await writer.FlushAsync();
            Assert.True(reply.Text.Length > 0, reply.Error);
        }
        output.WriteLine(outFile);
    }
}
