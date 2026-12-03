using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avamux.Core;

namespace Avamux;

/// <summary>Bridges core services to the window. Safe to call from any thread.</summary>
public sealed class AppHost(MainWindow window, IClassicDesktopStyleApplicationLifetime lifetime) : IAppHost
{
    private static void Ui(Action a)
    {
        if (Dispatcher.UIThread.CheckAccess()) a(); else Dispatcher.UIThread.Post(a);
    }

    public Task SetClipboardAsync(string text) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (window.Clipboard is { } c) await c.SetTextAsync(text);
    });

    public Task<string?> GetClipboardAsync() => Dispatcher.UIThread.InvokeAsync(async () =>
        window.Clipboard is { } c ? await c.TryGetTextAsync() : null);

    public Task<string> ScreenshotAsync(string file, string? title) => Dispatcher.UIThread.InvokeAsync<string>(() =>
    {
        var target = title is null ? window : lifetime.Windows.FirstOrDefault(w => w.IsVisible && (w.Title ?? "").Contains(title, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"No open window has '{title}' in its title.");
        // A minimized window is not laid out: a page shown since then (app nav) would be drawn as it was before.
        target.UpdateLayout();
        var scale = target.RenderScaling;
        var size = new Avalonia.PixelSize((int)(target.Bounds.Width * scale), (int)(target.Bounds.Height * scale));
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(size, new Avalonia.Vector(96 * scale, 96 * scale));
        bitmap.Render(target);
        bitmap.Save(file, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        return target.Title ?? "";
    }).GetTask();

    public void OpenDiskMap(string scanId) => Ui(() =>
    {
        if (App.Services.Disks.Find(scanId) is { } scan) Views.DiskMapWindow.Open(scan, start: false);
    });

    public void Navigate(string page) => Ui(() => window.Navigate(page));
    public string CurrentPage => window.CurrentPage;

    public void Activate() => Ui(() =>
    {
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Show();
        window.Activate();
    });

    public void SelectTerminal(string id) => Ui(() =>
    {
        // A detached tab is selected in its own window, which comes to the front.
        if (Views.TerminalLayout.WindowOf(id) is { } w) { w.Page.Select(id); w.Activate(); }
        // The terminal of a custom page is shown by going to that page.
        else if (Views.CustomTerminalPage.PageKeyOf(id) is { } page) window.Navigate(page);
        else window.Terminals.Select(id);
    });
    public string? SelectedTerminal => window.Terminals.SelectedId;
    public string? SelectedPane => SelectedTerminal is { } tab ? Views.TerminalLayout.FocusedPane(tab) : null;
    public void SplitTerminal(string pane, string newPane, bool down) => Ui(() =>
        (Views.TerminalLayout.WindowOf(pane)?.Page ?? window.Terminals).AddSplit(pane, newPane, down));
    public void Notify(string title, string message) => Ui(() =>
    {
        window.Toast(title, message);
        // Only worth the taskbar's attention when none of the app's windows is in front to show the toast.
        if (App.Services.Config.Settings.Ui.TaskbarAlert && !lifetime.Windows.Any(w => w.IsActive)) TaskbarAlert.Raise(window);
    });
    public void Quit() => Ui(() => lifetime.Shutdown());
    public void ReloadDashboard() => Ui(() => window.Page<Views.DashboardPage>("dashboard")?.Reload());
    public void OpenDashboardDevTools() => Ui(() => window.Page<Views.DashboardPage>("dashboard")?.OpenDevTools());
    public void OpenWikiPage(string path) => Ui(() => window.Page<Views.WikiPage>("wiki")?.Open(path));
    public void OpenWikiPageIn(string path, string where) => Ui(() =>
    {
        var place = where switch { "tab" => Views.WikiPlace.NewTab, "side" => Views.WikiPlace.Side, "below" => Views.WikiPlace.Below, "window" => Views.WikiPlace.Window, _ => Views.WikiPlace.Here };
        if (place == Views.WikiPlace.Window) { Views.WikiWindow.Show(path, window).Activate(); return; }
        window.Page<Views.WikiPage>("wiki")?.OpenIn(path, place);
    });
    public void OpenRepositoriesWindow(string? id) => Ui(() => Views.RepositoriesWindow.Show(window, id));
    public void BossScreen(bool? show) => Ui(() => window.ToggleBoss(show));
    public void OpenThemeEditor(string? theme) => Ui(() => Views.ThemeEditorWindow.Open(window, theme));
    public void Search(string query) => Ui(() => window.Page<Views.SearchPage>("search")?.Run(query));
    public void SelectRepository(string? id) => Ui(() =>
    {
        // The wiki's repository has a screen of its own.
        if (id == Avamux.Core.Wiki.WikiService.RepoId) Views.WikiGitWindow.Show(window);
        else window.Page<Views.RepositoriesPage>("repositories")?.SelectRepo(id);
    });
}
