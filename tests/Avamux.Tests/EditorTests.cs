extern alias avim;

using System.Collections.Concurrent;
using Avamux.Core;
using Avamux.Core.Config;
using Avamux.Core.Editing;
using Avamux.Neovim.Editing;
using Avamux.Neovim.Rpc;
using Avamux.Plugins;
using Shims = avim::Avamux.Plugins.Avim.Shims;

namespace Avamux.Tests;

public sealed class BufferSyncTests
{
    [Fact]
    public void LineEndsAndTheFinalNewlineSurviveTheRoundTrip()
    {
        foreach (var text in new[] { "", "a", "a\n", "a\nb", "a\r\nb\r\n", "\n\n" })
        {
            var s = new BufferSync(text);
            Assert.Equal(text, s.Text);
        }
        var crlf = new BufferSync("one\r\ntwo\r\n");
        Assert.Equal(["one", "two"], crlf.Lines);
        Assert.True(crlf.Crlf);
        Assert.True(crlf.FinalNewline);
    }

    [Fact]
    public void TheUsersEditsApplyInOrderAndOldOnesAreIgnored()
    {
        var s = new BufferSync("a\nb\nc");
        s.Started(3);
        Assert.True(s.ApplyLines(4, 1, 2, ["B", "B2"]));
        Assert.Equal("a\nB\nB2\nc", s.Text);
        Assert.False(s.ApplyLines(4, 0, 1, ["x"]));      // not newer
        Assert.True(s.ApplyLines(5, 3, 4, []));           // delete the last line
        Assert.Equal("a\nB\nB2", s.Text);
        Assert.True(s.ApplyLines(6, 3, 3, ["d"]));        // append
        Assert.Equal("a\nB\nB2\nd", s.Text);
        Assert.False(s.ApplyLines(7, 9, 10, ["out of range"]));
        s.ApplyTick(9);
        Assert.Equal(9, s.Tick);
    }

    [Fact]
    public void AvamuxsChangesSendTheSmallestRangeAndCountOnceConfirmed()
    {
        var s = new BufferSync("a\nb\nc\nd\n");
        s.Started(2);
        var c = s.Prepare("a\nB\nc\nd\n")!;
        Assert.Equal((1, 2), (c.First, c.Last));
        Assert.Equal(["B"], c.Lines);
        Assert.Equal(2, c.ExpectedTick);
        Assert.Equal("a\nB\nc\nd\n", s.Text);           // shown at once
        Assert.Equal("a\nb\nc\nd\n", s.ShadowText);     // nvim has not said yet
        // A second change before the first is confirmed cannot be checked against a tick: it goes whole.
        var c2 = s.Prepare("a\nB\nc\n")!;
        Assert.Equal(-1, c2.ExpectedTick);
        s.Applied(c.Seq, 3);
        Assert.Equal(1, s.PendingCount);
        s.Applied(c2.Seq, 4);
        Assert.Equal(0, s.PendingCount);
        Assert.Equal("a\nB\nc\n", s.ShadowText);
        Assert.Equal(4, s.Tick);
        Assert.Null(s.Prepare("a\nB\nc\n"));
    }

    [Fact]
    public void InsertingAndDeletingLinesFindsTheRange()
    {
        var s = new BufferSync("x\ny");
        var ins = s.Prepare("x\nnew\ny")!;
        Assert.Equal((1, 1), (ins.First, ins.Last));
        Assert.Equal(["new"], ins.Lines);
        s.Applied(ins.Seq, 1);
        var del = s.Prepare("x\ny")!;
        Assert.Equal((1, 2), (del.First, del.Last));
        Assert.Empty(del.Lines);
    }
}

public sealed class EditorServiceTests
{
    private sealed class FakeEditor(string provider, EditorRequest r) : IEmbeddedEditor
    {
        public string ProviderId => provider;
        public object Control => this;
        public string Text { get; set; } = r.Text;
        public event Action? TextChanged { add { } remove { } }
        public string SelectedText => "";
        public void ReplaceSelection(string text) { }
        public bool IsReadOnly { get; set; }
        public bool IsModified => false;
        public void MarkSaved() { }
        public bool Focus() => false;
        public event Action<string>? SaveRequested { add { } remove { } }
        public event Action<EditorClose>? CloseRequested { add { } remove { } }
        public event Action<string>? Failed { add { } remove { } }
        public void Dispose() { }
    }

