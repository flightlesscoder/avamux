extern alias mcp;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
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
        list = List(tools);
        CheckBox Box(string name) => list.Children.OfType<CheckBox>().First(b => (b.Content as TextBlock)?.Text?.StartsWith(name) == true
            || b.Content is StackPanel s && (s.Children[0] as TextBlock)?.Text?.StartsWith(name) == true);
        Assert.True(Box("read").IsChecked);
        Assert.False(Box("bash").IsChecked);
        Box("write").IsChecked = true; // and one more tool, for this chat
        h.Settle(minMs: 50);

        // The first message creates the chat: what was chosen is the chat's now.
        h.Input.Text = "hello";
        h.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        h.WaitFor(() => h.Services.Ai.Chats.List().Count == 1);
        var chat = h.Services.Ai.Chats.List()[0];
        var host = h.Services.Ai.ToolHost!;
        Assert.Equal("read-only", host.ChatProfile(chat.Id));
        var on = host.ToolsFor(new AiToolScope("h", chat.Id, chat.Folder)).Select(t => t.Tool.Name).ToList();
        Assert.Equal(["read", "write", "ls", "find", "grep"], on);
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
        host.SaveProfile(new AiToolProfile("", "Networking and network troubleshooting", "Routers, gateways, pings", ["category:network", "tool:bash", "tool:read"]));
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

        if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { Length: > 0 } dir)
            h.Window.CaptureRenderedFrame()?.Save(Path.Combine(dir, "mcp-settings.png"));
    }
}
