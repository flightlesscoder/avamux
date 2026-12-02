extern alias mcp;
using System.Text.Json.Nodes;
using Avamux.Core;
using Avamux.Core.Ai;
using Avamux.Plugins;
using mcp::Avamux.Plugins.Mcp;
using mcp::Avamux.Plugins.Mcp.Packs;

namespace Avamux.Tests;

/// <summary>The MCP tools plugin: its switches, its pi-like tools, and handing them to the avamux harness.</summary>
public class McpPluginTests
{
    private static AiTool T(string name, AiToolRisk risk = AiToolRisk.Read) => new()
    {
        Name = name, Description = name, InputSchema = new JsonObject { ["type"] = "object" }, Risk = risk,
        Run = _ => Task.FromResult(AiToolResult.Ok(name)),
    };

    private static List<AiToolPack> Packs() =>
    [
        new() { Id = "files", Name = "Files", Category = AiToolCategories.Files, Tools = [T("read"), T("write", AiToolRisk.Write)] },
        new() { Id = "shell", Name = "Shell", Category = AiToolCategories.Shell, Tools = [T("bash", AiToolRisk.Execute)] },
        new() { Id = "router", Name = "Router", Category = AiToolCategories.Network, Tools = [T("router_info"), T("read")] },
    ];

    private static List<string> Names(ToolHost host, string provider = "p", string? chat = null) =>
        host.ToolsFor(new AiToolScope(provider, chat, "/")).Select(t => t.Tool.Name).ToList();

    private static List<string> Asked(ToolHost host, string provider = "p", string? chat = null) =>
        host.ToolsFor(new AiToolScope(provider, chat, "/")).Where(t => t.Ask).Select(t => t.Tool.Name).ToList();

    [Fact]
    public void Each_tool_is_on_ask_or_off_from_the_narrowest_level_and_the_most_specific_key()
    {
        using var box = new Sandbox();
        var host = new ToolHost(box.Root, Packs);
        // Nobody chose: everything is offered (a second tool of the same name under its pack's name); reads are on, the rest ask.
        Assert.Equal(["read", "write", "bash", "router_info", "router_read"], Names(host));
        Assert.Equal(["write", "bash"], Asked(host));

        host.SetGlobal("category:shell", AiToolMode.Off);
        host.SetGlobal("pack:router", AiToolMode.Off);
        Assert.Equal(["read", "write"], Names(host));

        // The user decides how much they are asked: write runs freely, bash comes back but asks.
        host.SetGlobal("tool:write", AiToolMode.On);
        host.SetGlobal("tool:bash", AiToolMode.Ask);
        Assert.Equal(["read", "write", "bash"], Names(host));
        Assert.Equal(["bash"], Asked(host));

        // A provider can differ from avamux-wide, and a chat from its provider.
        host.SetForProvider("p", "category:files", AiToolMode.Off);
        Assert.Equal(["bash"], Names(host));
        Assert.Equal(["read", "write", "bash"], Names(host, provider: "other"));
        host.SetForChat("c1", "tool:write", AiToolMode.Ask);
        Assert.Equal(["write", "bash"], Names(host, chat: "c1"));
        Assert.Equal(["write", "bash"], Asked(host, chat: "c1"));

        var switches = host.Switches(new AiToolScope("p", "c1", "/"));
        Assert.True(switches.Single(s => s.Key == "tool:write").ChatOverride);
        Assert.Equal(AiToolMode.Ask, switches.Single(s => s.Key == "tool:write").Mode);
        Assert.True(switches.Single(s => s.Key == "pack:files").Mixed); // write asks, read is off
        Assert.Equal(["category:files", "pack:files", "tool:read", "tool:write"], switches.Take(4).Select(s => s.Key));

        // Setting a group sets all of it at that level: what was set for its tools there goes.
        host.SetForChat("c1", "category:files", AiToolMode.On);
        Assert.Empty(Asked(host, chat: "c1").Where(n => n is "read" or "write"));
        Assert.Equal(["category:files"], host.Snapshot().Chats["c1"].Keys);

        // Kept on disk (written as "on", "ask", "off"; true and false from before still read); default removes the key.
        File.WriteAllText(Path.Combine(box.Root, "config.json"), File.ReadAllText(Path.Combine(box.Root, "config.json")).Replace("\"tool:bash\": \"ask\"", "\"tool:bash\": true"));
        var again = new ToolHost(box.Root, Packs);
        Assert.Equal(AiToolMode.On, again.Snapshot().Switches["tool:bash"]);
        again.SetForChat("c1", "category:files", null);
        Assert.Empty(again.Snapshot().Chats);
        Assert.Throws<ArgumentException>(() => again.SetGlobal("pack:nope", AiToolMode.Off));
    }

