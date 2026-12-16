using Avamux.Neovim;
using Avamux.Neovim.Rpc;
using System.Buffers;
using System.Text;
using Avamux.Neovim.Grid;
using Avamux.Neovim.Images;
using Avamux.Neovim.Redraw;
using MessagePack;
using SkiaSharp;

namespace Avamux.Tests;

/// <summary>avim's pictures: nvim's ext_images events, the placeholder cells, and the scene applied at flushes.</summary>
public sealed class NeovimImageTests
{
    private delegate void W(ref MessagePackWriter w);

    private static List<RedrawEvent> Parse(W events)
    {
        var buf = new ArrayBufferWriter<byte>();
        var w = new MessagePackWriter(buf);
        events(ref w);
        w.Flush();
        var r = new MessagePackReader(buf.WrittenMemory);
        var list = new List<RedrawEvent>();
        Parser.ParseRedraw(ref r, list);
        return list;
    }

    /// <summary>A PNG's first bytes: not valid UTF-8, so they must not pass through a string.</summary>
    private static readonly byte[] PngStart = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0xFF, 0xFE, 0x00, 0x80];

    [Fact]
    public void ImageEventsKeepBinaryDataThatIsNotUtf8()
    {
        var events = Parse((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(4);
            w.WriteArrayHeader(2); w.Write("img_data");
            w.WriteArrayHeader(3); w.Write(5L); w.WriteString(PngStart); w.WriteMapHeader(0);
            w.WriteArrayHeader(3); w.Write("img_set");
            w.WriteArrayHeader(2); w.Write(5L);
            w.WriteMapHeader(5); w.Write("row"); w.Write(2); w.Write("col"); w.Write(3); w.Write("width"); w.Write(10); w.Write("height"); w.Write(4); w.Write("zindex"); w.Write(7);
            w.WriteArrayHeader(2); w.Write(6L);
            w.WriteMapHeader(3); w.Write("virtual"); w.Write(true); w.Write("width"); w.Write(8); w.Write("height"); w.Write(3);
            w.WriteArrayHeader(2); w.Write("img_del"); w.WriteArrayHeader(1); w.Write(5L);
            w.WriteArrayHeader(2); w.Write("ui_send"); w.WriteArrayHeader(1); w.WriteString(PngStart);
        });
        Assert.Equal(5, events.Count);
        var data = Assert.IsType<ImgData>(events[0]);
        Assert.Equal(5, data.Id);
        Assert.Equal(PngStart, data.Data);
        Assert.Equal(new ImgSet(5, false, 2, 3, 10, 4, 7), events[1]);
        Assert.Equal(new ImgSet(6, true, 0, 0, 8, 3, 0), events[2]);
        Assert.Equal(new ImgDel(5), events[3]);
        Assert.Equal(PngStart, Assert.IsType<UiSend>(events[4]).Data);
    }

    [Fact]
    public void DirectPlacementWithoutSizeHasNoWidthOrHeight()
    {
        var events = Parse((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(1);
            w.WriteArrayHeader(2); w.Write("img_set");
            w.WriteArrayHeader(2); w.Write(9L); w.WriteMapHeader(2); w.Write("row"); w.Write(0); w.Write("col"); w.Write(1);
        });
        Assert.Equal(new ImgSet(9, false, 0, 1, null, null, 0), Assert.Single(events));
    }

    // ---- placeholders (examples from kitty's graphics protocol spec) ----

    private static string Cell(params int[] diacritics)
    {
        var sb = new StringBuilder(char.ConvertFromUtf32(Placeholders.Char));
        foreach (var d in diacritics) sb.Append(char.ConvertFromUtf32(Placeholders.Diacritics[d]));
        return sb.ToString();
    }

    [Fact]
    public void PlaceholderTableIsKittys()
    {
        Assert.Equal(297, Placeholders.Diacritics.Length);
        Assert.Equal(0x0305, Placeholders.Diacritics[0]);
        Assert.Equal(0x030D, Placeholders.Diacritics[1]);
        Assert.Equal(0x030E, Placeholders.Diacritics[2]);
        Assert.Equal(0x1D244, Placeholders.Diacritics[^1]);
        Assert.True(Placeholders.Is(Cell()));
        Assert.False(Placeholders.Is("a"));
        Assert.False(Placeholders.Is(""));
    }

    [Fact]
    public void PlaceholderCellsGiveRowColumnAndId()
    {
        var reader = new Placeholders.RowReader();
        Assert.Equal(new PlaceholderCell(42, 0, 1, 0), reader.Next(Cell(1, 0), 42, -1));
        Assert.Equal(new PlaceholderCell(42, 0, 1, 1), reader.Next(Cell(1, 1), 42, -1));
        // A third diacritic is the most significant byte: 33554474 = 42 + (2 << 24). The underline colour is the placement.
        reader = new Placeholders.RowReader();
        Assert.Equal(new PlaceholderCell(42 + (2L << 24), 7, 0, 1), reader.Next(Cell(0, 1, 2), 42, 7));
        // Not placeholders, and a placeholder without an id colour.
        Assert.Null(reader.Next("x", 42, -1));
        Assert.Null(reader.Next(Cell(0, 0), -1, -1));
    }

    [Fact]
    public void MissingDiacriticsAreInheritedFromTheLeft()
    {
        // "2 rows by 3 columns" from the spec: only the first cell of each row has a row diacritic.
        var reader = new Placeholders.RowReader();
        Assert.Equal(new PlaceholderCell(42, 0, 1, 0), reader.Next(Cell(1), 42, -1));
        Assert.Equal(new PlaceholderCell(42, 0, 1, 1), reader.Next(Cell(), 42, -1));
        Assert.Equal(new PlaceholderCell(42, 0, 1, 2), reader.Next(Cell(), 42, -1));
        // The MSB carries over when row and column follow on.
        reader = new Placeholders.RowReader();
        reader.Next(Cell(0, 0, 3), 1, -1);
        Assert.Equal(new PlaceholderCell(1 + (3L << 24), 0, 0, 1), reader.Next(Cell(0, 1), 1, -1));
        // A different colour breaks the chain: back to 0.
        Assert.Equal(new PlaceholderCell(2, 0, 0, 0), reader.Next(Cell(), 2, -1));
        // So does a cell that is not a placeholder.
        reader.Next(" ", 2, -1);
        Assert.Equal(new PlaceholderCell(2, 0, 0, 0), reader.Next(Cell(), 2, -1));
    }

    // ---- the scene ----

    private static byte[] Png(int w, int h, SKColor color)
    {
        using var bitmap = new SKBitmap(w, h);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static async Task WaitDecoded(ImageScene scene, ImageKey key)
    {
        for (var i = 0; i < 200 && scene.Get(key) is { Done: false }; i++) await Task.Delay(10);
    }

    [Fact]
    public async Task ChangesShowOnlyAtFlush()
    {
        var model = new NeovimModel();
        model.Apply(new GridResize(1, 20, 5));
        var key = new ImageKey(ImageRoute.Ext, 3);
        model.Apply(new ImgData(3, Png(20, 10, SKColors.Red)));
        model.Apply(new ImgSet(3, false, 1, 2, 4, 2, 0));
        Assert.Null(model.Images.Get(key));
        Assert.Empty(model.Images.Direct);

        Assert.Equal(ModelChanges.Images, model.Apply(Signal.Flush));
        Assert.Equal(new DirectPlacement(key, 0, 1, 2, 4, 2, 0), Assert.Single(model.Images.Direct));
        await WaitDecoded(model.Images, key);
        Assert.Equal((20, 10), (model.Images.Get(key)!.Width, model.Images.Get(key)!.Height));

        // Delete and replace in one batch: no flush shows neither.
        model.Apply(new ImgDel(3));
        model.Apply(new ImgData(3, Png(2, 2, SKColors.Blue)));
        model.Apply(new ImgSet(3, true, 0, 0, 3, 1, 0));
        Assert.Single(model.Images.Direct);
        model.Apply(Signal.Flush);
        Assert.Empty(model.Images.Direct);
        Assert.True(model.Images.TryVirtual(3, 0, out var v, out _));
        Assert.Equal(new VirtualPlacement(key, 0, 3, 1), v);

        model.Apply(new ImgDel(3));
        model.Apply(Signal.Flush);
        Assert.Null(model.Images.Get(key));
        Assert.False(model.Images.TryVirtual(3, 0, out _, out _));
        // A flush with no image change reports none.
        Assert.Equal(ModelChanges.None, model.Apply(Signal.Flush));
    }

    [Fact]
    public void PlaceholderIdsLookAtNvimImagesBeforeKittyOnes()
    {
        var scene = new ImageScene();
        var ext = new ImageKey(ImageRoute.Ext, 9);
        var kitty = new ImageKey(ImageRoute.Kitty, 9);
        scene.PutImage(kitty, new StoredImage([1]));
        scene.PlaceVirtual(new VirtualPlacement(kitty, 4, 2, 2));
        scene.Commit();
        Assert.True(scene.TryVirtual(9, 4, out var p, out _));
        Assert.Equal(kitty, p.Image);
        scene.PutImage(ext, new StoredImage([1]));
        scene.PlaceVirtual(new VirtualPlacement(ext, 0, 5, 5));
        scene.Commit();
        Assert.True(scene.TryVirtual(9, 0, out p, out _));
        Assert.Equal(ext, p.Image);
        // A placement id that only the kitty image has still finds it.
        Assert.True(scene.TryVirtual(9, 4, out p, out _));
        Assert.Equal(kitty, p.Image);
    }

    [Fact]
    public async Task DataThatIsNotAnImageFailsWithoutThrowing()
    {
        var scene = new ImageScene();
        var key = new ImageKey(ImageRoute.Ext, 1);
        scene.PutImage(key, new StoredImage(PngStart));
        scene.Commit();
        await WaitDecoded(scene, key);
        Assert.True(scene.Get(key)!.Done);
        Assert.Null(scene.Get(key)!.Image);
        Assert.NotNull(scene.Get(key)!.Error);
    }

    [Fact]
    public async Task LargeImagesAreScaledOnceOffTheUiThread()
    {
        using var bmp = new SKBitmap(2000, 1000);
        bmp.Erase(SKColors.Teal);
        var stored = new StoredImage([]);
        stored.SetDecoded(SKImage.FromBitmap(bmp));
        // Small ones are drawn as they are.
        Assert.Same(stored.Image, stored.ImageFor(1500, 750, () => { }));
        var ready = new TaskCompletionSource();
        Assert.Null(stored.ImageFor(100, 50, () => ready.TrySetResult()));
        Assert.Null(stored.ImageFor(100, 50, () => { })); // still scaling: not started twice
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var scaled = stored.ImageFor(100, 50, () => { });
        Assert.NotNull(scaled);
        Assert.Equal((100, 50), (scaled!.Width, scaled.Height));
        Assert.Same(scaled, stored.ImageFor(100, 50, () => { }));
    }

    [Fact]
    public void ExtentInCellsFollowsKittysRules()
    {
        Assert.Equal((40f, 40f), RowPainter.ExtentPixels(4, 2, 100, 50, 10, 20));
        Assert.Equal((40f, 20f), RowPainter.ExtentPixels(4, null, 100, 50, 10, 20)); // shape kept
        Assert.Equal((80f, 40f), RowPainter.ExtentPixels(null, 2, 100, 50, 10, 20));
        Assert.Equal((100f, 50f), RowPainter.ExtentPixels(null, null, 100, 50, 10, 20)); // natural size
    }
}

