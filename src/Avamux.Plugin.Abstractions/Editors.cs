namespace Avamux.Plugins;

/// <summary>
/// The places in avamux that edit text, each of which can use its own editor (Settings → Editors: <c>editor.&lt;place&gt;</c>,
/// else <c>editor.default</c>). A plugin's own editors use <see cref="Plugins"/> unless they name another.
/// </summary>
public static class EditorPlaces
{
    /// <summary>Files opened for editing: <c>avamux edit</c>, Open with avamux, Repositories' Edit.</summary>
    public const string Files = "files";
    /// <summary>Wiki pages.</summary>
    public const string Wiki = "wiki";
    /// <summary>Commit messages.</summary>
    public const string Commit = "commit";
    /// <summary>The merge tool's result.</summary>
    public const string Merge = "merge";
    /// <summary>The Data plugin's query editor.</summary>
    public const string Data = "data";
    /// <summary>AI Chat's message box and message edits.</summary>
    public const string Chat = "chat";
    /// <summary>C# Interactive's prompt and XAML tab.</summary>
    public const string Interactive = "interactive";
    /// <summary>The theme editor.</summary>
    public const string Theme = "theme";
    /// <summary>Other multi-line boxes: notes, scripts, lists.</summary>
    public const string Fields = "fields";
    /// <summary>Plugins' own editors.</summary>
    public const string Plugins = "plugins";

    public static readonly IReadOnlyList<string> All = [Files, Wiki, Commit, Merge, Data, Chat, Interactive, Theme, Fields, Plugins];

    /// <summary>The place in words ("commit messages"), for Settings and messages.</summary>
    public static string Describe(string place) => place switch
    {
        Files => "files (avamux edit, Open with avamux)",
        Wiki => "wiki pages",
        Commit => "commit messages",
        Merge => "the merge tool's result",
        Data => "Data queries",
        Chat => "AI Chat's message box",
        Interactive => "C# Interactive",
        Theme => "the theme editor",
        Fields => "other multi-line boxes (notes, scripts, lists)",
        Plugins => "plugins' own editors",
        _ => place,
    };
}

/// <summary>What an editor is asked to edit (<see cref="IEditorProvider.Create"/>, <see cref="IPluginContext.CreateEditor"/>).</summary>
public sealed class EditorRequest
{
    /// <summary>Where it is edited: one of <see cref="EditorPlaces"/> (or a plugin's own word, which follows <c>editor.plugins</c>).</summary>
    public required string Place { get; init; }
    /// <summary>The text to start with.</summary>
    public string Text { get; init; } = "";
    /// <summary>
    /// What kind of text it is, as a file extension or a Neovim file type ("md", "markdown", "sh", "gitcommit", "sql").
    /// Empty: from <see cref="FilePath"/>, else plain text.
    /// </summary>
    public string FileType { get; init; } = "";
    /// <summary>
    /// The file the text belongs to, if any. The editor treats the text as that file (its type, language servers, the
    /// folder it is in) but never writes it: saving raises <see cref="IEmbeddedEditor.SaveRequested"/> and the place
    /// writes it.
    /// </summary>
    public string? FilePath { get; init; }
    /// <summary>A short name for it (window titles, messages): "COMMIT_EDITMSG", "Notes".</summary>
    public string Title { get; init; } = "";
    public bool ReadOnly { get; init; }
    /// <summary>The line to put the cursor on (1-based), or 0.</summary>
    public int Line { get; init; }
    /// <summary>Start typing at once (insert mode in Neovim): for message boxes.</summary>
    public bool StartInsert { get; init; }
    /// <summary>The text has changes that are not saved yet (carried over from another editor): it starts out modified, so Neovim's :q warns.</summary>
    public bool Modified { get; init; }
    /// <summary>
    /// What the place can do when asked from inside the editor (<see cref="EditorActions"/>): Neovim maps keys for
    /// them in the buffer and asks the place through <see cref="IEditorExtras.ActionHandler"/>.
    /// </summary>
    public IReadOnlyList<string> Actions { get; init; } = [];
}

/// <summary>What a place can be asked to do from inside an editor (<see cref="EditorRequest.Actions"/>).</summary>
public static class EditorActions
{
    /// <summary>Follow the link at the cursor (Neovim: gf, Enter). Not handled: Neovim does what the key does anyway.</summary>
    public const string Follow = "follow";
    /// <summary>Format the selection as markdown; the argument is the style (bold, italic, heading1 …; Neovim: &lt;localleader&gt;b …).</summary>
    public const string Format = "format";
    /// <summary>Show the place's menu (plugins' items) at the cursor (Neovim: &lt;localleader&gt;m, :AvamuxMenu).</summary>
    public const string Menu = "menu";
    /// <summary>Run what is selected, or all of it (Neovim: Ctrl+Enter, :AvamuxRun): a query, a message to send.</summary>
    public const string Run = "run";
    /// <summary>Send the message written (Neovim: Ctrl+Enter, :AvamuxSend): a chat's message box.</summary>
    public const string Send = "send";
}

