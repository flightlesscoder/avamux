using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

namespace Avamux.Plugins.Data;

/// <summary>
/// The query editor can be another editor (Settings → Editors → Data queries: avim): it takes the place of the page's
/// own, which stays hidden and keeps the text, so drafts, saved queries and First Rows work as before. Ctrl+Enter (or
/// :AvamuxRun) in it runs the selection, else the statement under the cursor; the schema's names are its completion.
/// The draft is kept as it changes, so :q needs no :w first.
/// </summary>
internal sealed partial class DataPage
{
    private IEmbeddedEditor? _other;
    private Border _editorBox = null!;
    private readonly Border _strip = new() { IsVisible = false, Padding = new Thickness(10, 6), Margin = new Thickness(0, 0, 0, 6), CornerRadius = new CornerRadius(4) };
    private bool _pulling, _paused;
    private IReadOnlyList<EditorWord> _words = [];

    /// <summary>The editor area: a strip for when the other editor stopped, and the editor.</summary>
    private Control EditorArea()
    {
        _editorBox = new Border { BorderBrush = _look.Brush("lineSoft"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Child = _editor };
        _strip.Background = _look.Brush("bgSide");
        var area = new DockPanel();
        DockPanel.SetDock(_strip, Avalonia.Controls.Dock.Top);
        area.Children.Add(_strip);
        area.Children.Add(_editorBox);
        // Text put in the page's editor (a draft, a saved query, First Rows, a name from the schema) goes to the other one.
        _editor.TextChanged += (_, _) =>
        {
            if (_pulling || _loadingDraft || _other is null || _other.Text == _editor.Text) return;
            _other.Text = _editor.Text;
        };
        return area;
    }

    private string FileType() =>
        _csharp ? "cs" : _current is not { } c ? "sql" : Kinds.IsSql(c.Kind) ? "sql" : c.Kind == Kinds.Mongo ? "javascript" : "text";

    private EditorRequest Request() => new()
    {
        Place = EditorPlaces.Data, Text = _editor.Text, FileType = FileType(),
        Title = (_current?.Name ?? "query") + (_csharp ? ".csx" : _current is { } c ? Extension(c) : ".sql"),
        Actions = [EditorActions.Run],
    };

    /// <summary>Shows the editor Settings → Editors chooses for queries, or the page's own when that is the built-in one.</summary>
    private void UseChosenEditor()
    {
        var chosen = _look.Context.ChosenEditor(EditorPlaces.Data);
        if (chosen == "built-in") { Detach(); _paused = false; _strip.IsVisible = false; return; }
        if (_other is not null && _other.ProviderId == chosen) return;
        if (_paused) return;
        Detach();
        var e = _look.Context.CreateEditor(Request());
        if (e.ProviderId == "built-in") { e.Dispose(); return; }
        Attach(e);
    }

    private void Attach(IEmbeddedEditor e)
    {
        _other = e;
        e.TextChanged += () =>
        {
            if (_other != e || _editor.Text == e.Text) return;
            _pulling = true;
            try { _editor.Text = e.Text; }
            finally { _pulling = false; }
        };
        // :w keeps the draft at once (it is kept a moment after each change anyway).
        e.SaveRequested += _ => { if (_other == e) SaveDraft(); };
        e.CloseRequested += _ => Dispatcher.UIThread.Post(() => { if (_other == e) Stopped(e, $"{e.ProviderId} was closed. The query is here in the page's own editor."); });
        e.Failed += message => Dispatcher.UIThread.Post(() => { if (_other == e) Stopped(e, $"{e.ProviderId} stopped: {message} Carrying on in the page's own editor; nothing you typed was lost."); });
        if (e is IEditorExtras x)
        {
            x.ActionHandler = a =>
            {
                if (a.Name != EditorActions.Run) return false;
                _ = RunAsync(TextToRun(a.Start, a.Length));
                return true;
            };
            x.Complete(_words);
        }
        _editorBox.Child = e.Control as Control;
        ToolTip.SetTip(_run, "Run the selection, or the statement under the cursor (Ctrl+Enter or :AvamuxRun in the editor)");
    }

    private void Detach()
    {
        if (_other is not { } e) return;
        _other = null;
        _pulling = true;
        try { if (_editor.Text != e.Text) _editor.Text = e.Text; }
        finally { _pulling = false; }
        _editorBox.Child = _editor;
        e.Dispose();
        ToolTip.SetTip(_run, "Run the selection, or everything (Ctrl+Enter)");
    }

    private void Stopped(IEmbeddedEditor e, string message)
    {
        Detach();
        _paused = true;
        var again = _look.Button("Start It Again", () => { _paused = false; _strip.IsVisible = false; UseChosenEditor(); });
        var hide = _look.Button("Carry On Here", () => _strip.IsVisible = false);
        var row = new DockPanel();
        var buttons = _look.Row(6, again, hide);
        DockPanel.SetDock(buttons, Avalonia.Controls.Dock.Right);
        row.Children.Add(buttons);
        row.Children.Add(_look.Text(message, 12, wrap: true).With(t => t.VerticalAlignment = VerticalAlignment.Center));
        _strip.Child = row;
        _strip.IsVisible = true;
    }

    /// <summary>The query, or the C# snippet, moved on (another connection, the mode): the other editor gets it with its type.</summary>
    private void ReloadOther()
    {
        if (_other is not { } e) return;
        if (e.Reload(Request())) return;
        Detach();
        UseChosenEditor();
    }

    /// <summary>The schema's names for the other editor's completion.</summary>
    private void SetWords(IReadOnlyList<SchemaNode> nodes)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var words = new List<EditorWord>();
        void Add(SchemaNode n)
        {
            if (seen.Add(n.Name)) words.Add(new EditorWord(n.Name, n.Kind));
            foreach (var child in n.Children ?? []) Add(child);
        }
        foreach (var n in nodes) Add(n);
        _words = words;
        (_other as IEditorExtras)?.Complete(words);
    }

