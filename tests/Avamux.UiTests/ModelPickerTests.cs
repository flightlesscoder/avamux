using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avamux.Core.Ai;
using Avamux.Core.Media;
using Avamux.Core.Workloads;
using Avamux.Plugins;
using Avamux.TestSupport;
using Avamux.Views;

namespace Avamux.UiTests;

/// <summary>The model picker: each choice described beside the list, with what can start it.</summary>
public class ModelPickerTests
{
    private sealed class Machine : IRemoteChatServer
    {
        public string Id => "box";
        public string Name => "Workstation";
        public string BaseUrl => "http://127.0.0.1:9";
        public Task<IReadOnlyList<RemoteChatModel>> ListAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RemoteChatModel>>(
        [
            new("phi", "Phi-4 mini", 32768, Heavy: false, Bytes: 2_500_000_000, Description: "A light model on the Workstation.", Loaded: false),
            new("big", "Qwen3 30B-A3B", 32768, Heavy: true, Bytes: 18_600_000_000, Description: "Everything else there pauses while it answers."),
        ]);
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static ChatHarness Harness() => new(x =>
    {
        x.Services.Ai.Put(new AiProviderConfig { Id = "h", Kind = HarnessProvider.KindId, Name = "avamux" });
        x.Services.Config.Set("ai.chatProvider", System.Text.Json.Nodes.JsonValue.Create("h"));
        var moe = Path.Combine(x.Root, "Moe-8x1B-Q4_K_M.gguf");
        TestModels.MoeGguf(moe);
        var projector = Path.Combine(x.Root, "mmproj-moe.gguf");
        File.WriteAllBytes(projector, new byte[2_000_000]);
        x.Services.Workloads.PutProfile(new WorkloadProfile { Id = "moe", Name = "Moe 8x1B", Kind = WorkloadProfile.LlamaCpp, Binary = "/bin/true", Model = moe, Port = 1, Context = 65536, Args = ["--mmproj", projector, "--n-cpu-moe", "16"], Group = "" });
        x.Services.Workloads.PutProfile(new WorkloadProfile { Id = "small", Name = "Small 4B", Kind = WorkloadProfile.LlamaCpp, Binary = "/bin/true", Port = 2, Context = 8192, Group = "", Notes = "For quick questions." });
        x.Services.Ai.RemoteChats.Add(new Machine());
        var pony = Path.Combine(x.Root, "ponyDiffusionV6XL.safetensors");
        File.WriteAllBytes(pony, new byte[3_000_000]);
        x.Services.Workloads.PutProfile(new WorkloadProfile
        {
            Id = "pony", Name = "Pony XL", Kind = WorkloadProfile.CommandKind, Command = $"sd-server -m {pony} --max-vram 6", Model = pony, Url = "http://127.0.0.1:3", Capabilities = ["image"], Group = "",
        });
        x.Services.Media.SavePreset(new MediaPreset { Name = "Pony HQ", Mode = MediaModes.Image, Profile = "pony", Settings = { ["steps"] = "30", ["prefix"] = "score_9, score_8_up" } });
    });

    private static void Capture(Window w, string name)
    {
        if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { Length: > 0 } dir) w.CaptureRenderedFrame()?.Save(Path.Combine(dir, name + ".png"));
    }

    private static List<string> Texts(Control c) => c.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").Where(t => t.Length > 0).ToList();

    [AvaloniaFact]
    public void An_avamux_model_is_described_with_its_tags_card_and_a_way_to_start_it()
    {
        using var h = Harness();
        var picker = h.OpenPicker();
        h.WaitFor(() => picker.Listed.Any(m => m.Id == "profile:moe") && picker.Listed.Any(m => m.Id == "remote:box|phi"), 10000);
        picker.Width = 1040; picker.Height = 660;
        var list = picker.GetVisualDescendants().OfType<ListBox>().Last();
        list.SelectedItem = list.Items.OfType<ListBoxItem>().First(i => i.Tag is ModelInfo { Id: "profile:moe" });
        h.Settle(minMs: 100);
        var shown = Texts(picker.Details);
        foreach (var t in new[] { "Moe 8x1B", "Experts in RAM", "Thinking", "Tools", "Vision", "64k tokens (the model can take 128k)", "This PC" }) Assert.Contains(t, shown);
        Assert.Contains(picker.Details.GetVisualDescendants().OfType<Button>(), b => b.Content as string == "Start it now");
        Assert.Contains(picker.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>(), b => (b.Content as string)?.StartsWith("Workstation") == true); // a filter
        Capture(picker, "picker-agents");

        list.SelectedItem = list.Items.OfType<ListBoxItem>().First(i => i.Tag is ModelInfo { Id: "remote:box|big" });
        h.Settle(minMs: 100);
        Assert.Contains("Takes all of Workstation", Texts(picker.Details));
        picker.Pick("profile:moe");
        h.WaitFor(() => !picker.IsVisible);
        h.Settle(minMs: 200);
        Assert.Equal("avamux · Moe 8x1B", h.Choice);
    }

