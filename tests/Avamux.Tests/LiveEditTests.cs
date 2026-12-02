using Avamux.Core;
using Avamux.Core.Media;
using Avamux.Core.Workloads;
using Avamux.Plugins;
using Avamux.TestSupport;
using SkiaSharp;

namespace Avamux.Tests;

/// <summary>
/// Edits on a real sd-server with an instruction model (FLUX.2 klein, Kontext, Qwen-Image-Edit), when
/// AVAMUX_LIVE_EDIT is its address (http://127.0.0.1:8095). What it makes is left in AVAMUX_LIVE_EDIT_OUT (or the
/// temp folder) to look at.
/// </summary>
public sealed class LiveEditFactAttribute : FactAttribute
{
    public static string? Url => Environment.GetEnvironmentVariable("AVAMUX_LIVE_EDIT") is { Length: > 0 } u ? u : null;
    public LiveEditFactAttribute() { if (Url is null) Skip = "Set AVAMUX_LIVE_EDIT to a running sd-server with an edit model to run it."; Timeout = 1_200_000; }
}

public sealed class LiveFindFactAttribute : FactAttribute
{
    public LiveFindFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AVAMUX_LIVE_FIND") is not { Length: > 0 } || Environment.GetEnvironmentVariable("AVAMUX_LIVE_FIND_PICTURE") is not { Length: > 0 })
            Skip = "Set AVAMUX_LIVE_FIND to a vision model's address and AVAMUX_LIVE_FIND_PICTURE to a picture to run it.";
        Timeout = 1_200_000;
    }
}

public class LiveEditTests
{
    [LiveEditFact]
    public async Task A_picture_is_made_then_edited_by_instruction_in_an_area_and_made_larger()
    {
        var outDir = Environment.GetEnvironmentVariable("AVAMUX_LIVE_EDIT_OUT") is { Length: > 0 } o ? o : Path.Combine(Path.GetTempPath(), "avamux-live-edit");
        Directory.CreateDirectory(outDir);
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        // The model the server runs, as its profile says (how a model edits is known from its file).
        using var http = new HttpClient();
        var caps = System.Text.Json.Nodes.JsonNode.Parse(await http.GetStringAsync(LiveEditFactAttribute.Url!.TrimEnd('/') + "/sdcpp/v1/capabilities"))!;
        var model = caps["model"]?["path"]?.ToString() ?? "";
        app.Workloads.PutProfile(new WorkloadProfile
        {
            Id = "edit", Name = Path.GetFileNameWithoutExtension(model), Kind = WorkloadProfile.CommandKind, Command = "sleep infinity", Url = LiveEditFactAttribute.Url!,
            Model = model, Capabilities = ["image"], Group = "",
        });
        Console.WriteLine($"{model}: {EditModels.StyleOf(app.Workloads.GetProfile("edit"))}");
        async Task<string> Run(string mode, string prompt, string? picture, params (string, string)[] settings)
        {
            var s = settings.ToDictionary(x => x.Item1, x => x.Item2);
            s.TryAdd("seed", "42");
            // A preset's settings for the edits (AVAMUX_LIVE_EDIT_SETTINGS: "loras=x:1;steps=8;cfg=1").
            if (mode == MediaModes.Edit && Environment.GetEnvironmentVariable("AVAMUX_LIVE_EDIT_SETTINGS") is { Length: > 0 } more)
                foreach (var kv in more.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split('=', 2)).Where(x => x.Length == 2)) s.TryAdd(kv[0].Trim(), kv[1].Trim());
            var files = picture is null ? new List<AiAttachment>() : [new AiAttachment(picture, "image/png", Path.GetFileName(picture))];
            var r = await app.Media.RunAsync(new MediaRequest(app.Media.GetPreset(mode), prompt, files, s, outDir), p => Console.WriteLine(p.Text));
            Console.WriteLine(r.Text);
            return Assert.Single(r.Files).Path;
        }

        // A picture to start from (AVAMUX_LIVE_EDIT_PICTURE, 1024×768), else one made by the model.
        var start = Environment.GetEnvironmentVariable("AVAMUX_LIVE_EDIT_PICTURE") is { Length: > 0 } given ? given
            : await Run(MediaModes.Image, "a photo of a brown horse standing in a green meadow, a wooden fence and hills behind it, daylight", null, ("size", "1024x768"));
        // AVAMUX_LIVE_EDIT_AREAS_ONLY: only the edits of a marked area and of making it larger.
        var areasOnly = Environment.GetEnvironmentVariable("AVAMUX_LIVE_EDIT_AREAS_ONLY") is { Length: > 0 };
        var night = areasOnly ? start : await Run(MediaModes.Edit, "make it night, with a full moon in the sky", start);
        var gone = areasOnly ? start : await Run(MediaModes.Edit, "remove the horse", start);
        // The left third marked: a red barn painted there, the rest kept exactly.
        var mask = new Mask(1024, 768);
        mask.Fill(new SKRectI(0, 200, 340, 768));
        var maskFile = Path.Combine(outDir, "left-mask.png");
        mask.Save(maskFile);
        var barn = await Run(MediaModes.Edit, "a red barn", start, ("mask", maskFile));
        var wide = await Run(MediaModes.Edit, "", start, ("expand", "16:9"));

        using var a = ImageOps.Load(start);
        using var b = ImageOps.Load(barn);
        Assert.Equal(a.GetPixel(900, 100), b.GetPixel(900, 100)); // outside the mask, untouched
        using var w = ImageOps.Load(wide);
        Assert.Equal((1365, 768), (w.Width, w.Height));
        foreach (var f in new[] { start, night, gone, barn, wide }) Console.WriteLine(f);
    }

    /// <summary>Finding by words with a real vision model, when AVAMUX_LIVE_FIND is its address and AVAMUX_LIVE_FIND_PICTURE a picture.</summary>
    [LiveFindFact]
    public async Task A_vision_model_marks_what_it_is_asked_to_find()
    {
        var url = Environment.GetEnvironmentVariable("AVAMUX_LIVE_FIND")!;
        var picture = Environment.GetEnvironmentVariable("AVAMUX_LIVE_FIND_PICTURE")!;
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Workloads.PutProfile(new WorkloadProfile { Id = "eyes", Name = "vision", Kind = WorkloadProfile.CommandKind, Command = "sleep infinity", Url = url, Capabilities = ["chat", "vision"], Group = "" });
        var words = Environment.GetEnvironmentVariable("AVAMUX_LIVE_FIND_WORDS") ?? "the horse";
        var found = await app.Media.FindAsync(picture, words, new Dictionary<string, string>(), p => Console.WriteLine(p.Text));
        foreach (var (label, b) in found.Boxes) Console.WriteLine($"{label}: {b.Left},{b.Top} – {b.Right},{b.Bottom}");
        var mask = Path.Combine(Path.GetDirectoryName(picture)!, "found-mask.png");
        found.Mask.Save(mask);
        Console.WriteLine(mask);
        Assert.NotEmpty(found.Boxes);
    }
}
