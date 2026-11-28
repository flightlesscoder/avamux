namespace Avamux.Core.Workloads;

/// <summary>
/// What a workload serves (chat, vision, image, speech …) and which API it speaks (openai, sd-server, whisper …). A
/// profile says so itself (<see cref="WorkloadProfile.Capabilities"/>, <see cref="WorkloadProfile.ServerApi"/>), or it is
/// worked out from what it runs: llama-server serves chat (and vision with a projector, embeddings with --embedding),
/// sd-server images (and video when it makes frames), whisper-server transcription, a speech server speech.
/// </summary>
public static class WorkloadCapabilities
{
    public const string Chat = "chat", Vision = "vision", Audio = "audio", Embedding = "embedding", Image = "image", Video = "video",
        Speech = "speech", Transcription = "transcription", Music = "music";

    public static readonly string[] All = [Chat, Vision, Audio, Embedding, Image, Video, Speech, Transcription, Music];

    /// <summary>The APIs avamux knows how to talk to.</summary>
    public const string OpenAi = "openai", SdServer = "sd-server", Whisper = "whisper", OpenAiSpeech = "openai-speech", Kokoro = "kokoro";

    public static readonly string[] Apis = [OpenAi, SdServer, Whisper, OpenAiSpeech, Kokoro];

    private static string Text(WorkloadProfile p) =>
        string.Join(' ', p.Binary, p.ServerType, p.Command, p.StartScript, Path.GetFileName(p.Model), p.Name, string.Join(' ', p.Args), string.Join(' ', p.StartArgs)).ToLowerInvariant();

    private static bool Has(string text, params string[] words) => words.Any(w => text.Contains(w, StringComparison.Ordinal));

    /// <summary>What it serves: its own list, else what it runs says.</summary>
    public static IReadOnlyList<string> Of(WorkloadProfile p)
    {
        if (p.Capabilities.Count > 0) return p.Capabilities;
        if (p.Kind == WorkloadProfile.Rpc) return [];
        var t = Text(p);
        if (Has(t, "rpc-server")) return [];
        if (Has(t, "sd-server", "stable-diffusion", "sdcpp")) return Has(t, "--video-frames", "wan2", "wan-2", "wan_2", "ltx") ? [Image, Video] : [Image];
        if (Has(t, "whisper")) return [Transcription];
        if (Has(t, "kokoro", "chatterbox", "xtts", "speech-server", "piper", "-tts", "tts-", "tts_")) return [Speech];
        if (Has(t, "ace-step", "acestep", "musicgen", "heartmula", "yue-", "yue2")) return [Music];
        if (Has(t, "--embedding", "--embeddings", "--pooling", "nomic-embed", "embed")) return [Embedding];
        var list = new List<string> { Chat };
        if (Has(t, "--mmproj", " -mm ", "mmproj")) list.Add(Vision);
        if (Has(t, "voxtral", "qwen2-audio", "qwen2.5-omni", "ultravox")) { list.Add(Audio); list.Add(Transcription); }
        return list;
    }

    /// <summary>The API it speaks: its own, else what its kind and capabilities say.</summary>
    public static string ApiOf(WorkloadProfile p)
    {
        if (p.ServerApi.Length > 0) return p.ServerApi;
        var caps = Of(p);
        if (caps.Contains(Image) || caps.Contains(Video)) return SdServer;
        if (caps.SequenceEqual([Transcription])) return Whisper;
        if (caps.Contains(Speech)) return Has(Text(p), "kokoro") && !Has(Text(p), "speech-server") ? Kokoro : OpenAiSpeech;
        return OpenAi;
    }

    public static bool Serves(WorkloadProfile p, string capability) => Of(p).Contains(capability, StringComparer.OrdinalIgnoreCase);

    /// <summary>A list as written on the command line ("image, video"), checked.</summary>
    public static List<string> Parse(string text)
    {
        var list = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => x.ToLowerInvariant()).Distinct().ToList();
        if (list.FirstOrDefault(x => !All.Contains(x)) is { } bad) throw new ArgumentException($"'{bad}' is not one of {string.Join(", ", All)}.");
        return list;
    }
}
