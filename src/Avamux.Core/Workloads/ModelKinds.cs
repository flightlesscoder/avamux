using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Avamux.Core.Workloads;

/// <summary>
/// What a model file is: a chat model, a projector, an embedding model, an image or video diffusion model, one of a
/// pipeline's parts (VAE, text encoder), a LoRA, an upscaler, a transcription or a speech model; and its family (sdxl,
/// flux, wan, whisper …). Read from what the file says about itself (a GGUF's architecture, its tensors' names, a
/// safetensors header, a diffusers folder's model_index.json), then from its name.
/// </summary>
public static class ModelKinds
{
    public const string Chat = "chat", Embedding = "embedding", Projector = "projector", Image = "image", Video = "video", Vae = "vae",
        TextEncoder = "text-encoder", Lora = "lora", Upscaler = "upscaler", Transcription = "transcription", Speech = "speech", Other = "other";

    /// <summary>Kinds that are a part of something else, never a model to serve on its own.</summary>
    public static bool IsPart(string? kind) => kind is Projector or Vae or TextEncoder or Lora or Upscaler;

    // GGUF architectures diffusion tools write (city96's, sd.cpp's).
    private static readonly Dictionary<string, (string Kind, string Family)> DiffusionArchs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["flux"] = (Image, "flux"), ["chroma"] = (Image, "chroma"), ["sdxl"] = (Image, "sdxl"), ["sd1"] = (Image, "sd1"), ["sd3"] = (Image, "sd3"),
        ["aura"] = (Image, "auraflow"), ["auraflow"] = (Image, "auraflow"), ["hidream"] = (Image, "hidream"), ["lumina2"] = (Image, "lumina"), ["qwen_image"] = (Image, "qwen-image"),
        ["flux2"] = (Image, "flux2"),
        ["wan"] = (Video, "wan"), ["ltxv"] = (Video, "ltx"), ["hyvid"] = (Video, "hunyuan-video"), ["cosmos"] = (Video, "cosmos"),
        ["t5"] = (TextEncoder, "t5"), ["t5encoder"] = (TextEncoder, "t5"), ["umt5"] = (TextEncoder, "umt5"),
    };

    private static readonly HashSet<string> EmbeddingArchs = new(StringComparer.OrdinalIgnoreCase) { "bert", "nomic-bert", "nomic-bert-moe", "jina-bert-v2", "jina-bert-v3", "xlm-roberta", "modern-bert", "neo-bert" };

    /// <summary>A GGUF file, from its metadata (and, when that does not say, its first tensors' names).</summary>
    public static (string Kind, string? Family, string? Projects) FromGguf(IReadOnlyDictionary<string, object> meta, IReadOnlyList<string> tensors, string name)
    {
        var arch = meta.TryGetValue("general.architecture", out var a) ? a as string : null;
        if (arch == "clip")
        {
            var vision = meta.TryGetValue("clip.has_vision_encoder", out var v) && v is true;
            var audio = meta.TryGetValue("clip.has_audio_encoder", out var au) && au is true;
            if (vision || audio || meta.ContainsKey("clip.projector_type") || name.Contains("mmproj", StringComparison.OrdinalIgnoreCase))
                return (Projector, null, vision && audio ? "vision+audio" : audio ? "audio" : "vision");
            return (TextEncoder, "clip", null);
        }
        if (arch is not null && DiffusionArchs.TryGetValue(arch, out var d)) return (d.Kind, Variant(d.Family, name), null);
        if (arch is not null && EmbeddingArchs.Contains(arch)) return (Embedding, arch, null);
        if (arch is not null && tensors.Count == 0) return (Chat, arch, null);
        var fromTensors = FromTensors(tensors, name);
        return fromTensors.Kind != Other ? (fromTensors.Kind, fromTensors.Family, null) : arch is not null ? (Chat, arch, null) : FromName(name);
    }

    /// <summary>A safetensors file, from its header: the tensors' names, and modelspec metadata when it has some.</summary>
    public static (string Kind, string? Family) FromSafetensors(string path, string name)
    {
        var (tensors, meta) = SafetensorsHeader(path);
        if (meta?["modelspec.architecture"]?.ToString() is { Length: > 0 } spec)
        {
            var family = spec.Contains("xl", StringComparison.OrdinalIgnoreCase) ? "sdxl" : spec.Contains("flux", StringComparison.OrdinalIgnoreCase) ? "flux"
                : spec.Contains("v1", StringComparison.OrdinalIgnoreCase) ? "sd1" : spec.Contains("v3", StringComparison.OrdinalIgnoreCase) ? "sd3" : null;
            if (spec.Contains("lora", StringComparison.OrdinalIgnoreCase)) return (Lora, family);
            if (family is not null && tensors.Count == 0) return (Image, Variant(family, name));
        }
        var k = FromTensors(tensors, name);
        return k.Kind != Other ? k : FromName(name) is var n ? (n.Kind, n.Family) : k;
    }

    /// <summary>The tensors' names say what it is: the blocks a model family has, or the parts a pipeline has.</summary>
    internal static (string Kind, string? Family) FromTensors(IReadOnlyCollection<string> tensors, string name)
    {
        if (tensors.Count == 0) return (Other, null);
        bool Any(string part) => tensors.Any(t => t.Contains(part, StringComparison.Ordinal));
        if (Any("lora_unet") || Any("lora_te") || Any(".lora_down") || Any(".lora_up") || Any(".lora_A.") || Any(".lora_B.") || Any("lora_transformer"))
        {
            var family = Any("lora_te2") || Any("label_emb") ? "sdxl" : Any("double_blocks") ? "flux" : Any("cross_attn") && Any("blocks") ? "wan" : null;
            return (Lora, family ?? FamilyFromName(name));
        }
        // A whole checkpoint (its text encoders come first in the file, then the UNet).
        if (Any("conditioner.embedders.1")) return (Image, Variant("sdxl", name));
        if (Any("cond_stage_model.") && !Any("lora")) return (Image, Variant("sd1", name));
        if (Any("single_transformer_blocks.") && Any("transformer_blocks."))
            return (Image, Any("distilled_guidance_layer") || name.Contains("chroma", StringComparison.OrdinalIgnoreCase) ? "chroma" : Variant("flux", name));
        if (Any("transformer_blocks.") && Any("adaln_single") && Any("caption_projection"))
            return name.Contains("ltx", StringComparison.OrdinalIgnoreCase) ? (Video, "ltx") : (Image, "pixart");
        if (Any("double_blocks.") || Any("double_stream_modulation"))
            return (Image, Any("distilled_guidance_layer") || name.Contains("chroma", StringComparison.OrdinalIgnoreCase) ? "chroma" : Variant("flux", name));
        if (Any("joint_blocks.")) return (Image, "sd3");
        if (Any("double_layers.") && Any("single_layers.")) return (Image, name.Contains("pony", StringComparison.OrdinalIgnoreCase) ? "auraflow (pony v7)" : "auraflow");
        if (Any("patchify_proj") && Any("transformer_blocks.")) return (Video, "ltx");
        if (Any("cross_attn") && (Any("patch_embedding") || Any("head.head"))) return (Video, "wan");
        if (Any("input_blocks.") || Any("model.diffusion_model.")) return (Image, Variant(Any("label_emb") || Any("conditioner.embedders.1") ? "sdxl" : "sd1", name));
        if (Any("encoder.block.0.layer.0") || Any("shared.weight") && Any("encoder.")) return (TextEncoder, name.Contains("umt5", StringComparison.OrdinalIgnoreCase) ? "umt5" : "t5");
        if (Any("text_model.encoder.layers") || Any("text_model.embeddings")) return (TextEncoder, name.Contains("clip_g", StringComparison.OrdinalIgnoreCase) ? "clip-g" : "clip");
        if (Any("decoder.conv_in") || Any("decoder.conv1") || Any("first_stage_model.decoder") || Any("decoder.up_blocks")) return (Vae, FamilyFromName(name));
        if (Any("conv_first") || Any("model.1.sub.")) return (Upscaler, FamilyFromName(name) ?? "esrgan");
        if (Any("down_blocks.") && Any("mid_block.") && Any("up_blocks.") && !Any("decoder."))
            return (Image, Variant(Any("add_embedding") ? "sdxl" : "sd1", name));
        if (Any(".layers.") && Any("embed_tokens")) return (Chat, null);
        return (Other, null);
    }

    /// <summary>What its name says, when the file itself does not.</summary>
    public static (string Kind, string? Family, string? Projects) FromName(string name)
    {
        var n = name.ToLowerInvariant();
        if (n.Contains("mmproj")) return (Projector, null, "vision");
        if (n.StartsWith("ggml-", StringComparison.Ordinal) || n.Contains("whisper")) return (Transcription, "whisper", null);
        if (n.Contains("kokoro")) return (Speech, "kokoro", null);
        if (n.Contains("chatterbox")) return (Speech, "chatterbox", null);
        if (n.Contains("xtts")) return (Speech, "xtts", null);
        if (n.Contains("piper")) return (Speech, "piper", null);
        if (n.Contains("/tts/") || n.StartsWith("tts/", StringComparison.Ordinal)) return (Speech, null, null);
        if (n.Contains("vae") || n.Contains("taesd")) return (Vae, FamilyFromName(n), null);
        if (n.Contains("t5xxl") || n.Contains("umt5")) return (TextEncoder, n.Contains("umt5") ? "umt5" : "t5", null);
        if (n.Contains("clip_l") || n.Contains("clip_g") || n.Contains("clip-l")) return (TextEncoder, "clip", null);
        if (n.Contains("lora")) return (Lora, FamilyFromName(n), null);
        if (n.Contains("esrgan") || n.Contains("upscal")) return (Upscaler, "esrgan", null);
        if (n.Contains("embed")) return (Embedding, null, null);
        if (FamilyFromName(n) is { } family) return (family is "wan" or "ltx" ? Video : Image, Variant(family, n), null);
        return (Other, null, null);
    }

    private static string? FamilyFromName(string name)
    {
        var n = name.ToLowerInvariant();
        if (n.Contains("chroma")) return "chroma";
        if (n.Contains("wan2") || n.Contains("wan-2") || n.Contains("wan_2")) return "wan";
        if (n.Contains("ltx")) return "ltx";
        if (n.Contains("flux3") || n.Contains("flux.3") || n.Contains("flux-3") || n.Contains("flux_3")) return "flux3";
        if (n.Contains("flux2") || n.Contains("flux.2") || n.Contains("flux-2") || n.Contains("flux_2") || n.Contains("klein")) return "flux2";
        if (n.Contains("flux") || n.Contains("kontext")) return "flux";
        if (n.Contains("qwen-image") || n.Contains("qwen_image") || n.Contains("qwenimage")) return "qwen-image";
        if (n.Contains("sdxl") || n.Contains("pony") || n.Contains("illustrious") || n.Contains("noobai") || n.Contains("-xl") || n.Contains("_xl")) return "sdxl";
        if (n.Contains("sd15") || n.Contains("sd-1.5") || n.Contains("v1-5") || n.Contains("sd_1.5")) return "sd1";
        if (n.Contains("sd3")) return "sd3";
        return null;
    }

    /// <summary>A family with the fine-tune its name says (an SDXL Pony or Illustrious model).</summary>
    private static string Variant(string family, string name)
    {
        var n = name.ToLowerInvariant();
        if (family == "flux")
        {
            if (n.Contains("chroma")) return "chroma";
            if (n.Contains("flux3") || n.Contains("flux.3") || n.Contains("flux-3") || n.Contains("flux_3")) return "flux3";
            if (n.Contains("flux2") || n.Contains("flux.2") || n.Contains("flux-2") || n.Contains("flux_2") || n.Contains("klein")) return "flux2";
            if (n.Contains("kontext")) return "flux (kontext)";
            if (n.Contains("fill")) return "flux (fill)";
            return family;
        }
        if (family == "qwen-image") return n.Contains("edit") ? "qwen-image (edit)" : n.Contains("2.1") ? "qwen-image (2.1)" : family;
        if (family != "sdxl") return family;
        return n.Contains("pony") ? "sdxl (pony)" : n.Contains("illustrious") || n.Contains("wai-") || n.Contains("wai_") ? "sdxl (illustrious)" : n.Contains("noobai") ? "sdxl (noobai)" : family;
    }

    /// <summary>The tensor names and metadata a safetensors file starts with (a JSON header behind its length).</summary>
    public static (List<string> Tensors, JsonObject? Meta) SafetensorsHeader(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Span<byte> size = stackalloc byte[8];
        if (f.Read(size) != 8) return ([], null);
        var length = BinaryPrimitives.ReadUInt64LittleEndian(size);
        if (length is 0 or > 100_000_000) return ([], null);
        var header = new byte[length];
        f.ReadExactly(header);
        if (JsonNode.Parse(header) is not JsonObject o) return ([], null);
        var meta = o["__metadata__"] as JsonObject;
        return (o.Select(p => p.Key).Where(k => k != "__metadata__").ToList(), meta);
    }

    private static readonly string[] Parts = ["unet", "transformer", "vae", "text_encoder", "tokenizer", "scheduler", "image_encoder", "prior", "decoder"];

    /// <summary>A diffusers pipeline a file is part of: the folder with model_index.json, its pipeline class, and the part (unet, vae …).</summary>
    public static (string Folder, string Pipeline, string Part)? Diffusers(string path)
    {
        var dir = Path.GetDirectoryName(path);
        for (var i = 0; i < 2 && dir is not null; i++, dir = Path.GetDirectoryName(dir))
        {
            var index = Path.Combine(dir, "model_index.json");
            if (!File.Exists(index)) continue;
            string pipeline;
            try { pipeline = JsonNode.Parse(File.ReadAllText(index))?["_class_name"]?.ToString() ?? ""; }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { pipeline = ""; }
            var part = Path.GetRelativePath(dir, Path.GetDirectoryName(path)!).Split(Path.DirectorySeparatorChar)[0];
            // Only a pipeline's own parts; a single-file copy kept beside them (a safetensors/ or gguf/ folder) is read on its own.
            if (part != "." && !Parts.Any(x => part.StartsWith(x, StringComparison.OrdinalIgnoreCase))) return null;
            return (dir, pipeline, part == "." ? "" : part);
        }
        return null;
    }

    /// <summary>The kind and family of a diffusers pipeline's part, from the pipeline's class (StableDiffusionXLPipeline …).</summary>
    public static (string Kind, string? Family) FromDiffusers(string pipeline, string part)
    {
        var p = pipeline.ToLowerInvariant();
        var family = p.Contains("xl") ? "sdxl" : p.Contains("flux") ? "flux" : p.Contains("wan") ? "wan" : p.Contains("ltx") ? "ltx" : p.Contains("stablediffusion3") ? "sd3"
            : p.Contains("hunyuanvideo") ? "hunyuan-video" : p.Contains("stablediffusion") ? "sd1" : p.Contains("chroma") ? "chroma" : p.Contains("auraflow") ? "auraflow"
            : p.Contains("pixart") ? "pixart" : p.Contains("sana") ? "sana" : p.Contains("qwenimage") ? "qwen-image" : null;
        var video = family is "wan" or "ltx" or "hunyuan-video" || p.Contains("video");
        return part.ToLowerInvariant() switch
        {
            "unet" or "transformer" or "transformer_2" or "" => (video ? Video : Image, family),
            var x when x.StartsWith("vae", StringComparison.Ordinal) => (Vae, family),
            var x when x.StartsWith("text_encoder", StringComparison.Ordinal) => (TextEncoder, null),
            "image_encoder" => (TextEncoder, "clip-vision"),
            _ => (Other, family),
        };
    }

    /// <summary>
    /// A fingerprint of a big file without reading all of it: its size and three 4 MB pieces (start, middle, end).
    /// Two files that match are, in practice, the same file.
    /// </summary>
    public static string PartialHash(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
        const int piece = 4 << 20;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[piece];
        sha.AppendData(BitConverter.GetBytes(f.Length));
        foreach (var at in new[] { 0L, Math.Max(0, f.Length / 2 - piece / 2), Math.Max(0, f.Length - piece) })
        {
            f.Position = at;
            var n = f.ReadAtLeast(buffer, Math.Min(piece, (int)Math.Min(piece, f.Length - at)), throwOnEndOfStream: false);
            sha.AppendData(buffer, 0, n);
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset())[..32];
    }
}
