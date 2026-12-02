using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using Avamux.Core;
using Avamux.Core.Workloads;

namespace Avamux.Tests;

/// <summary>What profiles serve, profiles other programs keep, and what the model library makes of the files on disk.</summary>
public class ModelLibraryTests
{
    /// <summary>A GGUF file with these metadata strings (and booleans) and these tensors, padded past the size floor.</summary>
    private static void Gguf(string path, Dictionary<string, object> meta, params string[] tensors)
    {
        using var f = File.Create(path);
        using var w = new BinaryWriter(f, Encoding.UTF8);
        void Str(string s) { var b = Encoding.UTF8.GetBytes(s); w.Write((ulong)b.Length); w.Write(b); }
        w.Write(0x46554747u); w.Write(3u); w.Write((ulong)tensors.Length); w.Write((ulong)meta.Count);
        foreach (var (k, v) in meta)
        {
            Str(k);
            if (v is bool b) { w.Write(7u); w.Write((byte)(b ? 1 : 0)); }
            else { w.Write(8u); Str((string)v); }
        }
        foreach (var t in tensors) { Str(t); w.Write(2u); w.Write(4ul); w.Write(4ul); w.Write(0u); w.Write(0ul); }
        w.Write(new byte[1_100_000]);
    }

    /// <summary>A safetensors file: its header (tensor names, optional metadata), then padding.</summary>
    private static void Safetensors(string path, IEnumerable<string> tensors, JsonObject? meta = null, int pad = 1_100_000)
    {
        var header = new JsonObject();
        if (meta is not null) header["__metadata__"] = meta;
        foreach (var t in tensors) header[t] = new JsonObject { ["dtype"] = "F16", ["shape"] = new JsonArray(1), ["data_offsets"] = new JsonArray(0, 2) };
        var bytes = Encoding.UTF8.GetBytes(header.ToJsonString());
        using var f = File.Create(path);
        Span<byte> size = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(size, (ulong)bytes.Length);
        f.Write(size);
        f.Write(bytes);
        f.Write(new byte[pad]);
    }

    [Fact]
    public void What_a_profile_serves_is_worked_out_from_what_it_runs_unless_it_says()
    {
        WorkloadProfile P(string binary = "/opt/llama/llama-server", string model = "/m/Qwen3-8B.gguf", params string[] args) =>
            new() { Binary = binary, Model = model, Args = [.. args] };
        Assert.Equal(["chat"], WorkloadCapabilities.Of(P()));
        Assert.Equal(["chat", "vision"], WorkloadCapabilities.Of(P(args: ["--mmproj", "/m/mmproj-F16.gguf"])));
        Assert.Equal(["embedding"], WorkloadCapabilities.Of(P(model: "/m/nomic-embed-text-v1.5.gguf", args: ["--embeddings"])));
        Assert.Equal(["chat", "vision", "audio", "transcription"], WorkloadCapabilities.Of(P(model: "/m/Voxtral-Mini-3B.gguf", args: ["--mmproj", "/m/mmproj-Voxtral.gguf"])));
        Assert.Equal(["image"], WorkloadCapabilities.Of(new WorkloadProfile { Kind = WorkloadProfile.CommandKind, Command = "/opt/sd/sd-server -m /m/sdxl.safetensors" }));
        Assert.Equal(["image", "video"], WorkloadCapabilities.Of(new WorkloadProfile { Kind = WorkloadProfile.CommandKind, Command = "sd-server --video-frames 33" }));
        Assert.Equal(["transcription"], WorkloadCapabilities.Of(new WorkloadProfile { Kind = WorkloadProfile.CommandKind, Command = "whisper-server -m base.en" }));
        Assert.Empty(WorkloadCapabilities.Of(new WorkloadProfile { Kind = WorkloadProfile.Rpc }));
        Assert.Equal("sd-server", WorkloadCapabilities.ApiOf(new WorkloadProfile { Kind = WorkloadProfile.CommandKind, Command = "sd-server" }));
        Assert.Equal("whisper", WorkloadCapabilities.ApiOf(new WorkloadProfile { Kind = WorkloadProfile.CommandKind, Command = "whisper-server" }));
        // What it says wins.
        Assert.Equal(["music"], WorkloadCapabilities.Of(new WorkloadProfile { Command = "sd-server", Capabilities = ["music"] }));
        Assert.Throws<ArgumentException>(() => WorkloadCapabilities.Parse("image, painting"));
    }

