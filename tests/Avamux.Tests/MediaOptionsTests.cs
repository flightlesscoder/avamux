using System.Text.Json.Nodes;
using Avamux.Core;
using Avamux.Core.Ai;
using Avamux.Core.Media;
using Avamux.Core.Workloads;
using Avamux.TestSupport;

namespace Avamux.Tests;

/// <summary>A preset's options (Fast, Balanced, High quality, Auto), and videos of a length asked for.</summary>
public class MediaOptionsTests
{
    private static Dictionary<string, string> S(params (string Key, string Value)[] pairs) => pairs.ToDictionary(p => p.Key, p => p.Value);

    [Fact]
    public void A_length_becomes_the_frames_the_model_takes()
    {
        Assert.Null(VideoPlan.Make(S(("frames", "33")))); // no length: frames decides
        var plan = VideoPlan.Make(S(("length", "5"), ("fps", "16"), ("frame-step", "4"), ("max-frames", "81")))!;
        Assert.Equal((16, 1, 81, null), (plan.Fps, plan.Clips, plan.LastClipFrames, plan.Note));
        // Rounded up to step × n + 1 (LTX: 8).
        plan = VideoPlan.Make(S(("length", "3"), ("fps", "24"), ("frame-step", "8")))!;
        Assert.Equal((1, 73), (plan.Clips, plan.LastClipFrames));
        Assert.Equal(3.0, plan.Seconds, 1);
    }

    [Fact]
    public void A_length_longer_than_one_clip_lowers_the_frame_rate_when_allowed_else_carries_on_in_more_clips()
    {
        // 6 s at 16 fps is 97 frames, more than 81: at 13 fps it fits one clip.
        var plan = VideoPlan.Make(S(("length", "6"), ("fps", "16"), ("frame-step", "4"), ("max-frames", "81"), ("min-fps", "12")))!;
        Assert.Equal((13, 1), (plan.Fps, plan.Clips));
        Assert.True(plan.LastClipFrames <= 81);
        Assert.Contains("13 frames a second", plan.Note);

        // 12 s at 16 fps (193 frames), no lower rate: three clips of 81 (each repeats the frame it starts from).
        plan = VideoPlan.Make(S(("length", "12"), ("fps", "16"), ("frame-step", "4"), ("max-frames", "81")))!;
        Assert.Equal((16, 3, 81), (plan.Fps, plan.Clips, plan.ClipFrames));
        Assert.Equal(193, plan.TotalFrames);
        Assert.Contains("3 clips", plan.Note);

        // One clip only: cut to the longest clip.
        plan = VideoPlan.Make(S(("length", "12"), ("fps", "16"), ("max-frames", "81"), ("extend", "no")))!;
        Assert.Equal((1, 81), (plan.Clips, plan.LastClipFrames));
        Assert.Contains("one clip only", plan.Note);

        // Never longer than max-length.
        plan = VideoPlan.Make(S(("length", "300"), ("fps", "16"), ("max-frames", "81"), ("max-length", "20")))!;
        Assert.Equal(20, plan.Seconds, 0);
        Assert.Contains("20 s", plan.Note);
    }

    private static MediaPreset Wan() => new()
    {
        Id = "wan-test", Name = "Wan test", Mode = MediaModes.Video, Profile = "five", Settings = { ["steps"] = "20" },
        Options =
        [
            new() { Id = MediaOptionLevels.Fast, Name = "Fast", Profile = "five", MemoryGb = 13 },
            new() { Id = MediaOptionLevels.Balanced, Name = "Balanced", Profile = "t2v-q6", ImageProfile = "i2v-q6", MemoryGb = 31, Settings = { ["steps"] = "4" } },
            new() { Id = MediaOptionLevels.Quality, Name = "High quality", Profile = "t2v-q8", ImageProfile = "i2v-q8", MemoryGb = 38, Settings = { ["steps"] = "4", ["size"] = "832x480" } },
        ],
    };

