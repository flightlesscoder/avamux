using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avamux.Core.Media;
using Avamux.Core.Workloads;
using Avamux.TestSupport;
using Avamux.Views;
using SkiaSharp;

namespace Avamux.UiTests;

/// <summary>The picture editor: a mask painted, an edit run on a stand-in sd-server, versions and candidates, back to the chat.</summary>
public sealed class ImageEditorTests
{
    /// <summary>An sd-server that paints every job a solid colour (a different one for each picture of a job).</summary>
    private static Http SdServer()
    {
        var sd = new Http();
        var made = new Dictionary<string, JsonArray>();
        var job = 0;
        SKColor[] colours = [SKColors.Lime, SKColors.Orange, SKColors.Magenta, SKColors.Yellow];
        sd.Handle = (method, path, body) =>
        {
            if (path == "/health") return Http.Json(new JsonObject { ["ok"] = true });
            if (path == "/sdcpp/v1/capabilities") return Http.Json(new JsonObject { ["defaults_by_mode"] = new JsonObject { ["img_gen"] = new JsonObject() } });
            if (path == "/sdcpp/v1/img_gen")
            {
                var o = JsonNode.Parse(body)!;
                var images = new JsonArray();
                for (var i = 0; i < (o["batch_count"]?.GetValue<int>() ?? 1); i++)
                {
                    using var b = new SKBitmap(new SKImageInfo(o["width"]!.GetValue<int>(), o["height"]!.GetValue<int>(), SKColorType.Rgba8888, SKAlphaType.Opaque));
                    using (var c = new SKCanvas(b)) c.Clear(colours[i % colours.Length]);
                    images.Add((JsonNode)new JsonObject { ["b64_json"] = Convert.ToBase64String(ImageOps.Png(b)) });
                }
                var id = $"job_{++job}";
                lock (made) made[id] = images;
                return Http.Json(new JsonObject { ["id"] = id, ["status"] = "queued" }, 202);
            }
            if (path.StartsWith("/sdcpp/v1/jobs/", StringComparison.Ordinal))
                lock (made)
                    if (made.TryGetValue(path[15..], out var images))
                        return Http.Json(new JsonObject { ["status"] = "completed", ["result"] = new JsonObject { ["output_format"] = "png", ["images"] = images.DeepClone() } });
            return (404, "text/plain", "no"u8.ToArray());
        };
        return sd;
    }

    private sealed class Disposer(Action done) : IDisposable { public void Dispose() => done(); }

    private static string Photo(string dir)
    {
        using var b = new SKBitmap(new SKImageInfo(480, 320, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using (var c = new SKCanvas(b)) { c.Clear(SKColors.SteelBlue); c.DrawCircle(240, 160, 60, new SKPaint { Color = SKColors.SaddleBrown }); }
        var path = Path.Combine(dir, "field.png");
        ImageOps.SavePng(b, path);
        return path;
    }

    private static void Capture(Window w, string name)
    {
        if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { Length: > 0 } dir) w.CaptureRenderedFrame()?.Save(Path.Combine(dir, name + ".png"));
    }

    [AvaloniaFact]
    public void A_marked_area_is_changed_into_a_new_version_and_candidates_can_be_chosen()
    {
        var sd = SdServer();
        using var stop = new Disposer(() => sd.DisposeAsync().AsTask().GetAwaiter().GetResult());
        using var h = new ChatHarness(x => x.Services.Workloads.PutProfile(new WorkloadProfile
        {
            Id = "pony", Name = "Pony XL", Kind = WorkloadProfile.CommandKind, Command = "true", Url = sd.Url, Capabilities = ["image"], Group = "",
        }));
        var editor = ImageEditor.Open(Photo(h.Root));
        editor.Width = 1280; editor.Height = 860;
        h.Settle(minMs: 200);
        Assert.Single(editor.Versions);

        editor.FillBox(new SKRectI(180, 100, 300, 220));
        Assert.InRange(editor.MaskNow.Coverage, 0.09, 0.1);
        editor.Prompt = "remove the horse";
        editor.SetCount(2);
        h.Settle(minMs: 100);
        Capture(editor, "editor-marked");
        _ = editor.RunAsync();
        h.WaitFor(() => editor.Versions.Count == 2 && !editor.Running, 15000);
        h.Settle(minMs: 200);

        Assert.Contains("Removed the marked area", editor.Status);
        Assert.Equal(2, editor.Candidates.Count);
        using (var made = ImageOps.Load(editor.Current!))
        {
            Assert.Equal((480, 320), (made.Width, made.Height));
            Assert.Equal(SKColors.Lime, made.GetPixel(240, 160));
            Assert.Equal(SKColors.SteelBlue, made.GetPixel(20, 20));
        }
        Assert.True(editor.MaskNow.IsEmpty); // a new version starts unmarked
        Capture(editor, "editor-result");
        editor.ExpandTo("16:9");
        h.Settle(minMs: 100);
        Capture(editor, "editor-larger");
        editor.ExpandTo("1:1"); // a square is not larger than a 3:2 picture … but it is taller
        h.Settle(minMs: 50);

        // The other candidate in its place, then back to the original and forward again.
        var choose = editor.GetVisualDescendants().OfType<Button>().Where(b => ToolTip.GetTip(b) is string tip && tip == Path.GetFileName(editor.Candidates[1])).First();
        choose.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        h.Settle(minMs: 100);
        Assert.Equal(editor.Candidates[1], editor.Current);
        using (var other = ImageOps.Load(editor.Current!)) Assert.Equal(SKColors.Orange, other.GetPixel(240, 160));
        editor.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Z, KeyModifiers = Avalonia.Input.KeyModifiers.Control });
        h.Settle(minMs: 100);
        Assert.EndsWith("v0.png", editor.Current);

