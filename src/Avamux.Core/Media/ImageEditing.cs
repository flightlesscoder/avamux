using System.Globalization;
using System.Text.RegularExpressions;
using Avamux.Core.Workloads;
using SkiaSharp;

namespace Avamux.Core.Media;

/// <summary>How a model can change a picture.</summary>
public enum EditStyle
{
    /// <summary>An ordinary picture model: it repaints marked areas (and redraws a whole picture loosely), from a description.</summary>
    Plain,
    /// <summary>Made for filling marked areas (FLUX Fill, SDXL inpainting): the best at repainting and making pictures larger.</summary>
    Inpaint,
    /// <summary>Follows instructions about a picture it is shown ("make it night"): FLUX Kontext, Qwen-Image-Edit, FLUX.2.</summary>
    Instruct,
    /// <summary>An older UNet edit model (InstructPix2Pix, CosXL Edit): instructions, the picture as its starting point.</summary>
    UnetEdit,
}

/// <summary>What a workload's model can do to a picture, from its files and arguments.</summary>
public static class EditModels
{
    private static string Text(WorkloadProfile p) =>
        string.Join(' ', p.Name, Path.GetFileName(p.Model), p.Command, string.Join(' ', p.Args), string.Join(' ', p.StartArgs), p.Notes).ToLowerInvariant();

    private static readonly string[] InstructWords =
    [
        "kontext", "qwen-image-edit", "qwen_image_edit", "qwenimageedit", "image-edit", "image_edit", "flux2", "flux.2", "flux-2", "flux_2", "klein",
        "flux3", "flux.3", "flux-3", "flux_3", "qwen-image-2.1", "qwen_image_2.1", "qwen-image 2.1", "qwen image 2.1",
        "longcat", "boogu", "mage-flow-edit", "mage_flow_edit", "step1x-edit", "omnigen", "hidream-e1", "hidream_e1", "krea2edit", "krea2-edit", "bagel",
    ];

    public static EditStyle StyleOf(WorkloadProfile p) => StyleOf(Text(p));

    public static EditStyle StyleOf(string text)
    {
        var t = text.ToLowerInvariant();
        if (t.Contains("pix2pix") || t.Contains("cosxl_edit") || t.Contains("cosxl-edit")) return EditStyle.UnetEdit;
        if (t.Contains("inpaint") || Regex.IsMatch(t, @"(^|[-_.\s/])fill([-_.\s]|$)")) return EditStyle.Inpaint;
        if (InstructWords.Any(t.Contains)) return EditStyle.Instruct;
        return EditStyle.Plain;
    }

    public static string Label(EditStyle style) => style switch
    {
        EditStyle.Instruct or EditStyle.UnetEdit => "Edits by instruction",
        EditStyle.Inpaint => "Inpainting model",
        _ => "Repaints marked areas",
    };

    public static string Tip(EditStyle style) => style switch
    {
        EditStyle.Instruct => "It is shown the picture and does what you say (“make it night”, “remove the horse”), keeping the rest. A mask keeps it to one area.",
        EditStyle.UnetEdit => "An older instruction model: it follows short instructions, starting from the picture.",
        EditStyle.Inpaint => "Made for filling marked areas: the best at repainting part of a picture and at making it larger. Describe what goes there.",
        _ => "It repaints the area you mark from a description of what goes there, and can make a picture larger. Without a mask it redraws the whole picture loosely.",
    };

    /// <summary>The picture size a family was trained at (pixels).</summary>
    public static int NativeArea(string? family) => family switch
    {
        "sd1" => 512 * 512,
        "sd2" => 768 * 768,
        _ => 1024 * 1024,
    };

    /// <summary>
    /// The best of <paramref name="profiles"/> for an edit, keeping their order within each kind: instruction models
    /// for an instruction, inpainting models for marked areas and for making a picture larger.
    /// </summary>
    public static List<WorkloadProfile> Order(IEnumerable<WorkloadProfile> profiles, string intent) =>
        [.. profiles.Select((p, i) => (p, i)).OrderBy(x => Rank(StyleOf(x.p), intent)).ThenBy(x => x.i).Select(x => x.p)];

