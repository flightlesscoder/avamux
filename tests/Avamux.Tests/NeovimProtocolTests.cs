using System.Buffers;
using Avamux.Neovim;
using Avamux.Neovim.Grid;
using Avamux.Neovim.Redraw;
using Avamux.Neovim.Rpc;
using MessagePack;

namespace Avamux.Tests;

/// <summary>Runs only where a Neovim 0.10 or newer is found (PATH or the usual places).</summary>
public sealed class NvimFactAttribute : FactAttribute
{
    public static readonly NvimInstall? Found = NvimLocator.Find(null).Found;
    public NvimFactAttribute() { if (Found is null) Skip = "Neovim 0.10+ was not found."; Timeout = 60_000; }
}

/// <summary>A session whose redraws are applied on nvim's reader thread under a lock the test reads under too.</summary>
internal sealed class TestNvim : IAsyncDisposable
{
    private readonly object _gate = new();
    public NeovimSession Session { get; }
    public SessionEnd? Ended;

    public TestNvim(NvimStartOptions? options = null)
    {
        Session = new NeovimSession(options ?? new NvimStartOptions { Clean = true, Args = ["-n", "-i", "NONE"] }, a => { lock (_gate) a(); });
        Session.Ended += e => Ended = e;
    }

    public static async Task<TestNvim> StartAsync(int cols = 60, int rows = 12, NvimStartOptions? options = null)
    {
        var t = new TestNvim(options);
        await t.Session.StartAsync(cols, rows);
        return t;
    }

    public T Read<T>(Func<NeovimModel, T> f) { lock (_gate) return f(Session.Model); }

    /// <summary>Waits until the screen dump satisfies <paramref name="ok"/>, and returns it.</summary>
    public async Task<string> WaitScreenAsync(Func<string, bool> ok, int ms = 8000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        string dump;
        while (!ok(dump = Read(m => m.Dump())))
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("Screen never matched:\n" + dump);
            await Task.Delay(20);
        }
        return dump;
    }

    public async Task WaitAsync(Func<bool> ok, int ms = 8000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (!ok())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException();
            await Task.Delay(20);
        }
    }

    public ValueTask DisposeAsync() => Session.DisposeAsync();
}

public class NeovimProtocolTests
{
    // ---- framing and parsing, without nvim ----

    private delegate void W(ref MessagePackWriter w);