/// <summary>
/// One action asked for from inside an editor, with the selection then as offsets into <see cref="IEmbeddedEditor.Text"/>
/// (no selection: <see cref="Length"/> 0 at the cursor).
/// </summary>
public sealed record EditorAction(string Name, string? Argument, int Start, int Length);

/// <summary>
/// What an editor can offer a place beyond <see cref="IEmbeddedEditor"/>: following where it is (a preview that scrolls
/// with it), its selection as offsets, and actions asked for from inside it. avim's editors have it.
/// </summary>
public interface IEditorExtras
{
    /// <summary>Called on the UI thread when an action of <see cref="EditorRequest.Actions"/> is asked for; returns whether the place did something.</summary>
    Func<EditorAction, bool>? ActionHandler { get; set; }
    /// <summary>The first line shown and the cursor's line changed (1-based).</summary>
    event Action<int, int>? ViewMoved;
    /// <summary>Scrolls so that <paramref name="topLine"/> (1-based) is the first line shown.</summary>
    void ScrollTo(int topLine);
    /// <summary>The selection (or the cursor, with length 0) as offsets into the text; null when it cannot be read.</summary>
    Task<(int Start, int Length)?> SelectionAsync();
    /// <summary>Selects text by offsets (length 0: puts the cursor there).</summary>
    void Select(int start, int length);
    /// <summary>
    /// Words the editor offers to complete, each with what it is ("table", "column"): a database's names for a query.
    /// In avim they are the buffer's omni completion (Ctrl+X Ctrl+O). Replaces the words given before.
    /// </summary>
    void Complete(IReadOnlyList<EditorWord> words) { }
}

/// <summary>A word an editor can complete (<see cref="IEditorExtras.Complete"/>), and what it is.</summary>
public sealed record EditorWord(string Word, string Kind = "");

/// <summary>How an editor was closed from inside (Neovim's quit commands), for the place to act on.</summary>
public enum EditorClose
{
    /// <summary>Saved during the session, then closed (:wq, :x, ZZ, or :w and later :q).</summary>
    Saved,
    /// <summary>Closed with nothing changed or saved (:q).</summary>
    Closed,
    /// <summary>Closed throwing changes away (:q!, ZQ).</summary>
    Discarded,
    /// <summary>Closed with an error code (:cq): "cancel", as git takes it.</summary>
    Cancelled,
}

/// <summary>
/// An editor made for one place (<see cref="IEditorProvider.Create"/>). Used on the UI thread. The place owns the text:
/// it reads <see cref="Text"/>, writes files on <see cref="SaveRequested"/>, and disposes the editor when done.
/// </summary>
public interface IEmbeddedEditor : IDisposable
{
    /// <summary>The provider that made it ("built-in", "avim").</summary>
    string ProviderId { get; }
    /// <summary>The Avalonia control to show.</summary>
    object Control { get; }
    /// <summary>The whole text. Setting it replaces the text (as one undo step where the editor has undo), keeping the cursor where it can.</summary>
    string Text { get; set; }
    /// <summary>Raised after the text changed by typing or by <see cref="Text"/>/<see cref="ReplaceSelection"/>.</summary>
    event Action? TextChanged;
    string SelectedText { get; }
    /// <summary>Replaces the selection (inserts at the cursor when nothing is selected).</summary>
    void ReplaceSelection(string text);
    bool IsReadOnly { get; set; }
    /// <summary>Whether the text changed since it was made or since <see cref="MarkSaved"/>.</summary>
    bool IsModified { get; }
    /// <summary>The text as it is now counts as saved.</summary>
    void MarkSaved();
    /// <summary>Gives it the keyboard; false when it could not take it (not shown yet).</summary>
    bool Focus();
    /// <summary>Asked to save from inside the editor (Ctrl+S, :w), with the text to save. The editor counts it as saved.</summary>
    event Action<string>? SaveRequested;
    /// <summary>Closed from inside (Neovim's :q, :wq, :cq …): the place should close what shows it.</summary>
    event Action<EditorClose>? CloseRequested;
    /// <summary>
    /// The editor stopped working (Neovim not found, crashed, killed), with why. <see cref="Text"/> still holds the
    /// last text it had, so the place can carry on with another editor.
    /// </summary>
    event Action<string>? Failed;
    /// <summary>
    /// Shows other text in this same editor (the place moved on to another page), keeping it running. False when it
    /// cannot: the place makes a new one.
    /// </summary>
    bool Reload(EditorRequest request) => false;
}

/// <summary>A kind of editor places can use (<see cref="IPluginContext.AddEditorProvider"/>): avamux's own, or a plugin's (avim).</summary>
public interface IEditorProvider
{
    /// <summary>What settings call it: lower case letters, digits and dashes ("avim").</summary>
    string Id { get; }
    /// <summary>Its name in Settings ("avim (Neovim)").</summary>
    string Title { get; }
    /// <summary>Makes an editor, on the UI thread. Throw (with a message for the user) when it cannot.</summary>
    IEmbeddedEditor Create(EditorRequest request);
}
