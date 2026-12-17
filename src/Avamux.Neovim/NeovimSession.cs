using System.Diagnostics;
using Avamux.Neovim.Grid;
using Avamux.Neovim.Images;
using Avamux.Neovim.Redraw;
using Avamux.Neovim.Rpc;

namespace Avamux.Neovim;

public enum SessionState { NotStarted, Starting, Running, Exited, Failed }

/// <summary>Why a session ended or could not start, for the page's error strip.</summary>
public sealed record SessionEnd(SessionState State, int? ExitCode, string Message, IReadOnlyList<string> Stderr, string? CorruptOutput = null);

/// <summary>
/// One nvim: the process, the RPC channel and the UI model (FVim's module-level Nvim and states, as one instance per
/// view). Redraw events are parsed on the reader thread and kept until nvim's "flush"; each flushed batch is then
/// applied to <see cref="Model"/> on the thread <c>dispatch</c> runs actions on (the UI thread), and
/// <see cref="Redrawn"/> is raised there.
/// </summary>
public sealed class NeovimSession : IAsyncDisposable
{
    private readonly Action<Action> _dispatch;
    private readonly List<RedrawEvent> _pending = new(1024);
    private readonly object _batchLock = new();
    private List<List<RedrawEvent>> _batches = [];
    private bool _dispatchQueued;
    private NvimProcess? _process;
    private RpcChannel? _rpc;
    private long _inputStamp;
    private int _ending;

    public NeovimSession(NvimStartOptions options, Action<Action>? dispatch = null)
    {
        Options = options;
        _dispatch = dispatch ?? (a => a());
        Facts = new TerminalFacts(this);
        // AVIM_TRACE_UI_SEND=<file>: appends what nvim sends to "the terminal" (<<) and avim's answers (>>), for debugging.
        var trace = Environment.GetEnvironmentVariable("AVIM_TRACE_UI_SEND") is { Length: > 0 } t ? t : null;
        Terminal = new KittyTerminal(Model.Images, Facts, reply =>
        {
            if (trace is not null) Trace(trace, ">> ", System.Text.Encoding.ASCII.GetBytes(reply));
            Api?.Channel.Notify("nvim_ui_term_event", "termresponse", TermResponse(reply));
        });
        if (options.TerminalImages)
            Model.TerminalOutput = data =>
            {
                if (trace is not null) Trace(trace, "<< ", data);
                Terminal.Feed(data);
            };
    }

    private static void Trace(string file, string dir, byte[] data)
    {
        var text = new System.Text.StringBuilder(dir);
        foreach (var b in data.Length > 600 ? data[..600] : data)
            text.Append(b switch { 0x1B => "\\e", 0x07 => "\\a", < 0x20 or >= 0x7F => $"\\x{b:x2}", _ => ((char)b).ToString() });
        if (data.Length > 600) text.Append($"… ({data.Length} bytes)");
        try { File.AppendAllText(file, text.Append('\n').ToString()); } catch (IOException) { }
    }

    /// <summary>What avim answers about itself as a terminal; the view keeps the cell size current.</summary>
    public TerminalFacts Facts { get; }
    /// <summary>The terminal avim pretends to be for ui_send output (only fed when <see cref="NvimStartOptions.TerminalImages"/>).</summary>
    public KittyTerminal Terminal { get; }

    /// <summary>
    /// A terminal's reply as nvim's own terminal UI passes it on: OSC, DCS and APC replies lose their terminator
    /// (ST or BEL; libtermkey strips it), so <c>TermResponse</c> handlers see the same text in avim as in a terminal.
    /// </summary>
    internal static string TermResponse(string reply)
    {
        if (reply.Length < 2 || reply[0] != '\x1b' || reply[1] is not (']' or 'P' or '_')) return reply;
        if (reply.EndsWith("\x1b\\", StringComparison.Ordinal)) return reply[..^2];
        if (reply.EndsWith('\a')) return reply[..^1];
        return reply;
    }

    public sealed class TerminalFacts(NeovimSession session) : ITerminalFacts
    {
        public string Name => string.IsNullOrWhiteSpace(session.Options.TerminalName) ? "avim" : session.Options.TerminalName.Trim();
        public string Version { get; set; } = typeof(NeovimSession).Assembly.GetName().Version?.ToString(3) ?? "0";
        public (int W, int H) CellPixels { get; set; } = (10, 20);
        public (int Cols, int Rows) GridCells => (session.Model.Grid.Width, session.Model.Grid.Height);
        public int Foreground => session.Model.DefaultFg;
        public int Background => session.Model.DefaultBg;
    }

    public NvimStartOptions Options { get; }
    public NeovimModel Model { get; } = new();
    /// <summary>Whether this nvim has the ext_images UI events (and avim asked for them).</summary>
    public bool ExtImages { get; private set; }
    public SessionState State { get; private set; } = SessionState.NotStarted;
    public SessionEnd? End { get; private set; }
    public NvimInstall? Install => _process?.Install;
    public int? Pid => _process?.Pid;
    public long ChannelId { get; private set; }
    public NvimApi? Api { get; private set; }
    public LatencyStats Latency { get; } = new();

