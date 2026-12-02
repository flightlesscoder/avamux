using System.Text;
using System.Text.Json.Nodes;
using Avamux.Core.Config;
using Avamux.Core.Terminal;

namespace Avamux.Tests;

/// <summary>Terminal profiles: which are offered, how each starts a tab, and what detection finds.</summary>
public class TerminalProfileTests
{
    private static TerminalSettings With(params TerminalProfile[] profiles) => new() { Profiles = [.. profiles] };

    [Fact]
    public void With_no_profiles_the_fallback_is_offered_and_is_the_default()
    {
        var settings = new TerminalSettings();
        var all = TerminalProfiles.All(settings);
        Assert.Same(TerminalProfiles.Fallback, Assert.Single(all));
        Assert.Same(TerminalProfiles.Fallback, TerminalProfiles.Default(settings));
        var options = TerminalProfiles.Options(TerminalProfiles.Fallback, settings, "/home/me");
        Assert.True(options.LoginShell);              // the shell starts as a login shell, as before profiles
        Assert.Null(options.Profile);
        Assert.Empty(options.Args!);
    }

    [Fact]
    public void Configured_profiles_come_first_then_detected_ones_not_already_there()
    {
        var settings = With(new TerminalProfile { Name = "Work", Command = "ssh me@example.com" }, new TerminalProfile { Name = "Zsh", Shell = "/usr/bin/zsh" },
            new TerminalProfile { Name = "Mac only", Platform = OperatingSystem.IsMacOS() ? "linux" : "macos" }, new TerminalProfile { Name = "work", Command = "duplicate" });
        var detected = new[]
        {
            new TerminalProfile { Name = "Zsh", Shell = "/bin/zsh", Detected = true },        // same name: left out
            new TerminalProfile { Name = "Fish", Shell = "/usr/bin/fish", Detected = true },
        };
        var all = TerminalProfiles.All(settings, detected);
        Assert.Equal(["Work", "Zsh", "Fish"], all.Select(p => p.Name));
        Assert.Equal("Work", TerminalProfiles.Default(settings, detected).Name);
        settings.DefaultProfile = "fish";
        Assert.Equal("Fish", TerminalProfiles.Default(settings, detected).Name);
        settings.DetectProfiles = false;
        Assert.Equal(["Work", "Zsh"], TerminalProfiles.All(settings, detected).Select(p => p.Name));
        Assert.Equal("Work", TerminalProfiles.Default(settings, detected).Name); // a default no longer offered: the first
        Assert.Equal("Zsh", TerminalProfiles.Find(all, "2")!.Name);              // by its number in the menu
        Assert.Null(TerminalProfiles.Find(all, "9"));
    }

    [Fact]
    public void A_profile_becomes_start_options()
    {
        var settings = new TerminalSettings { Shell = "/bin/bash" };
        var ssh = TerminalProfiles.Options(new TerminalProfile { Name = "Box", Command = "ssh me@example.com", Cwd = "~/work", Color = "#3fb950", Env = { ["A"] = "1" } }, settings, "/home/me");
        Assert.Equal("/bin/bash", ssh.Command);
        Assert.Equal(["-l", "-c", "ssh me@example.com"], ssh.Args!);
        Assert.Equal("/home/me/work", ssh.Cwd);
        Assert.Equal("Box", ssh.Profile);
        Assert.Equal("#3fb950", ssh.Color);
        Assert.Equal("1", ssh.Env!["A"]);
        Assert.Null(ssh.Look);

        var pwsh = TerminalProfiles.Options(new TerminalProfile { Name = "PS", Shell = "pwsh", Args = ["-NoLogo"], FontSize = 15, Background = "#101010", Color = "not a colour" }, settings, "/home/me", cwd: "/tmp", name: "ps tab");
        Assert.Equal("pwsh", pwsh.Command);
        Assert.Equal(["-NoLogo"], pwsh.Args!);
        Assert.Equal("/tmp", pwsh.Cwd);                // the caller's folder wins
        Assert.Equal("ps tab", pwsh.Name);
        Assert.Null(pwsh.Color);
        Assert.Equal(new TerminalLook(null, 15, "#101010", null), pwsh.Look);

        var fish = TerminalProfiles.Options(new TerminalProfile { Name = "Fish", Shell = "/usr/bin/fish", Command = "htop" }, settings, "/home/me");
        Assert.Equal(["-l", "-c", "htop"], fish.Args!);
        var nu = TerminalProfiles.Options(new TerminalProfile { Name = "Nu", Shell = "nu", Command = "ls" }, settings, "/home/me");
        Assert.Equal(["-c", "ls"], nu.Args!);
    }

