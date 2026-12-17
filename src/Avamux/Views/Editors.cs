using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using Avamux.Core.Editing;
using Avamux.Core.Logging;
using Avamux.Core.Text;
using Avamux.Plugins;

namespace Avamux.Views;

/// <summary>avamux's own editor for any place (Settings → Editors: "built-in").</summary>
public sealed class BuiltInEditorProvider : IEditorProvider
{
    public string Id => EditorService.BuiltInId;
    public string Title => "Built-in";
    public IEmbeddedEditor Create(EditorRequest request) => new BuiltInEditor(request);
}

/// <summary>
/// avamux's text editor (AvaloniaEdit) as an <see cref="IEmbeddedEditor"/>: the text coloured as its language
/// (markdown as the wiki colours it), Ctrl+S asks the place to save. It never closes itself.
/// </summary>
public sealed class BuiltInEditor : IEmbeddedEditor
{
    private readonly TextEditor _editor;
    private string _saved;
    private bool _setting;

    public BuiltInEditor(EditorRequest request)
    {
        var language = LanguageOf(request);
        var prose = language is null or "markdown";
        _editor = new TextEditor
        {
            FontFamily = Ui.Mono, FontSize = 13, BorderThickness = new Thickness(0), Padding = new Thickness(8, 6, 10, 6),
            Background = Ui.Tk("bgEditor"), Foreground = Ui.Tk("textCode"), ShowLineNumbers = !prose || request.FilePath is not null,
            WordWrap = prose, HorizontalScrollBarVisibility = prose ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto,
            IsReadOnly = request.ReadOnly, Text = request.Text,
        };
        _editor.Options.EnableHyperlinks = false;
        _editor.Options.EnableEmailHyperlinks = false;
        _editor.Options.ConvertTabsToSpaces = true;
        EditorCursor.Attach(_editor);
        if (language == "markdown")
        {
            var md = new MarkdownColorizer();
            _editor.TextArea.TextView.LineTransformers.Add(md);
            _editor.TextChanged += (_, _) => md.Invalidate();
        }
        else if (language is not null)
        {
            var code = new SyntaxColorizer { Language = language };
            _editor.TextArea.TextView.LineTransformers.Add(code);
            _editor.TextChanged += (_, _) => code.Invalidate();
        }
        _saved = request.Modified ? "\0unsaved" : request.Text;
        _editor.TextChanged += (_, _) => { if (!_setting) TextChanged?.Invoke(); };
        _editor.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.S && e.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control))
            {
                e.Handled = true;
                var text = Text;
                SaveRequested?.Invoke(text);
                _saved = text;
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        if (request.Line > 0)
            _editor.Loaded += (_, _) =>
            {
                var line = Math.Clamp(request.Line, 1, _editor.Document.LineCount);
                _editor.TextArea.Caret.Line = line;
                _editor.ScrollToLine(line);
            };
    }

    /// <summary>The language to colour the text as: from the request's file type (an extension or a name), else its file.</summary>
    internal static string? LanguageOf(EditorRequest r)
    {
        var hint = r.FileType.Trim().TrimStart('.');
        if (hint.Length > 0) return Syntax.Normalize(hint) ?? Syntax.LanguageOf("x." + hint);
        return r.FilePath is { } p ? Syntax.LanguageOf(p) : null;
    }

    public string ProviderId => EditorService.BuiltInId;
    public object Control => _editor;
    public TextEditor Editor => _editor;

    public string Text
    {
        get => _editor.Text;
        set
        {
            value ??= "";
            if (value == _editor.Text) return;
            _setting = true;
            try
            {
                var caret = _editor.CaretOffset;
                _editor.Document.Replace(0, _editor.Document.TextLength, value);
                _editor.CaretOffset = Math.Min(caret, value.Length);
            }
            finally { _setting = false; }
            TextChanged?.Invoke();
        }
    }

    public event Action? TextChanged;
    public event Action<string>? SaveRequested;
#pragma warning disable CS0067 // never closes itself and never fails: the interface has them for other editors
    public event Action<EditorClose>? CloseRequested;
    public event Action<string>? Failed;
#pragma warning restore CS0067

    public string SelectedText => _editor.SelectedText;

    public void ReplaceSelection(string text)
    {
        _editor.Document.Replace(_editor.SelectionStart, _editor.SelectionLength, text);
    }

    public bool IsReadOnly { get => _editor.IsReadOnly; set => _editor.IsReadOnly = value; }
    public bool IsModified => _editor.Text != _saved;
    public void MarkSaved() => _saved = _editor.Text;
    public bool Focus() => _editor.TextArea.Focus();
    public void Dispose() { }
}

/// <summary>
/// Where a place shows its editor: the one Settings → Editors chooses (or another, <see cref="SwitchTo"/>), and the
/// built-in one in its place when that one stops working (Neovim not found, crashed), with the text it had and a strip
/// that says so, with "Start it again" and "Use the built-in editor". The place talks to <see cref="Editor"/> through
/// the surface's events, which follow whichever editor is shown.
/// </summary>
public sealed class EditorSurface : DockPanel, IDisposable
{
    private readonly EditorRequest _request;
    private readonly Border _strip;
    private readonly TextBlock _stripText = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _again;
    private readonly ContentControl _host = new();
    private IEmbeddedEditor _editor;
    private string? _failedProvider;
    private string _saved;
    private bool _disposed;

