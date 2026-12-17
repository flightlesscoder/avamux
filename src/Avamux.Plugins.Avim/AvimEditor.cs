using Avalonia.Controls;
using Avamux.Neovim;
using Avamux.Neovim.Editing;
using Avamux.Neovim.Rpc;

namespace Avamux.Plugins.Avim;

/// <summary>avim as an editor for avamux's places (Settings → Editors): each editor is an nvim of its own.</summary>
internal sealed class AvimEditorProvider(AvimHost host) : IEditorProvider
{
    public string Id => "avim";
    public string Title => "avim (Neovim)";

    public IEmbeddedEditor Create(EditorRequest request)
    {
        var (session, started) = host.Pool.Take(request.Place);
        return new AvimEditor(host, request, session, started);
    }
}

/// <summary>
/// One of avamux's places edited in an nvim of its own. avamux owns the text: nvim edits a copy in a buffer bound
/// by the Lua module (<c>require("avamux").open</c>), and <see cref="BufferSync"/> keeps avamux's copy in step.
/// :w hands the text to the place (<see cref="SaveRequested"/>); quitting nvim tells the place how it was closed
/// (<see cref="CloseRequested"/>); nvim ending any other way is a failure (<see cref="Failed"/>) and the text is kept.
/// </summary>
internal sealed class AvimEditor : IEmbeddedEditor, IEditorExtras
{
    private static int _nextId;

    private readonly AvimHost _host;
    private EditorRequest _request;
    private readonly NeovimSession _session;
    private readonly NeovimView _nvim;
    private readonly AvimEditorView _view;
    private BufferSync _sync;
    private string _saved;
    private long _buf = -1;
    private bool _written, _disposed, _readOnly;
    private EditorClose? _leaving;

    public AvimEditor(AvimHost host, EditorRequest request, NeovimSession session, bool started)
    {
        Id = Interlocked.Increment(ref _nextId);
        _host = host;
        _request = request;
        _session = session;
        _sync = new BufferSync(request.Text);
        _saved = request.Modified ? "\0unsaved" : request.Text;
        _readOnly = request.ReadOnly;
        _nvim = host.NewView();
        _view = new AvimEditorView(this, host, _nvim);
        session.RequestHandler = OnRequestAsync;
        session.Notified += OnNotified;
        session.Ended += OnEnded;
        if (started)
        {
            _nvim.Attach(session);
            _nvim.SyncSize();
        }
        else _nvim.Start(session);
        host.Editors.Add(this);
        _ = OpenAsync();
    }

    public int Id { get; }
    public string Place => _request.Place;
    public string Title => _request.Title.Length > 0 ? _request.Title : _request.FilePath is { } p ? Path.GetFileName(p) : _request.Place;
    public NeovimSession Session => _session;
    /// <summary>Whether the text is in nvim (the buffer is bound).</summary>
    public bool IsOpen => _buf >= 0;

    public string ProviderId => "avim";
    public object Control => _view;

    public string Text
    {
        get => _sync.Text;
        set
        {
            value ??= "";
            if (!IsOpen)
            {
                if (value == _sync.Text) return;
                _sync = new BufferSync(value);
                TextChanged?.Invoke();
                return;
            }
            if (_sync.Prepare(value) is not { } change) return;
            Send(change);
            TextChanged?.Invoke();
        }
    }

    public event Action? TextChanged;
    public event Action<string>? SaveRequested;
    public event Action<EditorClose>? CloseRequested;
    public event Action<string>? Failed;

    public string SelectedText
    {
        get
        {
            if (!IsOpen || _session.Api is not { } api) return "";
            try
            {
                var t = api.ExecLuaAsync("return require('avamux').selection(...)", _buf);
                return t.Wait(TimeSpan.FromMilliseconds(300)) ? t.Result as string ?? "" : "";
            }
            catch { return ""; }
        }
    }

    public void ReplaceSelection(string text)
    {
        if (!IsOpen) { Text += text; return; }
        _session.Api?.Channel.Notify("nvim_exec_lua", "require('avamux').replace_selection(...)", new object?[] { _buf, text });
    }

    public bool IsReadOnly
    {
        get => _readOnly;
        set
        {
            if (_readOnly == value) return;
            _readOnly = value;
            if (IsOpen)
                _session.Api?.Channel.Notify("nvim_exec_lua", "local b, ro = ... vim.bo[b].modifiable = not ro vim.bo[b].readonly = ro", new object?[] { _buf, value });
        }
    }

    public bool IsModified => Text != _saved;

