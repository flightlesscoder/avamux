using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avamux.Core.OpenWith;

namespace Avamux.Views;

/// <summary>
/// The Mac's own list of recent documents (Apple menu → Recent Items, and avamux's menu in the Dock), through
/// NSDocumentController. It only lists types the app declares it opens (the kinds added under Settings → Open with
/// avamux); others are ignored by macOS. Taking avamux's entries off empties avamux's own list there, which holds
/// nothing else.
/// </summary>
public sealed class MacRecentDocuments : ISystemRecentList
{
    private const string Objc = "/usr/lib/libobjc.A.dylib";

    public string Name => "the Mac's Recent Items";

    public void Add(string fullPath, string mimeType, bool folder) => OnMain(() =>
    {
        var url = Send(objc_getClass("NSURL"), sel_registerName("fileURLWithPath:"), NsString(fullPath));
        if (url != 0) Send(Controller(), sel_registerName("noteNewRecentDocumentURL:"), url);
    });

    public int RemoveOurs()
    {
        var n = 0;
        OnMain(() =>
        {
            var urls = Send(Controller(), sel_registerName("recentDocumentURLs"));
            n = urls == 0 ? 0 : (int)SendLong(urls, sel_registerName("count"));
            Send(Controller(), sel_registerName("clearRecentDocuments:"), 0);
        });
        return n;
    }

    private static nint Controller() => Send(objc_getClass("NSDocumentController"), sel_registerName("sharedDocumentController"));

    private static nint NsString(string s) => SendString(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), s);

    /// <summary>AppKit must be called on the main thread, which is the UI thread here.</summary>
    private static void OnMain(Action run)
    {
        if (Dispatcher.UIThread.CheckAccess()) run();
        else Dispatcher.UIThread.Invoke(run);
    }

    [DllImport(Objc)] private static extern nint objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Objc)] private static extern nint sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector, nint arg);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern long SendLong(nint receiver, nint selector);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nint SendString(nint receiver, nint selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string arg);
}

/// <summary>
/// The File menu in the Mac's menu bar: Open File… (⌘O), Open Folder… (⇧⌘O) and Open Recent, which follows the
/// recent list. Other systems have no menu bar for it: the Open entry in the navigation and the palette do the same.
/// </summary>
public static class MacFileMenu
{
    public static void Install(Window window)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var recent = new NativeMenu();
        var file = new NativeMenu();
        var openFile = new NativeMenuItem("Open File…") { Gesture = new KeyGesture(Key.O, KeyModifiers.Meta) };
        openFile.Click += (_, _) => _ = OpenFiles.PickFilesAsync(window);
        var openFolder = new NativeMenuItem("Open Folder…") { Gesture = new KeyGesture(Key.O, KeyModifiers.Meta | KeyModifiers.Shift) };
        openFolder.Click += (_, _) => _ = OpenFiles.PickFolderAsync(window);
        file.Items.Add(openFile);
        file.Items.Add(openFolder);
        file.Items.Add(new NativeMenuItem("Open Recent") { Menu = recent });
        var bar = new NativeMenu { Items = { new NativeMenuItem("File") { Menu = file } } };
        NativeMenu.SetMenu(window, bar);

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
        App.Services.Recent.Changed += () => Dispatcher.UIThread.Post(soon);
        App.Services.Config.Changed += () => Dispatcher.UIThread.Post(soon);
    }
}