    [Fact]
    public async Task Imported_profiles_are_offered_read_from_their_source_and_the_user_can_correct_what_they_serve()
    {
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        // Another program's servers, as a plugin's importer reads them.
        var source = new List<WorkloadProfile>
        {
            new() { Id = "import:other:s1", Name = "Qwen 8B", Kind = WorkloadProfile.LlamaCpp, Binary = "/opt/llama/llama-server", Model = "/models/Qwen3-8B-Q4_K_M.gguf", Port = 8020 },
            new() { Id = "import:other:v1", Name = "Wan video", Kind = WorkloadProfile.CommandKind, Command = "exec /opt/sd/sd-server --video-frames 33 --listen-port 8019", Port = 8019, Capabilities = [WorkloadCapabilities.Video] },
            new() { Id = "import:other:ws", Name = "whisper base.en", Kind = WorkloadProfile.CommandKind, Command = "exec /opt/whisper/whisper-server -m /models/ggml-base.en.bin", Port = 18090, Capabilities = [WorkloadCapabilities.Transcription] },
            new() { Id = "import:other:sp", Name = "Chatterbox", Kind = WorkloadProfile.CommandKind, Command = "exec python speech-server.py --port 8091", Port = 8091, Capabilities = [WorkloadCapabilities.Speech] },
        };
        using var hook = app.Workloads.Importers.Add(new ProfileImporter("other", "other", () => source.ToList()));
        Assert.Contains(app.Workloads.Profiles, p => p.Id == "import:other:s1" && p.Discovered && p.ImportedFrom == "other");
        Assert.Equal(["Wan video"], app.Workloads.ProfilesFor("video").Select(p => p.Name));
        Assert.Contains(app.Workloads.ProfilesFor("transcription"), p => p.Name == "whisper base.en");
        // Only chat models are offered to AI Chat's avamux.
        Assert.DoesNotContain(app.Workloads.Profiles.Where(HarnessProviderChat), p => p.Name is "Wan video" or "Chatterbox" or "whisper base.en");

        var r = await app.Commands.ExecuteAsync("ai workloads profile set", new JsonObject { ["profile"] = "Qwen 8B", ["capabilities"] = "chat,vision", ["name"] = "Qwen eight" });
        Assert.True(r["ok"]!.GetValue<bool>(), r.ToJsonString());
        var changed = app.Workloads.GetProfile("import:other:s1");
        Assert.Equal(("Qwen eight", "chat, vision"), (changed.Name, string.Join(", ", WorkloadCapabilities.Of(changed))));
        Assert.Equal("/opt/llama/llama-server", changed.Binary); // what it runs still comes from its source

        // Gone from its source, gone here.
        source.Clear();
        Assert.DoesNotContain(app.Workloads.Profiles, p => p.ImportedFrom == "other");
        var listed = await app.Commands.ExecuteAsync("ai workloads profiles", new JsonObject { ["capability"] = "image" });
        Assert.Empty(listed["result"]!.AsArray());
    }

    private static bool HarnessProviderChat(WorkloadProfile p) => Avamux.Core.Ai.HarnessProvider.IsChatProfile(p);