/// <summary>Drawing: placeholder tiles and direct placements, sampled in pixels.</summary>
public sealed class NeovimImagePaintTests
{
    /// <summary>A 200×100 image: red, green / blue, yellow quarters.</summary>
    private static SKImage Quad()
    {
        using var bmp = new SKBitmap(200, 100);
        using (var c = new SKCanvas(bmp))
        {
            using var p = new SKPaint();
            (SKColor Color, SKRect Rect)[] parts =
            [
                (SKColors.Red, new SKRect(0, 0, 100, 50)), (SKColors.Lime, new SKRect(100, 0, 200, 50)),
                (SKColors.Blue, new SKRect(0, 50, 100, 100)), (SKColors.Yellow, new SKRect(100, 50, 200, 100)),
            ];
            foreach (var (color, rect) in parts) { p.Color = color; c.DrawRect(rect, p); }
        }
        return SKImage.FromBitmap(bmp);
    }

    private static string Cell(int row, int col) =>
        char.ConvertFromUtf32(Placeholders.Char) + char.ConvertFromUtf32(Placeholders.Diacritics[row]) + char.ConvertFromUtf32(Placeholders.Diacritics[col]);

    private static (NeovimModel Model, RowPainter Painter, int Cw, int Ch) Setup()
    {
        var model = new NeovimModel();
        model.Apply(new DefaultColorsSet(0xFFFFFF, 0x000000, 0xFF0000));
        model.Apply(new GridResize(1, 20, 6));
        var fonts = new Avamux.Neovim.Text.FontSet(Avamux.Neovim.Text.FontSpec.Default, 1);
        return (model, new RowPainter(fonts), fonts.CellWidth, fonts.CellHeight);
    }