    [AvaloniaFact]
    public void A_media_preset_says_how_to_write_for_its_model()
    {
        using var h = Harness();
        var picker = h.OpenPicker();
        picker.ShowSource(true, MediaModes.Image);
        h.WaitFor(() => picker.Loaded && picker.Listed.Any(m => m.Name == "Pony HQ"), 10000);
        var list = picker.GetVisualDescendants().OfType<ListBox>().Last();
        list.SelectedItem = list.Items.OfType<ListBoxItem>().First(i => i.Tag is ModelInfo { Name: "Pony HQ" });
        h.Settle(minMs: 100);
        var hints = picker.Details.GetVisualDescendants().OfType<SelectableTextBlock>().Select(t => t.Text ?? "").First(t => t.Contains("score_9"));
        Assert.Contains("starts with “score_9, score_8_up”", hints);
        Assert.Contains("SDXL · Pony", Texts(picker.Details));
        Assert.Contains("at most 6 GB", Texts(picker.Details));
        Capture(picker, "picker-media");
        picker.Pick("Pony HQ");
        h.WaitFor(() => !picker.IsVisible);
        h.Settle(minMs: 200);
        Assert.Equal("Image · Pony HQ", h.Choice);
    }

    [AvaloniaFact]
    public void Help_is_a_kind_of_chat_of_its_own_on_the_same_chat_models()
    {
        using var h = Harness();
        var picker = h.OpenPicker();
        // Not one of the agents.
        var sources = picker.GetVisualDescendants().OfType<ListBox>().First();
        Assert.DoesNotContain(sources.Items.OfType<ListBoxItem>(), i => i.Tag as string == HelpProvider.ProviderId);
        picker.ShowSource(false, HelpProvider.ProviderId);
        h.WaitFor(() => picker.Loaded && picker.Listed.Any(m => m.Id == "profile:moe"), 10000);
        Assert.Contains(picker.Listed, m => m.Id == "remote:box|phi");
        Capture(picker, "picker-help");
        picker.Pick("profile:small");
        h.WaitFor(() => !picker.IsVisible);
        h.Settle(minMs: 200);
        Assert.Equal("Help · Small 4B", h.Choice);
        Assert.Equal("profile:small", h.Services.Config.Settings.Ai.HelpModel); // the next Help chat starts on it
        Assert.Contains(h.Texts(), t => t.StartsWith("Ask anything about avamux", StringComparison.Ordinal) && t.Contains("on Small 4B"));
        Assert.Equal("Ask about avamux…", h.Input.PlaceholderText);
        // No folder and no tools: it answers, it does not act.
        Assert.DoesNotContain(h.Page.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && (ToolTip.GetTip(b) as string)?.StartsWith("Works in ", StringComparison.Ordinal) == true);

        // The picker opens on it again.
        var again = h.OpenPicker();
        Assert.True(again.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First(b => b.Content as string == "Help").IsChecked);
        again.Close();
    }

