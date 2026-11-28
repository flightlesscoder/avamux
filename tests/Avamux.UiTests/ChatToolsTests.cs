extern alias mcp;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Avamux.Core.Ai;
using Avamux.Plugins;
using Avamux.Views;

namespace Avamux.UiTests;

/// <summary>The Tools button of an avamux chat: a profile and single tools, before the first message and after.</summary>
public class ChatToolsTests
{
    private static ChatHarness Harness() => new(x =>
    {
        x.Services.Ai.Put(new AiProviderConfig { Id = "h", Kind = HarnessProvider.KindId, Name = "Harness", Model = "url:http://127.0.0.1:9|m" });
        x.Services.Config.Set("ai.chatProvider", System.Text.Json.Nodes.JsonValue.Create("h"));
        x.Services.Plugins.AddBuiltIn(() => new mcp::Avamux.Plugins.Mcp.McpPlugin());
        x.Services.Plugins.Start();
    });

    private static Button Tools(ChatHarness h) => h.Page.GetVisualDescendants().OfType<Button>().First(b => ToolTip.GetTip(b) as string == "Tools this chat may use");

    private static void ClickAt(ChatHarness h, Control c)
    {
        var at = c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), h.Window)!.Value;
        h.Window.MouseMove(at);
        h.Window.MouseDown(at, MouseButton.Left);
        h.Window.MouseUp(at, MouseButton.Left);
        h.Settle(minMs: 100);
    }

    private static StackPanel List(Button tools) => (StackPanel)((ScrollViewer)((Flyout)tools.Flyout!).Content!).Content!;

    [AvaloniaFact]
    public void A_new_chat_takes_a_profile_and_single_tools_before_its_first_message_and_keeps_them()
    {
        using var h = Harness();
        var tools = Tools(h);
        Assert.True(tools.IsVisible);
        ClickAt(h, tools);
        Assert.True(((Flyout)tools.Flyout!).IsOpen);
        var list = List(tools);
        var profile = list.Children.OfType<ComboBox>().Single();
        var names = profile.Items.OfType<ComboBoxItem>().Select(i => i.Content as string).ToList();
        Assert.Equal(["As the provider and avamux say (no profile)", "No profile: the switches decide", "Coding", "No tools", "Read only"], names);

        profile.SelectedItem = profile.Items.OfType<ComboBoxItem>().First(i => i.Content as string == "Read only");
        h.Settle(minMs: 50);
        // The list now shows what Read only gives: read on, bash off.
        Avalonia.Controls.Primitives.ToggleButton Mode(string name, string mode) => List(tools).Children.OfType<DockPanel>()
            .First(r => r.Children.OfType<StackPanel>().Any(l => (l.Children.FirstOrDefault() as TextBlock)?.Text == name))
            .Children.OfType<StackPanel>().First(p => p.Children.FirstOrDefault() is Avalonia.Controls.Primitives.ToggleButton)
            .Children.OfType<Avalonia.Controls.Primitives.ToggleButton>().First(b => b.Content as string == mode);
        Assert.True(Mode("read", "On").IsChecked);
        Assert.True(Mode("bash", "Off").IsChecked);
        ClickAt(h, Mode("write", "Ask")); // and one more tool for this chat, asking first
        h.Settle(minMs: 50);
        Assert.True(Mode("write", "Ask").IsChecked);

        // The first message creates the chat: what was chosen is the chat's now.
        h.Input.Text = "hello";
        h.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        h.WaitFor(() => h.Services.Ai.Chats.List().Count == 1);
        var chat = h.Services.Ai.Chats.List()[0];
        var host = h.Services.Ai.ToolHost!;
        Assert.Equal("read-only", host.ChatProfile(chat.Id));
        var on = host.ToolsFor(new AiToolScope("h", chat.Id, chat.Folder)).ToList();
        Assert.Equal(["read", "write", "ls", "find", "grep", "fetch", "web_search", "wiki_search", "wiki_read", "wiki_list", "ask_user"], on.Select(t => t.Tool.Name));
        Assert.Equal(["write", "fetch", "web_search"], on.Where(t => t.Ask).Select(t => t.Tool.Name));
    }
}