    private sealed class FakeProvider(string id, bool fails = false) : IEditorProvider
    {
        public string Id => id;
        public string Title => id;
        public IEmbeddedEditor Create(EditorRequest request) => fails ? throw new InvalidOperationException("no nvim") : new FakeEditor(id, request);
    }

    [Fact]
    public void PlacesFollowTheDefaultUnlessTheyNameTheirOwn()
    {
        var e = new EditorSettings();
        Assert.Equal("built-in", e.For("wiki"));
        e.Default = "avim";
        Assert.Equal("avim", e.For("commit"));
        e.Commit = "built-in";
        Assert.Equal("built-in", e.For("commit"));
        e.Commit = "default";
        Assert.Equal("avim", e.For("commit"));
        e.Plugins = "built-in";
        Assert.Equal("built-in", e.For("writing-chapters")); // a plugin's own word follows editor.plugins
    }

    [Fact]
    public void TheChosenEditorIsUsedAndAMissingOrFailingOneGivesWayToTheBuiltInOne()
    {
        var root = Directory.CreateTempSubdirectory("avamux-editors-");
        try
        {
            using var config = new ConfigService(new AppPaths(Path.Combine(root.FullName, "data"), root.FullName, root.FullName));
            var plugins = new List<IEditorProvider>();
            var service = new EditorService(config, () => plugins) { BuiltIn = new FakeProvider(EditorService.BuiltInId) };
            var request = new EditorRequest { Place = EditorPlaces.Files, Text = "hi" };

            Assert.Equal("built-in", service.Create(request).ProviderId);
            config.Settings.Editor.Files = "avim";
            Assert.Equal("built-in", service.Create(request).ProviderId);   // avim is not there
            plugins.Add(new FakeProvider("avim"));
            var made = service.Create(request);
            Assert.Equal("avim", made.ProviderId);
            Assert.Equal("hi", made.Text);
            Assert.Equal("built-in", service.Create(request, providerId: "built-in").ProviderId);
            plugins[0] = new FakeProvider("avim", fails: true);
            Assert.Equal("built-in", service.Create(request).ProviderId);   // it threw
            Assert.Equal(["built-in", "avim"], service.Providers().Select(p => p.Id));
        }
        finally { root.Delete(true); }
    }
}

/// <summary>avamux's Lua module in a real nvim: the buffer binding, :w, quitting, and :Avamux.</summary>
public sealed class AvamuxLuaModuleTests
{
    private sealed class Rig : IAsyncDisposable
    {
        public readonly DirectoryInfo Dir = Directory.CreateTempSubdirectory("avim-lua-");
        public TestNvim Nvim = null!;
        public BufferSync Sync = new("");
        public readonly ConcurrentQueue<(string Method, object?[] Args)> Requests = new();
        public readonly List<string> Notes = [];
        public readonly ConcurrentQueue<string[]> Runs = new();
        public readonly ConcurrentQueue<(long Top, long Line)> Views = new();
        public long Buf;

        public static async Task<Rig> StartAsync(string text, string? path = null, string filetype = "")
        {
            var rig = new Rig();
            var lua = Shims.Bootstrap(Shims.ExtractRuntime(rig.Dir.FullName), "9.9.9", "commit");
            rig.Nvim = new TestNvim(new NvimStartOptions { Clean = true, Args = ["-n", "-i", "NONE", "--cmd", "lua " + lua] });
            rig.Nvim.Session.Notified += rig.OnNote;
            rig.Nvim.Session.RequestHandler = (m, a) =>
            {
                rig.Requests.Enqueue((m, a));
                return Task.FromResult<object?>(m == "avamux_command" ? "pong" : true);
            };
            await rig.Nvim.Session.StartAsync(60, 12);
            rig.Sync = new BufferSync(text);
            var o = new Dictionary<string, object?>
            {
                ["lines"] = rig.Sync.Lines.ToArray(), ["path"] = path, ["name"] = "commit/1/COMMIT_EDITMSG", ["filetype"] = filetype,
            };
            var r = (object?[])(await rig.Nvim.Session.Api!.ExecLuaAsync("return require('avamux').open(...)", 1L, o))!;
            rig.Buf = MsgPack.ToLong(r[0]);
            rig.Sync.Started(MsgPack.ToLong(r[1]));
            return rig;
        }

