using System.Text.Json.Nodes;
using Avamux.Core;
using Avamux.Core.Media;
using Avamux.Core.Workloads;
using Avamux.Plugins;
using Avamux.TestSupport;
using SkiaSharp;

namespace Avamux.Tests;

/// <summary>Editing pictures: masks, how each kind of edit is made ready for a model, and edits against a stand-in sd-server.</summary>
public class ImageEditingTests
{
    private static string Picture(string dir, int w, int h, SKColor color, string name = "photo.png")
    {
        using var b = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using (var c = new SKCanvas(b)) c.Clear(color);
        var path = Path.Combine(dir, name);
        ImageOps.SavePng(b, path);
        return path;
    }

    private static string MaskFile(string dir, int w, int h, SKRectI box)
    {
        var m = new Mask(w, h);
        m.Fill(box);
        var path = Path.Combine(dir, "mask.png");
        m.Save(path);
        return path;
    }

    private static Dictionary<string, string> Settings(params (string, string)[] kv) => kv.ToDictionary(x => x.Item1, x => x.Item2);

    [Fact]
    public void Masks_grow_soften_and_say_where_they_are()
    {
        var m = new Mask(100, 80);
        m.Fill(new SKRectI(40, 30, 50, 40));
        Assert.Equal(new SKRectI(40, 30, 50, 40), m.Bounds());
        var grown = m.Grow(5);
        Assert.Equal(new SKRectI(35, 25, 55, 45), grown.Bounds());
        Assert.Equal(0, grown[33, 23]); // the corners are rounded off
        Assert.Equal(new SKRectI(42, 32, 48, 38), m.Grow(-2).Bounds());
        var soft = m.Feather(9);
        Assert.InRange(soft[45, 35], 150, 255);
        Assert.InRange(soft[40, 35], 40, 150); // the edge is about half way
        Assert.Equal(0, soft[10, 10]);
        Assert.Equal((128, 96), (m.Resize(128, 96).Width, m.Resize(128, 96).Height));
        Assert.True(new Mask(4, 4).IsEmpty);
        Assert.Equal(new SKRectI(50, 30, 60, 40), m.Pad(10, 0, 0, 0).Bounds());
        Assert.Equal(new SKRectI(0, 0, 10, 10), m.Crop(new SKRectI(40, 30, 60, 50)).Bounds());
    }

    [Fact]
    public void How_much_larger_and_the_size_to_work_at()
    {
        Assert.Equal((256, 256, 256, 256), EditJob.Expansion("256", 1000, 1000));
        Assert.Equal((0, 0, 512, 0), EditJob.Expansion("0,0,512,0", 1000, 1000));
        Assert.Equal((389, 0, 389, 0), EditJob.Expansion("16:9", 1000, 1000)); // 1000 tall at 16:9 is 1778 wide
        Assert.Equal((0, 150, 0, 150), EditJob.Expansion("1:1.3", 1000, 1000));
        Assert.Equal((250, 100, 250, 100), EditJob.Expansion("1.5x", 1000, 400));
        Assert.Throws<ArgumentException>(() => EditJob.Expansion("bigger", 10, 10));
        Assert.Equal((1024, 1024), ImageOps.Fit(3000, 3000, 1024 * 1024));
        Assert.Equal((1280, 832), ImageOps.Fit(1920, 1280, 1024 * 1024));
        Assert.Equal((512, 512), ImageOps.Fit(100, 100, 512 * 512));
        Assert.All(new[] { ImageOps.Fit(777, 333, 1024 * 1024) }, s => Assert.True(s.Width % 64 == 0 && s.Height % 64 == 0));
    }

