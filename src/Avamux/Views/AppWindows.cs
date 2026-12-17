using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Avamux.Views;

/// <summary>
/// avamux's own windows, and moving between them as other apps do: Meta+` (Cmd+` on macOS) for the next one,
/// with Shift for the previous one. The keys are caught wherever the keyboard is, so a terminal, avim or a browser
/// pane doesn't get them: every window's keys (a class handler), each web view's GTK key events on Linux
/// (<see cref="FromWebView"/>), and AppKit's key monitor on macOS (<see cref="FromMac"/>), where the Window menu
/// (<see cref="MacMenuBar"/>) shows them too. <c>ui.windowCycleKeys</c> off leaves the keys to what has the keyboard.
/// </summary>
public static class AppWindows
{
    private static bool _installed;

    /// <summary>
    /// Whether Meta+` and Meta+Shift+` (Cmd on macOS) step through avamux's windows. Safe from any thread: a change
    /// to the settings replaces the whole settings object.
    /// </summary>
    public static bool CycleKeysOn => App.Services.Config.Settings.Ui.WindowCycleKeys;

    /// <summary>Where the open windows come from, for tests (which run without the desktop lifetime that lists them).</summary>
    internal static Func<IEnumerable<Window>>? OpenWindows;

    /// <summary>The windows that can be stepped through and listed: not the palette or the which-key panel, nor helpers kept off the taskbar.</summary>
    public static List<Window> List() =>
        (OpenWindows?.Invoke() ?? (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows ?? [])
            .Where(w => w.IsVisible && w is not CommandPaletteWindow and not WhichKeyWindow && w.ShowInTaskbar).ToList();

    /// <summary>The window in front: the active one of ours, else the main window.</summary>
    public static Window? Active => List().FirstOrDefault(w => w.IsActive) ?? Ui.Main;

    /// <summary>
    /// Brings forward the window <paramref name="by"/> steps from <paramref name="from"/> in opening order, wrapping
    /// around. Minimised windows are passed over, as the Mac's Cmd+` does; false when there is no other window.
    /// </summary>
    public static bool Step(Window? from, int by)
    {
        var list = List();
        if (list.Count < 2) return false;
        var start = from is null ? -1 : list.IndexOf(from);
        if (start < 0) start = Math.Max(0, list.FindIndex(w => w.IsActive));
        for (var i = 1; i < list.Count; i++)
        {
            var next = list[((start + by * i) % list.Count + list.Count) % list.Count];
            if (next.WindowState == WindowState.Minimized) continue;
            Show(next);
            return true;
        }
        return false;
    }

    /// <summary>Brings a window forward (restoring it when minimised) and gives it the keyboard.</summary>
    public static void Show(Window window)
    {
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    /// <summary>A window's name for lists: its title without the "avamux — " every title starts with.</summary>
    public static string Name(Window window)
    {
        var title = window.Title ?? "";
        foreach (var prefix in new[] { "avamux — ", "avamux - " })
            if (title.StartsWith(prefix, StringComparison.Ordinal) && title.Length > prefix.Length) return title[prefix.Length..];
        return title.Length > 0 ? title : "avamux";
    }

    /// <summary>Starts catching the keys in every window. Call once.</summary>
    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        InputElement.KeyDownEvent.AddClassHandler<Window>(OnKeyDown, RoutingStrategies.Tunnel);
        if (OperatingSystem.IsMacOS()) MacMenuBar.InstallEverywhere();
    }

    private static void OnKeyDown(Window window, KeyEventArgs e)
    {
        if (!CycleKeysOn || window is CommandPaletteWindow or WhichKeyWindow) return;
        if (!IsCycleKey(e.Key, e.KeySymbol, e.KeyModifiers, out var back)) return;
        e.Handled = true;
        Step(window, back ? -1 : 1);
    }

    /// <summary>Meta+` or Meta+Shift+` (Cmd on macOS, the Super or Windows key elsewhere), with no other modifier.</summary>
    public static bool IsCycleKey(Key key, string? symbol, KeyModifiers mods, out bool back)
    {
        back = (mods & KeyModifiers.Shift) != 0;
        if ((mods & ~KeyModifiers.Shift) != KeyModifiers.Meta) return false;
        return key == Key.OemTilde || symbol is "`" or "~";
    }

    /// <summary>The same for a GTK key (a web view on Linux): its name and modifier state.</summary>
    public static bool IsCycleKey(string keyName, uint state, out bool back)
    {
        const uint shiftMask = 1, ctrlMask = 4, altMask = 8, mod4Mask = 1 << 6, superMask = 1 << 26, metaMask = 1 << 28;
        back = (state & shiftMask) != 0;
        if ((state & (ctrlMask | altMask)) != 0 || (state & (superMask | mod4Mask | metaMask)) == 0) return false;
        return keyName is "grave" or "asciitilde" or "dead_grave" or "dead_tilde";
    }

    /// <summary>
    /// A key typed into a web view (Linux, on the GLib thread). True swallows it: the page never sees the window keys
    /// while they step through the windows.
    /// </summary>
    public static bool FromWebView(Avalonia.Controls.NativeWebView web, string keyName, uint state, bool down)
    {
        if (!CycleKeysOn || !IsCycleKey(keyName, state, out var back)) return false;
        if (down) Dispatcher.UIThread.Post(() => Step(TopLevel.GetTopLevel(web) as Window, back ? -1 : 1));
        return true;
    }

    /// <summary>A key anywhere in the app on macOS (main thread). True swallows it.</summary>
    internal static bool FromMac(MacKeyMonitor.KeyEvent e)
    {
        if (!e.IsKey || !CycleKeysOn || !e.Meta || e.Ctrl || e.Alt || e.Name is not ("`" or "~")) return false;
        if (e.Down) Dispatcher.UIThread.Post(() => Step(Active, e.Shift ? -1 : 1));
        return true;
    }
}
