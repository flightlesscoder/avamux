using System.Text.Json.Nodes;
using Avamux.Core.Ai;
using Avamux.Core.Media;
using Avamux.Plugins;

namespace Avamux.Core.Commands;

public sealed partial class CommandRegistry
{
    private void AddMediaCommands(AppServices s)
    {
        static JsonObject Preset(MediaPreset p) => new()
        {
            ["id"] = p.Id, ["name"] = p.Name, ["mode"] = p.Mode, ["profile"] = p.Profile.Length > 0 ? p.Profile : "(best for the mode)",
            ["settings"] = p.Settings.Count == 0 ? null : string.Join(", ", p.Settings.Select(x => $"{x.Key}={x.Value}")),
            ["promptHelper"] = p.PromptHelper, ["private"] = p.Private ? true : null, ["from"] = p.From ?? "you", ["description"] = p.Description,
            ["imageProfile"] = p.ImageProfile.Length > 0 ? p.ImageProfile : null,
            ["options"] = p.Options.Count == 0 ? null : new JsonArray(p.Options.Select(o => (JsonNode)new JsonObject
            {
                ["id"] = o.Id, ["name"] = o.Name, ["profile"] = o.Profile.Length > 0 ? o.Profile : null, ["imageProfile"] = o.ImageProfile.Length > 0 ? o.ImageProfile : null,
                ["memoryGb"] = o.MemoryGb, ["settings"] = o.Settings.Count == 0 ? null : string.Join(", ", o.Settings.Select(x => $"{x.Key}={x.Value}")), ["description"] = o.Description,
            }).ToArray()),
        };
        static Dictionary<string, string> Pairs(IEnumerable<string> items) =>
            items.Select(x => x.Split('=', 2)).Where(x => x.Length == 2 && x[0].Trim().Length > 0).ToDictionary(x => x[0].Trim(), x => x[1].Trim());

        Add("media modes", "The media modes: what each makes or reads, what a workload must serve for it, and its settings.", [], _ =>
            new JsonArray(MediaModes.All.Select(m => (JsonNode)new JsonObject
            {
                ["id"] = m.Id, ["name"] = m.Name, ["needs"] = m.Capability, ["settings"] = string.Join(", ", m.Settings.Select(x => x.Key)), ["description"] = m.Description,
                ["workloads"] = string.Join(", ", s.Workloads.ProfilesFor(m.Capability).Select(p => p.Name).DefaultIfEmpty(m.Id == MediaModes.Speech && s.Speech.ProblemsOf(Ai.SpeechEngine.KokoroId).Count == 0 ? "Kokoro" : "(none)")),
            }).ToArray()));
        Add("media presets", "The media presets (modes with saved settings: their own name, workload and settings), the plain modes first.",
            [O("mode", "Only those of this mode.")], a =>
                new JsonArray(s.Media.Presets.Where(p => a.Str("mode") is not { } m || p.Mode == m).Select(p => (JsonNode)Preset(p)).ToArray()));
        Add("media preset info", "What the model picker shows of a preset: the workload it runs on, tags, VRAM, hints for writing prompts.",
            [P("preset", "Its id or name.", true)], async a =>
        {
            var p = s.Media.GetPreset(a.Require("preset"));
            return ModelJson((await ModelCatalog.ForMediaModeAsync(s, p.Mode)).First(m => m.Id == p.Id));
        });
        CommandParam[] fields =
        [
            O("mode", "image, video, speech, transcription, vision, receipts or music."), O("profile", "The AI Workloads profile it runs on (kokoro for avamux's own voice); empty: the best for the mode."),
            M("setting", "A setting, key=value (size=1024x1024, steps=26, voice=af_nova …; see `media modes`); once for each."),
            O("description", "A line about it."), O("system-prompt", "Vision and receipts: what the model is told. Image: the prompt helper's instruction."),
            O("prompt-helper", "Image and video: an AI Chat provider whose model rewrites the description first (as tags); empty: none."),
            O("private", "yes: its chats are private, and its prompt helper is used only on your own machines; no: not."),
        ];
        void Apply(MediaPreset p, Args a)
        {
            if (a.Str("mode") is { } mode) p.Mode = MediaModes.Get(mode).Id;
            if (a.Str("profile") is { } profile) p.Profile = profile;
            if (a.Has("setting")) foreach (var (k, v) in Pairs(a.List("setting"))) { if (v.Length == 0) p.Settings.Remove(k); else p.Settings[k] = v; }
            if (a.Str("description") is { } d) p.Description = d;
            if (a.Str("system-prompt") is { } sp) p.SystemPrompt = sp.Length > 0 ? sp : null;
            if (a.Str("prompt-helper") is { } ph) p.PromptHelper = ph.Length > 0 ? ph : null;
            if (a.Str("private") is { Length: > 0 } pv) p.Private = pv.ToLowerInvariant() is "yes" or "on" or "true";
        }
        Add("media preset add", "Adds a media preset: a mode with its own name, workload and settings (\"Chroma Fine\": image on Chroma, 30 steps).",
            [P("name", "Its name.", true), .. fields], a =>
        {
            var p = new MediaPreset { Name = a.Require("name"), Mode = a.Str("mode") ?? MediaModes.Image };
            Apply(p, a);
            return Preset(s.Media.SavePreset(p));
        });
        Add("media preset set", "Changes a media preset (one that comes with avamux or a plugin becomes your own, changed).", [P("preset", "Its id or name.", true), O("name", "A new name."), .. fields], a =>
        {
            var p = s.Media.GetPreset(a.Require("preset")).Clone();
            if (a.Str("name") is { Length: > 0 } n) p.Name = n;
            Apply(p, a);
            return Preset(s.Media.SavePreset(p));
        });
        Add("media preset remove", "Removes a media preset of yours.", [P("preset", "Its id or name.", true)], a => { s.Media.RemovePreset(a.Require("preset")); return "removed"; });
        Add("media run", "Runs one media job and prints what it said and the files it made: a picture, a video, speech, a transcript, a description, a receipt read.",
        [
            P("preset", "A preset or mode (image, video, speech, transcription, vision, receipts).", true), Rest("prompt", "The description, the text to say, or the question."),
            M("file", "A file to give it: a picture to change or read, a recording to transcribe, a voice to copy; once for each."),
            M("setting", "A setting for this job, key=value; once for each."), O("out", "The folder for what it makes (default: ai/media in the data folder)."),
            O("option", "The preset's option: fast, balanced, quality, auto (the best that fits in memory now) … (see `media presets`); default: its default."),
        ], async a =>
        {
            var files = a.List("file").Select(f => AiService.ExpandHome(f)).Select(f =>
                File.Exists(f) ? new AiAttachment(f, Mime(f), Path.GetFileName(f)) : throw new FileNotFoundException($"There is no file {f}.")).ToList();
            var found = s.Media.GetPreset(a.Require("preset"));
            var choice = await s.Media.ResolveOptionAsync(found, a.Str("option"), found.Mode == MediaModes.Video && files.Any(f => f.IsImage));
            var preset = choice.Preset;
            var settings = new Dictionary<string, string>(preset.Settings);
            foreach (var (k, v) in Pairs(a.List("setting"))) settings[k] = v;
            if (settings.Remove("profile", out var profile) && profile.Length > 0) preset.Profile = profile;
            var outDir = a.Str("out") is { Length: > 0 } o ? AiService.ExpandHome(o) : Path.Combine(s.Paths.DataDir, "ai", "media");
            var said = new List<string>();
            var result = await s.Media.RunAsync(new MediaRequest(preset, a.Str("prompt") ?? "", files, settings, outDir), p => { if (p.TextDelta is null && p.Text.Length > 0) said.Add(p.Text); });
            return new JsonObject
            {
                ["text"] = result.Text, ["ranOn"] = result.RanOn, ["option"] = choice.Option?.Name, ["optionNote"] = choice.Note,
                ["files"] = new JsonArray(result.Files.Select(f => (JsonNode)new JsonObject { ["path"] = f.Path, ["mimeType"] = f.MimeType }).ToArray()),
            };
        });
        Add("media find", "Finds things in a picture by words with a vision model, and writes a mask of them (white where they are) for an edit.",
        [
            P("picture", "The picture.", true), Rest("words", "What to find (\"the horse\", \"his shirt\")."),
            O("out", "Where to write the mask (default: beside the picture, <name>-mask.png)."), O("finder", "The vision workload to use (an AI Workloads profile; default the best)."),
            O("shape", "box (default) or oval."), O("grow", "Pixels to grow the mask by (default 0)."),
        ], async a =>
        {
            var picture = AiService.ExpandHome(a.Require("picture"));
            if (!File.Exists(picture)) throw new FileNotFoundException($"There is no file {picture}.");
            var settings = new Dictionary<string, string>();
            if (a.Str("finder") is { Length: > 0 } f) settings["finder"] = f;
            if (a.Str("shape") is { Length: > 0 } sh) settings["find-shape"] = sh;
            var found = await s.Media.FindAsync(picture, a.Str("words") ?? "", settings, _ => { });
            var mask = int.TryParse(a.Str("grow"), out var g) && g != 0 ? found.Mask.Grow(g) : found.Mask;
            var out_ = a.Str("out") is { Length: > 0 } o ? AiService.ExpandHome(o) : Path.Combine(Path.GetDirectoryName(picture)!, Path.GetFileNameWithoutExtension(picture) + "-mask.png");
            mask.Save(out_);
            return new JsonObject
            {
                ["mask"] = out_, ["ranOn"] = found.RanOn, ["covers"] = $"{mask.Coverage * 100:0.#}%",
                ["found"] = new JsonArray(found.Boxes.Select(b => (JsonNode)new JsonObject { ["label"] = b.Label, ["box"] = $"{b.Box.Left},{b.Box.Top},{b.Box.Right},{b.Box.Bottom}" }).ToArray()),
            };
        });
        Add("media edit", "Opens a picture in avamux's picture editor (mask, instruct, repaint, remove, make larger).", [P("picture", "The picture.", true)], async a =>
        {
            var picture = AiService.ExpandHome(a.Require("picture"));
            if (!File.Exists(picture)) throw new FileNotFoundException($"There is no file {picture}.");
            if (s.Media.EditorHost is not { } host) throw new InvalidOperationException("The editor needs avamux's window: start avamux first.");
            await host(Path.GetFullPath(picture));
            return "Opened " + picture;
        });
        Add("media runners", "Other machines that run media work, and what each offers now (they are presets too: <machine>-<id>).", [F("fresh", "Ask them again now.")], async a =>
        {
            var offers = await s.Media.OffersAsync(a.Flag("fresh"));
            var list = new JsonArray(offers.Select(o => (JsonNode)new JsonObject
            {
                ["preset"] = $"{o.Runner.Id}-{o.Offer.Id}", ["machine"] = o.Runner.Name, ["name"] = o.Offer.Name, ["mode"] = o.Offer.Mode, ["ready"] = o.Offer.Ready,
                ["heavy"] = o.Offer.Heavy, ["detail"] = o.Offer.Detail,
            }).ToArray());
            foreach (var (machine, why) in s.Media.RunnerProblems) list.Add((JsonNode)new JsonObject { ["machine"] = machine, ["detail"] = "not answering: " + why });
            return list;
        });
        Add("media chat", "Opens a media chat in AI Chat: a mode or preset instead of an agent.",
            [P("preset", "A preset or mode (default image)."), Rest("message", "A first message to send."), O("title", "Title.")], async a =>
        {
            var preset = s.Media.GetPreset(a.Str("preset") ?? MediaModes.Image);
            var request = new AiChatRequest { ProviderId = MediaProvider.ProviderId, Model = preset.Id, Title = a.Str("title") ?? preset.Name, Send = a.Str("message") };
            return s.Ai.ChatHost is { } host ? await host.OpenChatAsync(request) : s.Ai.Chats.Create(request).Id;
        });
    }

    /// <summary>A file's type, by its extension, for what media jobs are given.</summary>
    internal static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif", ".bmp" => "image/bmp",
        ".wav" => "audio/wav", ".mp3" => "audio/mpeg", ".flac" => "audio/flac", ".ogg" or ".oga" or ".opus" => "audio/ogg", ".m4a" => "audio/mp4",
        ".mp4" or ".m4v" => "video/mp4", ".webm" => "video/webm", ".mkv" => "video/x-matroska", ".avi" => "video/x-msvideo", ".mov" => "video/quicktime",
        _ => "application/octet-stream",
    };
}