/// <summary>MCP tools' settings panel: the profiles, the default one, and the switches for when none is in force.</summary>
public class McpSettingsTests
{
    [AvaloniaFact]
    public void The_settings_list_the_profiles_and_choosing_the_default_one_saves_it()
    {
        using var h = new ChatHarness(x => { x.Services.Plugins.AddBuiltIn(() => new mcp::Avamux.Plugins.Mcp.McpPlugin()); x.Services.Plugins.Start(); });
        var host = (mcp::Avamux.Plugins.Mcp.ToolHost)h.Services.Ai.ToolHost!;
        host.SaveProfile(new AiToolProfile("", "Networking and network troubleshooting", "Routers, gateways, pings", new Dictionary<string, AiToolMode?> { ["category:network"] = null, ["tool:bash"] = AiToolMode.Ask, ["tool:read"] = null }));
        var entry = h.Services.Plugins.Get("mcp");
        var view = (Control)entry.SettingsViews.Single()();
        h.Window.Content = new ScrollViewer { Content = view };
        h.Settle(minMs: 200);
        var texts = view.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("Networking and network troubleshooting", texts);
        Assert.Contains("Read only", texts);
        Assert.DoesNotContain(texts, t => t == "Files" && texts.Count(x => x == "Files") > 1); // the single pack is not shown twice

        var choose = view.GetVisualDescendants().OfType<ComboBox>().First();
        choose.SelectedItem = choose.Items.OfType<ComboBoxItem>().First(i => i.Content as string == "Read only");
        h.Settle(minMs: 50);
        Assert.Equal("read-only", host.Snapshot().DefaultProfile);

        // The web search server is kept as the tools' option.
        var searxng = view.GetVisualDescendants().OfType<TextBox>().Single(t => t.PlaceholderText?.Contains("DuckDuckGo") == true);
        searxng.Text = "http://localhost:8888";
        var save = view.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "Save" || (b.Content as TextBlock)?.Text == "Save");
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        h.Settle(minMs: 50);
        Assert.Equal("http://localhost:8888", ((mcp::Avamux.Plugins.Mcp.ToolHost)host).Option("searxngUrl"));

        if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { Length: > 0 } dir)
            h.Window.CaptureRenderedFrame()?.Save(Path.Combine(dir, "mcp-settings.png"));
    }
}