    [Fact]
    public void A_profile_in_force_says_exactly_which_tools_and_how_and_a_chat_can_still_change_single_ones()
    {
        using var box = new Sandbox();
        var host = new ToolHost(box.Root, Packs);
        // A fresh setup has starter profiles, and none is in force.
        Assert.Equal(["Coding", "No tools", "Read only"], host.Profiles.Select(p => p.Name));
        Assert.Null(host.ProfileFor(new AiToolScope("p", "c", "/")));

        var net = host.SaveProfile(new AiToolProfile("", "Networking and network troubleshooting", "Routers and pings",
            new Dictionary<string, AiToolMode?> { ["category:network"] = AiToolMode.On, ["tool:bash"] = AiToolMode.Ask, ["tool:read"] = null }));
        Assert.Equal("networking-and-network-troubleshooting", net.Id);
        host.SetGlobal("category:shell", AiToolMode.Off); // avamux-wide settings do not count while a profile is in force

        host.SetChatProfile("c1", net.Id);
        Assert.Equal(["read", "bash", "router_info", "router_read"], Names(host, chat: "c1"));
        Assert.Equal(["bash"], Asked(host, chat: "c1")); // read: its own default (on); router: on as the profile says
        host.SetForChat("c1", "tool:router_read", AiToolMode.Off);
        host.SetForChat("c1", "tool:write", AiToolMode.Ask);
        Assert.Equal(["read", "write", "bash", "router_info"], Names(host, chat: "c1"));
        var switches = host.Switches(new AiToolScope("p", "c1", "/"));
        Assert.True(switches.Single(x => x.Key == "pack:router").Mixed);
        Assert.True(switches.Single(x => x.Key == "tool:write").ChatOverride);

        // A provider's profile applies to its chats; avamux's default to the rest; "" is no profile for one chat.
        host.SetProviderProfile("p", "read-only");
        Assert.Equal(["read"], Names(host, chat: "c2"));
        host.SetDefaultProfile("coding");
        Assert.Equal(["read", "write", "bash"], Names(host, provider: "other", chat: "c3"));
        Assert.Equal(["write", "bash"], Asked(host, provider: "other", chat: "c3"));
        host.SetChatProfile("c4", "");
        Assert.Equal(["read", "write", "router_info", "router_read"], Names(host, chat: "c4")); // the settings: shell is off

        // Choices made for a chat before it existed move to it; a deleted chat's are forgotten.
        host.SetChatProfile("draft-1", "no-tools");
        host.MoveChat("draft-1", "c5");
        Assert.Empty(Names(host, chat: "c5"));
        Assert.Equal("no-tools", host.ChatProfile("c5"));
        host.ForgetChat("c5");
        Assert.Null(host.ChatProfile("c5"));

        // Removing a profile takes it away from whatever used it; it is all kept on disk.
        host.RemoveProfile("Read only");
        Assert.Equal(["read", "write", "bash"], Names(host, chat: "c2")); // back to avamux's default, coding
        var again = new ToolHost(box.Root, Packs);
        Assert.Equal(["read", "write", "bash", "router_info"], Names(again, chat: "c1"));
        Assert.Equal(AiToolMode.Ask, again.Profile(net.Id)!.Tools["tool:bash"]);
        Assert.Throws<ArgumentException>(() => again.SaveProfile(new AiToolProfile("", " ", "", new Dictionary<string, AiToolMode?>())));
        Assert.Throws<KeyNotFoundException>(() => again.SetChatProfile("c1", "nope"));
    }

