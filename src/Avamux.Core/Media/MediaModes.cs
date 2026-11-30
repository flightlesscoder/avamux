using System.Text.Json.Serialization;
using Avamux.Core.Workloads;
using Avamux.Plugins;

namespace Avamux.Core.Media;

/// <summary>
/// A kind of media work, separate from agents: what it makes or reads, what a workload must serve for it, and the
/// settings it takes. A media chat is in one mode at a time. avamux has its own modes; a plugin adds more with
/// <see cref="MediaModes.Added"/>.
/// </summary>
public sealed record MediaMode(string Id, string Name, string Capability, string Description, string Placeholder, IReadOnlyList<MediaSetting> Settings)
{
    /// <summary>An icon name (as for pages: <c>pencil</c>, <c>book</c> …) or SVG path data; empty: avamux's own for its modes.</summary>
    public string Icon { get; init; } = "";
    /// <summary>
    /// A mode whose chats are conversations, run by what the plugin that adds it gives: each chat's session, started
    /// with the chat's options (its preset's id as the model, the conversation so far as history). Null: one job per
    /// message, run by avamux's media engine.
    /// </summary>
    public Func<AiSessionOptions, IAiSession>? Converse { get; init; }
    /// <summary>The mode is a preset of its own too ("Image"), so a chat can use the mode as it is. Off when only its presets make sense.</summary>
    public bool Plain { get; init; } = true;
    /// <summary>Who adds it: null for avamux's own, else the plugin's name.</summary>
    public string? From { get; init; }
}

/// <param name="Choices">Values to pick from (sizes, samplers); empty: typed in.</param>
public sealed record MediaSetting(string Key, string Name, string Help, string Default = "", IReadOnlyList<string>? Choices = null);

public static class MediaModes
{
    public const string Image = "image", Edit = "edit", Video = "video", Speech = "speech", Transcription = "transcription", Vision = "vision", Receipts = "receipts", Music = "music";

    private static readonly MediaSetting Seed = new("seed", "Seed", "-1 for a new one each time.", "-1");
    private static readonly MediaSetting Negative = new("negative", "Leave out", "What the picture should not have (negative prompt).");
    private static readonly MediaSetting Prefix = new("prefix", "Always starts with", "Words every prompt starts with (quality tags a model wants, say).");
    private static readonly MediaSetting Loras = new("loras", "LoRAs", "LoRAs the server has, with their weights: name:0.8, other:1 (see the model's details).");

    /// <summary>Modes plugins add (after avamux's own). A mode of the same id as another is left out.</summary>
    public static HookList<MediaMode> Added { get; } = new();

    /// <summary>avamux's own modes, then those plugins add.</summary>
    public static IReadOnlyList<MediaMode> All
    {
        get
        {
            var added = Added.Items;
            if (added.Count == 0) return Builtin;
            var all = new List<MediaMode>(Builtin);
            foreach (var m in added) if (all.All(x => !x.Id.Equals(m.Id, StringComparison.OrdinalIgnoreCase))) all.Add(m);
            return all;
        }
    }

