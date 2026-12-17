namespace Avamux.Neovim.Editing;

/// <summary>
/// avamux's copy of an nvim buffer that edits avamux's text, kept in step both ways (vscode-neovim's design: avamux
/// owns the text, nvim edits a copy).
///
/// Everything that changes the copy arrives in the order nvim did it, as notifications from the avamux Lua module:
/// the user's edits (<see cref="ApplyLines"/>, from <c>nvim_buf_attach</c>'s on_lines), changedtick bumps without a
/// text change (<see cref="ApplyTick"/>, a write resetting 'modified'), whole-buffer reloads (<see cref="ApplyFull"/>),
/// and avamux's own changes once nvim has made them (<see cref="Applied"/>). avamux's changes are sent with the tick
/// they were worked out against (<see cref="Prepare"/>); when nvim has moved on meanwhile it refuses them and the
/// caller sends the whole text instead (avamux's text wins; rare, as it needs typing within the same moment).
///
/// Text is kept as lines without line ends, as nvim has it. Whether the text used CRLF and ended with a line end is
/// remembered from avamux's text and put back by <see cref="Text"/>.
/// </summary>
public sealed class BufferSync
{
    private List<string> _lines;
    private readonly List<LocalChange> _pending = [];
    private int _nextSeq;

    public BufferSync(string text)
    {
        (_lines, Crlf, FinalNewline) = Split(text);
    }

    /// <summary>nvim's changedtick for the buffer as this copy has it.</summary>
    public long Tick { get; private set; }
    public bool Crlf { get; private set; }
    public bool FinalNewline { get; private set; }
    public IReadOnlyList<string> Lines => _lines;

    /// <summary>The text as nvim has it (as far as its notifications have said).</summary>
    public string ShadowText => Join(_lines, Crlf, FinalNewline);

    /// <summary>The text: avamux's latest change while nvim has not confirmed it yet, else nvim's.</summary>
    public string Text => _pending.Count > 0 ? _pending[^1].Text : ShadowText;

    /// <summary>avamux's changes sent and not confirmed yet.</summary>
    public int PendingCount => _pending.Count;

    /// <summary>avamux's latest change not confirmed yet (to send whole after nvim refused one).</summary>
    public LocalChange? LastPending => _pending.Count > 0 ? _pending[^1] : null;

    /// <summary>The lines to start the buffer with, and the tick nvim gave it (once it is set up).</summary>
    public void Started(long tick) => Tick = tick;

    /// <summary>The user changed lines [first, lastOld) into <paramref name="lines"/>. False when it is older than what this copy has (ignored) or does not fit.</summary>
    public bool ApplyLines(long tick, int first, int lastOld, IReadOnlyList<string> lines)
    {
        if (tick <= Tick) return false;
        if (first < 0 || lastOld < first || first > _lines.Count) return false;
        var end = Math.Min(lastOld, _lines.Count);
        _lines.RemoveRange(first, end - first);
        _lines.InsertRange(first, lines);
        Tick = tick;
        return true;
    }

    /// <summary>The tick moved without a change to the text (a write reset 'modified').</summary>
    public void ApplyTick(long tick)
    {
        if (tick > Tick) Tick = tick;
    }

    /// <summary>The whole buffer, as nvim has it now (after :e!, or when the two disagree).</summary>
    public void ApplyFull(long tick, IReadOnlyList<string> lines)
    {
        _lines = [.. lines];
        Tick = Math.Max(Tick, tick);
    }

    /// <summary>
    /// Works out what to send nvim to make the text <paramref name="text"/>: the smallest range of lines that differs,
    /// against the copy as it is now (with avamux's unconfirmed changes on top). Null when nothing changes.
    /// </summary>
    public LocalChange? Prepare(string text)
    {
        var current = Text;
        if (text == current) return null;
        var (want, crlf, finalNewline) = Split(text);
        var have = _pending.Count > 0 ? _pending[^1].AllLines : _lines;
        var prefix = 0;
        while (prefix < have.Count && prefix < want.Count && have[prefix] == want[prefix]) prefix++;
        var suffix = 0;
        while (suffix < have.Count - prefix && suffix < want.Count - prefix && have[have.Count - 1 - suffix] == want[want.Count - 1 - suffix]) suffix++;
        var change = new LocalChange(++_nextSeq, text, prefix, have.Count - suffix, want.GetRange(prefix, want.Count - prefix - suffix), want, crlf, finalNewline,
            // A change on top of an unconfirmed one cannot be checked against a tick nvim has not reported yet.
            _pending.Count > 0 ? -1 : Tick);
        _pending.Add(change);
        return change;
    }

    /// <summary>nvim made change <paramref name="seq"/> (or the whole text, after a refusal) and is now at <paramref name="tick"/>.</summary>
    public void Applied(int seq, long tick)
    {
        var i = _pending.FindIndex(c => c.Seq == seq);
        if (i < 0) return;
        var change = _pending[i];
        _pending.RemoveRange(0, i + 1);
        _lines = [.. change.AllLines];
        Crlf = change.Crlf;
        FinalNewline = change.FinalNewline;
        Tick = Math.Max(Tick, tick);
    }

    /// <summary>Forgets avamux's unconfirmed changes (nvim went away).</summary>
    public void DropPending() => _pending.Clear();

    public static (List<string> Lines, bool Crlf, bool FinalNewline) Split(string text)
    {
        var crlf = text.Contains("\r\n", StringComparison.Ordinal);
        var t = crlf ? text.Replace("\r\n", "\n", StringComparison.Ordinal) : text;
        var finalNewline = t.EndsWith('\n');
        if (finalNewline) t = t[..^1];
        return ([.. t.Split('\n')], crlf, finalNewline);
    }

    public static string Join(IReadOnlyList<string> lines, bool crlf, bool finalNewline)
    {
        var nl = crlf ? "\r\n" : "\n";
        var s = string.Join(nl, lines);
        return finalNewline ? s + nl : s;
    }
}

/// <summary>
/// One change avamux makes: lines [First, Last) of the copy become <see cref="Lines"/>. <see cref="ExpectedTick"/> is
/// the tick it was worked out against (-1: not checkable, send the whole text).
/// </summary>
public sealed record LocalChange(int Seq, string Text, int First, int Last, List<string> Lines, List<string> AllLines, bool Crlf, bool FinalNewline, long ExpectedTick);