    public EditorSurface(EditorRequest request, string? providerId = null)
    {
        _request = request;
        _saved = request.Text;
        _again = Ui.TextButton("Start It Again", () => { if (_failedProvider is { } p) SwitchTo(p); }, "Start that editor again, with the text as it is now");
        var builtIn = Ui.TextButton("Carry On Here", () => { _strip!.IsVisible = false; _failedProvider = null; }, "Keep the built-in editor here; the next time this place opens, it tries the chosen editor again");
        _strip = new Border
        {
            Background = Ui.Tk("panel"), Padding = new Thickness(10, 6), IsVisible = false,
            Child = new DockPanel { Children = { Right(Ui.Row(6, _again, builtIn)), _stripText } },
        };
        SetDock(_strip, Dock.Top);
        Children.Add(_strip);
        Children.Add(_host);
        _editor = Make(request, providerId);
        Attach(_editor);
    }

    private static Control Right(Control c)
    {
        SetDock(c, Dock.Right);
        return c;
    }

    /// <summary>The editor shown now.</summary>
    public IEmbeddedEditor Editor => _editor;
    public string Text { get => _editor.Text; set => _editor.Text = value; }
    /// <summary>Whether the text differs from what was last saved (from inside, or <see cref="MarkSaved"/>).</summary>
    public bool IsModified => _editor.Text != _saved;

    /// <summary>The text as it is now counts as saved (the place saved it).</summary>
    public void MarkSaved()
    {
        _saved = _editor.Text;
        _editor.MarkSaved();
    }

    /// <summary>Raised after the text changed (typing, or from avamux).</summary>
    public event Action? TextChanged;
    /// <summary>Asked to save from inside the editor (Ctrl+S, :w), with the text.</summary>
    public event Action<string>? SaveRequested;
    /// <summary>Closed from inside the editor (Neovim's :wq, :q!, :cq …).</summary>
    public event Action<EditorClose>? CloseRequested;
    /// <summary>Another editor took over (after a failure, or <see cref="SwitchTo"/>).</summary>
    public event Action? EditorChanged;

    private IEmbeddedEditor Make(EditorRequest request, string? providerId)
    {
        try { return App.Services.Editors.Create(request, providerId); }
        catch (Exception ex)
        {
            Log.Warn("editor", "Could not make an editor: " + ex.Message);
            return new BuiltInEditor(request);
        }
    }

    private void Attach(IEmbeddedEditor e)
    {
        e.TextChanged += OnTextChanged;
        e.SaveRequested += OnSave;
        e.CloseRequested += OnClose;
        e.Failed += OnFailed;
        _host.Content = e.Control;
    }

    private void Detach(IEmbeddedEditor e)
    {
        e.TextChanged -= OnTextChanged;
        e.SaveRequested -= OnSave;
        e.CloseRequested -= OnClose;
        e.Failed -= OnFailed;
        _host.Content = null;
    }

    private void OnTextChanged() => TextChanged?.Invoke();
    private void OnSave(string text)
    {
        SaveRequested?.Invoke(text);
        _saved = text;
    }
    private void OnClose(EditorClose how) => CloseRequested?.Invoke(how);

    private void OnFailed(string why)
    {
        if (_disposed) return;
        var provider = _editor.ProviderId;
        Log.Warn("editor", $"The {provider} editor for {EditorPlaces.Describe(_request.Place)} stopped: {why}");
        _failedProvider = provider;
        Replace(new BuiltInEditor(Request(_editor)));
        _stripText.Text = $"{provider} stopped: {why} Carrying on in the built-in editor; nothing you typed was lost.";
        _stripText.Foreground = Ui.Tk("warn");
        _strip.IsVisible = true;
    }

    /// <summary>Shows the text in another editor (by provider id), keeping the text, whether it was saved, and the keyboard.</summary>
    public void SwitchTo(string providerId)
    {
        if (_disposed) return;
        _strip.IsVisible = false;
        _failedProvider = null;
        Replace(Make(Request(_editor), providerId));
    }

    private EditorRequest Request(IEmbeddedEditor from) => new()
    {
        Place = _request.Place, Text = from.Text, FileType = _request.FileType, FilePath = _request.FilePath, Title = _request.Title,
        ReadOnly = from.IsReadOnly, StartInsert = _request.StartInsert, Modified = from.Text != _saved,
    };

    private void Replace(IEmbeddedEditor next)
    {
        var old = _editor;
        var focused = (old.Control as InputElement)?.IsKeyboardFocusWithin == true;
        Detach(old);
        old.Dispose();
        _editor = next;
        // Saved or not is the surface's to say (it keeps what was last saved): the editor's own mark follows it.
        if (next.Text == _saved) next.MarkSaved();
        Attach(next);
        EditorChanged?.Invoke();
        if (focused) Avalonia.Threading.Dispatcher.UIThread.Post(() => next.Focus(), Avalonia.Threading.DispatcherPriority.Input);
    }

    public bool FocusEditor() => _editor.Focus();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Detach(_editor);
        _editor.Dispose();
    }
}