        private void OnNote(string method, object?[] a)
        {
            lock (Notes) Notes.Add(method);
            if (method == "avamux_view") Views.Enqueue((MsgPack.ToLong(a[1]), MsgPack.ToLong(a[2])));
            if (method == "avamux_run") Runs.Enqueue((a[0] as object?[] ?? []).Select(x => (string)x!).ToArray());
            List<string> L(object? v) => (v as object?[] ?? []).Select(x => (string)x!).ToList();
            lock (Sync)
            {
                switch (method)
                {
                    case "avamux_lines": Sync.ApplyLines(MsgPack.ToLong(a[1]), (int)MsgPack.ToLong(a[2]), (int)MsgPack.ToLong(a[3]), L(a[4])); break;
                    case "avamux_tick": Sync.ApplyTick(MsgPack.ToLong(a[1])); break;
                    case "avamux_applied": Sync.Applied((int)MsgPack.ToLong(a[1]), MsgPack.ToLong(a[2])); break;
                    case "avamux_full": Sync.ApplyFull(MsgPack.ToLong(a[1]), L(a[2])); break;
                }
            }
        }

        public string Text { get { lock (Sync) return Sync.Text; } }

        public async Task<string> BufferText() =>
            string.Join("\n", ((object?[])(await Nvim.Session.Api!.ExecLuaAsync("return vim.api.nvim_buf_get_lines(...)", Buf, 0L, -1L, false))!).Cast<string>());

        public void Send(LocalChange c, long? tick = null) => Nvim.Session.Api!.Channel.Notify("nvim_exec_lua", "require('avamux').apply(...)",
            new object?[] { 1L, Buf, c.Seq, tick ?? c.ExpectedTick, c.First, c.Last, c.Lines.ToArray(), c.AllLines.ToArray() });

        public async ValueTask DisposeAsync()
        {
            await Nvim.DisposeAsync();
            try { Dir.Delete(true); } catch (IOException) { }
        }
    }

    [NvimFact]
    public async Task TypingInNvimReachesAvamuxsCopyAndAvamuxsChangesReachNvim()
    {
        await using var rig = await Rig.StartAsync("first\nsecond\n");
        Assert.Equal("first\nsecond", await rig.BufferText());
        Assert.Equal("acwrite", await rig.Nvim.Session.Api!.ExecLuaAsync("return vim.bo.buftype"));
        Assert.Equal("commit", await rig.Nvim.Session.Api!.ExecLuaAsync("return vim.g.avamux.place"));

        rig.Nvim.Session.Input("ggOnew line<Esc>");
        await rig.Nvim.WaitAsync(() => rig.Text == "new line\nfirst\nsecond\n");

        LocalChange change;
        lock (rig.Sync) change = rig.Sync.Prepare("new line\nFIRST\nsecond\n")!;
        rig.Send(change);
        await rig.Nvim.WaitAsync(() => { lock (rig.Sync) return rig.Sync.PendingCount == 0; });
        Assert.Equal("new line\nFIRST\nsecond", await rig.BufferText());
        Assert.Equal("new line\nFIRST\nsecond\n", rig.Text);

        // Worked out against a tick nvim has left behind: refused, and nothing changes.
        lock (rig.Sync) change = rig.Sync.Prepare("stale\n")!;
        rig.Send(change, tick: 1);
        await rig.Nvim.WaitAsync(() => { lock (rig.Notes) return rig.Notes.Contains("avamux_refused"); });
        Assert.Equal("new line\nFIRST\nsecond", await rig.BufferText());
        // Sent whole instead, it goes through.
        rig.Send(change, tick: -1);
        await rig.Nvim.WaitAsync(() => { lock (rig.Sync) return rig.Sync.PendingCount == 0; });
        Assert.Equal("stale", await rig.BufferText());
    }