    [Fact]
    public void A_model_says_how_it_edits()
    {
        Assert.Equal(EditStyle.Instruct, EditModels.StyleOf("flux1-kontext-dev-Q4_K_S.gguf"));
        Assert.Equal(EditStyle.Instruct, EditModels.StyleOf("Qwen-Image-Edit-2511-Q4_K_M.gguf"));
        Assert.Equal(EditStyle.Instruct, EditModels.StyleOf("flux-2-klein-4b-Q8_0.gguf"));
        Assert.Equal(EditStyle.Inpaint, EditModels.StyleOf("flux1-fill-dev.gguf"));
        Assert.Equal(EditStyle.Inpaint, EditModels.StyleOf("sdxl-inpainting-0.1.safetensors"));
        Assert.Equal(EditStyle.UnetEdit, EditModels.StyleOf("instruct-pix2pix-00-22000.safetensors"));
        Assert.Equal(EditStyle.Plain, EditModels.StyleOf("ponyDiffusionV6XL.safetensors"));
        Assert.Equal(EditStyle.Plain, EditModels.StyleOf("waterfall-scene.safetensors")); // "fill" only as a word of its own
        Assert.Equal("flux (kontext)", ModelKinds.FromName("flux1-kontext-dev-Q4_K_S.gguf").Family);
        Assert.Equal("flux2", ModelKinds.FromName("flux-2-klein-4b-Q8_0.gguf").Family);
        Assert.Equal("qwen-image (edit)", ModelKinds.FromName("Qwen-Image-Edit-2511-Q4_K_M.gguf").Family);
        Assert.Equal("flux (fill)", ModelKinds.FromName("flux1-fill-dev-Q8_0.gguf").Family);

        var kontext = new WorkloadProfile { Name = "Kontext" };
        var pony = new WorkloadProfile { Name = "Pony" };
        var fill = new WorkloadProfile { Name = "FLUX Fill" };
        Assert.Equal(["Kontext", "Pony", "FLUX Fill"], EditModels.Order([pony, fill, kontext], EditOperations.Instruct).Select(p => p.Name));
        Assert.Equal(["FLUX Fill", "Kontext", "Pony"], EditModels.Order([pony, kontext, fill], EditOperations.Inpaint).Select(p => p.Name));
        Assert.Equal(["FLUX Fill", "Pony", "Kontext"], EditModels.Order([kontext, pony, fill], EditOperations.Outpaint).Select(p => p.Name));
    }

