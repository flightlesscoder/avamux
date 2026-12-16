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

/// <summary>The terminal avim pretends to be for ui_send output: replies to queries and the kitty graphics protocol.</summary>
public sealed class KittyTerminalTests
{
    private sealed class Facts : ITerminalFacts
    {
        public string Name { get; set; } = "avim";
        public string Version => "1.2.3";
        public (int W, int H) CellPixels => (10, 20);
        public (int Cols, int Rows) GridCells => (80, 24);
        public int Foreground => 0xEEDDCC;
        public int Background => 0x112233;
    }

    private readonly ImageScene _scene = new();
    private readonly List<string> _replies = [];
    private readonly KittyTerminal _t;

    public KittyTerminalTests() => _t = new KittyTerminal(_scene, new Facts(), _replies.Add);

    private void Send(string s) => _t.Feed(Encoding.Latin1.GetBytes(s));

    private static string B64(byte[] b) => Convert.ToBase64String(b);
    private static string B64(string s) => B64(Encoding.UTF8.GetBytes(s));

    private static byte[] Png(int w = 4, int h = 2)
    {
        using var bmp = new SKBitmap(w, h);
        bmp.Erase(SKColors.Red);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Fact]
    public void AnswersTheQueriesNvimSendsAtStartup()
    {
        Send("\x1b]11;?\x07\x1b[5n");
        Send("\x1b[> q"); // kitty multicursor probe: no answer, nvim then draws cursors itself
        Send("\x1b[c\x1bP+q4D73\x1b\\\x1bP$qm\x1b\\");
        Send("\x1b[>q\x1b[16t\x1b[14t\x1b[18t\x1b]10;?\x1b\\");
        Assert.Equal(
        [
            "\x1b]11;rgb:1111/2222/3333\x1b\\", "\x1b[0n", "\x1b[?62;22c", "\x1bP0+r\x1b\\", "\x1bP1$r0m\x1b\\",
            "\x1bP>|avim(1.2.3)\x1b\\", "\x1b[6;20;10t", "\x1b[4;480;800t", "\x1b[8;24;80t", "\x1b]10;rgb:eeee/dddd/cccc\x1b\\",
        ], _replies);
        Assert.Equal(1, _t.Ignored["CSI > q"]);
    }

    [Fact]
    public void SequencesSplitAnywhereStillWork()
    {
        foreach (var b in Encoding.Latin1.GetBytes("\x1b]11;?\x1b\\\x1b[3;7H\x1b[5n")) _t.Feed([b]);
        Assert.Equal(["\x1b]11;rgb:1111/2222/3333\x1b\\", "\x1b[0n"], _replies);
        Assert.Equal((2, 6), _t.Cursor);
    }

    [Fact]
    public void CursorMovesFollowCupSaveAndRestore()
    {
        Send("\x1b[5;9H");
        Assert.Equal((4, 8), _t.Cursor);
        Send("\u001b7\x1b[2;3H\u001b8");
        Assert.Equal((4, 8), _t.Cursor);
        // hologram: CSI s, CUP with a colon, CSI u.
        Send("\x1b[s\x1b[10:20H");
        Assert.Equal((9, 19), _t.Cursor);
        Send("\x1b[u");
        Assert.Equal((4, 8), _t.Cursor);
    }

    [Fact]
    public void ChunkedTransmitThenPlaceAtTheCursor()
    {
        var data = B64(Png());
        Send($"\x1b_Ga=t,f=100,t=d,i=7,q=2,m=1;{data[..8]}\x1b\\");
        Send($"\x1b_Gm=1;{data[8..16]}\x1b\\");
        Send($"\x1b_Gm=0;{data[16..]}\x1b\\");
        Send("\u001b7\x1b[?25l\x1b[3;5H\x1b_Ga=p,i=7,p=2,c=6,r=3,z=4,C=1,q=2\x1b\\\u001b8\x1b[?25h");
        _scene.Commit();
        var key = new ImageKey(ImageRoute.Kitty, 7);
        Assert.NotNull(_scene.Get(key));
        Assert.Equal(new DirectPlacement(key, 2, 2, 4, 6, 3, 4), Assert.Single(_scene.Direct));
        Assert.Empty(_replies); // q=2
    }

