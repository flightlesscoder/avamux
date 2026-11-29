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

/// <summary>Media chats in AI Chat: the mode and preset in the model picker, its settings, and a reply's files.</summary>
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
        Button Settings() => h.Page.GetVisualDescendants().OfType<Button>().First(b => (ToolTip.GetTip(b) as string)?.StartsWith("This chat's settings", StringComparison.Ordinal) == true);
        Assert.False(Settings().IsVisible);

        // The picker lists the mode's presets, each described: what it runs on and how to write for it.
        var picker = h.OpenPicker();
        picker.ShowSource(true, MediaModes.Speech);
        h.WaitFor(() => picker.Loaded && picker.Listed.Count > 0, 5000);
        var plain = picker.Listed.First(m => m.Id == "speech");
        Assert.Contains("Chatterbox", plain.Subtitle);
        Assert.NotNull(plain.Hints);
        picker.Pick("speech");
        h.WaitFor(() => !picker.IsVisible && Settings().IsVisible, 5000);
        Assert.Equal("Media · Speech", h.Choice);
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
        if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { Length: > 0 } dir)
            h.Window.CaptureRenderedFrame()?.Save(Path.Combine(dir, "media-chat.png"));
    }

    [AvaloniaFact]
    public async Task A_running_job_says_how_far_it_is_with_a_bar_rather_than_thinking()
    {
        await using var sd = new Http();
        var polls = 0;
        var release = new TaskCompletionSource();
        sd.Handle = (method, path, body) => path switch
        {
            "/health" => Http.Json(new JsonObject { ["ok"] = true }),
            "/sdcpp/v1/capabilities" => Http.Json(new JsonObject
            {
                ["defaults_by_mode"] = new JsonObject { ["vid_gen"] = new JsonObject { ["width"] = 64, ["height"] = 64 } },
                ["output_formats_by_mode"] = new JsonObject { ["vid_gen"] = new JsonArray("webm") },
            }),
            "/sdcpp/v1/vid_gen" => Http.Json(new JsonObject { ["id"] = "job_1", ["status"] = "queued" }, 202),
            "/sdcpp/v1/jobs/job_1" when !release.Task.IsCompleted => Http.Json(new JsonObject
            {
                ["status"] = "generating",
                ["progress"] = new JsonObject { ["stage"] = "sampling", ["completed"] = Math.Min(++polls, 7), ["total"] = 8, ["unit"] = "steps" },
            }),
            "/sdcpp/v1/jobs/job_1" => Http.Json(new JsonObject
            {
                ["status"] = "completed", ["result"] = new JsonObject { ["output_format"] = "webm", ["frame_count"] = 9, ["fps"] = 24, ["b64_json"] = Convert.ToBase64String(new byte[64]) },
            }),
            "/sdcpp/v1/jobs/job_1/cancel" => Http.Json(new JsonObject()),
            _ => (404, "text/plain", "no"u8.ToArray()),
        };
        using var h = new ChatHarness(x => x.Services.Workloads.PutProfile(new WorkloadProfile
        {
            Name = "Video server", Kind = WorkloadProfile.CommandKind, Command = "true", Url = sd.Url, Capabilities = ["video"], Group = "",
        }));
        h.Choose(MediaModes.Video, "video", media: true);
        h.Input.Text = "a fox in the snow";
        h.Input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        h.WaitFor(() => h.Texts().Any(t => t.Contains("Making the video: drawing, step 2 of 8")), 15000);
        var bar = h.Page.GetVisualDescendants().OfType<ProgressBar>().Single(b => b.IsEffectivelyVisible);
        Assert.False(bar.IsIndeterminate);
        Assert.InRange(bar.Value, 0.2, 0.9);
        Assert.DoesNotContain(h.Texts(), t => t.StartsWith("Thinking", StringComparison.Ordinal));
        if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { Length: > 0 } dir)
            h.Window.CaptureRenderedFrame()?.Save(Path.Combine(dir, "media-progress.png"));
        release.SetResult();
        h.WaitFor(() => !h.Services.Ai.Chats.IsBusy(h.Services.Ai.Chats.List()[0].Id), 15000);
        Assert.DoesNotContain(h.Page.GetVisualDescendants().OfType<ProgressBar>(), b => b.IsEffectivelyVisible);
    }
}