    private static SKBitmap Draw(SKPicture pic, int w, int h)
    {
        var bmp = new SKBitmap(w, h);
        using var c = new SKCanvas(bmp);
        c.Clear(SKColors.Black);
        c.DrawPicture(pic);
        return bmp;
    }

    private static bool Near(SKColor a, SKColor b) => Math.Abs(a.Red - b.Red) < 40 && Math.Abs(a.Green - b.Green) < 40 && Math.Abs(a.Blue - b.Blue) < 40;

    [Fact]
    public void PlaceholderCellsDrawTheirTileOfTheFittedImage()
    {
        var (model, painter, cw, ch) = Setup();
        // Image 77, a virtual placement 4 columns × 2 rows; hl 1 carries the id in its foreground colour.
        var key = new ImageKey(ImageRoute.Ext, 77);
        var stored = new StoredImage([]);
        stored.SetDecoded(Quad());
        model.Images.PutImage(key, stored);
        model.Images.PlaceVirtual(new VirtualPlacement(key, 0, 4, 2));
        model.Images.Commit();
        model.Apply(new HlAttrDefine(1, new HlAttr(77, -1, -1, HlFlags.None, 0)));
        for (var r = 0; r < 2; r++)
            model.Apply(new GridLine(1, r, 3, Enumerable.Range(0, 4).Select(c => new GridCell(Cell(r, c), 1, 1)).ToArray(), 4, false));

        // The image (2:1) fitted into 4×2 cells keeps its shape and is centred; sample the middle of each quarter of it.
        var boxW = 4f * cw;
        var boxH = 2f * ch;
        var scale = Math.Min(boxW / 200, boxH / 100);
        var (dw, dh) = (200 * scale, 100 * scale);
        var (ox, oy) = (3 * cw + (boxW - dw) / 2, (boxH - dh) / 2);
        var rows = new[] { painter.Paint(model, 0, 20 * cw), painter.Paint(model, 1, 20 * cw) };
        using var bmp = new SKBitmap(20 * cw, 2 * ch);
        using (var c = new SKCanvas(bmp))
        {
            c.DrawPicture(rows[0], 0, 0);
            c.DrawPicture(rows[1], 0, ch);
        }
        SKColor At(float fx, float fy) => bmp.GetPixel((int)(ox + fx * dw), (int)(oy + fy * dh));
        Assert.True(Near(At(0.25f, 0.25f), SKColors.Red), At(0.25f, 0.25f).ToString());
        Assert.True(Near(At(0.75f, 0.25f), SKColors.Lime), At(0.75f, 0.25f).ToString());
        Assert.True(Near(At(0.25f, 0.75f), SKColors.Blue), At(0.25f, 0.75f).ToString());
        Assert.True(Near(At(0.75f, 0.75f), SKColors.Yellow), At(0.75f, 0.75f).ToString());
        // Left of the placeholders is background, not image or a missing-glyph box.
        Assert.Equal(SKColors.Black, bmp.GetPixel(cw, ch / 2));
    }