    [Fact]
    public void Profiles_written_before_modes_are_read_with_each_tools_own_default()
    {
        using var box = new Sandbox();
        File.WriteAllText(Path.Combine(box.Root, "config.json"), """{"Profiles":{"old":{"Name":"Old","Description":"","On":["tool:read","tool:bash"]}}}""");
        var host = new ToolHost(box.Root, Packs);
        host.SetChatProfile("c", "old");
        Assert.Equal(["read", "bash"], Names(host, chat: "c"));
        Assert.Equal(["bash"], Asked(host, chat: "c"));
        Assert.DoesNotContain("\"On\"", File.ReadAllText(Path.Combine(box.Root, "config.json")));
    }

    private static AiToolCall Call(string cwd, string json, CancellationToken ct = default) =>
        new() { Input = JsonNode.Parse(json)!.AsObject(), WorkingDirectory = cwd, StateDirectory = Path.Combine(cwd, ".state"), Cancel = ct };

    private static AiTool Tool(string name) => FilesPack.Create().Tools.Concat(ShellPack.Create().Tools).Single(t => t.Name == name);

    [Fact]
    public async Task Read_pages_through_long_files_and_hands_pictures_over_as_pictures()
    {
        using var box = new Sandbox();
        File.WriteAllLines(Path.Combine(box.Root, "long.txt"), Enumerable.Range(1, 2500).Select(i => $"line {i}"));
        var first = await Tool("read").Run(Call(box.Root, """{"path":"long.txt"}"""));
        Assert.StartsWith("line 1\n", first.Text);
        Assert.Contains("[Showing lines 1-2000 of 2500. Use offset=2001 to continue.]", first.Text);
        var rest = await Tool("read").Run(Call(box.Root, """{"path":"long.txt","offset":2001,"limit":3}"""));
        Assert.StartsWith("line 2001\nline 2002\nline 2003", rest.Text);
        Assert.Contains("497 more lines in file. Use offset=2004", rest.Text);
        Assert.True((await Tool("read").Run(Call(box.Root, """{"path":"nope.txt"}"""))).IsError);
        Assert.Contains("beyond end of file", (await Tool("read").Run(Call(box.Root, """{"path":"long.txt","offset":9999}"""))).Text);

        File.WriteAllBytes(Path.Combine(box.Root, "dot.png"), [0x89, 0x50, 0x4E, 0x47, 0, 0]);
        var picture = await Tool("read").Run(Call(box.Root, """{"path":"dot.png"}"""));
        Assert.Equal("image/png", Assert.Single(picture.Files).MimeType);
    }