    /// <summary>What Ctrl+Enter runs from the other editor: the selection, else (SQL) the statement under the cursor, else everything.</summary>
    private string TextToRun(int start, int length)
    {
        var text = _editor.Text ?? "";
        start = Math.Clamp(start, 0, text.Length);
        if (length > 0) return text.Substring(start, Math.Min(length, text.Length - start));
        if (_csharp || _current is not { } c || !Kinds.IsSql(c.Kind)) return text;
        var (s, l) = SqlStatements.At(text, start);
        return l > 0 ? text.Substring(s, l) : text;
    }

    /// <summary>The Run button and the palette's Run: from the other editor, what Ctrl+Enter there would run.</summary>
    private async Task RunShownAsync()
    {
        if (_other is IEditorExtras x && await x.SelectionAsync() is { } sel) { await RunAsync(TextToRun(sel.Start, sel.Length)); return; }
        await RunAsync();
    }

    /// <summary>Where a name from the schema goes: the page's caret, or the other editor's cursor.</summary>
    private async Task<int> InsertOffsetAsync()
    {
        if (_other is IEditorExtras x && await x.SelectionAsync() is { } sel) return Math.Clamp(sel.Start, 0, _editor.Document.TextLength);
        return _editor.CaretOffset;
    }
}

/// <summary>Splitting SQL into statements at the semicolons that are not in quotes or comments.</summary>
internal static class SqlStatements
{
    /// <summary>The statement <paramref name="offset"/> is in (trimmed), or the one before it when it is in the space after the last.</summary>
    public static (int Start, int Length) At(string text, int offset)
    {
        var ends = Ends(text);
        var segments = new List<(int Start, int End)>();
        var from = 0;
        foreach (var e in ends) { segments.Add((from, e)); from = e + 1; }
        segments.Add((from, text.Length));
        var index = segments.FindIndex(s => offset >= s.Start && offset <= s.End);
        if (index < 0) index = segments.Count - 1;
        // In blank space after a statement's ';': that statement.
        while (index > 0 && string.IsNullOrWhiteSpace(text[segments[index].Start..segments[index].End])) index--;
        var (start, end) = segments[index];
        while (start < end && char.IsWhiteSpace(text[start])) start++;
        while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
        return (start, end - start);
    }

    /// <summary>The offsets of the semicolons that end statements.</summary>
    public static List<int> Ends(string text)
    {
        var ends = new List<int>();
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is '\'' or '"' or '`')
            {
                // A quoted string or name; a doubled quote stays inside.
                for (i++; i < text.Length; i++)
                    if (text[i] == ch) { if (i + 1 < text.Length && text[i + 1] == ch) i++; else break; }
            }
            else if (ch == '-' && i + 1 < text.Length && text[i + 1] == '-') { while (i < text.Length && text[i] != '\n') i++; }
            else if (ch == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var close = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = close < 0 ? text.Length : close + 1;
            }
            else if (ch == ';') ends.Add(i);
        }
        return ends;
    }
}