    [Fact]
    public void Files_are_known_by_what_they_say_about_themselves_then_by_their_names()
    {
        using var box = new Sandbox();
        var root = Path.Combine(box.Root, "models");
        string At(params string[] parts) { var p = Path.Combine([root, .. parts]); Directory.CreateDirectory(Path.GetDirectoryName(p)!); return p; }

        Gguf(At("chat", "Qwen3-VL-8B-Q4_K_M.gguf"), new() { ["general.architecture"] = "qwen3vl" }, "token_embd.weight", "blk.0.attn_q.weight");
        Gguf(At("chat", "mmproj-Qwen3-VL-8B-F16.gguf"), new() { ["general.architecture"] = "clip", ["clip.has_vision_encoder"] = true });
        Gguf(At("voice", "Voxtral-Mini-3B-Q4_K_M.gguf"), new() { ["general.architecture"] = "llama" });
        Gguf(At("voice", "mmproj-Voxtral-Mini-3B-Q8_0.gguf"), new() { ["general.architecture"] = "clip", ["clip.has_audio_encoder"] = true });
        Gguf(At("embed", "nomic-embed-text-v1.5.Q8_0.gguf"), new() { ["general.architecture"] = "nomic-bert" });
        Gguf(At("image", "chroma-unlocked-v11-Q4_K_S.gguf"), new() { ["general.architecture"] = "flux" });
        Gguf(At("video", "Wan2.2-TI2V-5B-Q8_0.gguf"), new(), "blocks.0.cross_attn.k.weight", "patch_embedding.weight", "head.head.weight");
        Gguf(At("image", "pony-v6-xl-Q4_K.gguf"), new(), "cond_stage_model.x", "conditioner.embedders.0.transformer.text_model.encoder.layers.0.x", "conditioner.embedders.1.model.x");
        Gguf(At("text", "umt5-xxl-encoder-Q8_0.gguf"), new() { ["general.architecture"] = "t5encoder" });
        Safetensors(At("sd", "Illustrious-XL-v0.1.safetensors"), ["model.diffusion_model.input_blocks.0.0.weight", "model.diffusion_model.label_emb.0.0.weight", "first_stage_model.decoder.conv_in.weight"]);
        Safetensors(At("sd", "sdxl_vae.safetensors"), ["decoder.conv_in.weight", "encoder.conv_in.weight"]);
        Safetensors(At("loras", "style.safetensors"), ["lora_unet_input_blocks_4_1.lora_down.weight", "lora_te2_text_model.lora_up.weight"]);
        Safetensors(At("loras", "tagged.safetensors"), [], new JsonObject { ["modelspec.architecture"] = "stable-diffusion-xl-v1-base/lora" });
        Safetensors(At("flux", "flux1-dev.safetensors"), ["double_blocks.0.img_attn.qkv.weight", "single_blocks.0.linear1.weight"]);
        // A diffusers pipeline: its parts are known by the folder they are in and the pipeline's class.
        File.WriteAllText(At("pipe", "model_index.json"), """{"_class_name":"StableDiffusionXLPipeline"}""");
        Safetensors(At("pipe", "unet", "diffusion_pytorch_model.safetensors"), ["whatever"]);
        Safetensors(At("pipe", "vae", "diffusion_pytorch_model.safetensors"), ["whatever"]);
        Safetensors(At("pipe", "text_encoder", "model.safetensors"), ["whatever"]);
        // Sharded safetensors are one model.
        Safetensors(At("t5", "model-00001-of-00002.safetensors"), ["encoder.block.0.layer.0.SelfAttention.k.weight", "shared.weight"]);
        Safetensors(At("t5", "model-00002-of-00002.safetensors"), ["encoder.block.9.layer.0.SelfAttention.k.weight"]);
        File.WriteAllBytes(At("whisper", "ggml-base.en.bin"), new byte[1_100_000]);
        File.WriteAllBytes(At("tts", "piper", "en_US-amy-medium.onnx"), new byte[1_100_000]);
        File.WriteAllText(At("tts", "piper", "en_US-amy-medium.onnx.json"), "{}");
        File.WriteAllBytes(At("kokoro", "kokoro-v1.0.int8.onnx"), new byte[1_100_000]);

        var models = new ModelLibrary(Path.Combine(box.Root, "cache.json")).Scan([root]);
        (string?, string?) K(string name) { var m = models.Single(x => x.Name == name && (name != "diffusion_pytorch_model" || true)); return (m.Kind, m.Family); }
        Assert.Equal(("chat", "qwen3vl"), K("Qwen3-VL-8B-Q4_K_M"));
        Assert.Equal(("projector", null), K("mmproj-Qwen3-VL-8B-F16"));
        Assert.Equal("vision", models.Single(m => m.Name == "mmproj-Qwen3-VL-8B-F16").Projects);
        Assert.Equal("audio", models.Single(m => m.Name == "mmproj-Voxtral-Mini-3B-Q8_0").Projects);
        Assert.Equal(("embedding", "nomic-bert"), K("nomic-embed-text-v1.5.Q8_0"));
        Assert.Equal(("image", "chroma"), K("chroma-unlocked-v11-Q4_K_S"));
        Assert.Equal(("video", "wan"), K("Wan2.2-TI2V-5B-Q8_0"));
        Assert.Equal(("image", "sdxl (pony)"), K("pony-v6-xl-Q4_K"));
        Assert.Equal(("text-encoder", "t5"), K("umt5-xxl-encoder-Q8_0"));
        Assert.Equal(("image", "sdxl (illustrious)"), K("Illustrious-XL-v0.1"));
        Assert.Equal(("vae", "sdxl"), K("sdxl_vae"));
        Assert.Equal(("lora", "sdxl"), K("style"));
        Assert.Equal(("lora", "sdxl"), K("tagged"));
        Assert.Equal(("image", "flux"), K("flux1-dev"));
        var parts = models.Where(m => m.Pipeline is not null).Select(m => (m.Kind, m.Family)).Order().ToList();
        Assert.Equal([("image", "sdxl"), ("text-encoder", null), ("vae", "sdxl")], parts);
        var t5 = models.Single(m => m.Name == "model" && m.Shards == 2);
        Assert.Equal(("text-encoder", "t5"), (t5.Kind, t5.Family));
        Assert.Equal(("transcription", "whisper"), K("ggml-base.en"));
        Assert.Equal(("speech", "piper"), K("en_US-amy-medium"));
        Assert.Equal(("speech", "kokoro"), K("kokoro-v1.0.int8"));

        // Projectors go with the model beside them.
        Assert.Equal(["mmproj-Qwen3-VL-8B-F16.gguf"], models.Single(m => m.Name == "Qwen3-VL-8B-Q4_K_M").PairedWith.Select(Path.GetFileName));
        Assert.Equal(["Voxtral-Mini-3B-Q4_K_M.gguf"], models.Single(m => m.Name == "mmproj-Voxtral-Mini-3B-Q8_0").PairedWith.Select(Path.GetFileName));
    }

