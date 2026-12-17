using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avamux.Core.OpenWith;

namespace Avamux.Views;

/// <summary>
/// The Mac's menu bar, on every avamux window: File (Open File… ⌘O, Open Folder… ⇧⌘O, Open Recent) and Window
/// (Minimize, Zoom, Cycle Through Windows ⌘` and ⇧⌘`, then the windows themselves, the one in front ticked). Other
/// systems have no menu bar for these: the Open entry in the navigation, the palette and Super+` do the same.
/// The window keys show in the menu only while <c>ui.windowCycleKeys</c> is on; off, ⌘` goes to what has the keyboard.
/// </summary>
public static class MacMenuBar
{
    /// <summary>Gives every window that opens from now on (the main one included) the menu bar. macOS only.</summary>
    public static void InstallEverywhere()
    {
        if (!OperatingSystem.IsMacOS()) return;
        Control.LoadedEvent.AddClassHandler<Window>((w, _) =>
        {
            if (w is CommandPaletteWindow or WhichKeyWindow || NativeMenu.GetMenu(w) is not null) return;
            Install(w);
        });
    }

    private static void Install(Window window)
    {
        var bar = new NativeMenu();
        bar.Items.Add(new NativeMenuItem("File") { Menu = FileMenu(window, out var refreshFile) });
        var windowMenu = new NativeMenu();
        bar.Items.Add(new NativeMenuItem("Window") { Menu = windowMenu });
        NativeMenu.SetMenu(window, bar);

        void FillWindowMenu()
        {
            windowMenu.Items.Clear();
            var minimize = new NativeMenuItem("Minimize") { Gesture = new KeyGesture(Key.M, KeyModifiers.Meta) };
            minimize.Click += (_, _) => window.WindowState = WindowState.Minimized;
            var zoom = new NativeMenuItem("Zoom");
            zoom.Click += (_, _) => window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            windowMenu.Items.Add(minimize);
            windowMenu.Items.Add(zoom);
            windowMenu.Items.Add(new NativeMenuItemSeparator());
            // ⌘` itself is caught by the key monitor (AppWindows.FromMac), before a terminal or avim could take it;
            // the gestures here show the keys, and do the work if the monitor could not start.
            var keys = AppWindows.CycleKeysOn;
            var list = AppWindows.List();
            var next = new NativeMenuItem("Cycle Through Windows") { IsEnabled = list.Count > 1, Gesture = keys ? new KeyGesture(Key.OemTilde, KeyModifiers.Meta) : null };
            next.Click += (_, _) => AppWindows.Step(window, 1);
            var previous = new NativeMenuItem("Cycle Through Windows Backwards") { IsEnabled = list.Count > 1, Gesture = keys ? new KeyGesture(Key.OemTilde, KeyModifiers.Meta | KeyModifiers.Shift) : null };
            previous.Click += (_, _) => AppWindows.Step(window, -1);
            windowMenu.Items.Add(next);
            windowMenu.Items.Add(previous);
            windowMenu.Items.Add(new NativeMenuItemSeparator());
            foreach (var w in list)
            {
                var entry = new NativeMenuItem(AppWindows.Name(w)) { ToggleType = MenuItemToggleType.Radio, IsChecked = ReferenceEquals(w, window) };
                var target = w;
                entry.Click += (_, _) => AppWindows.Show(target);
                windowMenu.Items.Add(entry);
            }
        }

        FillWindowMenu();
        // The list changes as windows open, close and are renamed: filled again each time AppKit asks (menuNeedsUpdate:).
        windowMenu.NeedsUpdate += (_, _) => FillWindowMenu();
        void OnConfig() => Dispatcher.UIThread.Post(() => { FillWindowMenu(); refreshFile(); });
        void OnRecent() => Dispatcher.UIThread.Post(refreshFile);
        App.Services.Config.Changed += OnConfig;
        App.Services.Recent.Changed += OnRecent;
        window.Closed += (_, _) =>
        {
            App.Services.Config.Changed -= OnConfig;
            App.Services.Recent.Changed -= OnRecent;
        };
    }

    private static NativeMenu FileMenu(Window window, out Action refresh)
    {
        var recent = new NativeMenu();
        var file = new NativeMenu();
        var openFile = new NativeMenuItem("Open File…") { Gesture = new KeyGesture(Key.O, KeyModifiers.Meta) };
        openFile.Click += (_, _) => _ = OpenFiles.PickFilesAsync(window);
        var openFolder = new NativeMenuItem("Open Folder…") { Gesture = new KeyGesture(Key.O, KeyModifiers.Meta | KeyModifiers.Shift) };
        openFolder.Click += (_, _) => _ = OpenFiles.PickFolderAsync(window);
        file.Items.Add(openFile);
        file.Items.Add(openFolder);
        file.Items.Add(new NativeMenuItem("Open Recent") { Menu = recent });

        void Fill()
        {
            recent.Items.Clear();
            var (outside, wiki) = App.Services.Recent.Shown();
            foreach (var item in outside.Concat(wiki).Take(25))
            {
                var entry = new NativeMenuItem(item.Group == RecentFiles.Wiki ? $"{item.Name} (wiki)" : item.Name) { ToolTip = item.Path };
                entry.Click += (_, _) => _ = OpenFiles.OpenRecentAsync(item);
                recent.Items.Add(entry);
            }
            if (recent.Items.Count > 0) recent.Items.Add(new NativeMenuItemSeparator());
            var clear = new NativeMenuItem("Clear Menu") { IsEnabled = recent.Items.Count > 0 };
            clear.Click += (_, _) => App.Services.Recent.Clear();
            recent.Items.Add(clear);
        }
        Fill();
        var soon = Ui.Debounced(Fill, 200);
        refresh = soon;
        return file;
    }
}