        editor.Turn(right: true);
        h.Settle(minMs: 100);
        using (var turned = ImageOps.Load(editor.Current!)) Assert.Equal((320, 480), (turned.Width, turned.Height));
        Assert.Equal(2, editor.Versions.Count); // turning from the original drops what came after it
        editor.Close();
    }

    [AvaloniaFact]
    public void A_picture_in_a_chat_opens_in_the_editor_and_a_version_goes_back_to_the_chat()
    {
        using var h = new ChatHarness();
        h.Send("hello");
        h.WaitFor(() => h.Services.Ai.Chats.List().Count == 1);
        var chat = h.Services.Ai.Chats.List()[0].Id;
        ImageEditor? opened = null;
        void Seen(ImageEditor e) => opened = e;
        ImageEditor.Opening += Seen;
        try
        {
            var editor = ImageEditor.Open(Photo(h.Root), chat);
            h.Settle(minMs: 100);
            Assert.Same(editor, opened);
            var send = editor.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "Send to the chat");
            Assert.True(send.IsVisible);
            send.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            h.Settle(minMs: 200);
            Assert.Contains(h.Page.GetVisualDescendants().OfType<Control>(), c => ToolTip.GetTip(c) is string tip && tip.Contains("v0.png"));
            editor.Close();
        }
        finally { ImageEditor.Opening -= Seen; }
    }

    [AvaloniaFact]
    public void A_private_chats_pictures_are_hidden_until_shown()
    {
        using var h = new ChatHarness();
        var chat = h.Services.Ai.Chats.Create(new Avamux.Plugins.AiChatRequest { ProviderId = "claude-code", Private = true });
        Assert.Equal(Avamux.Core.Ai.ChatService.PrivateTitle, chat.Title);
        h.Page.Open(chat.Id);
        var picture = h.Services.Ai.Chats.Attach(chat.Id, Photo(h.Root));
        _ = h.Services.Ai.Chats.SendAsync(chat.Id, "what is in it?", [picture]);
        h.WaitFor(() => h.Page.GetVisualDescendants().OfType<Image>().Any(i => i.Source is not null && i.Effect is Avalonia.Media.BlurEffect));
        Assert.True(h.Page.PicturesHidden);
        Assert.Equal(Avamux.Core.Ai.ChatService.PrivateTitle, h.Services.Ai.Chats.Get(chat.Id).Title); // not titled from the message

        var button = h.Page.GetVisualDescendants().OfType<Button>().First(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Pictures hidden"));
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        h.Settle(minMs: 100);
        Assert.False(h.Page.PicturesHidden);
        Assert.DoesNotContain(h.Page.GetVisualDescendants().OfType<Image>(), i => i.Effect is Avalonia.Media.BlurEffect);
    }
}