    [Fact]
    public void Each_kind_of_edit_is_made_ready_as_the_model_wants_it()
    {
        using var box = new Sandbox();
        var photo = Picture(box.Root, 1600, 1200, SKColors.SteelBlue);
        var mask = MaskFile(box.Root, 1600, 1200, new SKRectI(700, 500, 900, 700));

        // A plain model, an area marked: the area and room around it, at the model's own size, the mask with it.
        using (var job = EditJob.Prepare(photo, [], "a red jacket", Settings(("mask", mask)), EditStyle.Plain, "sdxl (pony)"))
        {
            Assert.Equal(EditOperations.Inpaint, job.Operation);
            Assert.True(job.Region.Width < 600 && job.Region.Contains(new SKRectI(692, 492, 908, 708)));
            Assert.Equal((1024, 1024), (job.WorkWidth, job.WorkHeight));
            Assert.NotNull(job.Init);
            Assert.NotNull(job.MaskImage);
            Assert.Empty(job.References);
            Assert.Equal(0.92, job.Strength);
            Assert.Equal("a red jacket", job.Prompt);
        }
        // Removing with a model that paints from a description: it is told what goes there, and what not to paint.
        using (var job = EditJob.Prepare(photo, [], "remove the horse from the picture", Settings(("mask", mask), ("negative", "blurry")), EditStyle.Plain, "sdxl"))
        {
            Assert.Equal(EditOperations.Remove, job.Operation);
            Assert.Equal("horse, blurry", job.Negative);
            Assert.Contains("background", job.Prompt);
            Assert.Equal(1.0, job.Strength);
        }
        // An instruction to an instruction model: the picture as a reference, nothing else.
        using (var job = EditJob.Prepare(photo, [Picture(box.Root, 400, 400, SKColors.Red, "jacket.png")], "give him the jacket from picture 2", Settings(), EditStyle.Instruct, "qwen-image (edit)"))
        {
            Assert.Equal(EditOperations.Instruct, job.Operation);
            Assert.Null(job.Init);
            Assert.Null(job.MaskImage);
            Assert.Equal(2, job.References.Count);
            Assert.Equal((1152, 896), (job.WorkWidth, job.WorkHeight));
        }
        // A marked area, to an instruction model: the area as its reference, no mask on its noise; the soft mask keeps the change in.
        using (var job = EditJob.Prepare(photo, [], "a red jacket", Settings(("mask", mask)), EditStyle.Instruct, "qwen-image (edit)"))
        {
            Assert.Equal(EditOperations.Inpaint, job.Operation);
            Assert.Null(job.Init);
            Assert.Null(job.MaskImage);
            Assert.Null(job.Strength);
            Assert.Single(job.References);
            Assert.NotNull(job.Soft);
            Assert.Equal("Add a red jacket", job.Prompt);
        }
        // … and to a model that cannot follow one: it redraws, and says why.
        using (var job = EditJob.Prepare(photo, [], "make it night", Settings(), EditStyle.Plain, "sdxl"))
        {
            Assert.Equal(EditOperations.Vary, job.Operation);
            Assert.Equal(0.6, job.Strength);
            Assert.Contains("cannot follow instructions", job.Note);
        }
        // Larger: the new margins are the mask, the whole canvas the model's.
        using (var job = EditJob.Prepare(photo, [], "a beach", Settings(("expand", "16:9")), EditStyle.Inpaint, "flux (fill)"))
        {
            Assert.Equal(EditOperations.Outpaint, job.Operation);
            Assert.Equal((1600 + 533, 1200), (job.Canvas.Width, job.Canvas.Height));
            Assert.Equal(new SKRectI(0, 0, 2133, 1200), job.Region);
            Assert.Equal(255, job.Marked![5, 600]);
            Assert.Equal(0, job.Marked![1000, 600]);
        }
        Assert.Throws<ArgumentException>(() => EditJob.Prepare(photo, [], "remove the horse", Settings(("operation", "remove")), EditStyle.Plain, null));
    }

