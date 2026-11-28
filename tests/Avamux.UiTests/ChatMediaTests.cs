using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avamux.Core.Media;
using Avamux.Core.Workloads;
using Avamux.TestSupport;
using Avamux.Views;

namespace Avamux.UiTests;

/// <summary>Media chats in AI Chat: the Agent | Media switch, the mode in the model list, its settings, and a reply's files.</summary>
public class ChatMediaTests
{
    private static byte[] Wav()
    {
        var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.ASCII, true);
        w.Write("RIFF"u8); w.Write(36u + 32000); w.Write("WAVE"u8); w.Write("fmt "u8); w.Write(16u); w.Write((ushort)1); w.Write((ushort)1); w.Write(16000u); w.Write(32000u); w.Write((ushort)2); w.Write((ushort)16);
        w.Write("data"u8); w.Write(32000u); w.Write(new byte[32000]);
        return ms.ToArray();
    }

    [AvaloniaFact]
    public async Task A_new_chat_switched_to_media_speaks_in_the_mode_chosen_with_its_settings_and_plays_what_it_made()
    {
        await using var speech = new Http();
        speech.Handle = (method, path, body) => path switch
        {
            "/health" => Http.Json(new JsonObject { ["status"] = "ok" }),
            "/v1/audio/speech" => (200, "audio/wav", Wav()),
            _ => (404, "text/plain", "no"u8.ToArray()),
        };
        using var h = new ChatHarness(x => x.Services.Workloads.PutProfile(new WorkloadProfile
        {
            Name = "Chatterbox", Kind = WorkloadProfile.CommandKind, Command = "true", Url = speech.Url, Capabilities = ["speech"], Group = "",
        }));
        ToggleButton Kind(string name) => h.Page.GetVisualDescendants().OfType<ToggleButton>().First(b => b.Content as string == name);
        Button Settings() => h.Page.GetVisualDescendants().OfType<Button>().First(b => (ToolTip.GetTip(b) as string)?.StartsWith("This chat's settings", StringComparison.Ordinal) == true);
        Assert.True(Kind("Agent").IsChecked);
        Assert.False(Settings().IsVisible);

        Kind("Media").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        h.WaitFor(() => Kind("Media").IsChecked == true && Settings().IsVisible, 5000);
        var model = h.Page.GetVisualDescendants().OfType<ComboBox>().First(c => (ToolTip.GetTip(c) as string)?.StartsWith("The mode", StringComparison.Ordinal) == true);
        h.WaitFor(() => model.Items.OfType<ComboBoxItem>().Any(i => i.Tag as string == "speech"), 5000);
        model.SelectedItem = model.Items.OfType<ComboBoxItem>().First(i => i.Tag as string == "speech");
        h.Settle(minMs: 200);
        Assert.Equal("What to say…", h.Input.PlaceholderText);
        Assert.Contains(h.Texts(), t => t.Contains("It runs on Chatterbox"));

        // Its settings: the workload and the voice, before the first message.
        Settings().Flyout!.ShowAt(Settings());
        h.Settle(minMs: 100);
        var panel = (StackPanel)((ScrollViewer)((Flyout)Settings().Flyout!).Content!).Content!;
        var voice = panel.GetVisualDescendants().OfType<TextBox>().First(t => t.PlaceholderText?.Contains("default") == true || t.PlaceholderText?.Contains("its own") == true);
        voice.Text = "/voices/calm.wav";
        h.Settle(minMs: 50); // its change is told a moment later
        ((Flyout)Settings().Flyout!).Hide();

        h.Input.Text = "Good morning.";
        h.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        h.WaitFor(() => h.Services.Ai.Chats.List().Count == 1 && !h.Services.Ai.Chats.IsBusy(h.Services.Ai.Chats.List()[0].Id));
        var chat = h.Services.Ai.Chats.List()[0];
        Assert.Equal((MediaProvider.ProviderId, "speech"), (chat.ProviderId, chat.Model));
        Assert.Equal("/voices/calm.wav", chat.MediaSettings["voice"]);
        var asked = speech.Seen.Single(s => s.Path == "/v1/audio/speech");
        Assert.Equal("/voices/calm.wav", JsonNode.Parse(asked.Body)!["voice"]!.ToString());
        h.WaitFor(() => h.Page.GetVisualDescendants().OfType<Slider>().Any(), 5000); // the reply plays here
        Assert.Contains(h.Texts(), t => t.Contains("0:01")); // its length, read from the file
        Assert.False(Kind("Agent").IsEffectivelyEnabled); // a chat keeps its kind once it has begun
        if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { Length: > 0 } dir)
            h.Window.CaptureRenderedFrame()?.Save(Path.Combine(dir, "media-chat.png"));
    }
}
