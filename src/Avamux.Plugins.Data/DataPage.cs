using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Avamux.Core.Interactive;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Data;

/// <summary>
/// The Data page: connections on the left with the selected one's schema and saved queries, an editor on the right
/// (SQL, a MongoDB command, Redis commands, or C# against the connection), and the results under it.
/// </summary>
internal sealed partial class DataPage : UserControl, IPageVisibility, IDisposable
{
    private readonly Look _look;
    private readonly DataPlugin _plugin;
    private readonly ListBox _connections = new() { MinHeight = 80, MaxHeight = 220 };
    private readonly TreeView _schema = new();
    private readonly ListBox _saved = new() { MaxHeight = 200 };
    private readonly TextEditor _editor = new()
    {
        FontFamily = Look.Mono, FontSize = 13, ShowLineNumbers = true, WordWrap = false, Padding = new Thickness(6, 4),
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
    };
    private readonly ComboBox _mode = new() { MinWidth = 150 };
    private readonly NumericUpDown _limit = new() { Minimum = 1, Maximum = 1_000_000, Increment = 100, FormatString = "0", Width = 140 };
    private readonly TabControl _results = new();
    private readonly StackPanel _messages = new() { Spacing = 2, Margin = new Thickness(8) };
    private readonly TextBlock _title, _status, _schemaStatus;
    private readonly Button _run, _stop;
    private readonly Dictionary<string, DataSession> _sessions = new();
    private readonly Dictionary<string, ReplSession> _repls = new();
    private CancellationTokenSource? _running;
    private DataConnection? _current;
    private bool _csharp, _switching;

    private ConnectionStore Store => _plugin.Store;

    /// <summary>The page last made (there is one at a time), for the palette's and which-key's actions.</summary>
    internal static DataPage? Last { get; private set; }

    internal Task AddConnection() => EditAsync(null);
    internal Task RunQuery() => RunShownAsync();
    internal void StopQuery() => Stop();
    internal Task SaveToWiki() => SaveAsync();
    internal Task ReloadSchema() => LoadSchemaAsync();

    public DataPage(Look look, DataPlugin plugin)
    {
        Last = this;
        _look = look;
        _plugin = plugin;
        _title = look.Text("No connection", 15, bold: true, wrap: false);
        _status = look.Text("", 12, "dim", wrap: false);
        _schemaStatus = look.Text("", 11.5, "dim");
        _run = look.Icon(PathIcons.Play, "Run the selection, or everything (Ctrl+Enter)", () => _ = RunShownAsync(), "Run");
        _stop = look.Icon(PathIcons.Stop, "Stop", Stop, "Stop");
        _stop.IsEnabled = false;
        _limit.Value = plugin.State.MaxRows;
        _limit.ValueChanged += (_, _) => { if (_limit.Value is { } v) { plugin.State.MaxRows = (int)v; plugin.SaveState(); } };
        ToolTip.SetTip(_limit, "The most rows shown of each result");
        _mode.SelectionChanged += (_, _) => { if (!_switching) SwitchMode(_mode.SelectedIndex == 1); };

        _editor.Background = look.Brush("bgEditor");
        _editor.Foreground = look.Brush("text");
        _editor.Options.ConvertTabsToSpaces = true;
        _editor.Options.HighlightCurrentLine = false;
        _editor.TextArea.TextView.LineTransformers.Add(new Colorizer(look, () => _csharp));
        foreach (var gesture in new[] { new KeyGesture(Key.Enter, KeyModifiers.Control), new KeyGesture(Key.F5) })
            _editor.TextArea.KeyBindings.Insert(0, new KeyBinding { Gesture = gesture, Command = new Act(() => _ = RunAsync()) });
        _editor.TextChanged += (_, _) => SaveDraftSoon();

        _connections.SelectionChanged += (_, _) => { if (_connections.SelectedItem is ListBoxItem { Tag: DataConnection c }) Select(c); };
        _connections.ContextMenu = ConnectionMenu();
        _schema.DoubleTapped += (_, _) => { if (_schema.SelectedItem is TreeViewItem { Tag: SchemaNode node } && node.Kind != "column") _ = PeekAsync(node); };
        _schema.ContextMenu = SchemaMenu();
        _saved.SelectionChanged += (_, _) => { if (_saved.SelectedItem is ListBoxItem { Tag: string file }) OpenSaved(file); };

        Content = Layout();
        Store.Changed += OnStoreChanged;
        BuildConnections();
        _results.Styles.Add(new Avalonia.Styling.Style(x => x.OfType<TabItem>())
        {
            Setters = { new Avalonia.Styling.Setter(TabItem.FontSizeProperty, 13.0), new Avalonia.Styling.Setter(TabItem.MinHeightProperty, 30.0), new Avalonia.Styling.Setter(TabItem.PaddingProperty, new Thickness(10, 2)) },
        });
        _results.Items.Add(new TabItem { Header = "Messages", Content = new ScrollViewer { Content = _messages } });
        UseChosenEditor();
        Dispatcher.UIThread.Post(() => _ = _plugin.AskAboutCommandsAsync());
    }

