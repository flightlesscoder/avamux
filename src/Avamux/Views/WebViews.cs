using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.VisualTree;
using Avamux.Core.Logging;

namespace Avamux.Views;

public static class WebViews
{
    // ---- menus ----

    private static readonly HashSet<ContextMenu> s_openMenus = [];

    static WebViews()
    {
        MenuBase.OpenedEvent.AddClassHandler<ContextMenu>((m, _) => s_openMenus.Add(m));
        MenuBase.ClosedEvent.AddClassHandler<ContextMenu>((m, _) => s_openMenus.Remove(m));
    }

    /// <summary>
    /// Closes the app's open right-click menus. A menu closes by itself when the app's window is clicked, but a click
    /// into a web view goes to the page's own native view and never reaches the window, so pages say when they are
    /// pressed (and on Linux the press is seen directly, see <see cref="FocusOnClick"/>).
    /// </summary>
    public static void CloseMenus()
    {
        foreach (var m in s_openMenus.ToList()) m.Close();
    }

    /// <summary>Common web view environment setup: developer tools on, where the platform supports it.</summary>
    public static void Configure(WebViewEnvironmentRequestedEventArgs e)
    {
        var enable = App.Services.Config.Settings.Dashboard.DeveloperTools;
        e.EnableDevTools = enable;
    }

    /// <summary>
    /// Waits until a page's own script is running. Navigation can complete before that, and a call made too early
    /// fails with "can't find variable".
    /// </summary>
    public static async Task<bool> WaitForAsync(NativeWebView web, string jsCondition, int seconds = 10)
    {
        for (var i = 0; i < seconds * 10; i++)
        {
            try { if (await web.InvokeScript($"({jsCondition}) ? '1' : '0'") is { } r && r.Contains('1')) return true; }
            catch { /* page not there yet */ }
            await Task.Delay(100);
        }
        return false;
    }

    /// <summary>
    /// Gives a web view the keyboard focus for real. On Linux the page lives in its own X window inside ours, and
    /// Avalonia's Focus() only moves GTK's focus within that window: X keeps the focus on our window, so the page
    /// believes it is in the background (no caret, no blinking cursor) until it is clicked. Only done while our
    /// window is the active one, so it never pulls focus away from another application.
    /// </summary>
    public static void FocusNative(NativeWebView web)
    {
        web.Focus();
        if (!OperatingSystem.IsLinux() || TopLevel.GetTopLevel(web) is not Window { IsActive: true }) return;
        try
        {
            if (web.TryGetPlatformHandle() is not { HandleDescriptor: "XID" } handle || handle.Handle == IntPtr.Zero) return;
            if (s_display == IntPtr.Zero) s_display = XOpenDisplay(IntPtr.Zero);
            if (s_display == IntPtr.Zero) return;
            XSetInputFocus(s_display, handle.Handle, RevertToParent, CurrentTime);
            XFlush(s_display);
            SettleLater((Window)TopLevel.GetTopLevel(web)!);
        }
        catch (Exception ex) { Log.Warn("web", "Could not focus the web view: " + ex.Message); }
    }

    /// <summary>
    /// Gives a web view the keyboard when it is clicked (and closes the app's open menus, see <see cref="CloseMenus"/>). On Linux the page's X window never takes it by itself (only a
    /// click on a text field asks for it), so without this a click into the page, or back into a terminal after using
    /// the page, leaves the keys going wherever they went before.
    /// </summary>
    public static void FocusOnClick(NativeWebView web)
    {
        if (!OperatingSystem.IsLinux()) return;
        var view = IntPtr.Zero;
        web.AdapterCreated += (_, _) =>
        {
            if (web.TryGetPlatformHandle() is not IGtkWebViewPlatformHandle { WebKitWebView: var v } || v == IntPtr.Zero) return;
            view = v;
            _ = Browser.WebKitGtk.WatchPressesAsync(v, () => Avalonia.Threading.Dispatcher.UIThread.Post(() => { CloseMenus(); FocusNative(web); }));
            // Keys typed into the page never reach the window, so the command palette's key is watched here too, and
            // the window keys (Super+`) are taken before the page sees them.
            _ = Browser.WebKitGtk.WatchKeysAsync(v, (keyval, name, state, down) =>
            {
                if (AppWindows.FromWebView(web, name, state, down)) return true;
                CommandPalette.FromWebView(web, keyval, name, state, down);
                return false;
            });
        };
        web.AdapterDestroyed += (_, _) =>
        {
            if (view != IntPtr.Zero) { Browser.WebKitGtk.UnwatchPresses(view); Browser.WebKitGtk.UnwatchKeys(view); }
            view = IntPtr.Zero;
        };
    }

    /// <summary>
    /// Takes the keyboard back from a web view for the window itself (an address bar, a text box). The counterpart of
    /// <see cref="FocusNative"/>: X would otherwise keep sending keys to the web view that had them last.
    /// </summary>
    /// <remarks>
    /// The focus goes to a small window of our own inside the window (<see cref="X11KeyProxy"/>), not to the window
    /// itself: X hands a key to the window under the mouse pointer when that is inside the focused one, so with the
    /// pointer resting over a terminal its keys would still go to the terminal.
    /// </remarks>
    public static void FocusWindow(Window window)
    {
        if (!OperatingSystem.IsLinux() || !window.IsActive) return;
        try
        {
            if (window.TryGetPlatformHandle() is not { HandleDescriptor: "XID" } handle || handle.Handle == IntPtr.Zero) return;
            if (s_display == IntPtr.Zero) s_display = XOpenDisplay(IntPtr.Zero);
            if (s_display == IntPtr.Zero) return;
            XSetInputFocus(s_display, X11KeyProxy.For(handle.Handle) ?? handle.Handle, RevertToParent, CurrentTime);
            XFlush(s_display);
            SettleLater(window);
        }
        catch (Exception ex) { Log.Warn("web", "Could not take the keyboard back from a web view: " + ex.Message); }
    }