    [Fact]
    public void UnknownImageIdsLeaveTheBackground()
    {
        var (model, painter, cw, ch) = Setup();
        model.Apply(new HlAttrDefine(1, new HlAttr(12345, -1, -1, HlFlags.None, 0)));
        model.Apply(new GridLine(1, 0, 0, [new GridCell(Cell(0, 0), 1, 1), new GridCell(Cell(0, 1), 1, 1)], 2, false));
        using var bmp = Draw(painter.Paint(model, 0, 20 * cw), 20 * cw, ch);
        for (var x = 0; x < 2 * cw; x++)
            for (var y = 0; y < ch; y++)
                Assert.Equal(SKColors.Black, bmp.GetPixel(x, y));
    }

    [Fact]
    public void DirectPlacementsAreDrawnOverTheGridAtTheirCells()
    {
        var (model, painter, cw, ch) = Setup();
        var key = new ImageKey(ImageRoute.Ext, 5);
        var stored = new StoredImage([]);
        stored.SetDecoded(Quad());
        model.Images.PutImage(key, stored);
        model.Images.PlaceDirect(new DirectPlacement(key, 0, 1, 2, 8, 4, 0));
        model.Images.Commit();
        using var bmp = Draw(painter.PaintOverlay(model, 20 * cw, 6 * ch), 20 * cw, 6 * ch);
        // Stretched to 8×4 cells from row 1, column 2.
        var (x0, y0, w, h) = (2 * cw, 1 * ch, 8 * cw, 4 * ch);
        Assert.True(Near(bmp.GetPixel(x0 + w / 4, y0 + h / 4), SKColors.Red));
        Assert.True(Near(bmp.GetPixel(x0 + 3 * w / 4, y0 + 3 * h / 4), SKColors.Yellow));
        Assert.Equal(SKColors.Black, bmp.GetPixel(x0 - 2, y0 + h / 2));
        Assert.Equal(SKColors.Black, bmp.GetPixel(x0 + w + 2, y0 + h / 2));
    }
}

