using System.Runtime.InteropServices;
using Avamux.Core.Logging;

namespace Avamux.Views;

/// <summary>
/// A 1×1 window of our own inside an app window that holds the X keyboard focus for it, and passes every key on to
/// the app window.
/// </summary>
/// <remarks>
/// <para>
/// Web views (terminals, previews, browser panes) are X windows inside ours. When the focus is on our window itself,
/// X does not send a key to it but to the window under the mouse pointer, if the pointer is inside it: with the
/// pointer resting over a terminal, the terminal keeps getting the keys whatever has the focus in the app. The proxy
/// contains no web view, so X sends the keys to it, and it hands them to the app window.
/// </para>
/// <para>
/// Avalonia has a focus proxy of its own (<c>X11PlatformOptions.EnableInputFocusProxy</c>), but it hands the keys
/// over inside Avalonia with the proxy as their window, and X's built-in input method only composes keys (dead keys,
/// the Compose key) whose window is the one it was set up for: without an input method daemon those would stop
/// composing. This one re-sends each key to the app window itself, as if X had sent it there.
/// </para>
/// </remarks>
internal sealed class X11KeyProxy
{
    private static readonly Dictionary<IntPtr, X11KeyProxy> s_proxies = new();

    private readonly IntPtr _owner;
    private IntPtr _window;

    private X11KeyProxy(IntPtr owner) => _owner = owner;

    /// <summary>The proxy window for an app window (made on first use), or null when it could not be made.</summary>
    public static IntPtr? For(IntPtr owner)
    {
        X11KeyProxy proxy;
        lock (s_proxies)
        {
            if (!s_proxies.TryGetValue(owner, out proxy!))
            {
                proxy = new X11KeyProxy(owner);
                s_proxies[owner] = proxy;
                proxy.Start();
            }
        }
        return proxy._window == IntPtr.Zero ? null : proxy._window;
    }

    private void Start()
    {
        var ready = new ManualResetEventSlim(); // not disposed: a slow thread may still set it
        var thread = new Thread(() => Run(ready)) { IsBackground = true, Name = "X11 key proxy" };
        thread.Start();
        ready.Wait(TimeSpan.FromSeconds(2));
    }

    private void Run(ManualResetEventSlim ready)
    {
        // A connection of its own: it is only ever used on this thread.
        var display = XOpenDisplay(IntPtr.Zero);
        var ev = Marshal.AllocHGlobal(EventSize);
        try
        {
            if (display == IntPtr.Zero) return;
            var window = XCreateSimpleWindow(display, _owner, -1, -1, 1, 1, 0, IntPtr.Zero, IntPtr.Zero);
            XSelectInput(display, window, KeyPressMask | KeyReleaseMask | StructureNotifyMask);
            XMapWindow(display, window);
            XSync(display, false);
            _window = window;
            ready.Set();
            while (true)
            {
                XNextEvent(display, ev);
                var type = Marshal.ReadInt32(ev);
                if (type is KeyPress or KeyRelease)
                {
                    // The same key, as if X had sent it to the app window.
                    Marshal.WriteIntPtr(ev, WindowOffset, _owner);
                    Marshal.WriteIntPtr(ev, SubwindowOffset, IntPtr.Zero);
                    XSendEvent(display, _owner, false, type == KeyPress ? KeyPressMask : KeyReleaseMask, ev);
                    XFlush(display);
                }
                else if (type == DestroyNotify && Marshal.ReadIntPtr(ev, DestroyedWindowOffset) == window) break;
            }
        }
        catch (Exception ex) { Log.Warn("web", "The keyboard focus window stopped: " + ex.Message); }
        finally
        {
            ready.Set();
            Marshal.FreeHGlobal(ev);
            lock (s_proxies) s_proxies.Remove(_owner);
            if (display != IntPtr.Zero) XCloseDisplay(display);
        }
    }

    // XEvent is 24 longs; the offsets below are for 64-bit Linux.
    private const int EventSize = 24 * 8;
    private const int WindowOffset = 32, SubwindowOffset = 48, DestroyedWindowOffset = 40;
    private const int KeyPress = 2, KeyRelease = 3, DestroyNotify = 17;
    private static readonly IntPtr KeyPressMask = 1, KeyReleaseMask = 2, StructureNotifyMask = 1 << 17;

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern IntPtr XCreateSimpleWindow(IntPtr display, IntPtr parent, int x, int y, uint width, uint height, uint borderWidth, IntPtr border, IntPtr background);
    [DllImport("libX11.so.6")] private static extern int XSelectInput(IntPtr display, IntPtr window, IntPtr mask);
    [DllImport("libX11.so.6")] private static extern int XMapWindow(IntPtr display, IntPtr window);
    [DllImport("libX11.so.6")] private static extern int XSync(IntPtr display, bool discard);
    [DllImport("libX11.so.6")] private static extern int XFlush(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XNextEvent(IntPtr display, IntPtr ev);
    [DllImport("libX11.so.6")] private static extern int XSendEvent(IntPtr display, IntPtr window, bool propagate, IntPtr mask, IntPtr ev);
}
