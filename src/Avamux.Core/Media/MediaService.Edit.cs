using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SkiaSharp;
using Avamux.Core.Workloads;
using Avamux.Plugins;

namespace Avamux.Core.Media;

public sealed partial class MediaService
{
    // ---- editing pictures: sd-server ----

    /// <summary>Opens a picture in the editor (set by the app; nothing without a window).</summary>
    public Func<string, Task>? EditorHost { get; set; }

    /// <summary>The model family a workload runs ("flux (kontext)", "sdxl (pony)"), from its model file or its name.</summary>
    internal string? FamilyOf(WorkloadProfile profile)
    {
        if (profile.Model.Length > 0 && File.Exists(profile.Model))
            try { if (_app.Workloads.Models.Info(profile.Model) is { Family: { Length: > 0 } f } && f != "other") return f; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
        foreach (var name in new[] { Path.GetFileName(profile.Model), profile.Name })
            if (name.Length > 0 && ModelKinds.FromName(name) is { Kind: ModelKinds.Image or ModelKinds.Video, Family: { } family }) return family;
        return Ai.ModelCatalog.FamilyOf(profile.Name);
    }

    /// <summary>
    /// An edit: the picture made ready here (see <see cref="EditJob"/>), the model given it as a reference (an
    /// instruction model) or as the start with a mask (repainting, removing, making it larger), and its pictures laid
    /// back over the original.
    /// </summary>
    private async Task<MediaResult> EditAsync(WorkloadProfile profile, MediaRequest r, Mask? found, Action<MediaProgress> progress, CancellationToken ct)
    {
        var pictures = r.Files.Where(f => f.IsImage).ToList();
        if (pictures.Count == 0) throw new ArgumentException("Attach the picture to edit.");
        var url = profile.BaseUrl!.TrimEnd('/');
        var caps = await SdCapabilitiesAsync(url, ct) ?? throw new InvalidOperationException($"{profile.Name} is an older sd-server without the job API; editing needs a newer one.");
        var style = EditModels.StyleOf(profile);
        var family = FamilyOf(profile);
        var maxSide = Math.Min(caps["limits"]?["max_width"]?.GetValue<int>() ?? 2048, caps["limits"]?["max_height"]?.GetValue<int>() ?? 2048);

        var prompt = style == EditStyle.Instruct ? r.Prompt : await HelpAsync(r, progress, ct);
        progress(new MediaProgress("Getting the picture ready…"));
        using var job = await Task.Run(() => EditJob.Prepare(pictures[0].Path, [.. pictures.Skip(1).Select(p => p.Path)], prompt, r.Settings, style, family, found, maxSide), ct);

        var settings = r.Settings.Where(kv => kv.Key != "size").ToDictionary();
        var body = SdBody(caps, "img_gen", settings, job.Prompt, job.Negative);
        body["width"] = job.WorkWidth;
        body["height"] = job.WorkHeight;
        if (job.Init is { } init) body["init_image"] = Convert.ToBase64String(init);
        if (job.MaskImage is { } mask) body["mask_image"] = Convert.ToBase64String(mask);
        if (job.References.Count > 0) body["ref_images"] = new JsonArray([.. job.References.Select(x => (JsonNode)Convert.ToBase64String(x))]);
        if (job.Strength is { } strength) body["strength"] = strength;

        var started = Stopwatch.StartNew();
        var res = await SdJobAsync(profile, url, "img_gen", body, EditOperations.Label(job.Operation), progress, ct);
        progress(new MediaProgress("Putting it back together…"));
        var result = new MediaResult();
        foreach (var image in SdImages(res))
        {
            var file = NewFile(r.OutDir, "edit", "png");
            await Task.Run(() =>
            {
                using var made = ImageOps.Decode(image);
                using var done = job.Finish(made);
                ImageOps.SavePng(done, file);
            }, ct);
            result.Files.Add(Saved(file));
        }
        if (result.Files.Count == 0) throw new InvalidOperationException($"{profile.Name} sent no picture back.");
        result.Text = $"{job.Summary(profile.Name)} In {started.Elapsed.TotalSeconds:0} s."
            + (job.Prompt != r.Prompt.Trim() && job.Prompt.Length > 0 ? $"\n\nPrompt: {job.Prompt}" + (job.Negative is { } n && n != EditOperations.Get(r.Settings, "negative") ? $"\nLeft out: {n}" : "") : "")
            + (job.Note is { } note ? "\n\n" + note : "");
        return result;
    }

    // ---- finding things by words ----

    /// <summary>What a vision model found: each thing's label and box (in the picture's own pixels), and a mask of them.</summary>
    public sealed record FoundThings(IReadOnlyList<(string Label, SKRectI Box)> Boxes, Mask Mask, string RanOn);

    /// <summary>
    /// Finds things in a picture by words ("the horse") with a vision model: the setting <c>finder</c> names one (an
    /// AI Workloads profile), else the best that serves vision. The model is asked for boxes on a 0–1000 scale, over the
    /// picture laid on a square, so models that answer in pixels (Qwen2.5-VL) and in thousandths (Qwen3-VL) agree.
    /// </summary>
    public async Task<FoundThings> FindAsync(string picture, string words, IReadOnlyDictionary<string, string> settings, Action<MediaProgress> progress, CancellationToken ct = default)
    {
        if (words.Trim().Length == 0) throw new ArgumentException("Say what to find.");
        WorkloadProfile profile;
        if (S(settings, "finder") is { } named) profile = _app.Workloads.GetProfile(named);
        else
        {
            var candidates = await CandidatesAsync(new MediaPreset { Mode = MediaModes.Vision }, ct);
            profile = candidates.FirstOrDefault() ?? throw new InvalidOperationException("Nothing here can find things in pictures: that needs a vision model (an AI Workloads profile that serves vision).");
        }
        IAsyncDisposable? card = profile.Group.Length > 0 ? await TakeCardAsync($"avamux: finding {words}", progress, ct) : null;
        try
        {
            await EnsureRunningAsync(profile, progress, ct);
            progress(new MediaProgress($"Finding {words.Trim()} with {profile.Name}…"));
            using var source = ImageOps.Load(picture);
            const int Square = 1008;
            var scale = Square / (double)Math.Max(source.Width, source.Height);
            int w = Math.Max(1, (int)Math.Round(source.Width * scale)), h = Math.Max(1, (int)Math.Round(source.Height * scale));
            int ox = (Square - w) / 2, oy = (Square - h) / 2;
            byte[] sent;
            using (var square = new SKBitmap(new SKImageInfo(Square, Square, SKColorType.Rgba8888, SKAlphaType.Opaque)))
            {
                using (var canvas = new SKCanvas(square))
                {
                    canvas.Clear(new SKColor(128, 128, 128));
                    using var flat = ImageOps.Flatten(source);
                    using var sized = ImageOps.Resize(flat, w, h);
                    canvas.DrawBitmap(sized, ox, oy);
                }
                sent = ImageOps.Png(square);
            }
            var ask = $"Find every {words.Trim()} in this picture. Reply with JSON only: a list with one entry for each, " +
                "{\"label\": \"what it is\", \"bbox_2d\": [x1, y1, x2, y2]}, the box's corners on a scale of 0 to 1000 across and down the whole picture. " +
                "Reply [] if there is none.";
            var content = new JsonArray
            {
                new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = "data:image/png;base64," + Convert.ToBase64String(sent) } },
                new JsonObject { ["type"] = "text", ["text"] = ask },
            };
            // Its answer is for avamux, not for the chat: nothing of it is passed on as text.
            var text = await ChatAsync(profile, null, content, p => { if (p.TextDelta is null) progress(p); }, ct);
            var boxes = new List<(string, SKRectI)>();
            foreach (var (label, b) in ParseBoxes(text))
            {
                // From the square's 0–1000 to the picture's own pixels.
                double X(double v) => (v / 1000 * Square - ox) / scale;
                double Y(double v) => (v / 1000 * Square - oy) / scale;
                var rect = SKRectI.Intersect(new SKRectI((int)Math.Floor(X(b[0])), (int)Math.Floor(Y(b[1])), (int)Math.Ceiling(X(b[2])), (int)Math.Ceiling(Y(b[3]))),
                    new SKRectI(0, 0, source.Width, source.Height));
                if (rect.Width > 1 && rect.Height > 1) boxes.Add((label, rect));
            }
            if (boxes.Count == 0)
            {
                var said = Regex.Replace(text, @"```\w*|```", "").Trim();
                throw new InvalidOperationException(said is "[]" or "" ? $"{profile.Name} found no {words.Trim()} in the picture."
                    : $"{profile.Name} did not mark anything; it said: {(said.Length > 300 ? said[..300] + "…" : said)}");
            }
            var mask = new Mask(source.Width, source.Height);
            var oval = S(settings, "find-shape") == "oval";
            foreach (var (_, b) in boxes) mask.Fill(b, oval);
            return new FoundThings(boxes, mask, profile.Name);
        }
        finally { if (card is not null) await card.DisposeAsync(); }
    }

    /// <summary>The boxes in a vision model's answer: a JSON list of {label, bbox_2d (or box, bbox)}, in a code block or not.</summary>
    internal static List<(string Label, double[] Box)> ParseBoxes(string text)
    {
        var list = new List<(string, double[])>();
        var json = Regex.Match(text, @"\[[\s\S]*\]") is { Success: true } m ? m.Value : null;
        if (json is null) return list;
        JsonNode? node;
        try { node = JsonNode.Parse(json); } catch (JsonException) { return list; }
        IEnumerable<JsonNode?> items = node is JsonArray a && a.Count > 0 && a[0] is JsonValue ? [node] : node as JsonArray ?? [];
        foreach (var item in items)
        {
            var box = item is JsonObject o ? (o["bbox_2d"] ?? o["box_2d"] ?? o["bbox"] ?? o["box"]) as JsonArray : item as JsonArray;
            if (box is not { Count: 4 }) continue;
            double[] v;
            try { v = [.. box.Select(x => x!.GetValue<double>())]; } catch (Exception ex) when (ex is InvalidOperationException or FormatException) { continue; }
            if (v[2] < v[0]) (v[0], v[2]) = (v[2], v[0]);
            if (v[3] < v[1]) (v[1], v[3]) = (v[3], v[1]);
            list.Add(((item as JsonObject)?["label"]?.ToString() ?? "", v));
        }
        return list;
    }
}
