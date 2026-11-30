using System.Text.Json.Nodes;
using Avamux.Plugins;
using static Avamux.Plugins.Mcp.Packs.ToolKit;

namespace Avamux.Plugins.Mcp.Packs;

/// <summary>
/// avamux's media work for models: making pictures, videos and speech, transcribing recordings, reading pictures and
/// receipts. Each runs `avamux media run` on the workload that serves it (started when needed), and hands back the
/// files it made (pictures as pictures).
/// </summary>
internal static class MediaPack
{
    public static AiToolPack Create(IPluginContext context) => new()
    {
        Id = "media", Name = "Media", Category = AiToolCategories.Media,
        Description = "Make and edit pictures, make videos and speech; transcribe recordings; read pictures and receipts — on avamux's workloads.",
        Tools =
        [
            Tool(context, "generate_image", "image", "Make a picture from a description, on the image model avamux runs (started if it is not running). Returns the picture. Optionally give a picture to change (path) and a preset (\"Chroma Fine\"; see avamux media presets).",
                "Make a picture from a description", ("prompt", "string", "What the picture shows.", true), ("negative", "string", "What it should not have (optional).", false),
                ("size", "string", "Width x height, e.g. 1024x1024 (optional).", false), ("steps", "number", "Sampling steps (optional).", false),
                ("image", "string", "A picture to change (a path; optional).", false), ("preset", "string", "An image preset (optional).", false),
                ("option", "string", "The preset's option: fast, balanced, quality or auto; optional.", false)),
            Tool(context, "edit_image", "edit", "Change a picture (a path) on avamux's own models: by instruction (\"give him a red jacket\", \"make it night\"), only where a mask or found words mark (\"find\": \"the horse\"), removing things (\"remove the horse\"), or making it larger (\"expand\": 16:9, 1.5x, 256 or left,top,right,bottom). Returns the changed picture; the original is kept.",
                "Change a picture", ("image", "string", "The picture to change (a path).", true), ("instruction", "string", "What to change, or what goes in the marked area.", true),
                ("find", "string", "What to change, found by a vision model (\"the horse\"); optional.", false), ("mask", "string", "A mask picture, white where to change (a path); optional.", false),
                ("expand", "string", "Make it larger: 16:9, 1.5x, 256, or left,top,right,bottom; optional.", false),
                ("operation", "string", "auto (default), instruct, inpaint, remove, outpaint or vary.", false), ("preset", "string", "An edit preset (optional).", false),
                ("option", "string", "The preset's option: fast, balanced, quality or auto; optional.", false)),
            Tool(context, "generate_video", "video", "Make a video from a description (and from a first frame, a path), on the video model avamux runs. Slow: minutes. Give seconds for its length: avamux fits it to the model (longer than the model makes at once: clips that carry on from each other, joined). Returns the video's path.",
                null, ("prompt", "string", "The scene.", true), ("seconds", "number", "How long, in seconds (optional; the preset's length otherwise).", false),
                ("frames", "number", "How many frames (optional; seconds decides when given).", false), ("image", "string", "A first frame (a path; optional).", false),
                ("preset", "string", "A video preset (optional).", false), ("option", "string", "The preset's option: fast, balanced, quality or auto (the best that fits in memory now); optional.", false)),
            Tool(context, "speak", "speech", "Speak text into an audio file, in a voice (Kokoro's voice names, or a reference clip's path for Chatterbox and XTTS). Returns the file's path; it is not played aloud.",
                "Speak text into an audio file", ("text", "string", "What to say.", true), ("voice", "string", "A voice name or a reference clip (optional).", false),
                ("preset", "string", "A speech preset (optional).", false)),
            Tool(context, "transcribe_audio", "transcription", "Transcribe the speech in an audio or video file (a path) into text, with whisper or an audio model. timestamps=true adds when each part was said.",
                "Transcribe speech in an audio or video file", ("path", "string", "The recording.", true), ("language", "string", "A language code, or auto (default).", false),
                ("timestamps", "boolean", "Write when each part was said.", false), ("preset", "string", "A transcription preset (optional).", false)),
            Tool(context, "describe_image", "vision", "Describe a picture (a path), read the text in it, or answer a question about it, with a vision model.",
                "Describe or ask about a picture", ("path", "string", "The picture.", true), ("question", "string", "What to ask (default: describe it).", false),
                ("preset", "string", "A vision preset (optional).", false)),
            Tool(context, "read_receipt", "receipts", "Read a receipt (a picture's path): the shop, the date, every item and price, the total, also as JSON.",
                null, ("path", "string", "The receipt picture.", true)),
        ],
    };

    private static AiTool Tool(IPluginContext context, string name, string mode, string description, string? snippet, params (string Name, string Type, string Description, bool Required)[] input) => new()
    {
        Name = name, Description = description, Snippet = snippet, InputSchema = Schema(input),
        // Making things on this machine's card: ask by default, as anything that runs a workload does.
        Risk = mode is "vision" or "receipts" or "transcription" ? AiToolRisk.Read : AiToolRisk.Execute,
        Run = call => Guard(async () =>
        {
            var args = new JsonObject { ["preset"] = Str(call.Input, "preset") is { Length: > 0 } p ? p : mode };
            var prompt = Str(call.Input, "prompt") ?? Str(call.Input, "instruction") ?? Str(call.Input, "text") ?? Str(call.Input, "question") ?? "";
            if (prompt.Length > 0) args["prompt"] = prompt;
            var files = new JsonArray();
            foreach (var key in new[] { "image", "path" })
                if (Str(call.Input, key) is { Length: > 0 } f) files.Add((JsonNode)Resolve(call, f));
            if (files.Count > 0) args["file"] = files;
            var settings = new JsonArray();
            foreach (var key in new[] { "negative", "size", "steps", "frames", "voice", "language", "find", "expand", "operation" })
                if (Str(call.Input, key) is { Length: > 0 } v) settings.Add((JsonNode)$"{key}={v}");
            if (Str(call.Input, "seconds") is { Length: > 0 } seconds) settings.Add((JsonNode)$"length={seconds}");
            if (Str(call.Input, "option") is { Length: > 0 } option) args["option"] = option;
            if (Str(call.Input, "mask") is { Length: > 0 } mask) settings.Add((JsonNode)$"mask={Resolve(call, mask)}");
            if (call.Input["timestamps"] is not null) settings.Add((JsonNode)$"timestamps={(Bool(call.Input, "timestamps") ? "yes" : "no")}");
            if (settings.Count > 0) args["setting"] = settings;
            args["out"] = Path.Combine(call.StateDirectory ?? Path.GetTempPath(), "media");
            JsonNode? result;
            try { result = await context.CommandAsync("media run", args).WaitAsync(call.Cancel); }
            catch (OperationCanceledException) when (call.Cancel.IsCancellationRequested) { throw; }
            catch (Exception ex) { return AiToolResult.Error(ex.Message); }
            var made = (result?["files"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(f => new AiAttachment(f["path"]!.ToString(), f["mimeType"]?.ToString() ?? "application/octet-stream", Path.GetFileName(f["path"]!.ToString()))).ToList();
            var text = result?["text"]?.ToString() ?? "";
            var lines = made.Select(f => $"[{f.MimeType}: {f.Path}]");
            return new AiToolResult
            {
                Text = string.Join('\n', new[] { text }.Concat(lines).Where(l => l.Length > 0)) is { Length: > 0 } all ? all : "Done.",
                Files = made.Where(f => f.IsImage).ToList(),
            };
        }),
    };
}