    [Fact]
    public void The_same_file_in_two_places_is_found_without_reading_all_of_it()
    {
        using var box = new Sandbox();
        var a = Path.Combine(box.Root, "a"); var b = Path.Combine(box.Root, "b");
        Directory.CreateDirectory(a); Directory.CreateDirectory(b);
        var content = new byte[20_000_000];
        new Random(7).NextBytes(content);
        File.WriteAllBytes(Path.Combine(a, "ggml-base.en.bin"), content);
        File.WriteAllBytes(Path.Combine(b, "ggml-base.en.bin"), content);
        var other = (byte[])content.Clone();
        other[^1] ^= 0xff; // same size, different end
        File.WriteAllBytes(Path.Combine(b, "ggml-other.bin"), other);

        var lib = new ModelLibrary(Path.Combine(box.Root, "cache.json"));
        var models = lib.Scan([a, b]);
        var groups = lib.FindDuplicates(models);
        var group = Assert.Single(groups);
        Assert.Equal(2, group.Count);
        Assert.All(group, m => Assert.Equal("ggml-base.en", m.Name));
        Assert.Empty(models.Single(m => m.Name == "ggml-other").SameAs);
        Assert.Equal(Path.Combine(b, "ggml-base.en.bin"), models.Single(m => m.Path == Path.Combine(a, "ggml-base.en.bin")).SameAs.Single());
        // The fingerprints are kept: the next look needs no reading.
        var again = new ModelLibrary(Path.Combine(box.Root, "cache.json"));
        Assert.All(again.Scan([a, b]), m => Assert.NotNull(m.PartialHash));
    }
}