    [Fact]
    public void Profiles_round_trip_through_the_settings_files()
    {
        using var box = new Sandbox();
        using var config = new ConfigService(box.Paths);
        var profiles = new List<TerminalProfile> { new() { Name = "Box", Command = "ssh me@example.com", Env = { ["TERM"] = "xterm" }, FontSize = 14 } };
        config.Set("terminal.profiles", Avamux.Core.JsonUtil.ToNode(profiles), ConfigScope.Home);
        config.Reload();
        var read = Assert.Single(config.Settings.Terminal.Profiles);
        Assert.Equal("ssh me@example.com", read.Command);
        Assert.Equal("xterm", read.Env["TERM"]);
        Assert.Equal(14, read.FontSize);
        Assert.False(read.Detected);
        Assert.DoesNotContain("detected", File.ReadAllText(config.FileFor(ConfigScope.Home)));
    }

    [Fact]
    public void Shells_are_found_in_etc_shells_and_on_the_path()
    {
        var files = new HashSet<string> { "/usr/bin/zsh", "/bin/bash", "/usr/bin/bash", "/opt/pwsh/pwsh", "/usr/local/bin/nu" };
        var found = TerminalProfiles.Shells(["# comment", "/bin/bash", "/usr/bin/bash", "/usr/bin/zsh", "/bin/fish"], ["/opt/pwsh", "/usr/local/bin"], files.Contains);
        Assert.Equal(["Bash", "Zsh", "PowerShell", "Nushell"], found.Select(p => p.Name));
        Assert.Equal("/bin/bash", found[0].Shell);   // the first listed; /bin/fish does not exist
        Assert.All(found, p => Assert.True(p.Detected));
    }

    [Fact]
    public void Container_lists_are_read()
    {
        const string distrobox = "ID           | NAME                 | STATUS             | IMAGE\n1a2b3c4d5e6f | fedora               | Up 2 hours         | registry.fedoraproject.org/fedora-toolbox:41\n" +
                                 "abcdef123456 | arch-dev             | Exited (0) 3 days  | quay.io/toolbx/arch-toolbox:latest\nbad          | rm -rf;              | Up                 | x\n";
        Assert.Equal(["fedora", "arch-dev"], TerminalProfiles.DistroboxNames(distrobox));
        const string toolbox = "CONTAINER ID  CONTAINER NAME     CREATED      STATUS   IMAGE NAME\n5f2c1a3b4d5e  fedora-toolbox-41  2 weeks ago  exited   registry.fedoraproject.org/fedora-toolbox:41\n";
        Assert.Equal(["fedora-toolbox-41"], TerminalProfiles.ToolboxNames(toolbox));
        Assert.Empty(TerminalProfiles.ToolboxNames(""));
    }

    [Fact]
    public void Environment_values_expand_variables_and_home()
    {
        var env = new Dictionary<string, string> { ["HOME"] = "/home/me", ["USER"] = "me" };
        Assert.Equal("/home/me/bin:/usr/bin", TerminalManager.ExpandVariables("$HOME/bin:/usr/bin", env, "/home/me"));
        Assert.Equal("me-", TerminalManager.ExpandVariables("${USER}-$MISSING", env, "/home/me"));
        Assert.Equal("/home/me/x", TerminalManager.ExpandVariables("~/x", env, "/home/me"));
    }

    [Fact]
    public async Task A_tab_from_a_profile_gets_its_environment_folder_and_marks()
    {
        if (OperatingSystem.IsWindows()) return;
        using var box = new Sandbox();
        using var config = new ConfigService(box.Paths);
        config.Settings.Terminal.Profiles = [new TerminalProfile { Name = "Probe", Shell = "/bin/sh", Command = "echo greeting=$GREETING here=$(pwd); sleep 2", Cwd = box.Root, Env = { ["GREETING"] = "hi-$NAME_PART", ["NAME_PART"] = "x" }, Color = "#ff0000", FontSize = 16 }];
        using var terminals = new TerminalManager(box.Paths, config);
        var s = await terminals.CreateFromProfileAsync("probe");
        var seen = "";
        for (var i = 0; i < 100 && !seen.Contains("here="); i++) { await Task.Delay(50); seen = Encoding.UTF8.GetString(s.Snapshot()); }
        Assert.Contains("greeting=hi-", seen);
        Assert.Contains("here=" + box.Root, seen);
        Assert.Equal("Probe", s.Profile);
        Assert.Equal("Probe", s.Info().Profile);
        Assert.Equal("#ff0000", s.Color);
        Assert.Equal(16, s.Look!.FontSize);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => terminals.CreateFromProfileAsync("nope"));
        var plain = terminals.CreateDefault(box.Root);   // no default set: the first profile
        Assert.Equal("Probe", plain.Profile);
        terminals.Close(s.Id); terminals.Close(plain.Id);
    }
}