    [Fact]
    public void A_picture_with_see_through_parts_is_its_own_mask()
    {
        using var box = new Sandbox();
        using var b = new SKBitmap(new SKImageInfo(200, 100, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var c = new SKCanvas(b)) { c.Clear(SKColors.Green); c.DrawRect(new SKRect(150, 0, 200, 100), new SKPaint { BlendMode = SKBlendMode.Clear }); }
        var path = Path.Combine(box.Root, "erased.png");
        ImageOps.SavePng(b, path);
        using var job = EditJob.Prepare(path, [], "a tree", Settings(), EditStyle.Plain, "sd1");
        Assert.Equal(EditOperations.Inpaint, job.Operation);
        Assert.Equal(255, job.Marked![175, 50]);
        Assert.Equal(0, job.Marked![50, 50]);
    }

    /// <summary>An sd-server that paints every job a solid colour, at the size it was asked for.</summary>
    private static Http SdServer(SKColor paint, string? loras = null)
    {
        var sd = new Http();
        var job = 0;
        var made = new Dictionary<string, byte[]>();
        sd.Handle = (method, path, body) =>
        {
            if (path == "/health") return Http.Json(new JsonObject { ["ok"] = true });
            if (path == "/sdcpp/v1/capabilities")
                return Http.Json(new JsonObject
                {
                    ["defaults_by_mode"] = new JsonObject { ["img_gen"] = new JsonObject { ["width"] = 512, ["height"] = 512, ["sample_params"] = new JsonObject { ["sample_steps"] = 20 } } },
                    ["loras"] = new JsonArray(new JsonObject { ["name"] = "detail", ["path"] = "/loras/detail.safetensors" }),
                    ["limits"] = new JsonObject { ["max_width"] = 2048, ["max_height"] = 2048 },
                });
            if (path == "/sdcpp/v1/img_gen")
            {
                var o = JsonNode.Parse(body)!;
                using var b = new SKBitmap(new SKImageInfo(o["width"]!.GetValue<int>(), o["height"]!.GetValue<int>(), SKColorType.Rgba8888, SKAlphaType.Opaque));
                using (var c = new SKCanvas(b)) c.Clear(paint);
                var id = $"job_{++job}";
                made[id] = ImageOps.Png(b);
                return Http.Json(new JsonObject { ["id"] = id, ["status"] = "queued" }, 202);
            }
            if (path.StartsWith("/sdcpp/v1/jobs/", StringComparison.Ordinal) && made.TryGetValue(path[15..], out var png))
                return Http.Json(new JsonObject
                {
                    ["status"] = "completed",
                    ["result"] = new JsonObject { ["output_format"] = "png", ["images"] = new JsonArray(new JsonObject { ["b64_json"] = Convert.ToBase64String(png) }) },
                });
            return (404, "text/plain", "no"u8.ToArray());
        };
        return sd;
    }

    private static WorkloadProfile Sd(string name, string url) => new() { Name = name, Kind = WorkloadProfile.CommandKind, Command = "true", Url = url, Capabilities = ["image"], Group = "" };

    [Fact]
    public async Task A_marked_area_is_repainted_and_the_rest_of_the_picture_kept_exactly()
    {
        await using var sd = SdServer(SKColors.Lime);
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Workloads.PutProfile(Sd("Pony", sd.Url));
        var photo = Picture(box.Root, 640, 480, SKColors.SteelBlue);
        var mask = MaskFile(box.Root, 640, 480, new SKRectI(300, 200, 360, 260));
        var preset = app.Media.GetPreset(MediaModes.Edit);
        var result = await app.Media.RunAsync(new MediaRequest(preset, "a lime", [new AiAttachment(photo, "image/png", "photo.png")],
            Settings(("mask", mask), ("loras", "detail:0.6"), ("grow", "4"), ("feather", "6")), Path.Combine(box.Root, "out")), _ => { });

        var sent = JsonNode.Parse(sd.Seen.Single(s => s.Path == "/sdcpp/v1/img_gen").Body)!;
        Assert.NotNull(sent["init_image"]);
        Assert.NotNull(sent["mask_image"]);
        Assert.Null(sent["ref_images"]);
        Assert.Equal("/loras/detail.safetensors", sent["lora"]![0]!["path"]!.ToString());
        Assert.Equal(0.6, sent["lora"]![0]!["multiplier"]!.GetValue<double>());
        Assert.Equal(20, sent["sample_params"]!["sample_steps"]!.GetValue<int>()); // the server's own default kept

        using var made = ImageOps.Load(Assert.Single(result.Files).Path);
        Assert.Equal((640, 480), (made.Width, made.Height));
        Assert.Equal(SKColors.Lime, made.GetPixel(330, 230));
        Assert.Equal(SKColors.SteelBlue, made.GetPixel(100, 100)); // untouched
        Assert.Equal(SKColors.SteelBlue, made.GetPixel(330, 180)); // just outside the grown, softened edge
        Assert.Contains("Repainted the marked area", result.Text);
    }

    [Fact]
    public async Task An_instruction_goes_to_the_edit_model_with_the_picture_as_its_reference()
    {
        await using var pony = SdServer(SKColors.Lime);
        await using var kontext = SdServer(SKColors.Orange);
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Workloads.PutProfile(Sd("Pony", pony.Url));
        app.Workloads.PutProfile(Sd("Kontext", kontext.Url));
        var photo = Picture(box.Root, 800, 600, SKColors.SteelBlue);
        var result = await app.Media.RunAsync(new MediaRequest(app.Media.GetPreset(MediaModes.Edit), "make it night", [new AiAttachment(photo, "image/png", "photo.png")],
            Settings(), Path.Combine(box.Root, "out")), _ => { });

        Assert.Equal("Kontext", result.RanOn);
        var sent = JsonNode.Parse(kontext.Seen.Single(s => s.Path == "/sdcpp/v1/img_gen").Body)!;
        Assert.Single(sent["ref_images"]!.AsArray());
        Assert.Null(sent["init_image"]);
        Assert.Equal("make it night", sent["prompt"]!.ToString());
        Assert.Equal((1152, 896), (sent["width"]!.GetValue<int>(), sent["height"]!.GetValue<int>()));
        using var made = ImageOps.Load(Assert.Single(result.Files).Path);
        Assert.Equal((800, 600), (made.Width, made.Height)); // back at the picture's own size
        Assert.Contains("Edited by instruction with Kontext", result.Text);

        // Larger, on the same two: Pony (it paints margins better than an instruction model).
        var larger = await app.Media.RunAsync(new MediaRequest(app.Media.GetPreset(MediaModes.Edit), "a city at dusk", [new AiAttachment(photo, "image/png", "photo.png")],
            Settings(("expand", "0,0,200,0")), Path.Combine(box.Root, "out")), _ => { });
        Assert.Equal("Pony", larger.RanOn);
        using var wide = ImageOps.Load(Assert.Single(larger.Files).Path);
        Assert.Equal((1000, 600), (wide.Width, wide.Height));
        Assert.Equal(SKColors.Lime, wide.GetPixel(990, 300));
        Assert.Equal(SKColors.SteelBlue, wide.GetPixel(100, 300));
    }

    [Fact]
    public async Task An_edit_without_a_picture_says_so()
    {
        await using var sd = SdServer(SKColors.Lime);
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Workloads.PutProfile(Sd("Pony", sd.Url));
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => app.Media.RunAsync(new MediaRequest(app.Media.GetPreset(MediaModes.Edit), "make it night", [], Settings(), box.Root), _ => { }));
        Assert.Contains("Attach the picture", ex.Message);
    }