    private static int Rank(EditStyle style, string intent) => intent switch
    {
        EditOperations.Instruct or EditOperations.Auto => style switch { EditStyle.Instruct => 0, EditStyle.UnetEdit => 1, EditStyle.Inpaint => 3, _ => 2 },
        EditOperations.Vary => style == EditStyle.Plain ? 0 : 1,
        EditOperations.Outpaint => style switch { EditStyle.Inpaint => 0, EditStyle.Plain => 1, _ => 2 },
        _ => style switch { EditStyle.Inpaint => 0, EditStyle.Instruct => 1, EditStyle.Plain => 2, _ => 3 },
    };
}

/// <summary>What an edit does (the setting <c>operation</c>).</summary>
public static class EditOperations
{
    public const string Auto = "auto", Instruct = "instruct", Inpaint = "inpaint", Remove = "remove", Outpaint = "outpaint", Vary = "vary";
    public static readonly string[] All = [Auto, Instruct, Inpaint, Remove, Outpaint, Vary];

    public static string Label(string op) => op switch
    {
        Instruct => "Edit by instruction", Inpaint => "Repaint the marked area", Remove => "Remove what is marked", Outpaint => "Make it larger",
        Vary => "Redraw it loosely", _ => "Auto",
    };

    private static readonly Regex RemoveWords = new(@"^\s*(please\s+)?(remove|erase|delete|get rid of|take out|take away|clear away|clean up)\b", RegexOptions.IgnoreCase);

    public static bool SaysRemove(string prompt) => RemoveWords.IsMatch(prompt);

    /// <summary>What is to go ("remove the horse from the field" → "horse").</summary>
    public static string WhatGoes(string prompt)
    {
        var rest = RemoveWords.Replace(prompt, "").Trim();
        rest = Regex.Replace(rest, @"\s+(from|in|out of|off)\s+(the|this|that|my)\s+(picture|photo|image|shot|background).*$", "", RegexOptions.IgnoreCase);
        rest = Regex.Replace(rest, @"^(the|this|that|a|an|all the|all)\s+", "", RegexOptions.IgnoreCase);
        return rest.Trim(' ', '.', '!');
    }

    /// <summary>What a request asks for before the model is known: making it larger, a marked area, or an instruction.</summary>
    public static string Intent(IReadOnlyDictionary<string, string> s, string prompt, bool marked)
    {
        var op = Get(s, "operation")?.ToLowerInvariant() ?? Auto;
        if (op != Auto) return All.Contains(op) ? op : throw new ArgumentException($"'{op}' is not an edit operation ({string.Join(", ", All)}).");
        if (Get(s, "expand") is not null) return Outpaint;
        if (marked || Get(s, "mask") is not null || Get(s, "find") is not null) return SaysRemove(prompt) ? Remove : Inpaint;
        return Instruct;
    }

    internal static string? Get(IReadOnlyDictionary<string, string> s, string key) => s.TryGetValue(key, out var v) && v.Trim().Length > 0 ? v.Trim() : null;
}

/// <summary>
/// One edit made ready for a model and finished after it: the picture loaded upright, its canvas made larger, the mask
/// grown and softened, the area worked on cropped and scaled to the model's own size, and afterwards the results
/// scaled back and laid over the original through the soft mask, so what is outside it stays exactly as it was.
/// </summary>
public sealed partial class EditJob : IDisposable
{
    public required string Operation { get; init; }
    public required EditStyle Style { get; init; }
    /// <summary>The picture with its new margins.</summary>
    public required SKBitmap Canvas { get; init; }
    /// <summary>The source's own size, before any margins.</summary>
    public required (int Width, int Height) SourceSize { get; init; }
    /// <summary>What changes (canvas-sized), grown; null when the whole picture is the model's.</summary>
    public Mask? Marked { get; init; }
    /// <summary>The mask softened, to lay the results over the canvas with.</summary>
    public Mask? Soft { get; init; }
    /// <summary>The part of the canvas the model works on.</summary>
    public required SKRectI Region { get; init; }
    public required int WorkWidth { get; init; }
    public required int WorkHeight { get; init; }
    public byte[]? Init { get; init; }
    public byte[]? MaskImage { get; init; }
    public List<byte[]> References { get; } = [];
    public required string Prompt { get; init; }
    public string? Negative { get; init; }
    public double? Strength { get; init; }
    /// <summary>Said with the result: what was done instead of what was asked, and why.</summary>
    public string? Note { get; init; }
    public (int Left, int Top, int Right, int Bottom) Margins { get; init; }

    public bool Masked => Marked is not null;