    [NvimFact]
    public async Task WritingHandsTheTextToAvamuxAndQuittingSaysHow()
    {
        await using var rig = await Rig.StartAsync("msg", filetype: "gitcommit");
        Assert.Equal("gitcommit", await rig.Nvim.Session.Api!.ExecLuaAsync("return vim.bo.filetype"));
        rig.Nvim.Session.Input("A more<Esc>:w<CR>");
        await rig.Nvim.WaitAsync(() => rig.Requests.Any(r => r.Method == "avamux_write"));
        var write = rig.Requests.First(r => r.Method == "avamux_write");
        Assert.Equal(1L, MsgPack.ToLong(write.Args[0]));
        Assert.Equal(["msg more"], ((object?[])write.Args[1]!).Cast<string>());
        await rig.Nvim.WaitAsync(() => rig.Nvim.Session.Api!.ExecLuaAsync("return vim.bo.modified").Result is false);

        rig.Nvim.Session.Input("x:cq<CR>");
        await rig.Nvim.WaitAsync(() => rig.Requests.Any(r => r.Method == "avamux_leave"));
        var leave = rig.Requests.First(r => r.Method == "avamux_leave");
        Assert.Equal(1L, MsgPack.ToLong(leave.Args[1]));   // :cq's exit code
        Assert.Equal(true, leave.Args[2]);                  // still modified
    }

    [NvimFact]
    public async Task ARealFileStaysThatFileButAvamuxWritesIt()
    {
        await using var rig = await Rig.StartAsync("from avamux\n", path: null);
        var file = Path.Combine(rig.Dir.FullName, "notes.md");
        await File.WriteAllTextAsync(file, "on disk\n");
        var o = new Dictionary<string, object?> { ["lines"] = new[] { "from avamux" }, ["path"] = file };
        var r = (object?[])(await rig.Nvim.Session.Api!.ExecLuaAsync("return require('avamux').open(...)", 2L, o))!;
        Assert.Equal("", await rig.Nvim.Session.Api!.ExecLuaAsync("return vim.bo.buftype"));
        Assert.Equal("markdown", await rig.Nvim.Session.Api!.ExecLuaAsync("return vim.bo.filetype"));
        Assert.Equal(true, await rig.Nvim.Session.Api!.ExecLuaAsync("return vim.bo.modified")); // differs from the file
        rig.Nvim.Session.Input(":w<CR>");
        await rig.Nvim.WaitAsync(() => rig.Requests.Any(x => x.Method == "avamux_write" && MsgPack.ToLong(x.Args[0]) == 2));
        Assert.Equal("on disk\n", await File.ReadAllTextAsync(file)); // avamux writes it, not nvim
        Assert.NotNull(r);
    }

    [NvimFact]
    public async Task FilesNvimReadsGoOnRecentButAPlacesOwnFileDoesNot()
    {
        await using var rig = await Rig.StartAsync("");
        var own = Path.Combine(rig.Dir.FullName, "own.txt");
        var other = Path.Combine(rig.Dir.FullName, "other.txt");
        await File.WriteAllTextAsync(own, "own\n");
        await File.WriteAllTextAsync(other, "other\n");
        await rig.Nvim.Session.Api!.ExecLuaAsync("return require('avamux').open(...)", 2L, new Dictionary<string, object?> { ["lines"] = new[] { "own" }, ["path"] = own });
        await rig.Nvim.Session.Api!.CommandAsync("edit " + other);
        await rig.Nvim.WaitAsync(() => !rig.Runs.IsEmpty);
        Assert.Equal(["recent", "add", other, "--as", "avim"], Assert.Single(rig.Runs));
        // Switched off in the settings: nothing.
        await rig.Nvim.Session.Api!.ExecLuaAsync("local t = vim.g.avamux t.recent = false vim.g.avamux = t");
        await rig.Nvim.Session.Api!.CommandAsync("edit " + own);
        await Task.Delay(300);
        Assert.Single(rig.Runs);
    }