    [Fact]
    public void Boxes_are_read_from_what_a_vision_model_says()
    {
        var two = MediaService.ParseBoxes("Here you go:\n```json\n[{\"label\": \"horse\", \"bbox_2d\": [500, 375, 750, 625]}, {\"label\": \"foal\", \"box\": [90, 80, 10, 20]}]\n```");
        Assert.Equal(["horse", "foal"], two.Select(b => b.Label));
        Assert.Equal([10.0, 20, 90, 80], two[1].Box); // corners put in order
        Assert.Single(MediaService.ParseBoxes("[100, 200, 300, 400]"));
        Assert.Empty(MediaService.ParseBoxes("I can't help with that."));
        Assert.Empty(MediaService.ParseBoxes("[]"));
    }

    /// <summary>A vision model that answers every question with the same boxes.</summary>
    private static Http Finder(string answer)
    {
        var vision = new Http();
        vision.Handle = (method, path, body) => path switch
        {
            "/health" => Http.Json(new JsonObject { ["status"] = "ok" }),
            "/v1/chat/completions" => (200, "text/event-stream", System.Text.Encoding.UTF8.GetBytes(
                $"data: {new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["delta"] = new JsonObject { ["content"] = answer } }) }.ToJsonString()}\n\ndata: [DONE]\n\n")),
            _ => (404, "text/plain", "no"u8.ToArray()),
        };
        return vision;
    }