    /// <param name="found">A mask found by words (the setting "find"), source-sized.</param>
    public static EditJob Prepare(string source, IReadOnlyList<string> references, string prompt, IReadOnlyDictionary<string, string> s, EditStyle style, string? family,
        Mask? found = null, int maxSide = 2048)
    {
        using var loaded = ImageOps.Load(source);
        var transparent = Mask.FromTransparency(loaded);
        using var flat = ImageOps.Flatten(loaded);
        int sw = flat.Width, sh = flat.Height;

        Mask? mask = null;
        if (EditOperations.Get(s, "mask") is { } maskPath)
        {
            var path = Ai.AiService.ExpandHome(maskPath);
            if (!File.Exists(path)) throw new ArgumentException($"The mask {maskPath} is not there.");
            mask = Mask.Load(path, sw, sh).Threshold();
        }
        if (found is not null) mask = mask is null ? found.Resize(sw, sh).Threshold() : mask.Union(found);
        if (mask is null && transparent is not null) mask = transparent;
        if (mask is { IsEmpty: true }) mask = null;

        var intent = EditOperations.Intent(s, prompt, mask is not null);
        var margins = intent == EditOperations.Outpaint ? Expansion(EditOperations.Get(s, "expand"), sw, sh) : (0, 0, 0, 0);
        if (intent == EditOperations.Outpaint && margins == (0, 0, 0, 0)) throw new ArgumentException("Say how much larger to make it (expand: 256, or left,top,right,bottom, or a shape such as 16:9).");
        if (intent is EditOperations.Inpaint or EditOperations.Remove && mask is null)
            throw new ArgumentException("Mark what to change first: paint a mask, give one (mask), or say what to find (find).");

        // The operation the model can do: an instruction to a model that cannot follow one redraws the picture instead.
        var op = intent;
        string? note = null;
        if (op == EditOperations.Instruct && style is EditStyle.Plain or EditStyle.Inpaint)
        {
            op = EditOperations.Vary;
            note = "This model cannot follow instructions, so it redrew the picture from your words (Change sets how much). For edits by instruction, use an edit model (FLUX Kontext, Qwen-Image-Edit, FLUX.2), or mark the area to change.";
        }

        var grow = Int(s, "grow") ?? 8;
        var feather = Int(s, "feather") ?? Math.Max(4, Math.Min(32, (int)(Math.Max(sw, sh) / 64.0)));
        var (l, t, r, b) = margins;
        // Making it larger, as each instruction model does it best: Qwen-Image-Edit is shown plain grey borders and told to
        // fill them; others (FLUX.2, Kontext) repaint the blurred margins under a mask on their noise.
        var plainBorders = op == EditOperations.Outpaint && style == EditStyle.Instruct && family?.StartsWith("qwen-image", StringComparison.Ordinal) == true;
        var noiseMask = style != EditStyle.Instruct || op == EditOperations.Outpaint && !plainBorders;
        var canvas = l + t + r + b > 0 ? ImageOps.Pad(flat, l, t, r, b, plainBorders ? new SKColor(128, 128, 128) : null) : flat.Copy();
        Mask? marked = null;
        if (op is EditOperations.Inpaint or EditOperations.Remove or EditOperations.Outpaint || op == EditOperations.Instruct && mask is not null)
        {
            var m = mask?.Pad(l, t, r, b).Grow(grow);
            if (op == EditOperations.Outpaint)
            {
                // The new margins, and a little of the picture's edge so the join is painted over too.
                var margin = new Mask(canvas.Width, canvas.Height);
                for (var i = 0; i < margin.Data.Length; i++) margin.Data[i] = 255;
                var keep = new SKRectI(l, t, l + sw, t + sh);
                for (var y = keep.Top; y < keep.Bottom; y++) Array.Clear(margin.Data, y * canvas.Width + keep.Left, keep.Width);
                margin = margin.Grow(Math.Max(grow, 16));
                m = m is null ? margin : m.Union(margin);
            }
            marked = m;
        }
        var soft = marked?.Feather(feather);
        // Kept exactly where the mask is empty: the soft mask goes no further out than the grown one plus the feather.

        // The area to work on: the marked part with room around it, when that is a small part of the picture.
        var region = new SKRectI(0, 0, canvas.Width, canvas.Height);
        var focus = EditOperations.Get(s, "focus")?.ToLowerInvariant() ?? "auto";
        if (marked?.Bounds() is { } bounds && focus != "whole" && op != EditOperations.Outpaint)
        {
            var pad = Int(s, "padding") ?? Math.Max(48, (int)(Math.Max(bounds.Width, bounds.Height) * 0.35));
            var around = SKRectI.Intersect(new SKRectI(bounds.Left - pad, bounds.Top - pad, bounds.Right + pad, bounds.Bottom + pad), region);
            if (focus == "masked" || (double)around.Width * around.Height < 0.6 * canvas.Width * canvas.Height) region = around;
        }

        var (ww, wh) = EditOperations.Get(s, "work-size") is { } ws && ws.Split('x', '×') is [var a, var c] && int.TryParse(a, out var wi) && int.TryParse(c, out var hi)
            ? (wi / 64 * 64, hi / 64 * 64)
            : ImageOps.Fit(region.Width, region.Height, EditModels.NativeArea(family), 64, maxSide);

        using var area = ImageOps.Crop(canvas, region);
        using var scaled = ImageOps.Resize(area, ww, wh);
        var png = ImageOps.Png(scaled);
        byte[]? maskPng = null;
        if (marked is not null) maskPng = marked.Crop(region).Resize(ww, wh).Threshold().ToPng();

        var negative = EditOperations.Get(s, "negative");
        var text = prompt.Trim();
        if (op == EditOperations.Remove && style != EditStyle.Instruct)
        {
            // A model that paints from a description is told what goes there instead, and what not to paint again.
            var gone = EditOperations.WhatGoes(text);
            text = EditOperations.Get(s, "fill") ?? "empty background, nothing there, seamless continuation of the surroundings";
            if (gone.Length > 0) negative = negative is null ? gone : $"{gone}, {negative}";
        }
        else if (op == EditOperations.Remove && style == EditStyle.Instruct && !EditOperations.SaysRemove(text))
            text = text.Length > 0 ? "Remove " + text : "Remove what is in the marked area, and fill it in to match its surroundings.";
        else if (op == EditOperations.Outpaint && plainBorders)
            text = "Replace the plain grey borders by extending the scene beyond its edges, matching its light, perspective and style" + (text.Length > 0 ? ": " + text : ".");
        else if (op == EditOperations.Outpaint && style == EditStyle.Instruct)
            text = "Fill in the blurred margins so the picture continues naturally beyond its edges" + (text.Length > 0 ? ": " + text : ".");
        else if (op == EditOperations.Inpaint && style == EditStyle.Instruct && !Instruction().IsMatch(text))
            text = "Add " + text; // "a red barn" said to an instruction model

        double? strength = op switch
        {
            EditOperations.Vary => Dbl(s, "strength") ?? 0.6,
            _ when style == EditStyle.Instruct => noiseMask ? Dbl(s, "strength") ?? 1.0 : null,
            _ when style == EditStyle.Inpaint => 1.0,
            EditOperations.Remove or EditOperations.Outpaint => Dbl(s, "strength") ?? 1.0,
            EditOperations.Inpaint => Dbl(s, "strength") ?? 0.92,
            _ => null,
        };

        var job = new EditJob
        {
            Operation = op, Style = style, Canvas = canvas, SourceSize = (sw, sh), Marked = marked, Soft = soft, Region = region, WorkWidth = ww, WorkHeight = wh,
            // An instruction model is shown the area as a reference and edits it whole (a mask on its noise it does not
            // follow): the soft mask then keeps the change to what is marked.
            Init = noiseMask ? png : null,
            MaskImage = noiseMask ? maskPng : null, Prompt = text, Negative = negative, Strength = strength, Note = note, Margins = margins,
        };
        // Shown as a reference only when it edits by it; under a mask on its noise a reference would be copied (blurred margins and all).
        if (style == EditStyle.Instruct && !noiseMask)
        {
            job.References.Add(png);
            foreach (var extra in references)
            {
                using var pic = ImageOps.Load(extra);
                using var f = ImageOps.Flatten(pic);
                var (rw, rh) = ImageOps.Fit(f.Width, f.Height, EditModels.NativeArea(family), 64, maxSide);
                using var rs = ImageOps.Resize(f, rw, rh);
                job.References.Add(ImageOps.Png(rs));
            }
        }
        return job;
    }

