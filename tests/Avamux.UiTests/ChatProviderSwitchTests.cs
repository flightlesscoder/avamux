using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avamux.Core.Ai;

namespace Avamux.UiTests;

/// <summary>Choosing the agent, model and effort in the model picker, before a chat starts and in one.</summary>
public sealed class ChatProviderSwitchTests
{
    [AvaloniaFact]
    public void Switching_back_and_forth_before_a_chat_starts()
    {
        using var h = new ChatHarness();
        h.Choose("pi");
        Assert.StartsWith("pi", h.Choice);
        h.Choose("claude-code");
        Assert.StartsWith("Claude Code", h.Choice);
        h.Choose("pi");
        Assert.StartsWith("pi", h.Choice);
    }

    private static string Empty(ChatHarness h) => h.Texts().First(t => t.StartsWith("Type a message below"));

    [AvaloniaFact]
    public void The_text_before_the_first_message_follows_the_choices()
    {
        using var h = new ChatHarness();
        Assert.Contains("with Claude Code.", Empty(h));
        Assert.Contains("It works in " + h.Services.Ai.DefaultFolder, Empty(h));
        h.Choose("pi");
        h.WaitFor(() => Empty(h).Contains("with pi."));
        h.Choose("claude-code", "haiku");
        h.WaitFor(() => Empty(h).Contains("with Claude Code (Haiku)."));
        Assert.Equal("Claude Code · Haiku", h.Choice);
        var folder = Path.Combine(h.Root, "elsewhere");
        Directory.CreateDirectory(folder);
        h.Page.ConfigureAsync(folder: folder).GetAwaiter().GetResult();
        h.Settle();
        Assert.Contains("It works in " + folder, Empty(h));
        Assert.Contains("with Claude Code (Haiku).", Empty(h));
    }

    [AvaloniaFact]
    public void Switching_back_and_forth_in_a_chat()
    {
        using var h = new ChatHarness();
        h.Send("hello");
        var chats = h.Services.Ai.Chats;
        h.WaitFor(() => chats.List().Count == 1 && !chats.IsBusy(chats.List()[0].Id));
        h.Choose("pi");
        h.WaitFor(() => chats.List()[0].ProviderId == "pi");
        h.Choose("claude-code");
        h.WaitFor(() => chats.List()[0].ProviderId == "claude-code");
        h.Choose("pi");
        h.WaitFor(() => chats.List()[0].ProviderId == "pi");
        // pi's thinking levels, picked twice over, keep working too.
        h.Choose("pi", effort: "minimal");
        h.WaitFor(() => chats.List()[0].Effort == "minimal");
        h.Choose("pi", effort: "high");
        h.WaitFor(() => chats.List()[0].Effort == "high");
        Assert.EndsWith(" · high", h.Choice);
        h.Choose("claude-code");
    }

    [AvaloniaFact]
    public void A_model_typed_in_the_picker_is_used_by_its_name()
    {
        using var h = new ChatHarness();
        h.Choose("claude-code", "claude-something-new");
        Assert.Equal("Claude Code · claude-something-new", h.Choice);
        h.Send("hello");
        var chats = h.Services.Ai.Chats;
        h.WaitFor(() => chats.List().Count == 1);
        Assert.Equal("claude-something-new", chats.List()[0].Model);
    }

    [AvaloniaFact]
    public void The_picker_describes_each_model_and_a_chat_keeps_its_kind()
    {
        using var h = new ChatHarness();
        var picker = h.OpenPicker();
        picker.ShowSource(false, "claude-code");
        h.WaitFor(() => picker.Loaded && picker.Listed.Count > 0);
        var opus = picker.Listed.First(m => m.Id == "opus");
        Assert.Contains(opus.Tags, t => t.Text == "Thinking");
        Assert.Contains(opus.Tags, t => t.Text == "Vision");
        picker.Close();
        h.WaitFor(() => !picker.IsVisible);

        h.Send("hello");
        h.WaitFor(() => h.Services.Ai.Chats.List().Count == 1);
        picker = h.OpenPicker();
        var media = picker.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First(b => b.Content as string == "Media");
        Assert.False(media.IsEffectivelyEnabled); // a chat keeps its kind once it has begun
        picker.Close();
    }
}