    [Fact]
    public void RepliesUnlessQuietAndErrorsForUnknownImages()
    {
        Send($"\x1b_Ga=T,f=100,i=3;{B64(Png())}\x1b\\");
        Assert.Equal("\x1b_Gi=3;OK\x1b\\", Assert.Single(_replies));
        _replies.Clear();
        Send("\x1b_Ga=p,i=99,p=1\x1b\\");
        Assert.StartsWith("\x1b_Gi=99,p=1;ENOENT", Assert.Single(_replies));
        _replies.Clear();
        Send("\x1b_Ga=p,i=99,q=1\x1b\\"); // q=1 still reports errors
        Assert.Single(_replies);
        _replies.Clear();
        Send("\x1b_Ga=p,i=99,q=2\x1b\\");
        Assert.Empty(_replies);
        // nvim's support check (no data) gets an answer it accepts.
        Send("\x1b_Gv=1,a=q,s=1,i=5\x1b\\");
        Assert.Equal("\x1b_Gi=5;OK\x1b\\", Assert.Single(_replies));
    }

    [Fact]
    public void RawPixelsAndZlib()
    {
        // 2×1 RGB, zlib-compressed.
        byte[] rgb = [255, 0, 0, 0, 0, 255];
        var z = new MemoryStream();
        using (var zs = new System.IO.Compression.ZLibStream(z, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true)) zs.Write(rgb);
        Send($"\x1b_Ga=t,f=24,s=2,v=1,o=z,i=4,q=2;{B64(z.ToArray())}\x1b\\");
        // 1×1 RGBA.
        Send($"\x1b_Ga=t,f=32,s=1,v=1,i=5,q=2;{B64([0, 255, 0, 128])}\x1b\\");
        _scene.Commit();
        var a = _scene.Get(new ImageKey(ImageRoute.Kitty, 4))!.Image!;
        Assert.Equal((2, 1), (a.Width, a.Height));
        using var bmp = SKBitmap.FromImage(a);
        Assert.Equal(SKColors.Red, bmp.GetPixel(0, 0));
        Assert.Equal(SKColors.Blue, bmp.GetPixel(1, 0));
        Assert.NotNull(_scene.Get(new ImageKey(ImageRoute.Kitty, 5))!.Image);
        // Too little data is an error.
        Send($"\x1b_Ga=t,f=32,s=4,v=4,i=6;{B64([1, 2, 3, 4])}\x1b\\");
        Assert.StartsWith("\x1b_Gi=6;ENODATA", _replies[^1]);
    }