    /// <summary>
    /// Whether a window's keys belong to the window itself rather than to one of its web views: what Avalonia has
    /// focused is not a web view.
    /// </summary>
    public static bool KeysBelongToWindow(Window window) =>
        window.FocusManager?.GetFocusedElement() is not Avalonia.Visual v || v is not NativeWebView && v.FindAncestorOfType<NativeWebView>() is null;

    /// <summary>
    /// The desktop finishes bringing a window to the front by giving the keyboard to the window itself, and that can
    /// arrive after we have handed it on (to a terminal, or to <see cref="X11KeyProxy"/>): the later one wins, and a
    /// terminal's cursor stays hollow. So look again shortly after, and hand it on again if the window itself has it.
    /// </summary>
    private static void SettleLater(Window window)
    {
        foreach (var ms in new[] { 200, 600 })
            Avalonia.Threading.DispatcherTimer.RunOnce(() => Settle(window), TimeSpan.FromMilliseconds(ms));
    }

    private static void Settle(Window window)
    {
        if (!window.IsActive || s_display == IntPtr.Zero) return;
        try
        {
            if (window.TryGetPlatformHandle() is not { HandleDescriptor: "XID" } top || top.Handle == IntPtr.Zero) return;
            XGetInputFocus(s_display, out var focus, out _);
            if (focus != top.Handle) return; // where we put it, or somewhere the user chose since
            var focused = window.FocusManager?.GetFocusedElement() as Avalonia.Visual;
            var web = focused as NativeWebView ?? focused?.FindAncestorOfType<NativeWebView>();
            var target = web is { IsEffectivelyVisible: true } && web.TryGetPlatformHandle() is { HandleDescriptor: "XID" } w && w.Handle != IntPtr.Zero
                ? w.Handle
                : X11KeyProxy.For(top.Handle) ?? IntPtr.Zero;
            if (target == IntPtr.Zero) return;
            XSetInputFocus(s_display, target, RevertToParent, CurrentTime);
            XFlush(s_display);
        }
        catch (Exception ex) { Log.Warn("web", "Could not settle the keyboard focus: " + ex.Message); }
    }

    private static IntPtr s_display;
    private const int RevertToParent = 2;
    private static readonly IntPtr CurrentTime = IntPtr.Zero;
    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport("libX11.so.6")] private static extern int XSetInputFocus(IntPtr display, IntPtr window, int revertTo, IntPtr time);
    [DllImport("libX11.so.6")] private static extern int XFlush(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XGetInputFocus(IntPtr display, out IntPtr focus, out int revertTo);

    /// <summary>Opens the web inspector for a view. Returns false when it has to be opened by hand (right-click → Inspect Element).</summary>
    public static bool OpenDevTools(NativeWebView web)
    {
        try
        {
            var handle = web.TryGetPlatformHandle();
            if (OperatingSystem.IsLinux() && handle is IGtkWebViewPlatformHandle gtk && gtk.WebKitWebView != IntPtr.Zero)
            {
                // WebKitGTK must be called on the GTK thread; g_main_context_invoke hops onto it.
                g_main_context_invoke(IntPtr.Zero, ShowInspector, gtk.WebKitWebView);
                return true;
            }
            if (OperatingSystem.IsMacOS() && handle is IAppleWKWebViewPlatformHandle apple && apple.WKWebView != IntPtr.Zero)
            {
                // WKWebView only exposes its inspector through a private selector; use it when present.
                var inspectorSel = sel_registerName("_inspector");
                if (objc_msgSend_bool(apple.WKWebView, sel_registerName("respondsToSelector:"), inspectorSel))
                {
                    var inspector = objc_msgSend(apple.WKWebView, inspectorSel);
                    if (inspector != IntPtr.Zero) { objc_msgSend(inspector, sel_registerName("show")); return true; }
                }
            }
        }
        catch (Exception ex) { Log.Warn("web", "Could not open developer tools: " + ex.Message); }
        return false;
    }

    private delegate int GSourceFunc(IntPtr data);
    private static readonly GSourceFunc ShowInspector = view =>
    {
        try { webkit_web_inspector_show(webkit_web_view_get_inspector(view)); }
        catch (Exception ex) { Log.Warn("web", "Could not open developer tools: " + ex.Message); }
        return 0; // G_SOURCE_REMOVE
    };

    [DllImport("libglib-2.0.so.0")] private static extern void g_main_context_invoke(IntPtr context, GSourceFunc function, IntPtr data);
    [DllImport("libwebkit2gtk-4.1.so.0")] private static extern IntPtr webkit_web_view_get_inspector(IntPtr webView);
    [DllImport("libwebkit2gtk-4.1.so.0")] private static extern void webkit_web_inspector_show(IntPtr inspector);
    [DllImport("/usr/lib/libobjc.dylib")] private static extern IntPtr sel_registerName(string name);
    [DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")] private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector);
    [DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] private static extern bool objc_msgSend_bool(IntPtr receiver, IntPtr selector, IntPtr arg);
}
