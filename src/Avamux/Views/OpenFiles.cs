using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Media;
using Avalonia.Threading;
using Avamux.Core;
using Avamux.Core.OpenWith;
using Avamux.Scripting;

namespace Avamux.Views;

/// <summary>
/// Opens files and folders in avamux: what the system's "Open with" (or `avamux open`, or Finder) hands it, and what
/// is picked or dropped in avamux itself (the Open button, Open File…, the recent list). Each goes by its kind
/// (<see cref="FileKinds"/>), the way Settings → Open with avamux says, asking when the setting is "choose"; a file
/// avamux has no way to open gets a window that says what it is. What opens goes on the recent list
/// (<see cref="Core.OpenWith.RecentFiles"/>). Files that arrive before the window is up wait for it.
/// </summary>
public static class OpenFiles
{
    private static readonly List<(IReadOnlyList<string> Paths, string? Action)> Waiting = [];
    private static bool _ready;

    /// <summary>Opens files and folders (full paths) on the UI thread, after the main window is up.</summary>
    public static void Open(IReadOnlyList<string> paths, string? action = null)
    {
        if (paths.Count == 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_ready) { Waiting.Add((paths, action)); return; }
            _ = OpenAllAsync(paths, action);
        });
    }

    /// <summary>The main window is up: opens what arrived before it.</summary>
    public static void Ready()
    {
        _ready = true;
        foreach (var (paths, action) in Waiting.ToList()) _ = OpenAllAsync(paths, action);
        Waiting.Clear();
    }

    /// <summary>The window dialogs belong to when there is no main window (the UI tests' own).</summary>
    internal static Window? DialogOwner { get; set; }

    /// <summary>Opens each in turn; one that fails says why and the rest still open.</summary>
    public static async Task OpenAllAsync(IReadOnlyList<string> paths, string? action = null)
    {
        foreach (var path in paths)
        {
            try { await OpenAsync(path, action); }
            catch (Exception ex) { Failed(path, ex); }
        }
    }

    private static IReadOnlyList<Avamux.Plugins.PluginFileHandler> Handlers() => App.Services.Plugins.FileHandlers().Select(h => h.Handler).ToList();

    /// <summary>The ways a file or folder can be opened (its kind's, and plugins'), without "Ask each time"; none for a file avamux does not know.</summary>
    public static IReadOnlyList<OpenAction> WaysFor(string path) =>
        FileKinds.Of(path) is { } kind ? FileKinds.ActionsFor(kind, Handlers()).Where(a => a.Id != FileKinds.Choose).ToList() : [];

    /// <summary>Files the wiki's preview shows although no kind covers them: audio, video and archives.</summary>
    private static bool Previewable(string path) => Core.Wiki.WikiService.KindOf(path) is Core.Wiki.WikiKind.Audio or Core.Wiki.WikiKind.Video or Core.Wiki.WikiKind.Archive;

    public static async Task OpenAsync(string path, string? forced = null)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) is { Length: > 0 } full ? full : path;
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            var listed = App.Services.Recent.Find(path) is not null;
            if (listed) Ui.Toast(null, $"{Name(path)} is not there any more", path, "Remove from Recent", () => App.Services.Recent.Remove(path));
            else Ui.Toast(null, "File not found", path);
            return;
        }
        if (CannotRead(path) is { } why) { Failed(path, why); return; }
        if (FileKinds.Of(path) is not { } kind)
        {
            // Audio, video and archives: the wiki's preview shows them, with "Open in default app".
            if (Previewable(path) || forced == "preview")
            {
                if (!MarkdownFiles.OpenInAvamux(path)) Note(path, null, "preview");
                return;
            }
            await UnknownAsync(path);
            return;
        }
        var actions = FileKinds.ActionsFor(kind, Handlers());
        var action = FileKinds.Pick(kind, actions, forced ?? App.Services.Config.Settings.OpenWith.For(kind.Id));
        if (action.Id == FileKinds.Choose)
        {
            if (await ChooseAsync(kind, actions, path) is not { } picked) return;
            action = picked;
        }
        // A page of the wiki opened in the wiki goes on the list as a wiki page (the wiki's view puts it there).
        if (!await RunAsync(kind, action, path)) Note(path, kind.Id, action.Id);
    }

    private static string Name(string path) => Path.GetFileName(path.TrimEnd('/', '\\')) is { Length: > 0 } n ? n : path;

    private static void Note(string path, string? kind, string? action)
    {
        try { App.Services.Recent.Note(path, kind, action); }
        catch (Exception ex) { Core.Logging.Log.Warn("recent", $"Could not note {path}: {ex.Message}"); }
    }

    /// <summary>Why a file or folder cannot be read (no permission, a broken disk), in words; null when it can.</summary>
    private static string? CannotRead(string path)
    {
        try
        {
            if (File.Exists(path)) { using var _ = File.OpenRead(path); }
            else using (var e = Directory.EnumerateFileSystemEntries(path).GetEnumerator()) e.MoveNext();
            return null;
        }
        catch (Exception ex) { return Why(ex); }
    }

    /// <summary>An exception as a reason a person can act on.</summary>
    private static string Why(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "avamux is not allowed to read it (its permissions keep it out).",
        FileNotFoundException or DirectoryNotFoundException => "It is not there any more.",
        PathTooLongException => "Its path is too long.",
        IOException io => "It could not be read: " + io.Message,
        OutOfMemoryException => "It is too big to open.",
        _ => ex.GetBaseException().Message,
    };

    /// <summary>Opening went wrong: says so, with what can still be done (its default app, or its folder).</summary>
    private static void Failed(string path, Exception ex)
    {
        Core.Logging.Log.Error("open", $"Could not open {path}", ex);
        Failed(path, Why(ex));
    }

    private static void Failed(string path, string why)
    {
        Core.Logging.Log.Warn("open", $"Could not open {path}: {why}");
        if (File.Exists(path)) Ui.Toast(null, "Could not open " + Name(path), why, "Show in Folder", () => Shell.ShowInFolder(path));
        else Ui.Toast(null, "Could not open " + Name(path), why);
    }

    /// <summary>
    /// A file avamux has no way to open: a window that says what it is (its type, size, date, the app the system
    /// opens it with) and offers that app or its folder instead.
    /// </summary>
    public static async Task UnknownAsync(string path)
    {
        if ((Ui.Main ?? DialogOwner) is not { } main) return;
        var facts = new StackPanel { Spacing = 4 };
        var looking = Ui.Text("Looking at the file…", "dim", 12.5);
        facts.Children.Add(looking);
        void Fact(string label, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            facts.Children.Add(new DockPanel
            {
                Children =
                {
                    new TextBlock { Text = label, Width = 110, Foreground = Ui.Dim, FontSize = 12.5 }.Dock(Dock.Left),
                    new TextBlock { Text = value, TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 12.5 },
                },
            });
        }
        _ = Task.Run(() => FileFacts.OfAsync(path)).ContinueWith(t => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            facts.Children.Remove(looking);
            var f = t.IsCompletedSuccessfully ? t.Result : new FileFacts(path, null, null, null, null, null);
            Fact("What it is", f.Description);
            Fact("Type", f.Mime);
            Fact("Size", f.Size is { } n ? FileFacts.Bytes(n) : null);
            Fact("Changed", f.Modified?.ToString("g"));
            Fact("Folder", Path.GetDirectoryName(path));
            Fact("Opens with", f.DefaultApp ?? (OperatingSystem.IsLinux() && f.Mime is not null ? "No app is set for this type." : null));
        }));
        main.Activate();
        var picked = await Ui.ChoiceAsync(main, "avamux cannot open this file",
            $"avamux has no way to open {Name(path)}: it is not text, a picture, a PDF, audio, video or another kind avamux knows, and no plugin takes it.",
            facts, ("Close", false), ("Show in Folder", false), ("Open in Default App", true));
        if (picked == 1) Shell.ShowInFolder(path);
        else if (picked == 2) Shell.Open(path);
    }

    // ---- from avamux itself: pickers, drops, the recent list ----

    /// <summary>Asks for files and opens each by its kind.</summary>
    public static async Task PickFilesAsync(TopLevel owner, string? action = null)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Open in avamux", AllowMultiple = true });
        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        if (paths.Count > 0) await OpenAllAsync(paths, action);
    }

    /// <summary>Asks for a folder and opens it the way folders open (a terminal tab, its repository, a disk map).</summary>
    public static async Task PickFolderAsync(TopLevel owner)
    {
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Open a folder in avamux", AllowMultiple = false });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path) await OpenAllAsync([path]);
    }

    /// <summary>
    /// Opens an item of the recent list again, the way it was opened last (or <paramref name="action"/>). A wiki page
    /// opens in <paramref name="wiki"/> when given (the wiki whose sidebar it was picked in), else on the Wiki page.
    /// </summary>
    public static async Task OpenRecentAsync(RecentItem item, string? action = null, WikiPage? wiki = null)
    {
        if (item.Group != RecentFiles.Wiki) { await OpenAllAsync([item.Path], action ?? item.Action); return; }
        if (!RecentFiles.Exists(item, p => App.Services.Wiki.Resolve(p)))
        {
            Ui.Toast(null, $"{item.Name} is not in the wiki any more", item.Path, "Remove from Recent", () => App.Services.Recent.Remove(item.Path, RecentFiles.Wiki));
            return;
        }
        if (wiki is not null) { wiki.Open(item.Path); return; }
        if (Ui.Main is not { } main) return;
        main.Navigate("wiki");
        main.Page<WikiPage>("wiki")?.Open(item.Path);
        main.Activate();
    }

    /// <summary>The local files and folders being dragged (none when it is not files).</summary>
    public static IReadOnlyList<string> Dragged(DragEventArgs e) =>
        e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).Where(p => p is not null && (File.Exists(p) || Directory.Exists(p))).Select(p => p!).ToList() ?? [];

    /// <summary>
    /// Files and folders dropped on <paramref name="target"/> open in avamux; while they are over it, it gets the
    /// "dropping" class (for a highlight). <paramref name="dropped"/> runs after a drop (to close a menu).
    /// </summary>
    public static void AcceptDrops(Control target, Action? dropped = null, Action<bool>? highlight = null)
    {
        DragDrop.SetAllowDrop(target, true);
        target.AddHandler(DragDrop.DragEnterEvent, (_, e) => { if (Dragged(e).Count > 0) { target.Classes.Add("dropping"); highlight?.Invoke(true); } });
        target.AddHandler(DragDrop.DragLeaveEvent, (_, _) => { target.Classes.Remove("dropping"); highlight?.Invoke(false); });
        target.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            if (Dragged(e).Count == 0) return;
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        target.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            target.Classes.Remove("dropping");
            highlight?.Invoke(false);
            var paths = Dragged(e);
            if (paths.Count == 0) return;
            e.Handled = true;
            dropped?.Invoke();
            Open(paths);
        }, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>Asks which way to open a file, with a box to make the answer the setting.</summary>
    private static async Task<OpenAction?> ChooseAsync(FileKind kind, IReadOnlyList<OpenAction> actions, string path)
    {
        if (Ui.Main is not { } main) return null;
        var ways = actions.Where(a => a.Id != FileKinds.Choose).ToList();
        var remember = new CheckBox { Content = $"Always open {kind.InText} this way (Settings → Open with avamux can change it)" };
        var body = new StackPanel { Spacing = 6 };
        foreach (var w in ways) body.Children.Add(new TextBlock { Text = $"{w.Title}: {w.Help}", TextWrapping = TextWrapping.Wrap, Foreground = Ui.Dim, FontSize = 12.5 });
        body.Children.Add(remember);
        main.Activate();
        var picked = await Ui.ChoiceAsync(main, "Open with avamux", $"How should avamux open {Path.GetFileName(path.TrimEnd('/'))}?\n{path}", body,
            [("Cancel", false), .. ways.Select((w, i) => (w.Title, i == 0))]);
        if (picked is not { } i || i == 0) return null;
        var chosen = ways[i - 1];
        if (remember.IsChecked == true)
            Ui.Try(main, () => App.Services.Config.Set(kind.SettingKey, System.Text.Json.Nodes.JsonValue.Create(chosen.Id)), "Could not save the choice");
        return chosen;
    }

    /// <summary>Opens a file one way. True when it went to the wiki as one of its own pages (which the wiki notes as recent).</summary>
    private static async Task<bool> RunAsync(FileKind kind, OpenAction action, string path)
    {
        var s = App.Services;
        var main = Ui.Main;
        if (Handlers().FirstOrDefault(h => h.Kind == kind.Id && h.Id == action.Id) is { } handler)
        {
            main?.Activate();
            await handler.Open(path);
            return false;
        }
        switch (kind.Id, action.Id)
        {
            case ("folders", "terminal"):
                await TerminalAsync(path);
                break;
            case ("folders", "repository"):
                try
                {
                    var repo = await s.Repos.AddAsync(path);
                    s.Host.Navigate("repositories");
                    s.Host.SelectRepository(repo.Id);
                    s.Host.Activate();
                }
                catch (InvalidOperationException)
                {
                    await TerminalAsync(path);
                    Ui.Toast(null, "Not a git repository", $"{path} is not in a git repository, so it opened in a terminal tab.");
                }
                break;
            case ("folders", "diskmap"):
                var scan = s.Disks.ForFolder(path);
                if (scan.State == Core.SystemInfo.DiskScanState.New) scan.Start();
                else if (scan.State is Core.SystemInfo.DiskScanState.Stopped or Core.SystemInfo.DiskScanState.Paused) scan.Resume();
                s.Host.OpenDiskMap(scan.Id);
                break;
            case ("csharp", "interactive"):
                if (new FileInfo(path).Length > Core.Wiki.WikiService.MaxEditableBytes) throw new InvalidOperationException("The file is too big for C# Interactive's input.");
                var code = await File.ReadAllTextAsync(path);
                if (main is null) break;
                main.Navigate("interactive");
                main.Page<InteractivePage>("interactive")?.LoadCode(code, Path.GetFileName(path));
                s.Host.Activate();
                break;
            case ("html" or "styles", "dashboard" or "dashboard-source"):
                await ToDashboardAsync(path, action.Id == "dashboard-source");
                break;
            case ("pictures", "imageeditor"):
                ImageEditor.Open(path, owner: main);
                break;
            case ("calendar", "import"):
                await CalendarImportWindow.ShowAsync(path);
                break;
            case ("patches", "apply"):
                await PatchApplyWindow.ShowAsync(path);
                break;
            default:
                // The editor and preview: the wiki's, in a window of its own (a page of the wiki opens on the Wiki page).
                return MarkdownFiles.OpenInAvamux(path);
        }
        return false;
    }

    private static async Task TerminalAsync(string folder)
    {
        var s = App.Services;
        var session = await s.Terminals.CreateFromProfileAsync(null, folder, null);
        s.Host.Navigate("terminals");
        s.Host.SelectTerminal(session.Id);
        s.Host.Activate();
    }

    /// <summary>
    /// Copies a file into the Dashboard's folder (asking before it replaces a different file of the same name) and,
    /// for <paramref name="asSource"/>, adds it as a source every Dashboard page loads; then shows the Dashboard.
    /// </summary>
    private static async Task ToDashboardAsync(string path, bool asSource)
    {
        var s = App.Services;
        var name = Path.GetFileName(path);
        var target = Path.Combine(s.Dashboard.Root, name);
        var same = string.Equals(Path.GetFullPath(target), Path.GetFullPath(path), StringComparison.Ordinal);
        if (!same && File.Exists(target) && !SameBytes(await File.ReadAllBytesAsync(target), await File.ReadAllBytesAsync(path)))
        {
            if (Ui.Main is not { } main) return;
            main.Activate();
            if (!await Ui.ConfirmAsync(main, "Replace a Dashboard file", $"The Dashboard's folder already has a different {name}. Replace it with this one?\n{path}", "Replace")) return;
        }
        if (!same) File.Copy(path, target, overwrite: true);
        var added = false;
        if (asSource && !s.Dashboard.Sources.Any(x => x.Url == name))
        {
            s.Dashboard.AddSource(name, Path.GetExtension(name).Equals(".css", StringComparison.OrdinalIgnoreCase) ? "css" : "js");
            added = true;
        }
        s.Host.ReloadDashboard();
        s.Host.Navigate("dashboard");
        s.Host.Activate();
        Ui.Toast(null, same ? $"{name} is the Dashboard's own" : $"Copied {name} to the Dashboard",
            added ? "Every Dashboard page loads it now (Settings → Dashboard lists the sources)." : asSource ? "It was a source already, so pages load the new copy." : "Pages that link to it use it.");
    }

    private static bool SameBytes(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);
}