    /// <summary>A model's picture made into the finished one.</summary>
    public SKBitmap Finish(SKBitmap result)
    {
        if (Soft is not null) return ImageOps.Composite(Canvas, result, Region, Soft);
        // The whole picture was the model's: back at the picture's size when it was smaller than what the model made.
        var (w, h) = (long)Canvas.Width * Canvas.Height <= (long)result.Width * result.Height ? (Canvas.Width, Canvas.Height) : (result.Width, result.Height);
        return ImageOps.Resize(result, w, h);
    }

    /// <summary>What was done, for the reply.</summary>
    public string Summary(string model)
    {
        var size = $"{Canvas.Width}×{Canvas.Height}";
        var work = $"{WorkWidth}×{WorkHeight}";
        var part = Marked is not null && Region.Width * (long)Region.Height < (long)Canvas.Width * Canvas.Height ? $", worked on at {work}" : $" at {work}";
        return Operation switch
        {
            EditOperations.Instruct when Marked is null => $"Edited by instruction with {model}{part}.",
            EditOperations.Instruct => $"Edited the marked area ({Math.Round(Marked!.Coverage * 100)}% of the picture) by instruction with {model}{part}.",
            EditOperations.Inpaint => $"Repainted the marked area ({Math.Round(Marked!.Coverage * 100)}% of the picture) with {model}{part}.",
            EditOperations.Remove => $"Removed the marked area ({Math.Round(Marked!.Coverage * 100)}% of the picture) with {model}{part}.",
            EditOperations.Outpaint => $"Made it larger with {model}: {Margins.Left}, {Margins.Top}, {Margins.Right}, {Margins.Bottom} px added left, top, right, bottom ({SourceSize.Width}×{SourceSize.Height} → {size}).",
            _ => $"Redrew it with {model} (change {Strength?.ToString("0.##", CultureInfo.InvariantCulture)}){part}.",
        };
    }