    private Control Layout()
    {
        Control Heading(string text, params Control[] buttons)
        {
            var row = new DockPanel { Margin = new Thickness(0, 10, 0, 4) };
            var right = _look.Row(0, buttons);
            DockPanel.SetDock(right, Avalonia.Controls.Dock.Right);
            row.Children.Add(right);
            row.Children.Add(_look.Text(text, 12.5, "dim", bold: true, wrap: false).With(t => t.VerticalAlignment = VerticalAlignment.Center));
            return row;
        }
        var left = new DockPanel { Margin = new Thickness(14, 6, 6, 10) };
        var top = _look.Column(0,
            Heading("Connections", _look.Icon(PathIcons.Plus, "Add a connection", () => _ = EditAsync(null))),
            _connections,
            Heading("Schema", _look.Icon(PathIcons.Refresh, "Read the schema again", () => _ = LoadSchemaAsync())),
            _schemaStatus);
        DockPanel.SetDock(top, Avalonia.Controls.Dock.Top);
        var bottom = _look.Column(0,
            Heading("Saved", _look.Icon(PathIcons.Save, "Save what is in the editor to the wiki", () => _ = SaveAsync()),
                _look.Icon(PathIcons.Folder, "Open the folder", () => { var d = SavedFolder(); if (d is not null) { Directory.CreateDirectory(d); Proc.Open(d); } })),
            _saved);
        DockPanel.SetDock(bottom, Avalonia.Controls.Dock.Bottom);
        left.Children.Add(top);
        left.Children.Add(bottom);
        left.Children.Add(_schema);

        var toolbar = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
        var tools = _look.Row(6, _mode, _run, _stop, _look.Text("Rows", 12, "dim", wrap: false).With(t => t.VerticalAlignment = VerticalAlignment.Center), _limit);
        DockPanel.SetDock(tools, Avalonia.Controls.Dock.Right);
        toolbar.Children.Add(tools);
        toolbar.Children.Add(_look.Column(0, _title, _status));

        var right = new Grid { RowDefinitions = new RowDefinitions("Auto,2*,6,3*"), Margin = new Thickness(6, 6, 14, 10) };
        right.Children.Add(toolbar);
        var editorBox = EditorArea();
        Grid.SetRow(editorBox, 1); right.Children.Add(editorBox);
        var splitter = new GridSplitter { ResizeDirection = GridResizeDirection.Rows, Background = Brushes.Transparent };
        Grid.SetRow(splitter, 2); right.Children.Add(splitter);
        Grid.SetRow(_results, 3); right.Children.Add(_results);

        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("280,6,*") };
        columns.Children.Add(left);
        var split = new GridSplitter { ResizeDirection = GridResizeDirection.Columns, Background = Brushes.Transparent };
        Grid.SetColumn(split, 1); columns.Children.Add(split);
        Grid.SetColumn(right, 2); columns.Children.Add(right);
        return columns;
    }

    public void OnShown() { BuildSaved(); UseChosenEditor(); }
    public void OnHidden() => SaveDraft();

    private void OnStoreChanged() => Dispatcher.UIThread.Post(BuildConnections);

    // ---- connections ----

    private void BuildConnections()
    {
        List<DataConnection> list;
        try { list = Store.List(); }
        catch (Exception ex) { _status.Text = ex.Message; list = []; }
        var keep = _current?.Id;
        _connections.Items.Clear();
        foreach (var c in list)
        {
            var row = _look.Row(6, _look.Text(c.Name, 13, wrap: false), _look.Chip(Kinds.Title(c.Kind), Kinds.IsSql(c.Kind) ? "accent" : "purple"));
            ToolTip.SetTip(row, c.Redacted + (c.Notes.Length > 0 ? "\n" + c.Notes : ""));
            _connections.Items.Add(new ListBoxItem { Tag = c, Content = row });
        }
        if (list.Count == 0)
        {
            _title.Text = "No connections yet";
            _status.Text = "Add one with + (SQLite, PostgreSQL, SQL Server, MySQL and MariaDB, MongoDB, Redis).";
            return;
        }
        _connections.SelectedItem = _connections.Items.OfType<ListBoxItem>().FirstOrDefault(i => ((DataConnection)i.Tag!).Id == keep) ?? _connections.Items[0];
    }

    private void Select(DataConnection c)
    {
        if (_current?.Id == c.Id && _current.ConnectionString == c.ConnectionString) return;
        SaveDraft();
        _current = c;
        _title.Text = $"{c.Name}";
        _status.Text = Kinds.Title(c.Kind) + " · " + c.Redacted;
        _switching = true;
        _mode.Items.Clear();
        _mode.Items.Add(Kinds.IsSql(c.Kind) ? "SQL" : c.Kind == Kinds.Mongo ? "MongoDB query" : "Redis commands");
        _mode.Items.Add("C# snippet");
        _mode.SelectedIndex = _csharp ? 1 : 0;
        _switching = false;
        LoadDraft();
        BuildSaved();
        _ = LoadSchemaAsync();
    }

    private ContextMenu ConnectionMenu()
    {
        var menu = new ContextMenu();
        DataConnection? Picked() => (_connections.SelectedItem as ListBoxItem)?.Tag as DataConnection;
        MenuItem Item(string header, Action<DataConnection> act)
        {
            var m = new MenuItem { Header = header };
            m.Click += (_, _) => { if (Picked() is { } c) act(c); };
            return m;
        }
        menu.Items.Add(Item("Edit…", c => _ = EditAsync(c)));
        menu.Items.Add(Item("Test", c => _ = TestAsync(c)));
        menu.Items.Add(Item("Disconnect", c => _ = CloseAsync(c.Id)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Remove…", c => _ = RemoveAsync(c)));
        return menu;
    }

    private async Task<DataSession> SessionAsync(DataConnection c, CancellationToken cancel = default)
    {
        if (_sessions.TryGetValue(c.Id, out var open)) return open;
        _status.Text = "Connecting…";
        var session = await Task.Run(() => DataSession.OpenAsync(c, cancel), cancel);
        _sessions[c.Id] = session;
        _status.Text = Kinds.Title(c.Kind) + " · connected";
        return session;
    }

    private async Task CloseAsync(string id)
    {
        if (_repls.Remove(id, out var repl)) repl.Stop();
        if (_sessions.Remove(id, out var s)) await s.DisposeAsync();
        if (_current?.Id == id) _status.Text = "Disconnected";
    }

    private async Task TestAsync(DataConnection c)
    {
        try
        {
            await using var s = await Task.Run(() => DataSession.OpenAsync(c));
            _look.Context.Toast("Connected", c.Name);
        }
        catch (Exception ex) { _look.Context.Toast("Could not connect to " + c.Name, ex.GetBaseException().Message); }
    }

    private async Task RemoveAsync(DataConnection c)
    {
        if (!await _look.Context.ConfirmAsync("Remove connection", $"Remove \"{c.Name}\"? Saved queries in the wiki stay." + (c.Secret == "keyring" ? " Its password is taken out of the keyring." : ""), "Remove")) return;
        await CloseAsync(c.Id);
        if (c.Secret == "keyring") await Keyring.ForgetAsync(c.Id);
        _look.Try("Could not remove it", () => Store.Remove(c.Id));
        if (_current?.Id == c.Id) _current = null;
    }

    private async Task EditAsync(DataConnection? existing)
    {
        var c = existing?.Clone() ?? new DataConnection();
        var name = _look.Box(c.Name, "Production replica, Local app.db");
        var kind = new ComboBox { MinWidth = 220 };
        foreach (var k in Kinds.All) kind.Items.Add(Kinds.Title(k));
        kind.SelectedIndex = Math.Max(0, Array.IndexOf(Kinds.All, c.Kind));
        var cs = _look.Box(c.ConnectionString, "", mono: true);
        var example = _look.Text("", 11.5, "dim");
        var password = new TextBox { PasswordChar = '•', PlaceholderText = existing?.Secret == "keyring" ? "Kept in the keyring: leave empty to keep it" : "Leave empty if there is none, or it is in the connection string" };
        var keyring = new CheckBox { Content = "Keep the password in the system keyring (else it goes into the connection string, in the file)", IsChecked = Keyring.Available };
        if (!Keyring.Available) { keyring.IsEnabled = false; keyring.Content = "No keyring here (secret-tool or security): the password goes into the connection string"; }
        var notes = _look.Box(c.Notes, "Anything worth remembering");
        void ShowKind()
        {
            var k = Kinds.All[Math.Max(0, kind.SelectedIndex)];
            cs.PlaceholderText = Kinds.Example(k).Split("     ")[0];
            example.Text = "For example: " + Kinds.Example(k);
            password.IsEnabled = keyring.IsVisible = k != Kinds.Sqlite;
        }
        kind.SelectionChanged += (_, _) => ShowKind();
        ShowKind();
        var test = _look.Button("Test", () => { }, tip: "Try to connect with what is written here");
        var testResult = _look.Text("", 12, "dim");
        DataConnection Read() => new()
        {
            Id = c.Id, Name = name.Text ?? "", Kind = Kinds.All[Math.Max(0, kind.SelectedIndex)], ConnectionString = (cs.Text ?? "").Trim(), Notes = notes.Text ?? "",
            Secret = (password.Text ?? "").Length == 0 ? c.Secret : "",
        };
        test.Click += async (_, _) =>
        {
            testResult.Text = "Connecting…";
            try
            {
                var trial = Read();
                if ((password.Text ?? "").Length > 0) { trial.Secret = ""; trial.ConnectionString = Keyring.WithPassword(trial.Kind, trial.ConnectionString, password.Text!); }
                await using var s = await Task.Run(() => DataSession.OpenAsync(trial));
                testResult.Text = "Connected.";
            }
            catch (Exception ex) { testResult.Text = "Could not connect: " + ex.GetBaseException().Message; }
        };
        var body = _look.Column(14,
            _look.Field("Name", name),
            _look.Field("Kind", kind),
            _look.Field("Connection string", _look.Column(4, cs, example)),
            _look.Field("Password", _look.Column(6, password, keyring)),
            _look.Field("Notes", notes),
            _look.Row(10, test, testResult));
        await _look.FormAsync(existing is null ? "Add a connection" : $"Edit {existing.Name}", body, async () =>
        {
            var updated = Read();
            if (updated.ConnectionString.Length == 0) return "Give the connection string.";
            var pw = password.Text ?? "";
            if (pw.Length > 0 && keyring.IsChecked == true && keyring.IsEnabled) updated.Secret = "keyring";
            else if (pw.Length > 0) updated.ConnectionString = Keyring.WithPassword(updated.Kind, updated.ConnectionString, pw);
            updated = Store.Put(updated);
            if (pw.Length > 0 && updated.Secret == "keyring") await Keyring.StoreAsync(updated.Id, pw);
            else if (existing?.Secret == "keyring" && updated.Secret != "keyring") await Keyring.ForgetAsync(updated.Id);
            await CloseAsync(updated.Id); // the next query connects with what was saved
            _current = null;
            Dispatcher.UIThread.Post(() => { BuildConnections(); _connections.SelectedItem = _connections.Items.OfType<ListBoxItem>().FirstOrDefault(i => ((DataConnection)i.Tag!).Id == updated.Id); });
            return null;
        }, existing is null ? "Add" : "Save", width: 640, height: 600);
    }

    // ---- schema ----

    private async Task LoadSchemaAsync()
    {
        if (_current is not { } c) return;
        _schema.Items.Clear();
        _schemaStatus.Text = "Reading…";
        try
        {
            var session = await SessionAsync(c);
            var nodes = await Task.Run(() => session.SchemaAsync());
            if (_current?.Id != c.Id) return;
            foreach (var n in nodes) _schema.Items.Add(Node(n));
            SetWords(nodes);
            _schemaStatus.Text = nodes.Count == 0 ? "Nothing here yet." : $"{nodes.Count:N0} {(c.Kind == Kinds.Redis ? "keys" : c.Kind == Kinds.Mongo ? "collections" : "tables and views")}. Double-click one for its first rows.";
        }
        catch (Exception ex) { _schemaStatus.Text = "Could not read it: " + ex.GetBaseException().Message; }
    }

    private TreeViewItem Node(SchemaNode n)
    {
        var header = _look.Row(6, _look.Text(n.Schema is { Length: > 0 } s && s is not ("public" or "dbo") ? $"{s}.{n.Name}" : n.Name, 12.5, n.Kind == "column" ? null : null, bold: n.Kind != "column", wrap: false));
        if (n.Detail.Length > 0) header.Children.Add(_look.Text(n.Detail, 11, "faint", wrap: false));
        if (n.Kind == "view") header.Children.Add(_look.Text("view", 11, "purple", wrap: false));
        var item = new TreeViewItem { Tag = n, Header = header };
        foreach (var child in n.Children ?? []) item.Items.Add(Node(child));
        return item;
    }

    private ContextMenu SchemaMenu()
    {
        var menu = new ContextMenu();
        var peek = new MenuItem { Header = "First Rows" };
        peek.Click += (_, _) => { if (_schema.SelectedItem is TreeViewItem { Tag: SchemaNode n }) _ = PeekAsync(n); };
        var copy = new MenuItem { Header = "Copy Name" };
        copy.Click += async (_, _) =>
        {
            if (_schema.SelectedItem is TreeViewItem { Tag: SchemaNode n } && TopLevel.GetTopLevel(this)?.Clipboard is { } clip) await clip.SetTextAsync(n.Qualified);
        };
        var insert = new MenuItem { Header = "Insert Name in the Editor" };
        insert.Click += async (_, _) => { if (_schema.SelectedItem is TreeViewItem { Tag: SchemaNode n }) _editor.Document.Insert(await InsertOffsetAsync(), n.Name); };
        menu.Items.Add(peek); menu.Items.Add(copy); menu.Items.Add(insert);
        menu.Opening += (_, _) => peek.IsEnabled = _schema.SelectedItem is TreeViewItem { Tag: SchemaNode { Kind: not "column" } };
        return menu;
    }

    private async Task PeekAsync(SchemaNode node)
    {
        if (_current is not { } c) return;
        var session = await SessionAsync(c);
        if (_csharp) SwitchMode(false);
        _editor.Text = session.Peek(node);
        await RunAsync();
    }

    // ---- editor, drafts, saved queries ----

    private string DraftFile(DataConnection c, bool csharp) => Path.Combine(_plugin.DataDirectory, "drafts", c.Id + (csharp ? ".csx" : Extension(c)));
    private static string Extension(DataConnection c) => Kinds.IsSql(c.Kind) ? ".sql" : c.Kind == Kinds.Mongo ? ".mongo" : ".redis";

    private void SwitchMode(bool csharp)
    {
        if (_csharp == csharp) return;
        SaveDraft();
        _csharp = csharp;
        _switching = true;
        _mode.SelectedIndex = csharp ? 1 : 0;
        _switching = false;
        LoadDraft();
    }

    private void LoadDraft()
    {
        if (_current is not { } c) return;
        var file = DraftFile(c, _csharp);
        _loadingDraft = true;
        _editor.Text = File.Exists(file) ? File.ReadAllText(file)
            : _csharp ? "// C# against this connection: db.Query(\"…\"), db.Execute(\"…\"), db.Scalar(\"…\"). Help() lists more.\ndb.Query(\"select 1 as one\")\n"
            : c.Kind == Kinds.Mongo ? "db.collection.find({})\n" : c.Kind == Kinds.Redis ? "PING\n" : "";
        _editor.TextArea.TextView.Redraw();
        _loadingDraft = false;
        ReloadOther();
    }

    private bool _loadingDraft;
    private DispatcherTimer? _draftTimer;

    private void SaveDraftSoon()
    {
        if (_loadingDraft) return;
        _draftTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1.5), DispatcherPriority.Background, (_, _) => { _draftTimer!.Stop(); SaveDraft(); });
        _draftTimer.Stop();
        _draftTimer.Start();
    }

    private void SaveDraft()
    {
        if (_current is not { } c || _loadingDraft) return;
        try
        {
            var file = DraftFile(c, _csharp);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, _editor.Text);
            // Kept: the other editor need not ask to save it before :q.
            if (_other is { } other && other.Text == _editor.Text) other.MarkSaved();
        }
        catch (Exception ex) { _look.Context.Log("Could not keep the draft: " + ex.Message); }
    }

    /// <summary>The wiki folder of the connection's saved queries: Data/&lt;name&gt;.</summary>
    private string? SavedFolder() =>
        _current is { } c ? Path.Combine(_look.Context.WikiDirectory, "Data", Regex.Replace(c.Name, @"[\\/:*?""<>|]", "-")) : null;

    private void BuildSaved()
    {
        _saved.Items.Clear();
        if (SavedFolder() is not { } dir || !Directory.Exists(dir)) return;
        foreach (var f in Directory.EnumerateFiles(dir).Where(f => Path.GetExtension(f) is ".sql" or ".csx" or ".mongo" or ".redis" or ".txt").Order(StringComparer.OrdinalIgnoreCase))
            _saved.Items.Add(new ListBoxItem { Tag = f, Content = _look.Row(6, _look.Text(Path.GetFileNameWithoutExtension(f), 12.5, wrap: false), _look.Text(Path.GetExtension(f).TrimStart('.'), 11, "faint", wrap: false)) });
    }

    private void OpenSaved(string file)
    {
        try
        {
            SwitchMode(file.EndsWith(".csx", StringComparison.OrdinalIgnoreCase));
            _editor.Text = File.ReadAllText(file);
            _status.Text = "Opened " + Path.GetFileName(file);
        }
        catch (Exception ex) { _status.Text = ex.Message; }
        Dispatcher.UIThread.Post(() => _saved.SelectedItem = null);
    }

    /// <summary>
    /// A query file handed to avamux (Open with, `avamux open`): into the editor of the connection that is open, as a
    /// saved query opens. It does not run.
    /// </summary>
    public Task OpenFile(string file)
    {
        OpenSaved(file);
        if (_current is null) _status.Text = $"Opened {Path.GetFileName(file)}. Add or pick a connection to run it.";
        return Task.CompletedTask;
    }

    private async Task SaveAsync()
    {
        if (_current is not { } c || SavedFolder() is not { } dir) return;
        var name = await _look.Context.PromptAsync("Save to the wiki", $"Name (kept in the wiki's Data/{Path.GetFileName(dir)} folder)");
        if (string.IsNullOrWhiteSpace(name)) return;
        var file = Path.Combine(dir, Regex.Replace(name.Trim(), @"[\\/:*?""<>|]", "-") + (_csharp ? ".csx" : Extension(c)));
        _look.Try("Could not save it", () =>
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(file, _editor.Text);
            _status.Text = "Saved to the wiki: " + Path.GetRelativePath(_look.Context.WikiDirectory, file);
        });
        BuildSaved();
    }

    // ---- running ----

    private void Stop()
    {
        _running?.Cancel();
        if (_current is { } c && _repls.TryGetValue(c.Id, out var repl)) repl.Stop();
    }

    private void Message(string text, string? token = null) =>
        Dispatcher.UIThread.Post(() =>
        {
            var t = new SelectableTextBlock { Text = text, FontFamily = Look.Mono, FontSize = 12, TextWrapping = TextWrapping.Wrap };
            if (token is not null) t.Foreground = _look.Brush(token);
            _messages.Children.Add(t);
        });

    private void ShowResults(IEnumerable<(string Title, ResultGrid Grid)> grids)
    {
        var messages = (TabItem)_results.Items[^1]!;
        while (_results.Items.Count > 1) _results.Items.RemoveAt(0);
        var i = 0;
        foreach (var (title, grid) in grids) _results.Items.Insert(i++, new TabItem { Header = title, Content = grid });
        _results.SelectedIndex = i > 0 ? 0 : _results.Items.IndexOf(messages);
    }

    private async Task RunAsync(string? given = null)
    {
        if (_current is not { } c) { _status.Text = "Add or pick a connection first."; return; }
        if (_running is not null) return;
        var text = given ?? (_editor.SelectionLength > 0 ? _editor.SelectedText : _editor.Text);
        if (string.IsNullOrWhiteSpace(text)) return;
        SaveDraft();
        _messages.Children.Clear();
        var cts = _running = new CancellationTokenSource();
        _run.IsEnabled = false;
        _stop.IsEnabled = true;
        var maxRows = _plugin.State.MaxRows;
        try
        {
            var session = await SessionAsync(c, cts.Token);
            _status.Text = "Running…";
            if (_csharp) await RunSnippetAsync(c, session, text, maxRows);
            else
            {
                var outcome = await Task.Run(() => session.RunAsync(text, maxRows, null, cts.Token), cts.Token);
                foreach (var m in outcome.Messages) Message(m);
                ShowResults(outcome.Results.Select((r, n) => (r.Table.TableName is { Length: > 0 } t ? t : outcome.Results.Count == 1 ? "Result" : $"Result {n + 1}", new ResultGrid(_look, r.Table, r.Truncated))));
                _status.Text = $"{string.Join(", ", outcome.Messages.DefaultIfEmpty("Done"))} · {outcome.Elapsed.TotalMilliseconds:N0} ms";
            }
        }
        catch (OperationCanceledException) { _status.Text = "Stopped."; Message("Stopped.", "warn"); }
        catch (Exception ex)
        {
            var e = ex.GetBaseException();
            _status.Text = "Failed: " + e.Message.Split('\n')[0];
            Message(e.Message, "error");
            ShowResults([]);
            // A connection that broke is opened again next time.
            if (e is System.Data.Common.DbException or System.Net.Sockets.SocketException or TimeoutException) await CloseAsync(c.Id);
        }
        finally
        {
            _running = null;
            _run.IsEnabled = true;
            _stop.IsEnabled = false;
        }
    }

    private async Task RunSnippetAsync(DataConnection c, DataSession session, string code, int maxRows)
    {
        if (!_repls.TryGetValue(c.Id, out var repl))
        {
            var api = _look.Context.Services is Avamux.Core.AppServices services ? new AvamuxApi(services) : null;
            repl = new ReplSession(new DatabaseGlobals(new SnippetDb(session, maxRows), api), imports: ["System.Data", "System.Data.Common"]);
            repl.Output += (kind, text) => { if (kind != ReplOutputKind.Result) Message(text, kind == ReplOutputKind.Error ? "error" : kind == ReplOutputKind.Info ? "dim" : null); };
            _repls[c.Id] = repl;
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = await Task.Run(() => repl.RunAsync(code));
        if (result.HasValue && Tables.FromValue(result.Value, maxRows) is { } table)
            ShowResults([("Result", new ResultGrid(_look, table, false))]);
        else
        {
            if (result.HasValue) Message(ReplFormatter.Format(result.Value));
            ShowResults([]);
        }
        _status.Text = (result.Ok ? "Done" : result.Stopped ? "Stopped" : "Failed") + $" · {watch.Elapsed.TotalMilliseconds:N0} ms";
    }

    public void Dispose()
    {
        Detach();
        SaveDraft();
        Store.Changed -= OnStoreChanged;
        _running?.Cancel();
        foreach (var r in _repls.Values) r.Stop();
        foreach (var s in _sessions.Values) _ = s.DisposeAsync().AsTask();
        _sessions.Clear();
    }

    /// <summary>A command from an action.</summary>
    private sealed class Act(Action run) : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => run();
    }

    /// <summary>Keywords, strings, numbers and comments in the theme's colours, for SQL (and the C# mode's keywords).</summary>
    private sealed partial class Colorizer(Look look, Func<bool> csharp) : DocumentColorizingTransformer
    {
        private readonly IBrush _keyword = look.Brush("accent"), _string = look.Brush("ok"), _number = look.Brush("warn"), _comment = look.Brush("faint");

        [GeneratedRegex(@"(?i)\b(select|from|where|and|or|not|insert|into|values|update|set|delete|create|alter|drop|table|view|index|join|left|right|inner|outer|full|cross|on|as|group|by|order|having|limit|offset|top|distinct|union|all|case|when|then|else|end|null|is|in|like|between|exists|with|returning|primary|key|foreign|references|default|asc|desc|count|sum|avg|min|max|begin|commit|rollback|transaction|explain|analyze|pragma|show|describe|use)\b")]
        private static partial Regex Sql();

        [GeneratedRegex(@"\b(var|new|return|await|async|if|else|for|foreach|in|while|using|class|record|public|private|static|void|string|int|long|double|bool|true|false|null|from|where|select|orderby|let|join|group|into|this|is|as)\b")]
        private static partial Regex CSharp();

        [GeneratedRegex(@"'(?:[^']|'')*'|""(?:[^""\\]|\\.)*""")]
        private static partial Regex Strings();

        [GeneratedRegex(@"\b\d+(?:\.\d+)?\b")]
        private static partial Regex Numbers();

        protected override void ColorizeLine(DocumentLine line)
        {
            var text = CurrentContext.Document.GetText(line);
            void Paint(Regex re, IBrush brush)
            {
                foreach (Match m in re.Matches(text))
                    ChangeLinePart(line.Offset + m.Index, line.Offset + m.Index + m.Length, e => e.TextRunProperties.SetForegroundBrush(brush));
            }
            Paint(csharp() ? CSharp() : Sql(), _keyword);
            Paint(Numbers(), _number);
            Paint(Strings(), _string);
            var comment = csharp() ? text.IndexOf("//", StringComparison.Ordinal) : text.IndexOf("--", StringComparison.Ordinal);
            if (!csharp() && comment < 0 && text.TrimStart().StartsWith('#')) comment = text.IndexOf('#');
            if (comment >= 0) ChangeLinePart(line.Offset + comment, line.EndOffset, e => e.TextRunProperties.SetForegroundBrush(_comment));
        }
    }
}