    [Fact]
    public void An_option_brings_its_workload_and_settings_and_auto_takes_the_best_that_fits()
    {
        var wan = Wan();
        // None chosen: the first (no option is called default).
        var c = MediaService.ResolveOption(wan, null, false, null);
        Assert.Equal(("Fast", "five", "20"), (c.Option!.Name, c.Preset.Profile, c.Preset.Settings["steps"]));
        c = MediaService.ResolveOption(wan, "quality", false, null);
        Assert.Equal(("t2v-q8", "4", "832x480"), (c.Preset.Profile, c.Preset.Settings["steps"], c.Preset.Settings["size"]));
        Assert.Equal("High quality", MediaService.ResolveOption(wan, "High quality", false, null).Option!.Name); // by name too
        // A first frame: the image-to-video workload.
        Assert.Equal("i2v-q6", MediaService.ResolveOption(wan, "balanced", true, null).Preset.Profile);
        Assert.Throws<ArgumentException>(() => MediaService.ResolveOption(wan, "turbo", false, null));

        c = MediaService.ResolveOption(wan, "auto", false, new MediaMemory(20, 10, 3));
        Assert.Equal("Balanced", c.Option!.Name); // 33 GB free: 31 fits, 38 does not
        Assert.Contains("Auto: Balanced", c.Note);
        c = MediaService.ResolveOption(wan, "auto", false, new MediaMemory(4, 2, 0));
        Assert.Equal("Fast", c.Option!.Name); // nothing fits: the lightest
        Assert.Contains("none fits", c.Note);
        Assert.Equal(["auto", "fast", "balanced", "quality"], MediaService.OptionChoices(wan).Select(x => x.Id));
        Assert.Empty(MediaService.OptionChoices(new MediaPreset { Name = "Plain" }));

        // The plain preset is untouched; a preset without options runs as it is.
        Assert.Equal("five", wan.Profile);
        Assert.Null(MediaService.ResolveOption(new MediaPreset { Name = "Plain", Profile = "x" }, "quality", false, null).Option);
    }

    [Fact]
    public void LoRAs_marked_high_go_to_the_high_noise_model()
    {
        var caps = new JsonObject { ["loras"] = new JsonArray(new JsonObject { ["name"] = "lightning-high", ["path"] = "/l/h.safetensors" }, new JsonObject { ["name"] = "lightning-low", ["path"] = "/l/l.safetensors" }) };
        var list = MediaService.Loras(caps, "high:lightning-high:1, lightning-low:0.8");
        Assert.Equal(("/l/h.safetensors", true), (list[0]!["path"]!.ToString(), list[0]!["is_high_noise"]!.GetValue<bool>()));
        Assert.Equal(("/l/l.safetensors", 0.8, null), (list[1]!["path"]!.ToString(), list[1]!["multiplier"]!.GetValue<double>(), list[1]!["is_high_noise"]));
    }

    /// <summary>A stand-in sd-server that makes a short webm for every video job (each a new job id), and says how many frames.</summary>
    private static async Task<Http?> FakeVideoServer(string root, string name)
    {
        var clip = Path.Combine(root, name + ".webm");
        var make = await Shell.RunAsync("ffmpeg", ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=64x64:rate=8:duration=1.125", "-c:v", "libvpx-vp9", "-deadline", "realtime", clip],
            null, null, TimeSpan.FromMinutes(1));
        if (make.ExitCode != 0) return null; // no ffmpeg here
        var sd = new Http();
        var jobs = 0;
        sd.Handle = (method, path, body) => (method, path) switch
        {
            ("GET", "/health") => Http.Json(new JsonObject { ["ok"] = true }),
            ("GET", "/sdcpp/v1/capabilities") => Http.Json(new JsonObject
            {
                ["defaults_by_mode"] = new JsonObject { ["vid_gen"] = new JsonObject { ["width"] = 64, ["height"] = 64 } },
                ["output_formats_by_mode"] = new JsonObject { ["vid_gen"] = new JsonArray("webm") },
            }),
            ("POST", "/sdcpp/v1/vid_gen") => Http.Json(new JsonObject { ["id"] = $"job_{Interlocked.Increment(ref jobs)}", ["status"] = "queued" }, 202),
            ("GET", var p) when p.StartsWith("/sdcpp/v1/jobs/", StringComparison.Ordinal) => Http.Json(new JsonObject
            {
                ["id"] = p[15..], ["status"] = "completed",
                ["result"] = new JsonObject { ["output_format"] = "webm", ["frame_count"] = 9, ["fps"] = 8, ["b64_json"] = Convert.ToBase64String(File.ReadAllBytes(clip)) },
            }),
            _ => (404, "text/plain", "no"u8.ToArray()),
        };
        return sd;
    }

    private static WorkloadProfile Video(string id, string url) =>
        new() { Id = id, Name = id, Kind = WorkloadProfile.CommandKind, Command = "true", Url = url, Capabilities = ["video"], Group = "", ServerType = "sd-server", ServerApi = WorkloadCapabilities.SdServer };