    [Fact]
    public async Task Write_and_edit_change_files_exactly_and_refuse_what_is_ambiguous()
    {
        using var box = new Sandbox();
        var w = await Tool("write").Run(Call(box.Root, """{"path":"sub/a.txt","content":"one\ntwo\nthree\ntwo\n"}"""));
        Assert.Equal($"Successfully wrote 18 bytes to {Path.Combine(box.Root, "sub", "a.txt")}", w.Text);

        var ambiguous = await Tool("edit").Run(Call(box.Root, """{"path":"sub/a.txt","edits":[{"oldText":"two","newText":"2"}]}"""));
        Assert.True(ambiguous.IsError);
        Assert.Contains("Found 2 occurrences", ambiguous.Text);

        var ok = await Tool("edit").Run(Call(box.Root, """{"path":"sub/a.txt","edits":[{"oldText":"one\ntwo","newText":"1\n2"},{"oldText":"three","newText":"3"}]}"""));
        Assert.False(ok.IsError, ok.Text);
        Assert.Equal("1\n2\n3\ntwo\n", File.ReadAllText(Path.Combine(box.Root, "sub", "a.txt")));

        Assert.Contains("Could not find", (await Tool("edit").Run(Call(box.Root, """{"path":"sub/a.txt","edits":[{"oldText":"zzz","newText":"y"}]}"""))).Text);
        Assert.Contains("overlap", (await Tool("edit").Run(Call(box.Root, """{"path":"sub/a.txt","edits":[{"oldText":"1\n2","newText":"x"},{"oldText":"2\n3","newText":"y"}]}"""))).Text);

        // Windows line endings are kept; the old single-edit form still works.
        File.WriteAllText(Path.Combine(box.Root, "crlf.txt"), "a\r\nb\r\n");
        await Tool("edit").Run(Call(box.Root, """{"path":"crlf.txt","oldText":"a\nb","newText":"A\nB"}"""));
        Assert.Equal("A\r\nB\r\n", File.ReadAllText(Path.Combine(box.Root, "crlf.txt")));
    }

    [Fact]
    public async Task Ls_find_and_grep_list_and_search_as_pi_does()
    {
        using var sandbox = new Sandbox();
        var box = new { Root = Directory.CreateDirectory(Path.Combine(sandbox.Root, "work")).FullName };
        Directory.CreateDirectory(Path.Combine(box.Root, "src", "deep"));
        File.WriteAllText(Path.Combine(box.Root, ".hidden"), "");
        File.WriteAllText(Path.Combine(box.Root, "src", "a.cs"), "class A { }\n// TODO: one\n");
        File.WriteAllText(Path.Combine(box.Root, "src", "deep", "b.cs"), "class B { } // todo two\n");
        File.WriteAllText(Path.Combine(box.Root, "src", "deep", "c.txt"), "TODO three\n");
        File.WriteAllText(Path.Combine(box.Root, ".gitignore"), "ignored/\n");
        Directory.CreateDirectory(Path.Combine(box.Root, "ignored"));
        File.WriteAllText(Path.Combine(box.Root, "ignored", "x.cs"), "TODO hidden\n");
        await Proc("git", "init", "-q", box.Root);

        Assert.Equal(".git/\n.gitignore\n.hidden\nignored/\nsrc/", (await Tool("ls").Run(Call(box.Root, "{}"))).Text);
        Assert.Equal("src/a.cs\nsrc/deep/b.cs", (await Tool("find").Run(Call(box.Root, """{"pattern":"*.cs"}"""))).Text);
        Assert.Equal("No files found matching pattern", (await Tool("find").Run(Call(box.Root, """{"pattern":"*.rs"}"""))).Text);

        var grep = await Tool("grep").Run(Call(box.Root, """{"pattern":"todo","ignoreCase":true,"glob":"*.cs"}"""));
        Assert.Equal(["src/a.cs:2:// TODO: one", "src/deep/b.cs:1:class B { } // todo two"], grep.Text.Split('\n').Order());
        var limited = await Tool("grep").Run(Call(box.Root, """{"pattern":"TODO","limit":1}"""));
        Assert.Contains("[Showing the first 1 matches.", limited.Text);
        Assert.Equal("No matches found", (await Tool("grep").Run(Call(box.Root, """{"pattern":"nowhere"}"""))).Text);
    }

    private static async Task Proc(string program, params string[] args)
    {
        using var p = System.Diagnostics.Process.Start(program, args)!;
        await p.WaitForExitAsync();
    }