/// <summary>The bar that offers to start an avamux chat's model follows the model chosen at the top, and the other way round.</summary>
public class ChatServerBarTests
{
    [AvaloniaFact]
    public void The_start_bar_names_and_picks_the_model_chosen_at_the_top_and_picking_one_there_changes_the_chat_model()
    {
        using var h = new ChatHarness(x =>
        {
            x.Services.Ai.Put(new AiProviderConfig { Id = "h", Kind = HarnessProvider.KindId, Name = "avamux" });
            x.Services.Config.Set("ai.chatProvider", System.Text.Json.Nodes.JsonValue.Create("h"));
            // Three profiles sharing a port nothing answers on, as start scripts often do.
            foreach (var (id, name) in new[] { ("alpha", "Alpha 7B"), ("beta", "Beta 13B"), ("gamma", "Gamma 30B") })
                x.Services.Workloads.PutProfile(new Avamux.Core.Workloads.WorkloadProfile { Id = id, Name = name, Kind = Avamux.Core.Workloads.WorkloadProfile.LlamaCpp, Binary = "/bin/true", Alias = id, Port = 1, Group = "" });
        });
        var combos = h.Page.GetVisualDescendants().OfType<ComboBox>().ToList();
        ComboBox Model() => h.Page.GetVisualDescendants().OfType<ComboBox>().First(c => ToolTip.GetTip(c) as string == "Model: pick one or type its name");
        ComboBox Bar() => h.Page.GetVisualDescendants().OfType<ComboBox>().First(c => c.Items.OfType<ComboBoxItem>().Any(i => (i.Content as string)?.StartsWith("Alpha 7B") == true) && ToolTip.GetTip(c) is null);
        string BarText() => h.Texts().First(t => t.StartsWith("Nothing answers on port 1"));
        void Choose(ComboBox c, string startsWith)
        {
            c.SelectedItem = c.Items.OfType<ComboBoxItem>().First(i => (i.Content as string)?.StartsWith(startsWith) == true);
            h.Settle(minMs: 50);
        }

        h.WaitFor(() => Model().Items.OfType<ComboBoxItem>().Any(i => (string?)i.Tag == "profile:beta"));
        Choose(Model(), "Beta 13B");
        h.WaitFor(() => h.Texts().Any(t => t.StartsWith("Nothing answers on port 1 (Beta 13B)")));
        Assert.Equal("beta", (Bar().SelectedItem as ComboBoxItem)?.Tag);

        // Changing quickly: the bar ends on the last choice, never one before it.
        Choose(Model(), "Alpha 7B");
        Choose(Model(), "Gamma 30B");
        try { h.WaitFor(() => BarText().StartsWith("Nothing answers on port 1 (Gamma 30B)") && (Bar().SelectedItem as ComboBoxItem)?.Tag as string == "gamma", 5000); }
        catch (TimeoutException) { Assert.Fail($"bar: {BarText()} | bar pick: {(Bar().SelectedItem as ComboBoxItem)?.Tag} | model: {(Model().SelectedItem as ComboBoxItem)?.Tag}"); }

        // Picking another profile in the bar makes it the chat's model.
        Choose(Bar(), "Alpha 7B");
        h.WaitFor(() => (Model().SelectedItem as ComboBoxItem)?.Tag as string == "profile:alpha" && BarText().StartsWith("Nothing answers on port 1 (Alpha 7B)"));
    }
}

/// <summary>Typing "/" in an avamux chat offers the prompt templates and /compact.</summary>
public class ChatSlashTests
{
    [AvaloniaFact]
    public void Typing_a_slash_offers_templates_and_tab_takes_the_first()
    {
        using var h = new ChatHarness(x =>
        {
            x.Services.Ai.Put(new AiProviderConfig { Id = "h", Kind = HarnessProvider.KindId, Name = "avamux", Model = "url:http://127.0.0.1:9|m" });
            x.Services.Config.Set("ai.chatProvider", System.Text.Json.Nodes.JsonValue.Create("h"));
            var prompts = Directory.CreateDirectory(Path.Combine(x.Services.Ai.Dir, "prompts")).FullName;
            File.WriteAllText(Path.Combine(prompts, "review.md"), "---\ndescription: Review staged changes\n---\nReview it.");
            File.WriteAllText(Path.Combine(prompts, "rename.md"), "Rename $1.");
        });
        h.Input.Text = "/re";
        h.Settle(minMs: 50);
        var offered = h.Texts().Where(t => t.StartsWith('/')).ToList();
        Assert.Contains(offered, t => t.StartsWith("/rename"));
        Assert.Contains(offered, t => t.StartsWith("/review  —  Review staged changes"));
        Assert.DoesNotContain(offered, t => t.StartsWith("/compact"));

        h.Input.Text = "/";
        h.Settle(minMs: 50);
        Assert.Contains(h.Texts(), t => t.StartsWith("/compact  [what to focus on]"));

        h.Input.Text = "/rev";
        h.Settle(minMs: 50);
        h.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
        h.Settle(minMs: 50);
        Assert.Equal("/review ", h.Input.Text);
        Assert.DoesNotContain(h.Texts(), t => t.StartsWith("/rename"));
    }
}
