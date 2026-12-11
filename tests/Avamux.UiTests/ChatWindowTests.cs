using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avamux.Core.Ai;
using Avamux.Plugins;
using Avamux.Views;

namespace Avamux.UiTests;

/// <summary>One conversation in a window of its own (for plugins such as a voice companion), and plugin windows that keep their place.</summary>
public class ChatWindowTests
{
    [AvaloniaFact]
    public async Task A_chat_window_shows_that_chat_alone_without_the_list_or_provider_choices()
    {
        using var h = new ChatHarness();
        var other = h.Services.Ai.Chats.Create(new AiChatRequest { ProviderId = "claude-code", Title = "Other" });
        var mine = h.Services.Ai.Chats.Create(new AiChatRequest { ProviderId = "claude-code", Title = "Mine", Owner = "plugin:test" });
        await h.Services.Ai.Chats.SendAsync(mine.Id, "hello window").WaitAsync(TimeSpan.FromSeconds(30));
        var host = new AppChatHost(null!);
        var window = (PluginWindow)await host.ShowChatWindowAsync(mine.Id, "Mine", new PluginWindowOptions { Activate = false, Standalone = true, Width = 600, Height = 500 });
        try
        {
            h.Settle(200);
            var page = window.GetVisualDescendants().OfType<ChatPage>().Single();
            Assert.Equal(mine.Id, page.CurrentChat);
            Assert.False(window.ShowActivated);
            Assert.Empty(page.GetVisualDescendants().OfType<ListBox>()); // no list of chats
            Assert.DoesNotContain(page.GetVisualDescendants().OfType<ComboBox>(), c => c.IsEffectivelyVisible);
            var texts = page.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? string.Concat((t.Inlines ?? []).OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text))).ToList();
            Assert.Contains(texts, t => t.Contains("Echo: hello window"));
            Assert.Equal("plugin:test", h.Services.Ai.Chats.Get(mine.Id).Owner);
            Assert.Null(h.Services.Ai.Chats.Get(other.Id).Owner);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void A_plugin_window_keeps_its_place_under_the_name_it_was_given()
    {
        using var h = new ChatHarness();
        var ui = new AppPluginUi();
        var first = (PluginWindow)ui.ShowWindow("Pictures", new TextBlock { Text = "x" }, new PluginWindowOptions { RememberAs = "test-pictures", Standalone = true, Width = 500, Height = 400 });
        h.Settle();
        first.Position = new Avalonia.PixelPoint(120, 90);
        first.Width = 640;
        h.Settle(700); // remembered after it has been still for a moment
        first.Close();
        var place = h.Services.Ui.Window("test-pictures");
        Assert.NotNull(place);
        Assert.Equal(640, place!.Width);
        var second = (PluginWindow)ui.ShowWindow("Pictures", new TextBlock { Text = "y" }, new PluginWindowOptions { RememberAs = "test-pictures", Standalone = true, Width = 500, Height = 400 });
        h.Settle();
        try { Assert.Equal(640, second.Width); }
        finally { second.Close(); }
    }

    [AvaloniaFact]
    public void A_plugin_can_show_the_same_content_again_after_its_window_was_closed()
    {
        using var h = new ChatHarness();
        var ui = new AppPluginUi();
        var board = new Border { Child = new TextBlock { Text = "pictures" } };
        var first = (PluginWindow)ui.ShowWindow("Pictures", board, new PluginWindowOptions { Standalone = true, Width = 500, Height = 400 });
        h.Settle();
        first.Close(); // by hand, say: the plugin still has the content and shows it again
        h.Settle();
        Assert.Null(board.Parent);
        var second = (PluginWindow)ui.ShowWindow("Pictures", board, new PluginWindowOptions { Standalone = true, Width = 500, Height = 400 });
        h.Settle();
        try { Assert.Same(board, second.Body); Assert.True(board.IsAttachedToVisualTree()); }
        finally { second.Close(); }
    }
}