    [Fact]
    public void FileTransmissionReadsRegularFilesAndDeletesKittyTempFilesOnly()
    {
        var dir = Directory.CreateTempSubdirectory("avim-kitty-");
        try
        {
            var plain = Path.Combine(dir.FullName, "pic.png");
            File.WriteAllBytes(plain, Png());
            Send($"\x1b_Ga=t,t=f,f=100,i=1,q=2;{B64(plain)}\x1b\\");
            var temp = Path.Combine(dir.FullName, "tty-graphics-protocol-1.png");
            File.WriteAllBytes(temp, Png());
            Send($"\x1b_Ga=t,t=t,f=100,i=2,q=2;{B64(temp)}\x1b\\");
            var other = Path.Combine(dir.FullName, "keep.png");
            File.WriteAllBytes(other, Png());
            Send($"\x1b_Ga=t,t=t,f=100,i=3,q=2;{B64(other)}\x1b\\");
            _scene.Commit();
            Assert.NotNull(_scene.Get(new ImageKey(ImageRoute.Kitty, 1)));
            Assert.True(File.Exists(plain));
            Assert.False(File.Exists(temp));
            Assert.True(File.Exists(other));

            Send($"\x1b_Ga=t,t=f,f=100,i=9;{B64("/proc/self/environ")}\x1b\\");
            Send($"\x1b_Ga=t,t=f,f=100,i=10;{B64("relative/path.png")}\x1b\\");
            Send($"\x1b_Ga=t,t=s,f=100,i=11;{B64("shm-name")}\x1b\\");
            Assert.StartsWith("\x1b_Gi=9;EPERM", _replies[^3]);
            Assert.StartsWith("\x1b_Gi=10;ENOENT", _replies[^2]);
            Assert.StartsWith("\x1b_Gi=11;EINVAL", _replies[^1]);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void VirtualPlacementsServePlaceholderCells()
    {
        Send($"\x1b_Ga=t,f=100,i=42,q=2;{B64(Png())}\x1b\\\x1b_Ga=p,U=1,i=42,p=3,c=5,r=2,C=1,q=2\x1b\\");
        _scene.Commit();
        Assert.True(_scene.TryVirtual(42, 3, out var p, out _));
        Assert.Equal((5, 2), (p.Cols, p.Rows));
        Assert.True(_scene.TryVirtual(42, 0, out _, out _)); // placement id 0 = any
        Assert.Empty(_scene.Direct);
    }

    [Fact]
    public void DeleteModes()
    {
        var png = B64(Png(10, 20)); // one cell at 10×20
        Send($"\x1b_Ga=t,f=100,i=1,q=2;{png}\x1b\\\x1b_Ga=t,f=100,i=2,q=2;{png}\x1b\\");
        Send("\x1b[1;1H\x1b_Ga=p,i=1,p=1,z=1,q=2\x1b\\\x1b[3;3H\x1b_Ga=p,i=1,p=2,z=2,q=2\x1b\\\x1b[5;5H\x1b_Ga=p,i=2,p=1,c=2,r=2,q=2\x1b\\");
        Send("\x1b_Ga=p,U=1,i=2,p=9,c=1,r=1,q=2\x1b\\");
        _scene.Commit();
        Assert.Equal(3, _scene.Direct.Count);

        Send("\x1b_Ga=d,d=p,x=6,y=6,q=2\x1b\\"); // the cell (6,6) is inside image 2's 2×2 placement
        _scene.Commit();
        Assert.Equal(2, _scene.Direct.Count);
        Send("\x1b_Ga=d,d=z,z=2,q=2\x1b\\");
        _scene.Commit();
        Assert.Equal([1], _scene.Direct.Select(p => p.PlacementId));
        Send("\x1b_Ga=d,d=i,i=1,q=2\x1b\\"); // lowercase: placements go, data stays
        _scene.Commit();
        Assert.Empty(_scene.Direct);
        Assert.NotNull(_scene.Get(new ImageKey(ImageRoute.Kitty, 1)));
        // d=a removes placements on screen, not virtual ones.
        Send("\x1b_Ga=p,i=1,p=5,q=2\x1b\\\x1b_Ga=d,q=2\x1b\\");
        _scene.Commit();
        Assert.Empty(_scene.Direct);
        Assert.True(_scene.TryVirtual(2, 9, out _, out _));
        Send("\x1b_Ga=d,d=I,i=2,q=2\x1b\\"); // uppercase: data freed too
        _scene.Commit();
        Assert.Null(_scene.Get(new ImageKey(ImageRoute.Kitty, 2)));
        Assert.False(_scene.TryVirtual(2, 9, out _, out _));
    }

    [Fact]
    public void ImageNumbersGetIdsAndADeleteAbortsAnUpload()
    {
        Send($"\x1b_Ga=t,f=100,I=13;{B64(Png())}\x1b\\");
        Assert.Matches(@"^\x1b_Gi=\d+,I=13;OK\x1b\\$", Assert.Single(_replies));
        Send($"\x1b_Ga=t,f=100,i=20,q=2,m=1;{B64(Png())[..8]}\x1b\\");
        Send("\x1b_Ga=d,d=a,q=2\x1b\\");
        Send($"\x1b_Ga=t,f=100,i=21,q=2;{B64(Png())}\x1b\\");
        _scene.Commit();
        Assert.Null(_scene.Get(new ImageKey(ImageRoute.Kitty, 20)));
        Assert.NotNull(_scene.Get(new ImageKey(ImageRoute.Kitty, 21)));
    }
}

/// <summary>The kitty route with a real (released) nvim: avim attached as a terminal UI.</summary>
public sealed class NeovimTerminalImagesTests
{
    [NvimFact]
    public async Task NvimStartsCleanlyAsATerminalUiAndVimUiImgDraws()
    {
        await using var n = await TestNvim.StartAsync(options: new NvimStartOptions { Clean = true, Args = ["-n", "-i", "NONE"], TerminalImages = true });
        var api = n.Session.Api!;
        Assert.Equal(true, await api.ExecLuaAsync("return vim.api.nvim_list_uis()[1].stdout_tty"));
        // The startup background query was answered (avim's default background is black), without E1568.
        Assert.Equal("dark", await api.ExecLuaAsync("return vim.o.background"));
        var messages = (string?)await api.ExecLuaAsync("return vim.api.nvim_exec2('messages', { output = true }).output") ?? "";
        Assert.DoesNotContain("E1568", messages);
        if (await api.ExecLuaAsync("return vim.ui.img ~= nil and vim.api.nvim_ui_send ~= nil") is not true) return; // nvim before 0.13

        Assert.Equal(true, await api.ExecLuaAsync("return require('vim.ui.img')._supported()"));
        // The reply reached TermResponse as from nvim's own terminal UI: "OK", with no terminator left in it.
        Assert.Equal(true, await api.ExecLuaAsync("return select(2, require('vim.ui.img')._supported()) == nil"));
        if (n.Session.ExtImages) return; // an nvim with ext_images sends events instead (tested elsewhere)
        using var bmp = new SKBitmap(30, 10);
        bmp.Erase(SKColors.Purple);
        using var img = SKImage.FromBitmap(bmp);
        using var png = img.Encode(SKEncodedImageFormat.Png, 100);
        var b64 = Convert.ToBase64String(png.ToArray());
        await api.ExecLuaAsync($"_G.id = vim.ui.img.set(vim.base64.decode('{b64}'), {{ row = 4, col = 6, width = 3, height = 2 }})");
        await n.WaitAsync(() => n.Read(m => m.Images.Direct.Count) == 1);
        var p = n.Read(m => m.Images.Direct[0]);
        Assert.Equal((ImageRoute.Kitty, 3, 5, 3, 2), (p.Image.Route, p.Row, p.Col, p.Cols!.Value, p.Rows!.Value));
        await api.ExecLuaAsync("vim.ui.img.del(_G.id)");
        await n.WaitAsync(() => n.Read(m => m.Images.Direct.Count) == 0);
    }
}

public sealed class ImageQuotaTests
{
    [Fact]
    public void ImagesWithoutPlacementsAreDroppedOldestFirstPastTheirQuota()
    {
        var scene = new ImageScene { UnplacedQuotaBytes = 3 * 100 * 100 * 4 };
        StoredImage Img()
        {
            using var bmp = new SKBitmap(100, 100);
            var s = new StoredImage([]);
            s.SetDecoded(SKImage.FromBitmap(bmp));
            return s;
        }
        var placed = new ImageKey(ImageRoute.Kitty, 1);
        scene.PutImage(placed, Img());
        scene.PlaceDirect(new DirectPlacement(placed, 1, 0, 0, null, null, 0));
        for (var i = 2; i <= 6; i++) scene.PutImage(new ImageKey(ImageRoute.Kitty, i), Img());
        scene.Commit();
        // The placed one stays; of the five unplaced, the newest three.
        Assert.NotNull(scene.Get(placed));
        Assert.Equal([4L, 5, 6], Enumerable.Range(2, 5).Where(i => scene.Get(new ImageKey(ImageRoute.Kitty, i)) is not null).Select(i => (long)i));
    }

    [Fact]
    public void TheNewestImageStaysEvenInAFreedDictionarySlot()
    {
        var scene = new ImageScene { UnplacedQuotaBytes = 3 * 100 * 100 * 4 };
        StoredImage Img()
        {
            using var bmp = new SKBitmap(100, 100);
            var s = new StoredImage([]);
            s.SetDecoded(SKImage.FromBitmap(bmp));
            return s;
        }
        ImageKey K(int i) => new(ImageRoute.Kitty, i);
        for (var i = 1; i <= 3; i++) scene.PutImage(K(i), Img());
        scene.Commit();
        scene.RemoveImage(K(1)); // frees the first slot
        scene.Commit();
        scene.PutImage(K(4), Img()); // reuses it: first when the dictionary is enumerated
        scene.PutImage(K(5), Img());
        scene.Commit();
        Assert.Null(scene.Get(K(2)));
        Assert.NotNull(scene.Get(K(4)));
        Assert.NotNull(scene.Get(K(5)));
    }
}

public sealed class TermResponseTests
{
    [Theory]
    [InlineData("\u001b_Gi=5;OK\u001b\\", "\u001b_Gi=5;OK")]
    [InlineData("\u001bP>|avim(1.0)\u001b\\", "\u001bP>|avim(1.0)")]
    [InlineData("\u001b]11;rgb:0000/0000/0000\u0007", "\u001b]11;rgb:0000/0000/0000")]
    [InlineData("\u001b[0n", "\u001b[0n")]
    [InlineData("\u001b[?62;22c", "\u001b[?62;22c")]
    public void StringRepliesLoseTheirTerminatorAsInNvimsTui(string wire, string expected) =>
        Assert.Equal(expected, NeovimSession.TermResponse(wire));
}

public sealed class PlaceholderLookupTests
{
    [Fact]
    public void TheSameImageIdOnBothRoutesIsToldApartByThePlacementId()
    {
        // nvim's vim.ui.img and snacks.nvim make image ids the same way, so ids collide; placement ids differ.
        var scene = new ImageScene();
        var ext = new ImageKey(ImageRoute.Ext, 31);
        var kitty = new ImageKey(ImageRoute.Kitty, 31);
        scene.PutImage(ext, new StoredImage([]));
        scene.PutImage(kitty, new StoredImage([]));
        scene.PlaceVirtual(new VirtualPlacement(ext, 1000, 4, 2));
        scene.PlaceVirtual(new VirtualPlacement(kitty, 11, 8, 3));
        scene.Commit();
        Assert.True(scene.TryVirtual(31, 11, out _, out _, out var k1));
        Assert.Equal(kitty, k1);
        Assert.True(scene.TryVirtual(31, 1000, out _, out _, out var k2));
        Assert.Equal(ext, k2);
        Assert.False(scene.TryVirtual(31, 12, out _, out _, out _));
    }
}

public sealed class NeovimPasteTests
{
    [Theory]
    [InlineData(Avalonia.Input.Key.V, Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Shift, false, true)]
    [InlineData(Avalonia.Input.Key.Insert, Avalonia.Input.KeyModifiers.Shift, false, true)]
    [InlineData(Avalonia.Input.Key.V, Avalonia.Input.KeyModifiers.Control, false, false)] // Ctrl+V stays nvim's
    [InlineData(Avalonia.Input.Key.V, Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Shift, true, false)] // macOS: Cmd+V
    public void PasteKeys(Avalonia.Input.Key key, Avalonia.Input.KeyModifiers mods, bool macOS, bool paste) =>
        Assert.Equal(paste, NeovimView.IsPasteKey(key, mods, macOS));

    [NvimFact]
    public async Task PasteGoesIntoTheCommandLine()
    {
        await using var n = await TestNvim.StartAsync(options: new NvimStartOptions { Clean = true, Args = ["-n", "-i", "NONE"] });
        n.Session.Input(":");
        await n.WaitAsync(() => n.Read(m => m.Mode) is "cmdline_normal");
        n.Session.Paste("echo 'two\nlines'");
        // In the command line, nvim's paste joins lines (a newline would run the command).
        var line = "";
        for (var i = 0; i < 200 && line.Length == 0; i++)
        {
            line = (string?)await n.Session.Api!.EvalAsync("getcmdline()") ?? "";
            if (line.Length == 0) await Task.Delay(25);
        }
        Assert.StartsWith("echo 'two", line);
        Assert.Equal("cmdline_normal", n.Read(m => m.Mode)); // still on the command line: nothing ran
    }
}