    /// <summary>On the UI thread, after a flushed batch was applied.</summary>
    public event Action<ModelChanges>? Redrawn;
    /// <summary>On the UI thread, once nvim has exited or failed to start.</summary>
    public event Action<SessionEnd>? Ended;
    /// <summary>Unhandled redraw event names and other notes worth a log line.</summary>
    public event Action<string>? Log;
    /// <summary>
    /// nvim's requests to avim (rpcrequest(g:avim_channel, …): the avamux Lua module's), answered on the reader
    /// thread's behalf; return the result or throw for an error nvim shows.
    /// </summary>
    public Func<string, object?[], Task<object?>>? RequestHandler { get; set; }
    /// <summary>
    /// nvim's notifications to avim (rpcnotify(g:avim_channel, …)) other than redraws, on the UI thread, in the order
    /// nvim sent them.
    /// </summary>
    public event Action<string, object?[]>? Notified;

    /// <summary>Finds nvim, starts it and attaches with a grid of <paramref name="cols"/> × <paramref name="rows"/>.</summary>
    public async Task StartAsync(int cols, int rows)
    {
        if (State is SessionState.Starting or SessionState.Running) throw new InvalidOperationException("Neovim is already running.");
        State = SessionState.Starting;
        var (install, problem) = await Task.Run(() => NvimLocator.Find(Options.Path)).ConfigureAwait(false);
        if (install is null)
        {
            Fail(new SessionEnd(SessionState.Failed, null, problem ?? "Neovim was not found.", []));
            return;
        }
        try
        {
            _process = NvimProcess.Start(install, Options);
        }
        catch (Exception e)
        {
            Fail(new SessionEnd(SessionState.Failed, null, $"Could not start {install.Path}: {e.Message}", []));
            return;
        }
        var rpc = new RpcChannel(_process.FromNvim, _process.ToNvim);
        _rpc = rpc;
        rpc.Redraw = OnRedraw;
        rpc.Request = (m, a) => RequestHandler?.Invoke(m, a) ?? Task.FromException<object?>(new InvalidOperationException($"avim has no handler for '{m}'."));
        rpc.Notification = (m, a) => _dispatch(() => Notified?.Invoke(m, a));
        rpc.Closed += OnClosed;
        Parser.UnknownEvent += OnUnknownEvent;
        Api = new NvimApi(rpc);
        rpc.Start();
        try
        {
            var (channel, uiOptions) = await Api.ApiInfoAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            ChannelId = channel;
            // nvim's proposed image events (neovim PR #41287): asked for whenever this nvim has them.
            ExtImages = uiOptions.Contains("ext_images");
            await Api.SetVarAsync("avim_channel", ChannelId).ConfigureAwait(false);
            // Before attaching, so the first option_set can be told from nvim's own default.
            try
            {
                if (await Api.Channel.CallAsync("nvim_get_option_info2", "guifont", new Dictionary<string, object?>()).ConfigureAwait(false) is Dictionary<string, object?> info
                    && info.GetValueOrDefault("default") is string d)
                    _dispatch(() => Model.GuiFontDefault = d);
            }
            catch (NvimException) { }
            var extra = new Dictionary<string, object?>();
            if (ExtImages) extra["ext_images"] = true;
            if (Options.TerminalImages) extra["stdout_tty"] = true;
            await Api.UiAttachAsync(Math.Max(cols, 2), Math.Max(rows, 2), extra).ConfigureAwait(false);
            State = SessionState.Running;
        }
        catch (Exception e) when (e is NvimException or TimeoutException)
        {
            // OnClosed reports exits and corrupt output; a call that fails while nvim runs is reported here.
            if (!rpc.IsClosed)
            {
                Fail(new SessionEnd(SessionState.Failed, null, "Neovim did not answer: " + e.Message, _process.StderrTail()));
                _process.Kill();
            }
        }
    }

    private void OnUnknownEvent(string name) => Log?.Invoke($"avim: nvim sent '{name}', which avim does not handle.");

    private void OnRedraw(List<RedrawEvent> events)
    {
        foreach (var e in events)
        {
            if (e is Signal { Kind: SignalKind.Flush })
            {
                _pending.Add(e);
                var batch = new List<RedrawEvent>(_pending);
                _pending.Clear();
                lock (_batchLock)
                {
                    _batches.Add(batch);
                    if (_dispatchQueued) continue;
                    _dispatchQueued = true;
                }
                _dispatch(ApplyBatches);
            }
            else _pending.Add(e);
        }
    }

    private void ApplyBatches()
    {
        List<List<RedrawEvent>> batches;
        lock (_batchLock)
        {
            batches = _batches;
            _batches = [];
            _dispatchQueued = false;
        }
        var changes = ModelChanges.None;
        foreach (var b in batches) changes |= Model.Apply(b);
        var stamp = Interlocked.Exchange(ref _inputStamp, 0);
        if (stamp != 0)
        {
            Latency.AddApplied(Stopwatch.GetElapsedTime(stamp));
            _appliedStamp = stamp;
        }
        Redrawn?.Invoke(changes);
    }

    private long _appliedStamp;

