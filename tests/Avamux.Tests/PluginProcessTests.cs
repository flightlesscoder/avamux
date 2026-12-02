using System.Diagnostics;
using Avamux.Core;
using Avamux.Plugins;

namespace Avamux.Tests;

/// <summary>Starts a program that leaves a helper behind in a session of its own, as daemons and many tools do.</summary>
public sealed class SpawningPlugin : IAvamuxPlugin
{
    public static IPluginProcesses? Last;
    public static string Tag = "";
    public string Id => "spawner";
    public string Name => "Spawner";
    public string Description => "";
    public void Activate(IPluginContext context)
    {
        Last = context.Processes;
        var psi = new ProcessStartInfo("sh") { UseShellExecute = false };
        foreach (var a in new[] { "-c", $"setsid sleep {Tag}1 & sleep {Tag}2", "spawner" }) psi.ArgumentList.Add(a);
        context.Processes.Start(psi);
    }
    public void Deactivate() { }
}

[Collection("plugins")]
public class PluginProcessTests
{
    private static List<int> Sleeps(string tag) =>
        Directory.EnumerateDirectories("/proc").Select(d => Path.GetFileName(d)).Where(n => n.All(char.IsAsciiDigit)).Select(int.Parse)
            .Where(pid => { try { return File.ReadAllText($"/proc/{pid}/cmdline").StartsWith("sleep\0" + tag, StringComparison.Ordinal); } catch { return false; } }).ToList();

    private static async Task Until(Func<bool> ok, int ms = 5000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!ok()) { if (DateTime.UtcNow > end) return; await Task.Delay(50); }
    }

    private static async Task Run(bool systemd)
    {
        if (!OperatingSystem.IsLinux()) return;
        Environment.SetEnvironmentVariable("AVAMUX_NO_SYSTEMD_SCOPES", systemd ? null : "1");
        try
        {
            SpawningPlugin.Tag = "97" + Random.Shared.Next(1000, 9999);
            using var box = new Sandbox();
            await using var app = new AppServices(box.Paths);
            app.Plugins.AddBuiltIn(() => new SpawningPlugin());
            app.Plugins.Start();
            var tag = SpawningPlugin.Tag;
            await Until(() => Sleeps(tag).Count == 2);
            Assert.Equal(2, Sleeps(tag).Count);
            if (systemd && !SpawningPlugin.Last!.Contained) return; // no systemd user session here: the fallback test covers the rest
            var listed = SpawningPlugin.Last!.List();
            Assert.True(2 == listed.Count(p => p.Name == "sleep" && p.CommandLine.Contains("sleep " + tag)), string.Join(" | ", listed.Select(p => $"{p.Pid} {p.CommandLine}")));
            app.Plugins.SetEnabled("spawner", false);
            await Until(() => Sleeps(tag).Count == 0);
            Assert.Empty(Sleeps(tag)); // the helper in its own session too
        }
        finally { Environment.SetEnvironmentVariable("AVAMUX_NO_SYSTEMD_SCOPES", null); }
    }

    [Fact]
    public Task A_plugins_programs_end_with_it_and_so_does_what_they_started() => Run(systemd: true);

    [Fact]
    public async Task When_avamux_dies_without_quitting_its_plugins_programs_end_too_even_ones_that_ignore_SIGTERM()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var box = new Sandbox();
        var tag = "96" + Random.Shared.Next(1000, 9999);
        using var avamux = Process.Start(new ProcessStartInfo("sleep", ["1000"]) { UseShellExecute = false })!; // stands in for avamux
        var processes = new Avamux.Core.Plugins.PluginProcesses("crash", box.Root, owner: avamux.Id);
        if (!processes.Contained) { avamux.Kill(); return; } // the sentinel needs a systemd user session
        var psi = new ProcessStartInfo("sh") { UseShellExecute = false };
        foreach (var a in new[] { "-c", $"trap '' TERM; setsid sh -c 'trap \"\" TERM; exec sleep {tag}1' & exec sleep {tag}2" }) psi.ArgumentList.Add(a);
        processes.Start(psi);
        await Until(() => Sleeps(tag).Count == 2);
        Assert.Equal(2, Sleeps(tag).Count);
        avamux.Kill();
        await Until(() => Sleeps(tag).Count == 0, 6000);
        Assert.Empty(Sleeps(tag));
    }

    [Fact]
    public Task Without_systemd_they_are_followed_by_parent_and_ended_too() => Run(systemd: false);
}

public sealed class SetupPlugin : IAvamuxPlugin
{
    public static string Command = "", Log = "";
    public string Id => "setup";
    public string Name => "Setup";
    public string Description => "";
    public void Activate(IPluginContext context) => context.AddAiProviderSetup(new AiProviderConfig
    {
        Id = "setup-voice", Kind = Avamux.Core.Ai.ClaudeCodeProvider.KindId, Name = "Voice", Command = Command, Model = "haiku",
        Args = ["--name", "Voice"], Env = { ["ENABLE_TOOL_SEARCH"] = "false", ["FAKE_AGENT_LOG"] = Log },
    });
    public void Deactivate() { }
}

[Collection("plugins")]
public class PluginAiSetupTests
{
    [Fact]
    public async Task A_plugin_sets_up_a_provider_of_its_own_that_chats_use_and_settings_do_not_list()
    {
        await using var b = new AiTests.Box();
        SetupPlugin.Command = AiTests.Fake("fake-claude.py");
        SetupPlugin.Log = b.Log;
        b.App.Plugins.AddBuiltIn(() => new SetupPlugin());
        b.App.Plugins.Start();
        Assert.DoesNotContain(b.App.Ai.Configs, c => c.Id == "setup-voice");
        Assert.DoesNotContain(b.App.Ai.Providers, p => p.Id == "setup-voice");
        var chat = b.App.Ai.Chats.Create(new AiChatRequest { ProviderId = "setup-voice", WorkingDirectory = b.Sandbox.Root });
        await b.App.Ai.Chats.SendAsync(chat.Id, "hello").WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains("Echo: hello", Avamux.Core.Ai.ChatService.Thread(b.App.Ai.Chats.Get(chat.Id)).Last().Text);
        var args = b.Args();
        Assert.Equal("Voice", args[args.IndexOf("--name") + 1]);
        Assert.Equal("haiku", args[args.IndexOf("--model") + 1]);
        Assert.Throws<InvalidOperationException>(() => b.App.Ai.Put(new AiProviderConfig { Id = "setup-voice", Kind = "claude-code", Name = "x" }));
        Assert.Contains("AI set-ups of its own: Voice", b.App.Plugins.Get("setup").Adds);
        b.App.Plugins.SetEnabled("setup", false);
        Assert.Null(b.App.Ai.Config("setup-voice"));
    }
}