    private static byte[] PackRef(W write)
    {
        var buf = new ArrayBufferWriter<byte>();
        var w = new MessagePackWriter(buf);
        write(ref w);
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    private static byte[] RedrawNotification(W events) => PackRef((ref MessagePackWriter w) =>
    {
        w.WriteArrayHeader(3);
        w.Write(2);
        w.Write("redraw");
        events(ref w);
    });

    private static List<RedrawEvent> ParseParams(W events)
    {
        var bytes = PackRef(events);
        var r = new MessagePackReader(bytes);
        var list = new List<RedrawEvent>();
        Parser.ParseRedraw(ref r, list);
        return list;
    }

    [Fact]
    public void GridLineRepeatsWideCellsAndOmittedHighlights()
    {
        var events = ParseParams((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(1);
            w.WriteArrayHeader(2);
            w.Write("grid_line");
            w.WriteArrayHeader(5);
            w.Write(1); w.Write(2); w.Write(3);
            w.WriteArrayHeader(4);
            w.WriteArrayHeader(2); w.Write("a"); w.Write(7);          // a, hl 7
            w.WriteArrayHeader(1); w.Write("b");                       // b, same hl
            w.WriteArrayHeader(3); w.Write("漢"); w.Write(9); w.Write(1); // wide
            w.WriteArrayHeader(1); w.Write("");                        // its right half
            w.Write(true);
        });
        var line = Assert.IsType<GridLine>(Assert.Single(events));
        Assert.Equal((1, 2, 3, true), (line.Grid, line.Row, line.ColStart, line.Wrap));
        Assert.Equal([new GridCell("a", 7, 1), new GridCell("b", 7, 1), new GridCell("漢", 9, 1), new GridCell("", 9, 1)], line.Cells);

        var model = new NeovimModel();
        model.Apply(new GridResize(1, 10, 4));
        model.Apply(line);
        model.Apply(new GridLine(1, 0, 0, [new GridCell("-", 1, 4)], 1, false));
        Assert.Equal("----", model.Grid.RowString(0).TrimEnd());
        Assert.Equal("   ab漢", model.Grid.RowString(2).TrimEnd());
        Assert.Equal(9, model.Grid.Hl(2, 6));
    }

    [Fact]
    public void GridLineWithoutWrapFlagFromOldNvim()
    {
        var events = ParseParams((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(1);
            w.WriteArrayHeader(2);
            w.Write("grid_line");
            w.WriteArrayHeader(4);
            w.Write(1); w.Write(0); w.Write(0);
            w.WriteArrayHeader(1);
            w.WriteArrayHeader(3); w.Write(" "); w.Write(0); w.Write(80);
        });
        var line = Assert.IsType<GridLine>(Assert.Single(events));
        Assert.False(line.Wrap);
        Assert.Equal(80, line.Cells[0].Repeat);
    }

    [Fact]
    public void HighlightsModesAndUnknownEvents()
    {
        var unknown = new List<string>();
        Parser.UnknownEvent += unknown.Add;
        try
        {
            var events = ParseParams((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(4);
                // hl_attr_define with two definitions in one item
                w.WriteArrayHeader(3);
                w.Write("hl_attr_define");
                w.WriteArrayHeader(4); w.Write(1);
                w.WriteMapHeader(4); w.Write("foreground"); w.Write(0x112233); w.Write("bold"); w.Write(true); w.Write("undercurl"); w.Write(true); w.Write("url"); w.Write("x");
                w.WriteMapHeader(0); w.WriteArrayHeader(0);
                w.WriteArrayHeader(4); w.Write(2);
                w.WriteMapHeader(2); w.Write("reverse"); w.Write(true); w.Write("blend"); w.Write(30);
                w.WriteMapHeader(0); w.WriteArrayHeader(0);
                // mode_info_set
                w.WriteArrayHeader(2);
                w.Write("mode_info_set");
                w.WriteArrayHeader(2); w.Write(true);
                w.WriteArrayHeader(1);
                w.WriteMapHeader(4); w.Write("name"); w.Write("insert"); w.Write("cursor_shape"); w.Write("vertical"); w.Write("cell_percentage"); w.Write(25); w.Write("mouse_shape"); w.Write(0);
                // something new
                w.WriteArrayHeader(2);
                w.Write("tabline_update_9000");
                w.WriteArrayHeader(1); w.Write(1);
                w.WriteArrayHeader(2);
                w.Write("flush");
                w.WriteArrayHeader(0);
            });
            Assert.Equal(4, events.Count);
            var h1 = Assert.IsType<HlAttrDefine>(events[0]).Attr;
            Assert.Equal(0x112233, h1.Fg);
            Assert.True(h1.Has(HlFlags.Bold) && h1.Has(HlFlags.Undercurl) && !h1.Has(HlFlags.Italic));
            var h2 = Assert.IsType<HlAttrDefine>(events[1]).Attr;
            Assert.Equal(30, h2.Blend);
            var mode = Assert.Single(Assert.IsType<ModeInfoSet>(events[2]).Modes);
            Assert.Equal((CursorShape.Vertical, 25), (mode.Shape, mode.CellPercentage));
            Assert.Same(Signal.Flush, events[3]);
            Assert.Contains("tabline_update_9000", unknown);
        }
        finally { Parser.UnknownEvent -= unknown.Add; }
    }

    [Fact]
    public void ScrollMovesCellsInsideTheRegion()
    {
        var g = new GridModel();
        g.Resize(4, 5);
        for (var r = 0; r < 5; r++) g.SetLine(new GridLine(1, r, 0, [new GridCell(r.ToString(), r, 4)], 1, false));
        g.Scroll(1, 4, 0, 2, 1); // rows 1-3, cols 0-1 up one
        Assert.Equal("0000\n2211\n3322\n3333\n4444", g.ToText());
        g.Scroll(0, 5, 0, 4, -2); // everything down two
        Assert.Equal("0000\n2211\n0000\n2211\n3322", g.ToText());
        g.Resize(2, 2);
        Assert.Equal("00\n22", g.ToText());
    }

    [Fact]
    public void ReverseAndDefaultColours()
    {
        var m = new NeovimModel();
        m.Apply(new DefaultColorsSet(0xEEEEEE, 0x101010, -1));
        m.Apply(new HlAttrDefine(3, new HlAttr(0xFF0000, -1, -1, HlFlags.Reverse, 0)));
        Assert.Equal((0x101010, 0xFF0000, 0xFF0000), m.Colors(3));
        Assert.Equal((0xEEEEEE, 0x101010, 0xFF0000), m.Colors(0));
    }

    [Fact]
    public async Task ChannelReadsMessagesSplitAcrossReads()
    {
        var note = RedrawNotification((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(2);
            w.WriteArrayHeader(2); w.Write("grid_resize"); w.WriteArrayHeader(3); w.Write(1); w.Write(80); w.Write(24);
            w.WriteArrayHeader(2); w.Write("flush"); w.WriteArrayHeader(0);
        });
        var big = RedrawNotification((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(1);
            w.WriteArrayHeader(2); w.Write("grid_line");
            w.WriteArrayHeader(5); w.Write(1); w.Write(0); w.Write(0);
            w.WriteArrayHeader(5000);
            for (var i = 0; i < 5000; i++) { w.WriteArrayHeader(2); w.Write("é"); w.Write(i); }
            w.Write(false);
        });
        var response = PackRef((ref MessagePackWriter w) => { w.WriteArrayHeader(4); w.Write(1); w.Write(1); w.WriteNil(); w.Write("ok"); });
        var all = response.Concat(note).Concat(note).Concat(big).ToArray();
        var input = new TrickleStream(all, 7);
        var got = new List<RedrawEvent>();
        var closed = new TaskCompletionSource<RpcClosed>();
        var rpc = new RpcChannel(input, Stream.Null) { Redraw = e => { lock (got) got.AddRange(e); } };
        rpc.Closed += c => closed.TrySetResult(c);
        // Asked before reading starts: the canned reply comes first in the stream (nvim's never comes before the request).
        var call = rpc.CallAsync("nvim_get_mode");
        rpc.Start();
        Assert.Equal("ok", await call.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(RpcCloseKind.Ended, (await closed.Task.WaitAsync(TimeSpan.FromSeconds(5))).Kind);
        Assert.Equal(5, got.Count);
        Assert.Equal(5000, Assert.IsType<GridLine>(got[4]).Count);
    }

    [Fact]
    public async Task OutputThatIsNotMsgpackIsReported()
    {
        var rpc = new RpcChannel(new MemoryStream("hello from a wrapper\n"u8.ToArray()), Stream.Null);
        var closed = new TaskCompletionSource<RpcClosed>();
        rpc.Closed += c => closed.TrySetResult(c);
        rpc.Start();
        var c = await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RpcCloseKind.CorruptOutput, c.Kind);
        Assert.Contains("hello from a wrapper", c.Detail);
    }

    [Fact]
    public void VersionsAndArguments()
    {
        Assert.Equal(new Version(0, 13, 0), NvimLocator.ParseVersion("NVIM v0.13.0-dev+12-gabc")!.Value.Version);
        Assert.Equal("0.10.4", NvimLocator.ParseVersion("NVIM v0.10.4")!.Value.Text);
        Assert.Null(NvimLocator.ParseVersion("VIM - Vi IMproved 9.1"));
        var args = NvimProcess.Arguments(new NvimStartOptions { Clean = true, Args = ["-n"], Files = ["a b.txt"] });
        Assert.Equal(["--embed", "--clean", "-n", "--cmd", "let g:avim = 1", "--", "a b.txt"], args);
    }

    // ---- a real nvim --clean --embed ----

    [NvimFact]
    public async Task AttachTypeAndReadTheScreen()
    {
        await using var nvim = await TestNvim.StartAsync(40, 8);
        Assert.Equal(SessionState.Running, nvim.Session.State);
        await nvim.WaitScreenAsync(s => s.Contains("size 40x8") && s.Contains('~'));
        nvim.Session.Input("ihello<Esc>");
        var screen = await nvim.WaitScreenAsync(s => s.StartsWith("hello") && s.Contains("mode normal"));
        Assert.Contains("cursor 0,4", screen);
        Assert.True(nvim.Read(m => m.Modes.Length) > 5);
        Assert.Equal(1L, (long)(await nvim.Session.Api!.EvalAsync("g:avim"))!);
        Assert.Equal(nvim.Session.ChannelId, (long)(await nvim.Session.Api.EvalAsync("g:avim_channel"))!);
        Assert.True(nvim.Session.Latency.Snapshot().Applied.Count > 0);
    }

    [NvimFact]
    public async Task ResizeGivesRowsAndColumns()
    {
        await using var nvim = await TestNvim.StartAsync(40, 8);
        await nvim.WaitScreenAsync(s => s.Contains("size 40x8"));
        nvim.Session.Api!.UiTryResize(70, 20);
        await nvim.WaitScreenAsync(s => s.Contains("size 70x20"));
        Assert.Equal(70L, (long)(await nvim.Session.Api.EvalAsync("&columns"))!);
    }

    [NvimFact]
    public async Task MouseClickMovesTheCursor()
    {
        await using var nvim = await TestNvim.StartAsync(40, 8);
        nvim.Session.Input("iabc<CR>defgh<Esc>gg0");
        await nvim.WaitScreenAsync(s => s.Contains("defgh") && s.Contains("cursor 0,0"));
        nvim.Session.Api!.InputMouse("left", "press", "", 0, 1, 3);
        nvim.Session.Api.InputMouse("left", "release", "", 0, 1, 3);
        await nvim.WaitScreenAsync(s => s.Contains("cursor 1,3"));
    }

    [NvimFact]
    public async Task QuitRaisesTheExit()
    {
        await using var nvim = await TestNvim.StartAsync();
        nvim.Session.Input(":qa!<CR>");
        await nvim.WaitAsync(() => nvim.Ended is not null);
        Assert.Equal(SessionState.Exited, nvim.Ended!.State);
        Assert.Equal(0, nvim.Ended.ExitCode);
    }

    [NvimFact]
    public async Task AWrapperThatPrintsGivesAClearError()
    {
        var dir = Directory.CreateTempSubdirectory("avim-test");
        try
        {
            var script = Path.Combine(dir.FullName, "nvim-wrapper");
            File.WriteAllText(script, $"#!/bin/sh\necho 'Welcome to my shell'\nexec '{NvimFactAttribute.Found!.Path}' \"$@\"\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            // The locator wants "NVIM v…" from --version, which the wrapper gives after its greeting.
            await using var nvim = new TestNvim(new NvimStartOptions { Path = script, Clean = true });
            await nvim.Session.StartAsync(40, 8);
            await nvim.WaitAsync(() => nvim.Ended is not null);
            Assert.Equal(SessionState.Failed, nvim.Ended!.State);
            Assert.Contains("Welcome to my shell", nvim.Ended.CorruptOutput);
        }
        finally { dir.Delete(true); }
    }

    /// <summary>Gives at most <c>chunk</c> bytes per read.</summary>
    private sealed class TrickleStream(byte[] data, int chunk) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, chunk));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, chunk)]);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => new(Read(buffer.Span));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Task.FromResult(Read(buffer, offset, count));
    }

    [Fact]
    public void The_login_shells_PATH_comes_first_and_its_output_around_the_markers_is_ignored()
    {
        Assert.Equal("/a" + Path.PathSeparator + "/b" + Path.PathSeparator + "/usr/bin",
            LoginShell.Merge("/a" + Path.PathSeparator + "/b", "/usr/bin" + Path.PathSeparator + "/a"));
        Assert.Equal("/usr/bin", LoginShell.Merge(null, "/usr/bin"));
        Assert.Equal("/opt/homebrew/bin:/usr/bin", LoginShell.Between("Welcome!\n__AVIM_PATH_START__/opt/homebrew/bin:/usr/bin__AVIM_PATH_END__\nbye"));
        Assert.Null(LoginShell.Between("no markers"));
        Assert.Null(LoginShell.Between("__AVIM_PATH_START____AVIM_PATH_END__"));
        // Only asked on macOS.
        if (!OperatingSystem.IsMacOS()) Assert.Null(LoginShell.Path);
    }

    [NvimFact]
    public async Task nvim_gets_a_TERM_and_the_macOS_Cmd_keys_map_only_what_the_config_left_free()
    {
        await using var t = await TestNvim.StartAsync(options: new NvimStartOptions { Clean = true, Args = ["-n", "-i", "NONE"], Env = new Dictionary<string, string> { ["TERM"] = "" } });
        var api = t.Session.Api!;
        Assert.Equal("xterm-256color", await api.ExecLuaAsync("return vim.env.TERM"));
        Assert.Equal("truecolor", await api.ExecLuaAsync("return vim.env.COLORTERM"));
        await api.ExecLuaAsync("vim.keymap.set('x', '<D-c>', '\"ay') return 1");
        await api.ExecLuaAsync(MacKeys.Lua);
        Assert.Equal("\"ay", await api.ExecLuaAsync("return vim.fn.maparg('<D-c>', 'x')"));
        Assert.Equal("\"+d", await api.ExecLuaAsync("return vim.fn.maparg('<D-x>', 'x')"));
        foreach (var mode in new[] { "n", "x", "i", "c", "t" })
            Assert.Contains("Paste (avim)", (string)(await api.ExecLuaAsync($"return vim.fn.maparg('<D-v>', '{mode}', false, true).desc"))!);
        // Cmd+V in insert mode pastes the clipboard register through nvim's paste.
        await api.ExecLuaAsync("vim.fn.setreg('+', 'pasted') return 1");
        t.Session.Input("i<D-v><Esc>");
        var until = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < until && !((string?)await api.ExecLuaAsync("return vim.fn.getline(1)") ?? "").Contains("pasted")) await Task.Delay(50);
        Assert.Equal("pasted", await api.ExecLuaAsync("return vim.fn.getline(1)"));
    }
}
