namespace Avamux.Core;

/// <summary>What the core needs from the UI shell. The default implementation does nothing (tests, headless).</summary>
public interface IAppHost
{
    Task SetClipboardAsync(string text);
    Task<string?> GetClipboardAsync();
    /// <summary>Switches the main window to a page (terminals, settings, watching, …).</summary>
    void Navigate(string page);
    string CurrentPage { get; }
    void Activate();
    void SelectTerminal(string id);
    string? SelectedTerminal { get; }
    /// <summary>The terminal with the keyboard in the selected tab: a pane of it when it is split, else the tab's own.</summary>
    string? SelectedPane { get; }
    /// <summary>Shows <paramref name="newPane"/> beside (or below) <paramref name="pane"/>, as a pane of the same tab.</summary>
    void SplitTerminal(string pane, string newPane, bool down);
    void Notify(string title, string message);
    void Quit();
    void ReloadDashboard();
    void OpenDashboardDevTools();
    void OpenWikiPage(string path);
    /// <summary>Opens a wiki page in the Wiki tab's tab in front ("here"), a new tab ("tab"), a group to the right ("side") or below ("below"), or a window of its own ("window").</summary>
    void OpenWikiPageIn(string path, string where) => OpenWikiPage(path);
    /// <summary>Opens Repositories in a new window, on one repository (null: all of them).</summary>
    void OpenRepositoriesWindow(string? id) { }
    /// <summary>Opens the command palette (or the which-key panel) over the window in front; null opens what the palette key opens.</summary>
    void OpenPalette(bool? whichKey) { }
    /// <summary>The actions the palette and which-key panel offer (id, title, topic, keys), or null without a window.</summary>
    System.Text.Json.Nodes.JsonNode? Actions() => null;
    /// <summary>Runs an action over the main window; <paramref name="pick"/> answers one that asks for a choice.</summary>
    Task<string> RunActionAsync(string id, string? pick) => throw new NotSupportedException("Actions need the running app.");
    /// <summary>The which-key map: { keys: [...], conflicts: [...] }, or null without a window.</summary>
    System.Text.Json.Nodes.JsonNode? KeyMap() => null;
    void SelectRepository(string? id);
    /// <summary>Runs a query in the Search tab.</summary>
    void Search(string query);
    /// <summary>Opens the theme editor, on a given theme or the current one.</summary>
    void OpenThemeEditor(string? theme);
    /// <summary>Shows (true), hides (false) or toggles (null) the boss screen.</summary>
    void BossScreen(bool? show);
    /// <summary>Renders a window (the main one, or the first whose title contains <paramref name="title"/>) to a PNG file; returns its title.</summary>
    Task<string> ScreenshotAsync(string file, string? title);
    /// <summary>Opens the map window of a disk scan.</summary>
    void OpenDiskMap(string scanId);
    /// <summary>
    /// Opens files and folders as Settings → Open with avamux says (or with <paramref name="action"/>, an action id
    /// or "choose"), as the system's Open with does. Returns at once; asking which way happens in the window.
    /// </summary>
    void OpenFiles(IReadOnlyList<string> paths, string? action) => throw new NotSupportedException("Opening files needs the running app.");

    /// <summary>
    /// Opens a file in an editor window (the editor Settings → Editors chooses for files). Completes when the window
    /// has opened, or with <paramref name="wait"/>, once it has closed, saying how.
    /// </summary>
    Task<EditOutcome> EditFileAsync(string path, int line, bool wait) => throw new NotSupportedException("Editing files needs the running app.");
}

/// <summary>How an editor window (`avamux edit`) ended.</summary>
public enum EditOutcome
{
    /// <summary>Still open (not waited for).</summary>
    Open,
    /// <summary>Closed with everything saved (or nothing changed).</summary>
    Done,
    /// <summary>Closed with changes not saved.</summary>
    Unsaved,
    /// <summary>Cancelled from inside (Neovim's :cq).</summary>
    Cancelled,
}

