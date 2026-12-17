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
internal sealed class AvimEditor : IEmbeddedEditor
{
    private static int _nextId;

    private readonly AvimHost _host;
    private readonly EditorRequest _request;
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
        switch (method)
        {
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
        if (method is "avamux_write" or "avamux_leave")
        {
            if (args.Length == 0 || MsgPack.ToLong(args[0]) != Id) return Task.FromException<object?>(new InvalidOperationException("Not this editor's buffer."));
            return _host.OnUi<object?>(() => Task.FromResult(method == "avamux_write" ? Write(Strings(args.ElementAtOrDefault(1))) : Leave(args)));
        }
        return AvimRpc.HandleAsync(_host.Context, method, args);
    }

    private object? Write(List<string> lines)
    {
        if (_disposed) return "the editor was closed";
        _sync.ApplyFull(_sync.Tick, lines);
        var text = BufferSync.Join(lines, _sync.Crlf, _sync.FinalNewline);
        try { SaveRequested?.Invoke(text); }
        catch (Exception ex) { return ex.Message; }
        _saved = text;
        _written = true;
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