    [Fact]
    public async Task What_is_found_by_words_is_marked_and_repainted()
    {
        await using var sd = SdServer(SKColors.Lime);
        // On the 1008 px square the 800×400 picture is laid on, the horse at 400–600 across and 100–300 down.
        await using var vision = Finder("```json\n[{\"label\": \"horse\", \"bbox_2d\": [500, 375, 750, 625]}]\n```");
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Workloads.PutProfile(Sd("Pony", sd.Url));
        app.Workloads.PutProfile(new WorkloadProfile { Name = "Eyes", Kind = WorkloadProfile.CommandKind, Command = "true", Url = vision.Url, Capabilities = ["chat", "vision"], Group = "" });
        var photo = Picture(box.Root, 800, 400, SKColors.SteelBlue);

        var found = await app.Media.FindAsync(photo, "the horse", Settings(), _ => { });
        var (label, rect) = Assert.Single(found.Boxes);
        Assert.Equal("horse", label);
        Assert.InRange(rect.Left, 398, 401); Assert.InRange(rect.Right, 599, 602);
        Assert.InRange(rect.Top, 98, 101); Assert.InRange(rect.Bottom, 299, 302);
        Assert.Equal("Eyes", found.RanOn);
        var asked = JsonNode.Parse(vision.Seen.First(x => x.Path == "/v1/chat/completions").Body)!;
        Assert.Contains("the horse", asked.ToJsonString());

        var progress = new List<MediaProgress>();
        var result = await app.Media.RunAsync(new MediaRequest(app.Media.GetPreset(MediaModes.Edit), "remove the horse", [new AiAttachment(photo, "image/png", "photo.png")],
            Settings(("find", "the horse")), Path.Combine(box.Root, "out")), progress.Add);
        Assert.DoesNotContain(progress, p => p.TextDelta is not null); // the boxes are not the reply
        Assert.Contains("Removed the marked area", result.Text);
        using var made = ImageOps.Load(Assert.Single(result.Files).Path);
        Assert.Equal(SKColors.Lime, made.GetPixel(500, 200));
        Assert.Equal(SKColors.SteelBlue, made.GetPixel(100, 200));
        var sent = JsonNode.Parse(sd.Seen.Single(x => x.Path == "/sdcpp/v1/img_gen").Body)!;
        Assert.Equal("horse", sent["negative_prompt"]!.ToString());
    }

    [Fact]
    public async Task A_finder_that_marks_nothing_says_what_it_said()
    {
        await using var vision = Finder("I won't help with that.");
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Workloads.PutProfile(new WorkloadProfile { Name = "Eyes", Kind = WorkloadProfile.CommandKind, Command = "true", Url = vision.Url, Capabilities = ["chat", "vision"], Group = "" });
        var photo = Picture(box.Root, 100, 100, SKColors.SteelBlue);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => app.Media.FindAsync(photo, "the horse", Settings(), _ => { }));
        Assert.Contains("it said: I won't help with that.", ex.Message);
    }

    [Fact]
    public async Task Private_work_skips_a_prompt_helper_that_runs_elsewhere()
    {
        await using var sd = SdServer(SKColors.Lime);
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Workloads.PutProfile(Sd("Pony", sd.Url));
        app.Ai.Put(new AiProviderConfig { Id = "web", Kind = Avamux.Core.Ai.HarnessProvider.KindId, Name = "web", Model = "url:https://llm.example.org/v1|qwen" });
        var preset = new MediaPreset { Id = "mine", Name = "Mine", Mode = MediaModes.Edit, PromptHelper = "web", Private = true };
        var photo = Picture(box.Root, 320, 240, SKColors.SteelBlue);
        var mask = MaskFile(box.Root, 320, 240, new SKRectI(100, 100, 150, 150));
        var progress = new List<MediaProgress>();
        await app.Media.RunAsync(new MediaRequest(preset, "a red hat", [new AiAttachment(photo, "image/png", "photo.png")], Settings(("mask", mask)), Path.Combine(box.Root, "out")), progress.Add);
        Assert.Contains(progress, p => p.Text.Contains("prompt helper is not used"));
        Assert.Equal("a red hat", JsonNode.Parse(sd.Seen.Single(x => x.Path == "/sdcpp/v1/img_gen").Body)!["prompt"]!.ToString());
    }
}
