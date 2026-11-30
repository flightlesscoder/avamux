using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Avamux.Core;
using Avamux.Core.Ai;
using Avamux.Core.Media;
using Avamux.Core.Workloads;
using Avamux.Plugins;
using Avamux.TestSupport;

namespace Avamux.Tests;

/// <summary>Media modes and presets, and media jobs against stand-ins for sd-server, whisper-server, a speech server and a vision model.</summary>
public class MediaTests
{
    private static readonly byte[] Png = Convert.FromHexString("89504E470D0A1A0A0000000D4948445200000001000000010806000000" + "1F15C4890000000D49444154789C6360000002000154A24F5D0000000049454E44AE426082");

    [Fact]
    public async Task Every_mode_is_a_preset_and_presets_of_ones_own_and_of_plugins_come_with_them()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        Assert.Equal(["image", "edit", "video", "speech", "transcription", "vision", "receipts", "music"], app.Media.Presets.Take(8).Select(p => p.Id));
        app.Media.PresetSources.Add(() => [new MediaPreset { Id = "chroma-fine", Name = "Chroma Fine", Mode = "image", Settings = { ["steps"] = "30" } }]);
        Assert.Equal("30", app.Media.GetPreset("Chroma Fine").Settings["steps"]);
        Assert.NotNull(app.Media.GetPreset("chroma-fine").From);