    /// <summary>A mode by id, or null when there is none (a plugin's mode while it is off).</summary>
    public static MediaMode? Find(string id) => All.FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public static readonly IReadOnlyList<MediaMode> Builtin =
    [
        new(Image, "Image", WorkloadCapabilities.Image, "Pictures from a description (and from a picture you attach).", "Describe the picture…",
        [
            new("size", "Size", "Width × height.", "", ["512x512", "768x768", "1024x1024", "832x1216", "1216x832", "896x1152", "1152x896"]),
            new("steps", "Steps", "More is slower and usually finer.", ""), new("cfg", "Guidance", "How closely it follows the description (CFG).", ""),
            new("sampler", "Sampler", "", "", ["euler_a", "euler", "dpm++2m", "dpm++2mv2", "lcm", "ddim_trailing"]),
            Prefix, Negative, Seed, new("count", "Pictures", "How many at once.", "1", ["1", "2", "3", "4"]),
            new("strength", "Change", "With a picture attached: how much of it to change (0 to 1).", "0.75"), Loras,
        ]),
        new(Edit, "Edit", WorkloadCapabilities.Image, "Changes a picture: by instruction (“make it night”), in an area you mark, removing things, or making it larger.",
            "Say what to change (“give him a red jacket”, “remove the horse”)…",
        [
            new("operation", "Operation", "auto: an instruction, or the marked area, or making it larger; instruct, inpaint (repaint the marked area), remove, outpaint (larger), vary (redraw loosely).",
                EditOperations.Auto, EditOperations.All),
            new("strength", "Change", "Repainting or redrawing: how much to change (0 to 1). Inpainting models always repaint fully.", ""),
            new("mask", "Mask", "A picture of what to change: white changes, black stays (the editor paints one).", ""),
            new("find", "Find", "Words for what to change (“the horse”): a vision model marks it.", ""),
            new("finder", "Finds with", "The vision workload that finds things (an AI Workloads profile); empty: the best one.", ""),
            new("find-shape", "Found shape", "What is found is marked as its box, or the oval in it.", "box", ["box", "oval"]),
            new("expand", "Make larger", "256 all round; left,top,right,bottom (0,0,512,0); a shape (16:9); or a factor (1.5x).", ""),
            new("grow", "Grow the mask", "Pixels the mask is grown by, so edges are painted over.", "8"),
            new("feather", "Soft edge", "Pixels over which the new part blends into the old.", ""),
            new("focus", "Work on", "masked: only the marked area, at the model's own size (finer for small areas); whole: the whole picture; auto chooses.", "auto",
                ["auto", "masked", "whole"]),
            new("fill", "Fill with", "Removing, with a model that paints from a description: what goes there instead.", ""),
            new("steps", "Steps", "", ""), new("cfg", "Guidance", "", ""), new("sampler", "Sampler", "", "", ["euler", "euler_a", "dpm++2m", "lcm"]),
            Prefix, Negative, Seed, new("count", "Pictures", "How many to choose from.", "1", ["1", "2", "3", "4"]), Loras,
        ]),
        new(Video, "Video", WorkloadCapabilities.Video, "Short videos from a description (and from a first frame you attach).", "Describe the scene…",
        [
            new("size", "Size", "Width × height.", "", ["704x384", "832x480", "480x832", "768x512", "1280x704", "704x1280"]),
            new("length", "Length", "Seconds of video. avamux fits it to the model: its frame count, a lower frame rate when the model allows, or clips that carry on from the last frame of the one before (see video-limits). Over Frames.", "",
                ["2", "3", "5", "8", "10", "15", "20", "30"]),
            new("frames", "Frames", "How many frames (LTX: 8n+1, Wan: 4n+1; rounded up by the server). Length, when set, decides instead.", "", ["17", "33", "49", "81", "121"]), new("fps", "Frames a second", "", "16"),
            new("sound", "Sound", "With a model that makes sound with the video (LTX-2): keep it, or leave it out.", "yes", ["yes", "no"]),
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
        Find(id) ?? throw new ArgumentException($"There is no media mode '{id}' ({string.Join(", ", All.Select(m => m.Id))}).");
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
    /// <summary>Video: the workload when a first frame is given (an image-to-video model beside a text-to-video one); empty: <see cref="Profile"/>.</summary>
    public string ImageProfile { get; set; } = "";
    public Dictionary<string, string> Settings { get; set; } = [];
    /// <summary>
    /// Ways to run it, lightest first ("Fast", "Balanced", "High quality"): each its own workload and settings, chosen
    /// in the model picker (the chat's effort holds the choice). Empty: it runs as it is.
    /// </summary>
    public List<MediaPresetOption> Options { get; set; } = [];
    /// <summary>Vision and receipts: what the model is told. Image: an instruction for the prompt helper.</summary>
    public string? SystemPrompt { get; set; }
    /// <summary>Image and video: rewrite the description first with a chat model (an AI Chat provider id), as tags the image model knows.</summary>
    public string? PromptHelper { get; set; }
    /// <summary>Its chats are private (see <c>AiChat.Private</c>), and its jobs use a prompt helper only on the user's own machines.</summary>
    public bool Private { get; set; }
    /// <summary>Where it comes from when not the user: "avamux" for the plain modes, a plugin's name for its own.</summary>
    [JsonIgnore] public string? From { get; set; }
    /// <summary>The heading it is listed under in the model picker; null: by where it comes from.</summary>
    [JsonIgnore] public string? Group { get; set; }

    public MediaPreset Clone() => new()
    {
        Id = Id, Name = Name, Mode = Mode, Description = Description, Profile = Profile, ImageProfile = ImageProfile, Settings = new(Settings), SystemPrompt = SystemPrompt,
        PromptHelper = PromptHelper, From = From, Private = Private, Group = Group, Options = Options.Select(o => o.Clone()).ToList(),
    };
}
