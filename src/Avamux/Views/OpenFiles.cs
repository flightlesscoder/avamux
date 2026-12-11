using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avamux.Core;
using Avamux.Core.OpenWith;
using Avamux.Scripting;

namespace Avamux.Views;

/// <summary>
/// Opens what the system's "Open with" (or `avamux open`, or Finder) hands avamux: each file or folder by its kind
/// (<see cref="FileKinds"/>), the way Settings → Open with avamux says, asking when the setting is "choose".
/// Files that arrive before the window is up wait for it.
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

    private static async Task OpenAllAsync(IReadOnlyList<string> paths, string? action)
    {
        foreach (var path in paths)
        {
            try { await OpenAsync(path, action); }
            catch (Exception ex)
            {
                Core.Logging.Log.Error("open", $"Could not open {path}", ex);
                Ui.Toast(null, "Could not open " + Path.GetFileName(path.TrimEnd('/')), ex.Message);
            }
        }
    }

    private static IReadOnlyList<Avamux.Plugins.PluginFileHandler> Handlers() => App.Services.Plugins.FileHandlers().Select(h => h.Handler).ToList();

    public static async Task OpenAsync(string path, string? forced = null)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) { Ui.Toast(null, "File not found", path); return; }
        if (FileKinds.Of(path) is not { } kind)
        {
            // Audio, video, archives and the like: the wiki's preview shows them, with "Open in default app".
            MarkdownFiles.OpenInAvamux(path);
            return;
        }
        var actions = FileKinds.ActionsFor(kind, Handlers());
        var action = FileKinds.Pick(kind, actions, forced ?? App.Services.Config.Settings.OpenWith.For(kind.Id));
        if (action.Id == FileKinds.Choose)
        {
            if (await ChooseAsync(kind, actions, path) is not { } picked) return;
            action = picked;
        }
        await RunAsync(kind, action, path);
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

    private static async Task RunAsync(FileKind kind, OpenAction action, string path)
    {
        var s = App.Services;
        var main = Ui.Main;
        if (Handlers().FirstOrDefault(h => h.Kind == kind.Id && h.Id == action.Id) is { } handler)
        {
            main?.Activate();
            await handler.Open(path);
            return;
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
                MarkdownFiles.OpenInAvamux(path);
                break;
        }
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