    [AvaloniaFact]
    public void A_plugins_media_mode_is_listed_under_media_with_its_presets_grouped()
    {
        using var h = Harness();
        h.Services.Workloads.PutProfile(new WorkloadProfile { Id = "teller", Name = "Teller 12B (writer)", Kind = WorkloadProfile.LlamaCpp, Binary = "/bin/true", Port = 4, Context = 131072, Group = "", Capabilities = ["chat", "tales"] });
        using var mode = MediaModes.Added.Add(new MediaMode("tales", "Tales", "tales", "Stories with your own models.", "Tell me…", [new MediaSetting("tone", "Tone", "")])
        {
            Icon = "book-open-variant", Plain = false, From = "Tales plugin",
            Converse = o => h.Services.Ai.Harness.StartSession(new AiSessionOptions { Provider = o.Provider, WorkingDirectory = o.WorkingDirectory }),
        });
        using var presets = h.Services.Media.PresetSources.Add(() =>
        [
            new MediaPreset { Id = "tales-draft", Name = "✍️ Draft", Mode = "tales", Profile = "teller", Group = "One-tap modes", Description = "Fast scene drafting." },
            new MediaPreset { Id = "tales-teller", Name = "Teller 12B", Mode = "tales", Profile = "teller", Group = "Writer models · Small" },
        ]);
        var picker = h.OpenPicker();
        picker.ShowSource(true, "tales");
        h.WaitFor(() => picker.Loaded && picker.Listed.Any(m => m.Id == "tales-teller"), 10000);
        Assert.Equal(["tales-draft", "tales-teller"], picker.Listed.Select(m => m.Id));
        var texts = Texts(picker);
        Assert.Contains("ONE-TAP MODES", texts);
        Assert.Contains("WRITER MODELS · SMALL", texts);
        Assert.Contains("Tales", texts);
        Capture(picker, "picker-plugin-mode");
        picker.Pick("tales-draft");
        h.WaitFor(() => !picker.IsVisible);
        h.Settle(minMs: 200);
        Assert.Equal("Tales · ✍️ Draft", h.Choice);
    }
    [AvaloniaFact]
    public void A_presets_options_are_a_row_under_the_list_and_the_one_chosen_shows_in_the_header()
    {
        using var h = Harness();
        foreach (var id in new[] { "five", "big", "huge" })
            h.Services.Workloads.PutProfile(new WorkloadProfile { Id = id, Name = "Wan " + id, Kind = WorkloadProfile.CommandKind, Command = "sd-server", Url = "http://127.0.0.1:5", Capabilities = ["video"], Group = "" });
        using var presets = h.Services.Media.PresetSources.Add(() =>
        [
            new MediaPreset
            {
                Id = "wan-test", Name = "Wan test", Mode = MediaModes.Video, Profile = "five", Description = "Video, three ways.",
                Options =
                [
                    new() { Id = MediaOptionLevels.Fast, Name = "Fast", Profile = "five", MemoryGb = 13, Description = "The 5B model." },
                    new() { Id = MediaOptionLevels.Balanced, Name = "Balanced", Profile = "big", MemoryGb = 31, Description = "The 14B pair at Q6_K." },
                    new() { Id = MediaOptionLevels.Quality, Name = "High quality", Profile = "huge", MemoryGb = 9999, Description = "The 14B pair at Q8_0." },
                ],
            },
        ]);
        h.Services.Media.MemoryForTests = () => new MediaMemory(30, 8, 0);
        var picker = h.OpenPicker();
        picker.ShowSource(true, MediaModes.Video);
        h.WaitFor(() => picker.Loaded && picker.Listed.Any(m => m.Id == "wan-test"), 10000);
        picker.Width = 1040; picker.Height = 660;
        var list = picker.GetVisualDescendants().OfType<ListBox>().Last();
        list.SelectedItem = list.Items.OfType<ListBoxItem>().First(i => i.Tag is ModelInfo { Id: "wan-test" });
        h.Settle(minMs: 150);
        var row = picker.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Where(b => b.Content is string).Select(b => (string)b.Content!).ToList();
        Assert.Contains("Auto", row);
        Assert.Contains("Fast", row);
        Assert.Contains("Balanced", row);
        Assert.Contains("High quality ⚠", row); // more memory than any machine has free
        var details = Texts(picker.Details);
        Assert.Contains("OPTIONS", details);
        Assert.Contains(details, t => t.Contains("The 14B pair at Q6_K") && t.Contains("about 31 GB") && t.Contains("fits now") && t.Contains("runs on Wan big"));
        var balanced = picker.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First(b => b.Content as string == "Balanced");
        balanced.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        h.Settle(minMs: 100);
        Capture(picker, "picker-media-options");
        picker.Pick("wan-test");
        h.WaitFor(() => !picker.IsVisible);
        h.Settle(minMs: 200);
        Assert.Equal("Video · Wan test · Balanced", h.Choice);
    }
}