    [Fact]
    public async Task Bash_runs_in_the_chat_folder_keeps_the_end_of_long_output_and_reports_failures()
    {
        using var box = new Sandbox();
        var ok = await Tool("bash").Run(Call(box.Root, """{"command":"pwd; echo oops >&2"}"""));
        Assert.Equal($"{box.Root}\noops", ok.Text);

        var failed = await Tool("bash").Run(Call(box.Root, """{"command":"echo half; exit 3"}"""));
        Assert.True(failed.IsError);
        Assert.Equal("half\n\nCommand exited with code 3", failed.Text);

        var big = await Tool("bash").Run(Call(box.Root, """{"command":"seq 1 5000"}"""));
        Assert.StartsWith("3001\n", big.Text);
        var saved = big.Text[(big.Text.IndexOf("Full output: ") + 13)..].TrimEnd(']');
        Assert.Contains("[Showing the last 2000 of 5000 lines.", big.Text);
        Assert.Equal(5000, File.ReadLines(saved).Count());

        var slow = await Tool("bash").Run(Call(box.Root, """{"command":"echo started; sleep 30","timeout":1}"""));
        Assert.True(slow.IsError);
        Assert.Equal("started\n\nCommand timed out after 1 seconds", slow.Text);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Tool("bash").Run(Call(box.Root, """{"command":"sleep 30"}""", cts.Token)));
    }

    [Fact]
    public async Task Once_installed_and_on_the_plugin_hands_its_tools_to_the_harness_and_without_it_there_are_none()
    {
        await using var server = new HarnessTests.FakeServer();
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Ai.Put(new AiProviderConfig { Id = "h", Kind = HarnessProvider.KindId, Name = "Harness", Model = $"url:{server.Url}|m" });
        Assert.Null(app.Ai.ToolHost); // not installed: no tools

        app.Plugins.AddBuiltIn(() => new McpPlugin());
        app.Plugins.Start();
        Assert.NotNull(app.Ai.ToolHost);
        File.WriteAllText(Path.Combine(box.Root, "notes.txt"), "the answer is 42\n");
        var chat = app.Ai.Chats.Create(new AiChatRequest { ProviderId = "h", WorkingDirectory = box.Root });
        server.Script.Enqueue((null, "read", """{"path":"notes.txt"}"""));
        server.Script.Enqueue(("It is 42.", null, null));
        await app.Ai.Chats.SendAsync(chat.Id, "what is the answer?").WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("the answer is 42", ChatService.Thread(chat)[1].Tools.Single().Output);
        var offered = ((JsonArray)server.Requests[0]["tools"]!).Select(t => t!["function"]!["name"]!.ToString()).ToList();
        Assert.Equal(["read", "write", "edit", "ls", "find", "grep", "bash"], offered.Take(7));
        Assert.Contains("fetch", offered);
        Assert.Contains("ask_user", offered);

        // Switched off for this chat: the next turn offers no shell.
        app.Ai.ToolHost!.SetForChat(chat.Id, "category:shell", AiToolMode.Off);
        await app.Ai.Chats.SendAsync(chat.Id, "thanks");
        Assert.DoesNotContain("bash", ((JsonArray)server.Requests[^1]["tools"]!).Select(t => t!["function"]!["name"]!.ToString()));

        app.Plugins.SetEnabled("mcp", false);
        Assert.Null(app.Ai.ToolHost);
    }

    [Fact]
    public void Avamux_ships_the_plugin_ready_to_install_not_installed()
    {
        var available = Path.Combine(AppRun.RepoRoot, "src", "Avamux", "bin", "Debug", "net10.0", "plugins-available", "mcp");
        Assert.True(File.Exists(Path.Combine(available, "plugin.json")), "Build avamux first.");
        Assert.True(File.Exists(Path.Combine(available, "Avamux.Plugins.Mcp.dll")));
        Assert.DoesNotContain("Avamux.Plugins.Mcp", File.ReadAllText(Path.Combine(AppRun.RepoRoot, "src", "Avamux", "App.axaml.cs")));
    }
}