    public void MarkSaved()
    {
        _saved = Text;
        if (IsOpen) _session.Api?.Channel.Notify("nvim_exec_lua", "require('avamux').mark_saved(...)", new object?[] { _buf });
    }

    public bool Focus() => _nvim.Focus();

    /// <summary>Waits for nvim, then puts the text in a buffer bound to this editor.</summary>
    private async Task OpenAsync()
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (_session.State is SessionState.NotStarted or SessionState.Starting && DateTime.UtcNow < until && !_disposed) await Task.Delay(20);
        if (_disposed || _session.State != SessionState.Running || _session.Api is not { } api) return; // OnEnded reports it
        try
        {
            // nvim answers requests while it is still starting (its own vim.wait calls), before --cmd has loaded
            // avamux's module: wait for VimEnter.
            while (MsgPack.ToLong(await api.ExecLuaAsync("return vim.v.vim_did_enter")) != 1)
            {
                if (_disposed) return;
                if (DateTime.UtcNow > until) { Fail("Neovim did not finish starting in 30 seconds."); return; }
                await Task.Delay(20);
            }
            await api.ExecLuaAsync("local place = ... local g = vim.g.avamux or {} g.place = place vim.g.avamux = g", _request.Place);
            var sent = _sync;
            var o = new Dictionary<string, object?>
            {
                ["lines"] = _sync.Lines.ToArray(),
                ["path"] = _request.FilePath,
                ["name"] = Name(),
                ["filetype"] = _request.FileType,
                ["readonly"] = _readOnly,
                ["line"] = _request.Line,
                ["insert"] = _request.StartInsert,
                ["modified"] = _request.Modified,
                ["actions"] = _request.Actions.Count > 0 ? _request.Actions.ToArray() : null,
            };
            foreach (var k in o.Where(p => p.Value is null).Select(p => p.Key).ToList()) o.Remove(k);
            var r = await api.ExecLuaAsync("return require('avamux').open(...)", Id, o) as object?[];
            if (_disposed) return;
            var wanted = _sync.Text;
            _sync = sent;
            _sync.Started(MsgPack.ToLong(r?.ElementAtOrDefault(1)));
            _buf = MsgPack.ToLong(r?.ElementAtOrDefault(0), -1);
            // Text set while the buffer was being made goes to nvim now.
            if (wanted != _sync.Text) Text = wanted;
            SendWords();
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            _host.Context.Log($"avim: could not open {Title} in nvim: {ex.Message}");
            Fail("avim could not open the text in Neovim: " + ex.Message);
        }
    }

    /// <summary>The buffer's name when there is no file: avamux://&lt;place&gt;/&lt;title&gt;.</summary>
    private string Name()
    {
        var t = string.Concat((_request.Title.Length > 0 ? _request.Title : "text").Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '-'));
        return $"{_request.Place}/{Id}/{t}";
    }

    private void Send(LocalChange change)
    {
        var all = change.ExpectedTick < 0;
        _session.Api?.Channel.Notify("nvim_exec_lua", "require('avamux').apply(...)", new object?[]
        {
            Id, _buf, change.Seq, change.ExpectedTick, change.First, change.Last, all ? Array.Empty<string>() : change.Lines.ToArray(),
            all ? change.AllLines.ToArray() : Array.Empty<string>(),
        });
    }

    private void OnNotified(string method, object?[] args)
    {
        if (_disposed || args.Length == 0 || MsgPack.ToLong(args[0]) != Id) return;
        // Between pages (Reload) the old buffer's last words are not about this text.
        if (!IsOpen && method is "avamux_lines" or "avamux_tick" or "avamux_full" or "avamux_applied" or "avamux_view") return;
        switch (method)
        {
            case "avamux_view" when args.Length >= 3:
                ViewMoved?.Invoke((int)MsgPack.ToLong(args[1]), (int)MsgPack.ToLong(args[2]));
                break;
            case "avamux_lines" when args.Length >= 5:
                if (_sync.ApplyLines(MsgPack.ToLong(args[1]), (int)MsgPack.ToLong(args[2]), (int)MsgPack.ToLong(args[3]), Strings(args[4])))
                    TextChanged?.Invoke();
                break;
            case "avamux_tick" when args.Length >= 2:
                _sync.ApplyTick(MsgPack.ToLong(args[1]));
                break;
            case "avamux_full" when args.Length >= 3:
                _sync.ApplyFull(MsgPack.ToLong(args[1]), Strings(args[2]));
                TextChanged?.Invoke();
                break;
            case "avamux_applied" when args.Length >= 3:
                _sync.Applied((int)MsgPack.ToLong(args[1]), MsgPack.ToLong(args[2]));
                break;
            case "avamux_refused":
                // The user typed in the same moment: send the whole text instead (avamux's text wins).
                if (_sync.LastPending is { } last) Send(last with { ExpectedTick = -1 });
                break;
        }
    }

    private static List<string> Strings(object? v) => (v as object?[] ?? []).Select(x => x as string ?? MsgPack.Describe(x)).ToList();

    private Task<object?> OnRequestAsync(string method, object?[] args)
    {
        if (method is "avamux_write" or "avamux_leave" or "avamux_action")
        {
            if (args.Length == 0 || MsgPack.ToLong(args[0]) != Id) return Task.FromException<object?>(new InvalidOperationException("Not this editor's buffer."));
            return _host.OnUi<object?>(() => Task.FromResult(method switch
            {
                "avamux_write" => Write(Strings(args.ElementAtOrDefault(1))),
                "avamux_action" => Act(args),
                _ => Leave(args),
            }));
        }
        return AvimRpc.HandleAsync(_host.Context, method, args);
    }

    private object? Write(List<string> lines)
    {
        if (_disposed) return "the editor was closed";
        var before = _sync.Text;
        _sync.ApplyFull(_sync.Tick, lines);
        var text = BufferSync.Join(lines, _sync.Crlf, _sync.FinalNewline);
        if (_sync.Text != before) TextChanged?.Invoke();
        try { SaveRequested?.Invoke(text); }
        catch (Exception ex) { return ex.Message; }
        _saved = text;
        _written = true;
        return true;
    }

    /// <summary>An action of the request's Actions asked for from inside nvim, with nvim's selection then.</summary>
    private object? Act(object?[] args)
    {
        if (_disposed || ActionHandler is not { } handler) return false;
        var name = args.ElementAtOrDefault(1) as string ?? "";
        var arg = args.ElementAtOrDefault(2) as string is { Length: > 0 } a ? a : null;
        var (start, length) = args.ElementAtOrDefault(3) is object?[] { Length: 4 } r
            ? Span((int)MsgPack.ToLong(r[0]), (int)MsgPack.ToLong(r[1]), (int)MsgPack.ToLong(r[2]), (int)MsgPack.ToLong(r[3]))
            : (0, 0);
        try { return handler(new EditorAction(name, arg, start, length)); }
        catch (Exception ex)
        {
            _host.Context.Log($"avim: the {name} action failed: {ex.Message}");
            return false;
        }
    }

    // ---- positions: nvim counts lines from 1 and bytes (UTF-8) from 0; avamux counts characters (UTF-16) ----

    // Positions go by the text as avamux has it, avamux's changes on their way included: nvim makes those before it
    // reads anything sent after them.
    private (List<string> Lines, int Newline) Layout()
    {
        var (lines, crlf, _) = BufferSync.Split(Text);
        return (lines, crlf ? 2 : 1);
    }

    /// <summary>The offset in <see cref="Text"/> of a line (from 1) and a byte in it (from 0).</summary>
    internal int OffsetOf(int line, int bytes)
    {
        var (lines, Newline) = Layout();
        if (lines.Count == 0) return 0;
        line = Math.Clamp(line, 1, lines.Count);
        var offset = 0;
        for (var i = 0; i < line - 1; i++) offset += lines[i].Length + Newline;
        return offset + CharsOf(lines[line - 1], bytes);
    }

    private static int CharsOf(string line, int bytes)
    {
        if (bytes <= 0) return 0;
        var utf8 = System.Text.Encoding.UTF8.GetBytes(line);
        return System.Text.Encoding.UTF8.GetCharCount(utf8, 0, Math.Min(bytes, utf8.Length));
    }

    /// <summary>A line (from 1) and byte (from 0) for an offset in <see cref="Text"/>.</summary>
    internal (int Line, int Byte) PositionOf(int offset)
    {
        var (lines, Newline) = Layout();
        if (lines.Count == 0) return (1, 0);
        offset = Math.Max(0, offset);
        for (var i = 0; i < lines.Count; i++)
        {
            if (offset <= lines[i].Length || i == lines.Count - 1)
                return (i + 1, System.Text.Encoding.UTF8.GetByteCount(lines[i].AsSpan(0, Math.Min(offset, lines[i].Length))));
            offset -= lines[i].Length + Newline;
            if (offset < 0) return (i + 1, System.Text.Encoding.UTF8.GetByteCount(lines[i]));
        }
        return (lines.Count, 0);
    }

    private (int Start, int Length) Span(int sl, int sc, int el, int ec)
    {
        var start = OffsetOf(sl, sc);
        return (start, Math.Max(0, OffsetOf(el, ec) - start));
    }

    // ---- IEditorExtras ----

    public Func<EditorAction, bool>? ActionHandler { get; set; }
    public event Action<int, int>? ViewMoved;

    private object?[]? _words;

    public void Complete(IReadOnlyList<EditorWord> words)
    {
        _words = words.Select(w => (object?)new object?[] { w.Word, w.Kind }).ToArray();
        SendWords();
    }

    private void SendWords()
    {
        if (IsOpen && _words is not null) _session.Api?.Channel.Notify("nvim_exec_lua", "require('avamux').words(...)", new object?[] { _buf, _words });
    }

    public void ScrollTo(int topLine)
    {
        if (IsOpen) _session.Api?.Channel.Notify("nvim_exec_lua", "require('avamux').scroll(...)", new object?[] { _buf, topLine });
    }

    public async Task<(int Start, int Length)?> SelectionAsync()
    {
        if (!IsOpen || _session.Api is not { } api) return null;
        try
        {
            if (await api.ExecLuaAsync("return require('avamux').range()") is not object?[] { Length: 4 } r) return null;
            return Span((int)MsgPack.ToLong(r[0]), (int)MsgPack.ToLong(r[1]), (int)MsgPack.ToLong(r[2]), (int)MsgPack.ToLong(r[3]));
        }
        catch { return null; }
    }

    public void Select(int start, int length)
    {
        if (!IsOpen) return;
        var (sl, sc) = PositionOf(start);
        object? el = null, ec = null;
        if (length > 0)
        {
            // nvim's visual selection includes its last character: the one before the end.
            var text = Text;
            var last = Math.Min(start + length, text.Length) - 1;
            if (last > 0 && char.IsLowSurrogate(text[last])) last--;
            if (text[last] == '\n') last = Math.Max(start, last - (last > 0 && text[last - 1] == '\r' ? 2 : 1));
            (var l, var b) = PositionOf(last);
            (el, ec) = (l, b);
        }
        _session.Api?.Channel.Notify("nvim_exec_lua", "require('avamux').select(...)", new object?[] { _buf, sl, sc, el, ec });
    }

    public bool Reload(EditorRequest request)
    {
        if (_disposed || _session.State != SessionState.Running) return false;
        _request = request;
        _buf = -1;
        _sync = new BufferSync(request.Text);
        _saved = request.Modified ? "\0unsaved" : request.Text;
        _readOnly = request.ReadOnly;
        _written = false;
        _ = OpenAsync();
        TextChanged?.Invoke();
        return true;
    }

    private object? Leave(object?[] args)
    {
        var code = MsgPack.ToLong(args.ElementAtOrDefault(1));
        var modified = args.ElementAtOrDefault(2) is true;
        _leaving = code != 0 ? EditorClose.Cancelled : modified ? EditorClose.Discarded : _written ? EditorClose.Saved : EditorClose.Closed;
        return true;
    }

    private void OnEnded(SessionEnd end)
    {
        if (_disposed) return;
        if (_leaving is { } how) { CloseRequested?.Invoke(how); return; }
        var detail = end.Stderr.Count > 0 ? " " + string.Join(" ", end.Stderr.TakeLast(3)) : "";
        Fail(end.Message + detail);
    }

    private void Fail(string why)
    {
        _buf = -1;
        Failed?.Invoke(why);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session.Notified -= OnNotified;
        _session.Ended -= OnEnded;
        _host.Editors.Remove(this);
        _host.ForgetView(_nvim);
        _view.Children.Clear();
        _ = StopAsync();
    }

    private async Task StopAsync()
    {
        try { await _session.DisposeAsync(); }
        catch (Exception ex) { _host.Context.Log("avim: stopping an editor's nvim: " + ex.Message); }
    }
}

/// <summary>What an avim editor shows: its nvim view. It takes the keys avamux would (F6, Ctrl+Tab …) as the avim page does.</summary>
internal sealed class AvimEditorView : Panel, IKeyCapturingView
{
    private readonly AvimHost _host;

    public AvimEditorView(AvimEditor editor, AvimHost host, NeovimView view)
    {
        Editor = editor;
        _host = host;
        Children.Add(view);
        MinHeight = 60;
    }

    public AvimEditor Editor { get; }
    public bool WantsKey(string gesture) => _host.WantsKey(gesture);
}