    /// <summary>For the view: when the input the batch just applied answers was sent (0: none), once.</summary>
    public long TakeAppliedInputStamp()
    {
        var s = _appliedStamp;
        _appliedStamp = 0;
        return s;
    }

    /// <summary>Called by the view when a key or text went to nvim: the next applied flush counts as its answer.</summary>
    public void MarkInput()
    {
        Interlocked.CompareExchange(ref _inputStamp, Stopwatch.GetTimestamp(), 0);
    }

    /// <summary>Pastes text into nvim, in whatever mode it is in (nvim_paste).</summary>
    public void Paste(string text)
    {
        if (State != SessionState.Running || Api is null || text.Length == 0) return;
        MarkInput();
        Api.Paste(text);
    }

    /// <summary>Sends keys (nvim notation).</summary>
    public void Input(string keys)
    {
        if (State != SessionState.Running || Api is null) return;
        MarkInput();
        Api.Input(keys);
    }

    private void OnClosed(RpcClosed why)
    {
        Parser.UnknownEvent -= OnUnknownEvent;
        var code = _process?.ExitCode();
        var stderr = _process?.StderrTail() ?? [];
        SessionEnd end = why.Kind switch
        {
            RpcCloseKind.CorruptOutput => new SessionEnd(SessionState.Failed, code,
                "Neovim's output was not msgpack: something printed to its standard output (a wrapper script, or the config). " +
                "A start script must `exec nvim \"$@\"` and print nothing on stdout.", stderr, why.Detail),
            RpcCloseKind.Error => new SessionEnd(SessionState.Failed, code, "avim could not read Neovim's output: " + why.Detail, stderr),
            _ => new SessionEnd(SessionState.Exited, code, code is null or 0 ? "Neovim exited." : $"Neovim exited (code {code}).", stderr),
        };
        if (why.Kind == RpcCloseKind.CorruptOutput) _process?.Kill();
        Fail(end);
    }

    private void Fail(SessionEnd end)
    {
        if (Interlocked.Exchange(ref _ending, 1) != 0) return;
        End = end;
        State = end.State;
        _dispatch(() => Ended?.Invoke(end));
    }

    /// <summary>Asks nvim to quit (discarding changes), waits up to <paramref name="grace"/>, then kills it.</summary>
    public async Task StopAsync(TimeSpan? grace = null)
    {
        var p = _process;
        if (p is null || p.HasExited) return;
        try { _rpc?.Notify("nvim_command", "qa!"); } catch { }
        using var cts = new CancellationTokenSource(grace ?? TimeSpan.FromSeconds(2));
        try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { p.Kill(); }
    }

    /// <summary>Whether any buffer has unsaved changes (for the quit question).</summary>
    public async Task<IReadOnlyList<string>> ModifiedBuffersAsync()
    {
        if (State != SessionState.Running || Api is null) return [];
        try
        {
            var r = await Api.ExecLuaAsync(
                "local out = {} for _, b in ipairs(vim.api.nvim_list_bufs()) do " +
                "if vim.bo[b].modified and vim.bo[b].buftype == '' then " +
                "local n = vim.api.nvim_buf_get_name(b) table.insert(out, n ~= '' and vim.fn.fnamemodify(n, ':~:.') or '[No Name]') end end return out")
                .WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            return (r as object?[])?.Select(x => x?.ToString() ?? "").ToList() ?? [];
        }
        catch { return []; }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        if (_rpc is not null) await _rpc.DisposeAsync().ConfigureAwait(false);
        _process?.Dispose();
        Parser.UnknownEvent -= OnUnknownEvent;
    }
}

/// <summary>Key-to-screen figures: from input sent to the flush applied, and (from the view) to the frame drawn.</summary>
public sealed class LatencyStats
{
    private readonly object _lock = new();
    private readonly List<double> _applied = [];
    private readonly List<double> _drawn = [];
    private readonly List<double> _render = [];

    public void AddApplied(TimeSpan t) { lock (_lock) Push(_applied, t.TotalMilliseconds); }
    public void AddDrawn(TimeSpan t) { lock (_lock) Push(_drawn, t.TotalMilliseconds); }
    public void AddRender(TimeSpan t) { lock (_lock) Push(_render, t.TotalMilliseconds); }

    private static void Push(List<double> l, double v)
    {
        l.Add(v);
        if (l.Count > 2000) l.RemoveRange(0, 1000);
    }

    public void Reset() { lock (_lock) { _applied.Clear(); _drawn.Clear(); _render.Clear(); } }

    public (Summary Applied, Summary Drawn, Summary Render) Snapshot()
    {
        lock (_lock) return (Summary.Of(_applied), Summary.Of(_drawn), Summary.Of(_render));
    }

    public readonly record struct Summary(int Count, double Median, double P95, double Max)
    {
        public static Summary Of(List<double> v)
        {
            if (v.Count == 0) return default;
            var s = v.ToArray();
            Array.Sort(s);
            return new Summary(s.Length, s[s.Length / 2], s[Math.Min(s.Length - 1, (int)(s.Length * 0.95))], s[^1]);
        }
    }
}
