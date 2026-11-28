using System.Text.Json.Serialization;
using Avamux.Core.Workloads;

namespace Avamux.Core.Media;

/// <summary>
/// A kind of media work, separate from agents: what it makes or reads, what a workload must serve for it, and the
/// settings it takes. A media chat is in one mode at a time.
/// </summary>
public sealed record MediaMode(string Id, string Name, string Capability, string Description, string Placeholder, IReadOnlyList<MediaSetting> Settings);

/// <param name="Choices">Values to pick from (sizes, samplers); empty: typed in.</param>
public sealed record MediaSetting(string Key, string Name, string Help, string Default = "", IReadOnlyList<string>? Choices = null);

public static class MediaModes
{
    public const string Image = "image", Video = "video", Speech = "speech", Transcription = "transcription", Vision = "vision", Receipts = "receipts", Music = "music";

    private static readonly MediaSetting Seed = new("seed", "Seed", "-1 for a new one each time.", "-1");
    private static readonly MediaSetting Negative = new("negative", "Leave out", "What the picture should not have (negative prompt).");
    private static readonly MediaSetting Prefix = new("prefix", "Always starts with", "Words every prompt starts with (quality tags a model wants, say).");

    public static readonly IReadOnlyList<MediaMode> All =
    [
        new(Image, "Image", WorkloadCapabilities.Image, "Pictures from a description (and from a picture you attach).", "Describe the picture…",
        [
            new("size", "Size", "Width × height.", "", ["512x512", "768x768", "1024x1024", "832x1216", "1216x832", "896x1152", "1152x896"]),
            new("steps", "Steps", "More is slower and usually finer.", ""), new("cfg", "Guidance", "How closely it follows the description (CFG).", ""),
            new("sampler", "Sampler", "", "", ["euler_a", "euler", "dpm++2m", "dpm++2mv2", "lcm", "ddim_trailing"]),
            Prefix, Negative, Seed, new("count", "Pictures", "How many at once.", "1", ["1", "2", "3", "4"]),
            new("strength", "Change", "With a picture attached: how much of it to change (0 to 1).", "0.75"),
        ]),
        new(Video, "Video", WorkloadCapabilities.Video, "Short videos from a description (and from a first frame you attach).", "Describe the scene…",
        [
            new("size", "Size", "Width × height.", "", ["704x384", "832x480", "480x832", "1280x704"]),
            new("frames", "Frames", "How many frames.", "", ["17", "33", "49", "81"]), new("fps", "Frames a second", "", "16"),
            new("steps", "Steps", "", ""), new("cfg", "Guidance", "", ""), Prefix, Negative, Seed,
        ]),
        new(Speech, "Speech", WorkloadCapabilities.Speech, "Speaks text in a voice (and copies a voice from a clip you attach, where the engine can).", "What to say…",
        [new("voice", "Voice", "Kokoro: its voice name; Chatterbox and XTTS: a reference clip (a path), or attach one.", ""), new("speed", "Speed", "", "1.0"), new("language", "Language", "", "en")]),
        new(Transcription, "Transcription", WorkloadCapabilities.Transcription, "Turns speech in audio or video you attach into text.", "Attach audio or video (and say anything about it)…",
        [new("language", "Language", "A language code, or auto.", "auto"), new("timestamps", "Times", "Write when each part was said.", "no", ["no", "yes"])]),
        new(Vision, "Vision", WorkloadCapabilities.Vision, "Describes pictures you attach, reads text in them, answers questions about them.", "Attach a picture and ask about it…",
        [new("detail", "Detail", "", "normal", ["brief", "normal", "thorough"])]),
        new(Receipts, "Receipts", WorkloadCapabilities.Vision, "Reads receipts you attach: the shop, the date, every item and price, the total.", "Attach a receipt…", []),
        new(Music, "Music", WorkloadCapabilities.Music, "Songs and music from a description and lyrics (on a machine that has a music model).", "Describe the music, and write lyrics below if it has words…",
        [new("seconds", "Length", "Seconds.", "60", ["30", "60", "120", "180"]), new("lyrics", "Lyrics", "", "")]),
    ];

    public static MediaMode Get(string id) =>
        All.FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"There is no media mode '{id}' ({string.Join(", ", All.Select(m => m.Id))}).");
}

/// <summary>
/// A mode with saved settings: its own name, the workload it runs on (or the best one for the mode), its settings
/// ("Chroma Fine": Image on Chroma, 30 steps), and for some modes a system prompt or a prompt helper. The plain modes are
/// presets too ("Image"), so a chat always has one.
/// </summary>
public sealed class MediaPreset
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Mode { get; set; } = MediaModes.Image;
    public string Description { get; set; } = "";
    /// <summary>A workload profile's id; empty: the best profile for the mode (running ones first).</summary>
    public string Profile { get; set; } = "";
    public Dictionary<string, string> Settings { get; set; } = [];
    /// <summary>Vision and receipts: what the model is told. Image: an instruction for the prompt helper.</summary>
    public string? SystemPrompt { get; set; }
    /// <summary>Image and video: rewrite the description first with a chat model (an AI Chat provider id), as tags the image model knows.</summary>
    public string? PromptHelper { get; set; }
    /// <summary>Where it comes from when not the user: "avamux" for the plain modes, a plugin's name for its own.</summary>
    [JsonIgnore] public string? From { get; set; }

    public MediaPreset Clone() => new()
    {
        Id = Id, Name = Name, Mode = Mode, Description = Description, Profile = Profile, Settings = new(Settings), SystemPrompt = SystemPrompt,
        PromptHelper = PromptHelper, From = From,
    };
}