    [Fact]
    public async Task A_video_longer_than_one_clip_is_clips_that_carry_on_from_the_last_frame_on_the_image_to_video_workload_joined()
    {
        using var box = new Sandbox();
        await using var t2v = await FakeVideoServer(box.Root, "t2v");
        if (t2v is null) return;
        await using var i2v = (await FakeVideoServer(box.Root, "i2v"))!;
        await using var app = new AppServices(box.Paths);
        app.Workloads.PutProfile(Video("t2v", t2v.Url));
        app.Workloads.PutProfile(Video("i2v", i2v.Url));
        var preset = new MediaPreset { Name = "Long", Mode = MediaModes.Video, Profile = "t2v", ImageProfile = "i2v" };
        // 2 s at 8 fps (17 frames) with clips of 9 at most: two clips.
        var settings = S(("length", "2"), ("fps", "8"), ("frame-step", "4"), ("max-frames", "9"));
        var said = new List<string>();
        var result = await app.Media.RunAsync(new MediaRequest(preset, "a ball rolls", [], settings, Path.Combine(box.Root, "out")), p => said.Add(p.Text));

        var first = JsonNode.Parse(t2v.Seen.Single(s => s.Path == "/sdcpp/v1/vid_gen").Body)!;
        Assert.Equal(9, first["video_frames"]!.GetValue<int>());
        Assert.Null(first["init_image"]);
        var second = JsonNode.Parse(i2v.Seen.Single(s => s.Path == "/sdcpp/v1/vid_gen").Body)!;
        Assert.False(string.IsNullOrEmpty(second["init_image"]?.ToString())); // the last frame of clip 1
        Assert.Contains(said, s => s.Contains("carries on from the last frame"));
        var video = Assert.Single(result.Files);
        Assert.Equal("video/webm", video.MimeType);
        Assert.Contains("2 clips joined", result.Text);
        Assert.Contains("To fit 2 s", result.Text);
        var frames = await Shell.RunAsync("ffprobe", ["-v", "error", "-count_frames", "-select_streams", "v:0", "-show_entries", "stream=nb_read_frames", "-of", "csv=p=0", video.Path], null, null, TimeSpan.FromMinutes(1));
        Assert.Equal(17, int.Parse(frames.Stdout.Trim())); // 9 + 8: the second clip's first frame is the first's last
        Assert.Single(Directory.GetFiles(Path.Combine(box.Root, "out"))); // the clips themselves are gone
    }

    [Fact]
    public async Task A_media_chats_option_is_its_effort_and_runs_the_options_workload_and_settings()
    {
        using var box = new Sandbox();
        await using var five = await FakeVideoServer(box.Root, "five");
        if (five is null) return;
        await using var big = (await FakeVideoServer(box.Root, "big"))!;
        await using var app = new AppServices(box.Paths);
        app.Workloads.PutProfile(Video("five", five.Url));
        app.Workloads.PutProfile(Video("t2v-q8", big.Url));
        var wan = Wan();
        wan.Options.RemoveAt(1); // fast and quality only
        using var source = app.Media.PresetSources.Add(() => [wan]);

        var opened = await app.Commands.ExecuteAsync("media chat", new JsonObject { ["preset"] = "wan-test" });
        var chat = app.Ai.Chats.Get(opened["result"]!.ToString());
        await app.Ai.Chats.ConfigureAsync(chat.Id, null, null, "quality", null);
        await app.Ai.Chats.SendAsync(chat.Id, "a heron lands").WaitAsync(TimeSpan.FromSeconds(60));

        var reply = ChatService.Thread(chat).Last();
        Assert.Null(reply.Error);
        Assert.DoesNotContain(five.Seen, s => s.Path == "/sdcpp/v1/vid_gen");
        var body = JsonNode.Parse(big.Seen.Single(s => s.Path == "/sdcpp/v1/vid_gen").Body)!;
        Assert.Equal((4, 832), (body["sample_params"]!["sample_steps"]!.GetValue<int>(), body["width"]!.GetValue<int>()));
        Assert.Contains("Wan test (High quality) on t2v-q8", reply.Notes);

        // The command line takes it too.
        var ran = await app.Commands.ExecuteAsync("media run", new JsonObject { ["preset"] = "wan-test", ["prompt"] = "a heron", ["option"] = "fast", ["out"] = Path.Combine(box.Root, "cli") });
        Assert.True(ran["ok"]!.GetValue<bool>(), ran.ToJsonString());
        Assert.Equal("Fast", ran["result"]!["option"]!.ToString());
        Assert.Single(five.Seen, s => s.Path == "/sdcpp/v1/vid_gen");
    }
}