    [NvimFact]
    public async Task SelectionsAndPlacesGoBothWaysInBytesAndTheViewIsReported()
    {
        await using var rig = await Rig.StartAsync(string.Join("\n", Enumerable.Range(1, 60).Select(i => i == 2 ? "héllo wörld" : "line " + i)));
        var api = rig.Nvim.Session.Api!;
        // A selection of "wörld" on line 2 (bytes, as nvim counts): from 7 to its "d" at 12; range() gives the end after it, 13.
        await api.ExecLuaAsync("require('avamux').select(...)", rig.Buf, 2L, 7L, 2L, 12L);
        var r = ((object?[])(await api.ExecLuaAsync("return require('avamux').range()"))!).Select(x => MsgPack.ToLong(x)).ToArray();
        Assert.Equal([2L, 7L, 2L, 13L], r);
        Assert.Equal("wörld", await api.ExecLuaAsync("return require('avamux').selection(...)", rig.Buf));
        // Only the cursor: an empty range there.
        await api.ExecLuaAsync("require('avamux').select(...)", rig.Buf, 3L, 2L);
        r = ((object?[])(await api.ExecLuaAsync("return require('avamux').range()"))!).Select(x => MsgPack.ToLong(x)).ToArray();
        Assert.Equal([3L, 2L, 3L, 2L], r);
        Assert.Equal("n", await api.ExecLuaAsync("return vim.fn.mode()"));
        // Scrolling puts the line at the top, and the view is reported.
        await api.ExecLuaAsync("require('avamux').scroll(...)", rig.Buf, 30L);
        Assert.Equal(30L, MsgPack.ToLong(await api.ExecLuaAsync("return vim.fn.line('w0')")));
        await rig.Nvim.WaitAsync(() => rig.Views.Any(v => v.Top == 30));
    }

    [NvimFact]
    public async Task OpeningOtherTextForTheSameEditorLetsGoOfTheOldBuffer()
    {
        await using var rig = await Rig.StartAsync("first");
        var api = rig.Nvim.Session.Api!;
        var r = (object?[])(await api.ExecLuaAsync("return require('avamux').open(...)", 1L, new Dictionary<string, object?> { ["lines"] = new[] { "second" }, ["name"] = "x/1/two", ["actions"] = new[] { "follow" } }))!;
        var buf = MsgPack.ToLong(r[0]);
        Assert.Equal(0L, MsgPack.ToLong(await api.ExecLuaAsync("return vim.api.nvim_buf_is_valid(...) and 1 or 0", rig.Buf)));
        Assert.Equal("second", await api.ExecLuaAsync("return vim.api.nvim_get_current_line()"));
        // The place's keys are mapped in the new buffer: gf asks avamux, and avamux said no, so nothing else happens.
        rig.Nvim.Session.Input("gf");
        await rig.Nvim.WaitAsync(() => rig.Requests.Any(q => q.Method == "avamux_action"));
        var ask = rig.Requests.First(q => q.Method == "avamux_action");
        Assert.Equal("follow", ask.Args[1]);
        Assert.Equal([1L, 0L, 1L, 0L], ((object?[])ask.Args[3]!).Select(x => MsgPack.ToLong(x)));
        Assert.Equal(buf, MsgPack.ToLong(await api.ExecLuaAsync("return vim.api.nvim_get_current_buf()")));
    }

    [NvimFact]
    public async Task TheAvamuxCommandAsksAvamux()
    {
        await using var rig = await Rig.StartAsync("");
        await rig.Nvim.Session.Api!.CommandAsync("Avamux app ping");
        var call = rig.Requests.First(r => r.Method == "avamux_command");
        Assert.Equal(["app", "ping"], ((object?[])((object?[])call.Args)[0]!).Cast<string>());
        Assert.Equal("pong", await rig.Nvim.Session.Api!.ExecLuaAsync("return require('avamux').command('app', 'ping')"));
    }
}