        var mine = app.Media.SavePreset(new MediaPreset { Name = "Big pictures", Mode = "image", Settings = { ["size"] = "1024x1024" } });
        Assert.Equal("big-pictures", mine.Id);
        Assert.Null(mine.From);
        await using (var again = new AppServices(box.Paths)) Assert.Equal("1024x1024", again.Media.GetPreset("big-pictures").Settings["size"]); // kept
        Assert.Throws<ArgumentException>(() => app.Media.RemovePreset("chroma-fine")); // a plugin's
        app.Media.RemovePreset("Big pictures");
        Assert.Null(app.Media.Preset("big-pictures"));
        Assert.Throws<ArgumentException>(() => app.Media.SavePreset(new MediaPreset { Name = "x", Mode = "painting" }));
    }

    private static WorkloadProfile Command(string name, string url, params string[] caps) =>
        new() { Name = name, Kind = WorkloadProfile.CommandKind, Command = "true", Url = url, Capabilities = [.. caps], Group = "" };

    [Fact]
    public async Task A_web_page_on_a_servers_port_is_not_taken_for_the_server_answering()
    {
        // Another program on one profile's port answers every path with its page (200, HTML): that profile is not
        // running, and the one listed before it stays first.
        await using var web = new Http { Handle = (_, _, _) => (200, "text/html; charset=UTF-8", "<!doctype html><html></html>"u8.ToArray()) };
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Workloads.PutProfile(Command("Illustrious", $"http://127.0.0.1:{WorkloadTests.FreePort()}", "image"));
        app.Workloads.PutProfile(Command("Chroma", web.Url, "image"));
        var candidates = await app.Media.CandidatesAsync(app.Media.GetPreset("image"));
        Assert.Equal(["Illustrious", "Chroma"], candidates.Select(c => c.Name));
    }

    [Fact]
    public async Task An_image_job_goes_to_sd_servers_job_api_with_its_settings_and_the_pictures_are_saved()
    {
        await using var sd = new Http();
        var polls = 0;
        sd.Handle = (method, path, body) => (method, path) switch
        {
            ("GET", "/health") => Http.Json(new JsonObject { ["ok"] = true }),
            ("GET", "/sdcpp/v1/capabilities") => Http.Json(new JsonObject
            {
                ["defaults_by_mode"] = new JsonObject { ["img_gen"] = new JsonObject { ["width"] = 512, ["height"] = 512, ["sample_params"] = new JsonObject { ["sample_steps"] = 20, ["guidance"] = new JsonObject { ["txt_cfg"] = 7.0 } } } },
                ["output_formats_by_mode"] = new JsonObject { ["img_gen"] = new JsonArray("png") },
            }),
            ("POST", "/sdcpp/v1/img_gen") => Http.Json(new JsonObject { ["id"] = "job_1", ["status"] = "queued" }, 202),
            ("GET", "/sdcpp/v1/jobs/job_1") => ++polls < 2
                ? Http.Json(new JsonObject { ["id"] = "job_1", ["status"] = "generating" })
                : Http.Json(new JsonObject
                {
                    ["id"] = "job_1", ["status"] = "completed",
                    ["result"] = new JsonObject { ["output_format"] = "png", ["images"] = new JsonArray(new JsonObject { ["index"] = 0, ["b64_json"] = Convert.ToBase64String(Png) }, new JsonObject { ["index"] = 1, ["b64_json"] = Convert.ToBase64String(Png) }) },
                }),
            _ => (404, "text/plain", "no"u8.ToArray()),
        };
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Workloads.PutProfile(Command("Pictures", sd.Url, "image"));
        var preset = new MediaPreset { Id = "p", Name = "Pictures HQ", Mode = "image", Settings = { ["steps"] = "26" } };
        var progress = new List<MediaProgress>();
        var result = await app.Media.RunAsync(new MediaRequest(preset, "a red fox in snow", [], new Dictionary<string, string>(preset.Settings) { ["size"] = "832x1216", ["count"] = "2", ["negative"] = "blurry" },
            Path.Combine(box.Root, "out")), progress.Add);

        Assert.Equal("Pictures", result.RanOn);
        Assert.Equal(2, result.Files.Count);
        Assert.All(result.Files, f => { Assert.Equal("image/png", f.MimeType); Assert.Equal(Png, File.ReadAllBytes(f.Path)); });
        var sent = JsonNode.Parse(sd.Seen.Single(s => s.Path == "/sdcpp/v1/img_gen").Body)!;
        Assert.Equal(("a red fox in snow", "blurry", 832, 1216, 2), (sent["prompt"]!.ToString(), sent["negative_prompt"]!.ToString(), sent["width"]!.GetValue<int>(), sent["height"]!.GetValue<int>(), sent["batch_count"]!.GetValue<int>()));
        Assert.Equal(26, sent["sample_params"]!["sample_steps"]!.GetValue<int>());
        Assert.Equal(7.0, sent["sample_params"]!["guidance"]!["txt_cfg"]!.GetValue<double>()); // its own default kept
        Assert.Contains(progress, p => p.Text.StartsWith("Making the picture", StringComparison.Ordinal));
    }

    [Fact]
    public void A_jobs_progress_says_its_stage_and_steps_as_sd_server_reports_them()
    {
        var t = TimeSpan.FromSeconds(72);
        var sampling = MediaService.SdProgress(JsonNode.Parse("""{"stage":"sampling","detail":"","pass":1,"completed":3,"total":8,"unit":"steps"}""")!.AsObject(), "Making the video", t);
        Assert.Equal("Making the video: drawing, step 3 of 8, 1 min 12 s", sampling.Text);
        Assert.Equal(3 / 8.0, sampling.Fraction);
        var sound = MediaService.SdProgress(JsonNode.Parse("""{"stage":"audio_decode","completed":null,"total":null}""")!.AsObject(), "Making the video", TimeSpan.FromSeconds(9));
        Assert.Equal(("Making the video: making the sound, 9 s", (double?)null), (sound.Text, sound.Fraction));
        Assert.Equal("Making the picture: reading the prompt, 2 s", MediaService.SdProgress(JsonNode.Parse("""{"stage":"conditioning","detail":"positive_prompt"}""")!.AsObject(), "Making the picture", TimeSpan.FromSeconds(2)).Text);
        Assert.Equal("Making the picture, 2 s", MediaService.SdProgress(null, "Making the picture", TimeSpan.FromSeconds(2)).Text); // an older server
    }

    [Fact]
    public async Task A_video_with_sound_comes_as_avi_from_sd_server_and_is_made_a_webm_that_keeps_it()
    {
        using var box = new Sandbox();
        var avi = Path.Combine(box.Root, "made.avi");
        var make = await Avamux.Core.Shell.RunAsync("ffmpeg", ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=64x64:rate=8:duration=1", "-f", "lavfi", "-i", "sine=frequency=440:duration=1",
            "-c:v", "mjpeg", "-c:a", "pcm_s16le", "-shortest", avi], null, null, TimeSpan.FromMinutes(1));
        if (make.ExitCode != 0) return; // no ffmpeg here
        await using var sd = new Http();
        sd.Handle = (method, path, body) => (method, path) switch
        {
            ("GET", "/health") => Http.Json(new JsonObject { ["ok"] = true }),
            ("GET", "/sdcpp/v1/capabilities") => Http.Json(new JsonObject
            {
                ["defaults_by_mode"] = new JsonObject { ["vid_gen"] = new JsonObject { ["width"] = 64, ["height"] = 64 } },
                ["output_formats_by_mode"] = new JsonObject { ["vid_gen"] = new JsonArray("webm", "webp", "avi") },
                ["runtime"] = new JsonObject { ["models"] = new JsonObject { ["diffusion_model"] = "ltx.gguf", ["audio_vae"] = "audio-vae.safetensors" } },
            }),
            ("POST", "/sdcpp/v1/vid_gen") => Http.Json(new JsonObject { ["id"] = "job_1", ["status"] = "queued" }, 202),
            ("GET", "/sdcpp/v1/jobs/job_1") => Http.Json(new JsonObject
            {
                ["id"] = "job_1", ["status"] = "completed",
                ["result"] = new JsonObject { ["output_format"] = "avi", ["frame_count"] = 8, ["fps"] = 8, ["b64_json"] = Convert.ToBase64String(File.ReadAllBytes(avi)) },
            }),
            _ => (404, "text/plain", "no"u8.ToArray()),
        };
        await using var app = new AppServices(box.Paths);
        app.Workloads.PutProfile(Command("LTX", sd.Url, "video"));
        var result = await app.Media.RunAsync(new MediaRequest(app.Media.GetPreset("video"), "a beep", [], new Dictionary<string, string> { ["frames"] = "9" }, Path.Combine(box.Root, "out")), _ => { });

        Assert.Equal("avi", JsonNode.Parse(sd.Seen.Single(s => s.Path == "/sdcpp/v1/vid_gen").Body)!["output_format"]!.ToString());
        var video = Assert.Single(result.Files);
        Assert.Equal("video/webm", video.MimeType);
        Assert.Contains("with sound", result.Text);
        var probe = await Avamux.Core.Shell.RunAsync("ffprobe", ["-v", "error", "-show_entries", "stream=codec_name", "-of", "csv=p=0", video.Path], null, null, TimeSpan.FromMinutes(1));
        Assert.Equal(["vp9", "opus"], probe.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        Assert.False(File.Exists(Path.ChangeExtension(video.Path, ".avi"))); // only the playable one is kept
    }

    [Fact]
    public async Task A_webm_with_sound_players_cannot_play_is_made_playable_though_the_server_does_not_say_it_makes_sound()
    {
        // Newer sd-servers write LTX's sound into webm as PCM, and their capabilities no longer name the audio VAE.
        using var box = new Sandbox();
        var made = Path.Combine(box.Root, "made.webm");
        var make = await Avamux.Core.Shell.RunAsync("ffmpeg", ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=64x64:rate=8:duration=1", "-f", "lavfi", "-i", "sine=frequency=440:duration=1",
            "-c:v", "libvpx", "-c:a", "pcm_s16le", "-shortest", "-f", "matroska", made], null, null, TimeSpan.FromMinutes(1));
        if (make.ExitCode != 0) return; // no ffmpeg here
        await using var sd = new Http();
        sd.Handle = (method, path, body) => (method, path) switch
        {
            ("GET", "/health") => Http.Json(new JsonObject { ["ok"] = true }),
            ("GET", "/sdcpp/v1/capabilities") => Http.Json(new JsonObject { ["output_formats_by_mode"] = new JsonObject { ["vid_gen"] = new JsonArray("webm", "avi") } }),
            ("POST", "/sdcpp/v1/vid_gen") => Http.Json(new JsonObject { ["id"] = "job_1", ["status"] = "queued" }, 202),
            ("GET", "/sdcpp/v1/jobs/job_1") => Http.Json(new JsonObject
            {
                ["id"] = "job_1", ["status"] = "completed",
                ["result"] = new JsonObject { ["output_format"] = "webm", ["frame_count"] = 8, ["fps"] = 8, ["b64_json"] = Convert.ToBase64String(File.ReadAllBytes(made)) },
            }),
            _ => (404, "text/plain", "no"u8.ToArray()),
        };
        await using var app = new AppServices(box.Paths);
        app.Workloads.PutProfile(Command("LTX", sd.Url, "video"));
        var result = await app.Media.RunAsync(new MediaRequest(app.Media.GetPreset("video"), "a beep", [], new Dictionary<string, string>(), Path.Combine(box.Root, "out")), _ => { });

        var video = Assert.Single(result.Files);
        Assert.EndsWith(".webm", video.Path);
        Assert.Contains("with sound", result.Text);
        var probe = await Avamux.Core.Shell.RunAsync("ffprobe", ["-v", "error", "-show_entries", "stream=codec_name", "-of", "csv=p=0", video.Path], null, null, TimeSpan.FromMinutes(1));
        Assert.Equal(["vp9", "opus"], probe.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        Assert.Single(Directory.GetFiles(Path.Combine(box.Root, "out")));
    }

    [Fact]
    public async Task Transcription_converts_the_recording_and_prefers_whisper_and_vision_streams_its_answer()
    {
        await using var whisper = new Http();
        whisper.Handle = (method, path, body) => path switch
        {
            "/health" => Http.Json(new JsonObject { ["status"] = "ok" }),
            "/inference" => Http.Json(new JsonObject
            {
                ["text"] = " Hello there. ", ["segments"] = new JsonArray(new JsonObject { ["start"] = 0.0, ["text"] = " Hello" }, new JsonObject { ["start"] = 61.5, ["text"] = " there." }),
            }),
            _ => (404, "text/plain", "no"u8.ToArray()),
        };
        await using var vision = new Http();
        vision.Handle = (method, path, body) => path switch
        {
            "/health" => Http.Json(new JsonObject { ["status"] = "ok" }),
            "/v1/chat/completions" => (200, "text/event-stream", Encoding.UTF8.GetBytes(
                "data: {\"choices\":[{\"delta\":{\"content\":\"A small \"}}]}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"red square.\"}}]}\n\ndata: [DONE]\n\n")),
            _ => (404, "text/plain", "no"u8.ToArray()),
        };
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        // An audio chat model and whisper both transcribe: whisper is chosen (it keeps off the card).
        app.Workloads.PutProfile(new WorkloadProfile { Name = "Voxtral", Kind = WorkloadProfile.CommandKind, Command = "true", Url = "http://127.0.0.1:9", Capabilities = ["chat", "audio", "transcription"], Group = "" });
        app.Workloads.PutProfile(new WorkloadProfile { Name = "Whisper", Kind = WorkloadProfile.CommandKind, Command = "whisper-server --inference-path /inference", Url = whisper.Url, Capabilities = ["transcription"], Group = "" });
        app.Workloads.PutProfile(Command("Eyes", vision.Url, "chat", "vision"));
        var recording = Path.Combine(box.Root, "talk.wav");
        var tone = await Shell.RunAsync("ffmpeg", ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=1", "-ar", "44100", recording]);
        Assert.Equal(0, tone.ExitCode);

        var heard = await app.Media.RunAsync(new MediaRequest(app.Media.GetPreset("transcription"), "", [new AiAttachment(recording, "audio/wav", "talk.wav")],
            new Dictionary<string, string> { ["timestamps"] = "yes", ["language"] = "en" }, Path.Combine(box.Root, "out")), _ => { });
        Assert.Equal("Whisper", heard.RanOn);
        Assert.Equal("[00:00] Hello\n[01:01] there.", heard.Text);
        Assert.StartsWith("talk-transcript-", Path.GetFileName(heard.Files.Single().Path));
        var upload = whisper.Seen.Single(s => s.Path == "/inference");
        var form = Encoding.Latin1.GetString(upload.Body);
        Assert.Contains("RIFF", form); // a WAV, made 16 kHz mono by ffmpeg
        Assert.Contains("verbose_json", form);
        Assert.Contains("name=language", form);
        Assert.Empty(Directory.GetFiles(Path.Combine(box.Root, "out"), "rec-*.wav")); // the converted copy is not kept

        var picture = Path.Combine(box.Root, "p.png");
        File.WriteAllBytes(picture, Png);
        var streamed = new List<string>();
        var looked = await app.Media.RunAsync(new MediaRequest(app.Media.GetPreset("vision"), "", [new AiAttachment(picture, "image/png", "p.png")], new Dictionary<string, string>(), Path.Combine(box.Root, "out")),
            p => { if (p.TextDelta is { } d) streamed.Add(d); });
        Assert.Equal("A small red square.", looked.Text);
        Assert.Equal(["A small ", "red square."], streamed);
        var asked = JsonNode.Parse(vision.Seen.Single(s => s.Path == "/v1/chat/completions").Body)!;
        Assert.StartsWith("data:image/png;base64,", asked["messages"]![0]!["content"]![0]!["image_url"]!["url"]!.ToString());
        Assert.Equal("Describe this picture.", asked["messages"]![0]!["content"]![1]!["text"]!.ToString());

        await Assert.ThrowsAsync<ArgumentException>(() => app.Media.RunAsync(new MediaRequest(app.Media.GetPreset("vision"), "?", [], new Dictionary<string, string>(), box.Root), _ => { }));
        var none = await Assert.ThrowsAsync<InvalidOperationException>(() => app.Media.RunAsync(new MediaRequest(app.Media.GetPreset("video"), "x", [], new Dictionary<string, string>(), box.Root), _ => { }));
        Assert.Contains("Nothing here serves video", none.Message);
    }

    [Fact]
    public async Task A_media_chat_is_its_own_kind_of_chat_whose_replies_carry_the_files_it_made()
    {
        await using var speech = new Http();
        var wav = new MemoryStream();
        using (var w = new BinaryWriter(wav, Encoding.ASCII, true))
        {
            w.Write("RIFF"u8); w.Write(36u + 3200); w.Write("WAVE"u8); w.Write("fmt "u8); w.Write(16u); w.Write((ushort)1); w.Write((ushort)1); w.Write(16000u); w.Write(32000u); w.Write((ushort)2); w.Write((ushort)16);
            w.Write("data"u8); w.Write(3200u); w.Write(new byte[3200]);
        }
        speech.Handle = (method, path, body) => path switch
        {
            "/health" => Http.Json(new JsonObject { ["status"] = "ok" }),
            "/v1/audio/speech" => (200, "audio/wav", wav.ToArray()),
            _ => (404, "text/plain", "no"u8.ToArray()),
        };
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Workloads.PutProfile(Command("Chatterbox", speech.Url, "speech"));
        Assert.DoesNotContain(app.Ai.Configs, c => c.Kind == MediaProvider.KindId); // not among the providers

        var opened = await app.Commands.ExecuteAsync("media chat", new JsonObject { ["preset"] = "speech" });
        Assert.True(opened["ok"]!.GetValue<bool>(), opened.ToJsonString());
        var chat = app.Ai.Chats.Get(opened["result"]!.ToString());
        Assert.Equal((MediaProvider.ProviderId, "speech"), (chat.ProviderId, chat.Model));
        lock (chat) chat.MediaSettings["voice"] = "/voices/narrator.wav";
        await app.Ai.Chats.SendAsync(chat.Id, "Good evening, everyone.").WaitAsync(TimeSpan.FromSeconds(30));

        var reply = ChatService.Thread(chat).Last();
        Assert.Null(reply.Error);
        var file = Assert.Single(reply.Attachments);
        Assert.Equal("audio/wav", file.MimeType);
        Assert.StartsWith(Path.Combine(app.Ai.Chats.FolderOf(chat.Id), "media"), file.Path);
        Assert.Contains("Speech on Chatterbox", reply.Notes);
        var asked = JsonNode.Parse(speech.Seen.Single(s => s.Path == "/v1/audio/speech").Body)!;
        Assert.Equal(("Good evening, everyone.", "/voices/narrator.wav"), (asked["input"]!.ToString(), asked["voice"]!.ToString()));
        Assert.Equal("Speech", app.Ai.ModelLabel(MediaProvider.ProviderId, "speech"));
    }

    [Fact]
    public async Task The_command_line_runs_a_job_and_lists_modes_with_what_serves_them()
    {
        await using var sd = new Http();
        sd.Handle = (method, path, body) => path switch
        {
            "/health" => Http.Json(new JsonObject()),
            "/sdcpp/v1/capabilities" => (404, "text/plain", "no"u8.ToArray()), // an older server: the WebUI API
            "/sdapi/v1/txt2img" => Http.Json(new JsonObject { ["images"] = new JsonArray(Convert.ToBase64String(Png)) }),
            _ => (404, "text/plain", "no"u8.ToArray()),
        };
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Workloads.PutProfile(Command("Old SD", sd.Url, "image"));
        var modes = await app.Commands.ExecuteAsync("media modes", new JsonObject());
        Assert.Equal("Old SD", modes["result"]!.AsArray().First(m => m!["id"]!.ToString() == "image")!["workloads"]!.ToString());
        var ran = await app.Commands.ExecuteAsync("media run", new JsonObject { ["preset"] = "image", ["prompt"] = "a lighthouse", ["setting"] = new JsonArray("steps=12"), ["out"] = Path.Combine(box.Root, "pics") });
        Assert.True(ran["ok"]!.GetValue<bool>(), ran.ToJsonString());
        Assert.StartsWith(Path.Combine(box.Root, "pics"), ran["result"]!["files"]![0]!["path"]!.ToString());
        Assert.Equal(12, JsonNode.Parse(sd.Seen.Single(s => s.Path == "/sdapi/v1/txt2img").Body)!["steps"]!.GetValue<int>());
    }
}