/// <summary>Runs only when AVIM_EXT_IMAGES_NVIM names an nvim built with the ext_images UI events (neovim PR #41287).</summary>
public sealed class ExtImagesNvimFactAttribute : FactAttribute
{
    public static readonly string? Path = Environment.GetEnvironmentVariable("AVIM_EXT_IMAGES_NVIM") is { Length: > 0 } p && File.Exists(p) ? p : null;
    public ExtImagesNvimFactAttribute() { if (Path is null) Skip = "AVIM_EXT_IMAGES_NVIM does not name an nvim with ext_images."; Timeout = 60_000; }
}

/// <summary>vim.ui.img in a real nvim that has ext_images: the events reach the scene and placeholder cells reach the grid.</summary>
public sealed class NeovimExtImagesTests
{
    private static NvimStartOptions Options() => new() { Path = ExtImagesNvimFactAttribute.Path!, Clean = true, Args = ["-n", "-i", "NONE"] };

    private static string PngLiteral()
    {
        using var bmp = new SKBitmap(40, 20);
        bmp.Erase(SKColors.Orange);
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return "vim.base64.decode('" + Convert.ToBase64String(data.ToArray()) + "')";
    }

    [ExtImagesNvimFact]
    public async Task DirectPlacementsFollowSetAndDel()
    {
        await using var n = await TestNvim.StartAsync(options: Options());
        Assert.True(n.Session.ExtImages);
        var id = await n.Session.Api!.ExecLuaAsync($"return vim.ui.img.set({PngLiteral()}, {{ row = 3, col = 5, width = 6, height = 2, zindex = 4 }})");
        await n.WaitAsync(() => n.Read(m => m.Images.Direct.Count) == 1);
        var p = n.Read(m => m.Images.Direct[0]);
        Assert.Equal((2, 4, 6, 2, 4), (p.Row, p.Col, p.Cols!.Value, p.Rows!.Value, p.Z)); // 1-based in Lua, 0-based on the wire
        await n.WaitAsync(() => n.Read(m => m.Images.Get(p.Image)?.Done == true));
        Assert.Equal(40, n.Read(m => m.Images.Get(p.Image)!.Width));

        await n.Session.Api.ExecLuaAsync("vim.ui.img.set(..., { row = 1, col = 1 })", id);
        await n.WaitAsync(() => n.Read(m => m.Images.Direct is [{ Row: 0, Col: 0 }]));
        await n.Session.Api.ExecLuaAsync("vim.ui.img.del(...)", id);
        await n.WaitAsync(() => n.Read(m => m.Images.Direct.Count == 0 && m.Images.ImageCount == 0));
    }

    [ExtImagesNvimFact]
    public async Task BufferImagesArePlaceholderCellsInTheGrid()
    {
        await using var n = await TestNvim.StartAsync(cols: 40, rows: 12, options: Options());
        await n.Session.Api!.ExecLuaAsync("vim.api.nvim_buf_set_lines(0, 0, -1, false, { 'one', 'two', 'three' })");
        await n.Session.Api.ExecLuaAsync($"return vim.ui.img.set({PngLiteral()}, {{ relative = 'buffer', buf = 0, row = 2, col = 1, width = 4, height = 2 }})");
        await n.WaitAsync(() => n.Read(m => m.Images.HasVirtual));
        // Rows with placeholder cells appear (as virtual lines), each cell resolving to the image.
        await n.WaitAsync(() => n.Read(m => Enumerable.Range(0, m.Grid.Height).Count(r => Enumerable.Range(0, m.Grid.Width).Any(c => Placeholders.Is(m.Grid.Text(r, c))))) == 2);
        var resolved = n.Read(m =>
        {
            var cells = new List<PlaceholderCell>();
            for (var r = 0; r < m.Grid.Height; r++)
            {
                var reader = new Placeholders.RowReader();
                for (var c = 0; c < m.Grid.Width; c++)
                    if (reader.Next(m.Grid.Text(r, c), m.Highlight(m.Grid.Hl(r, c)).Fg, m.Highlight(m.Grid.Hl(r, c)).Sp) is { } cell) cells.Add(cell);
            }
            return cells;
        });
        Assert.Equal(8, resolved.Count);
        Assert.All(resolved, c => Assert.True(n.Read(m => m.Images.TryVirtual(c.ImageId, c.PlacementId, out _, out _))));
        Assert.Equal([(0, 0), (0, 1), (0, 2), (0, 3), (1, 0), (1, 1), (1, 2), (1, 3)], resolved.Select(c => (c.Row, c.Col)));
    }
}