public class NullAppHost : IAppHost
{
    public string? Clipboard { get; set; }
    public virtual Task SetClipboardAsync(string text) { Clipboard = text; return Task.CompletedTask; }
    public virtual Task<string?> GetClipboardAsync() => Task.FromResult(Clipboard);
    public virtual void Navigate(string page) => CurrentPage = page;
    public string CurrentPage { get; protected set; } = "terminals";
    public virtual void Activate() { }
    public virtual void SelectTerminal(string id) => SelectedTerminal = id;
    public string? SelectedTerminal { get; protected set; }
    public string? SelectedPane => SelectedTerminal;
    public virtual void SplitTerminal(string pane, string newPane, bool down) { }
    public virtual void Notify(string title, string message) { }
    public virtual void Quit() { }
    public virtual void ReloadDashboard() { }
    public virtual void OpenDashboardDevTools() { }
    public virtual void OpenWikiPage(string path) { }
    public virtual void SelectRepository(string? id) { }
    public virtual void Search(string query) { }
    public virtual void OpenThemeEditor(string? theme) { }
    public virtual void BossScreen(bool? show) { }
    public virtual void OpenDiskMap(string scanId) { }
    public virtual Task<string> ScreenshotAsync(string file, string? title) => throw new NotSupportedException("There is no window to take a picture of.");
}

public static class Shell
{
    /// <summary>Opens a URL or file with the desktop's default handler.</summary>
    public static void Open(string target)
    {
        try
        {
            var psi = OperatingSystem.IsMacOS() ? new System.Diagnostics.ProcessStartInfo("open")
                : OperatingSystem.IsWindows() ? new System.Diagnostics.ProcessStartInfo("explorer")
                : new System.Diagnostics.ProcessStartInfo("xdg-open");
            psi.ArgumentList.Add(target);
            psi.UseShellExecute = false;
            psi.RedirectStandardError = true;
            psi.RedirectStandardOutput = true;
            System.Diagnostics.Process.Start(psi);
        }
        catch (Exception ex) { Logging.Log.Error("shell", $"Could not open {target}", ex); }
    }

    /// <summary>Opens the file manager with a file selected (or, failing that, its folder).</summary>
    public static void ShowInFolder(string path)
    {
        try
        {
            path = Path.GetFullPath(path);
            if (OperatingSystem.IsMacOS()) { Start("open", "-R", path); return; }
            if (OperatingSystem.IsWindows()) { Start("explorer", "/select," + path); return; }
            // The freedesktop file manager interface selects the file; most file managers implement it.
            try
            {
                using var p = Start("dbus-send", "--session", "--print-reply", "--dest=org.freedesktop.FileManager1", "/org/freedesktop/FileManager1",
                    "org.freedesktop.FileManager1.ShowItems", "array:string:" + new Uri(path).AbsoluteUri, "string:");
                if (p is not null && p.WaitForExit(3000) && p.ExitCode == 0) return;
            }
            catch { /* fall back to opening the folder */ }
            Open(Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? path);
        }
        catch (Exception ex) { Logging.Log.Error("shell", $"Could not show {path}", ex); }
    }

    private static System.Diagnostics.Process? Start(string file, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return System.Diagnostics.Process.Start(psi);
    }

    public sealed record RunResult(int ExitCode, string Stdout, string Stderr, bool TimedOut);

    /// <summary>Runs a command line through the user's shell and captures its output.</summary>
    public static async Task<RunResult> RunAsync(string commandLine, string? cwd = null, IDictionary<string, string>? env = null,
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(commandLine);
        return await RunAsync(psi, cwd, env, timeout, ct);
    }

    public static async Task<RunResult> RunAsync(string file, IEnumerable<string> args, string? cwd = null, IDictionary<string, string>? env = null,
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return await RunAsync(psi, cwd, env, timeout, ct);
    }

    private static async Task<RunResult> RunAsync(System.Diagnostics.ProcessStartInfo psi, string? cwd, IDictionary<string, string>? env, TimeSpan? timeout, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(cwd) && Directory.Exists(cwd)) psi.WorkingDirectory = cwd;
        if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;
        using var p = new System.Diagnostics.Process { StartInfo = psi };
        p.Start();
        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = p.StandardError.ReadToEndAsync(CancellationToken.None);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout is { } t) cts.CancelAfter(t);
        var timedOut = false;
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            timedOut = true;
            try { p.Kill(true); } catch { }
        }
        var o = await stdout.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(x => x.IsCompletedSuccessfully ? x.Result : "");
        var e = await stderr.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(x => x.IsCompletedSuccessfully ? x.Result : "");
        return new RunResult(timedOut ? -1 : p.ExitCode, o, e, timedOut);
    }
}