    /// <summary>
    /// How much larger: "256" all round, "left,top,right,bottom", a shape ("16:9", grown out from the middle to it), or a
    /// factor ("1.5x").
    /// </summary>
    public static (int Left, int Top, int Right, int Bottom) Expansion(string? text, int width, int height)
    {
        if (text is null) return (0, 0, 0, 0);
        var t = text.Replace(" ", "").ToLowerInvariant();
        if (Regex.Match(t, @"^(\d+(?:\.\d+)?):(\d+(?:\.\d+)?)$") is { Success: true } ratio)
        {
            var want = double.Parse(ratio.Groups[1].Value, CultureInfo.InvariantCulture) / double.Parse(ratio.Groups[2].Value, CultureInfo.InvariantCulture);
            var now = width / (double)height;
            if (Math.Abs(want - now) < 0.01) throw new ArgumentException($"The picture is already {text}.");
            if (want > now) { var extra = (int)Math.Round(height * want) - width; return (extra / 2, 0, extra - extra / 2, 0); }
            var more = (int)Math.Round(width / want) - height;
            return (0, more / 2, 0, more - more / 2);
        }
        if (Regex.Match(t, @"^(\d+(?:\.\d+)?)x$") is { Success: true } factor)
        {
            var f = double.Parse(factor.Groups[1].Value, CultureInfo.InvariantCulture);
            if (f <= 1) throw new ArgumentException("A factor to make it larger is more than 1 (1.5x).");
            int ew = (int)Math.Round(width * (f - 1)), eh = (int)Math.Round(height * (f - 1));
            return (ew / 2, eh / 2, ew - ew / 2, eh - eh / 2);
        }
        var parts = t.Split(',');
        if (parts.Length == 1 && int.TryParse(parts[0], out var all)) return (all, all, all, all);
        if (parts.Length == 4 && parts.All(p => int.TryParse(p, out _))) return (int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3]));
        throw new ArgumentException($"'{text}' is not how much larger: write 256, left,top,right,bottom (0,0,512,0), a shape (16:9) or a factor (1.5x).");
    }

    [GeneratedRegex(@"^\s*(please\s+)?(add|make|change|put|place|replace|remove|turn|give|let|have|set|swap|move|paint|draw|fill|show|dress|wear|use|keep|transform|convert|restyle)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Instruction();

    private static int? Int(IReadOnlyDictionary<string, string> s, string key) => EditOperations.Get(s, key) is { } v && int.TryParse(v, out var i) ? i : null;
    private static double? Dbl(IReadOnlyDictionary<string, string> s, string key) =>
        EditOperations.Get(s, key) is { } v && double.TryParse(v, CultureInfo.InvariantCulture, out var d) ? d : null;

    public void Dispose() => Canvas.Dispose();
}
