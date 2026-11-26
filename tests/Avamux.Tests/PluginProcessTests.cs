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
    public Task Without_systemd_they_are_followed_by_parent_and_ended_too() => Run(systemd: false);
}
