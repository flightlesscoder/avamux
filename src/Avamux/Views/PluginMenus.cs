using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avamux.Core.Logging;
using Avamux.Core.Plugins;
using Avamux.Plugins;

namespace Avamux.Views;

/// <summary>
/// Puts the items plugins add (<see cref="PluginService.MenuItems"/>) into avamux's right-click menus: native
/// Avalonia menus (the wiki editor and folder tree), and the HTML menus inside web views (the wiki preview and
/// terminals), which ask for them as they open and say which one was picked.
/// </summary>
public static class PluginMenus
{
    private const string Marker = "plugin-item";

    /// <summary>
    /// Makes <paramref name="menu"/> end with the plugin items for the context <paramref name="context"/> gives each
    /// time it opens (a separator first when there are any).
    /// </summary>
    public static void Attach(ContextMenu menu, Func<MenuContext?> context)
    {
        var fresh = false;
        void Fill()
        {
            fresh = true;
            foreach (var old in menu.Items.OfType<Control>().Where(c => c.Tag as string == Marker).ToList()) menu.Items.Remove(old);
            if (context() is not { } ctx) return;
            var items = App.Services.Plugins.MenuItems(ctx);
            if (items.Count == 0) return;
            if (menu.Items.Count > 0) menu.Items.Add(new Separator { Tag = Marker });
            foreach (var item in items) menu.Items.Add(Build(item, marked: true));
        }
        menu.Opening += (_, _) => Fill();
        // Opened straight from code (menu.Open), Opening may not be raised: fill it then.
        menu.Opened += (_, _) => { if (!fresh) Fill(); };
        menu.Closed += (_, _) => fresh = false;
    }

    public static Control Build(PluginMenuItem item, bool marked = false)
    {
        if (item.IsSeparator) return new Separator { Tag = marked ? Marker : null };
        var m = new MenuItem { Header = item.Header, IsEnabled = item.IsEnabled, Tag = marked ? Marker : null };
        if (item.Icon is { } icon && Icons.Resolve(icon) is { } geometry) m.Icon = new PathIcon { Data = geometry, Width = 14, Height = 14 };
        if (item.ToolTip is { } tip) ToolTip.SetTip(m, tip);
        foreach (var child in item.Children) m.Items.Add(Build(child));
        if (item.OnClick is { } click && item.Children.Count == 0) m.Click += (_, _) => Run(item.Header, click);
        return m;
    }

    /// <summary>Runs a plugin's menu command, telling the user (rather than crashing) when it fails.</summary>
    public static void Run(string header, Func<Task> click) => Dispatcher.UIThread.Post(async () =>
    {
        try { await click(); }
        catch (Exception ex)
        {
            Log.Error("plugin", $"Menu item '{header}' failed", ex);
            Ui.Toast(null, $"{header} failed", ex.GetBaseException().Message);
        }
    });

    /// <summary>The items of a web view's menu as JSON ({k, h, e, c} or {s:1}), remembering each by key for <see cref="Pick"/>.</summary>
    public sealed class WebMenu
    {
        private readonly Dictionary<string, PluginMenuItem> _byKey = [];
        private int _next;

        public JsonArray Items(MenuContext context)
        {
            _byKey.Clear();
            return Json(App.Services.Plugins.MenuItems(context));
        }

        private JsonArray Json(IEnumerable<PluginMenuItem> items)
        {
            var array = new JsonArray();
            foreach (var item in items)
            {
                if (item.IsSeparator) { array.Add(new JsonObject { ["s"] = 1 }); continue; }
                var key = (++_next).ToString();
                _byKey[key] = item;
                var o = new JsonObject { ["k"] = key, ["h"] = item.Header, ["e"] = item.IsEnabled };
                if (item.ToolTip is { } tip) o["t"] = tip;
                if (item.Children.Count > 0) o["c"] = Json(item.Children);
                array.Add(o);
            }
            return array;
        }

        /// <summary>Runs the item the web view said was picked.</summary>
        public void Pick(string? key)
        {
            if (key is not null && _byKey.TryGetValue(key, out var item) && item.OnClick is { } click && item.IsEnabled) Run(item.Header, click);
        }
    }
}

/// <summary>What plugins get of the window: the theme, toasts, questions and windows of their own.</summary>
public sealed class AppPluginUi : IPluginUi
{
    public AppPluginUi() => Ui.ThemeChanged += () => ThemeChanged?.Invoke();

    public event Action? ThemeChanged;

    public string ThemeColor(string token)
    {
        try { return Ui.Theme[token]; } catch (KeyNotFoundException) { return Ui.Theme["text"]; }
    }

    public void Post(Action action) => Dispatcher.UIThread.Post(action);
    public void Toast(string title, string message) => Dispatcher.UIThread.Post(() => Ui.Toast(null, title, message));

    private static Window Owner => Ui.Main ?? throw new InvalidOperationException("The window is not open yet.");

    /// <summary>The windows plugins have open (tests look into them).</summary>
    internal static readonly List<Window> Open = [];

    public Task<string?> PromptAsync(string title, string label, string initial) => Ui.PromptAsync(Owner, title, label, initial);
    public Task<bool> ConfirmAsync(string title, string message, string action) => Ui.ConfirmAsync(Owner, title, message, action);
    public Task SpeakAsync(string text) => SpeechUi.ToggleAsync(Owner, text, "plugin:" + text.GetHashCode());

    /// <summary>A web page as Custom pages show one, without the window.avamux object (the page is a plugin's, not the user's own).</summary>
    public object CreateWebView(string url, string? title) =>
        new CustomWebPage(new Avamux.Core.Nav.CustomPage { Id = "plugin-web-" + Guid.NewGuid().ToString("N")[..8], Name = title ?? url, Kind = Avamux.Core.Nav.CustomPage.Web, Url = url, InjectApi = false });

    public IPluginWindow ShowWindow(string title, object content, double width, double height) =>
        ShowWindow(title, content, new PluginWindowOptions { Width = width, Height = height });

    public IPluginWindow ShowWindow(string title, object content, PluginWindowOptions options)
    {
        var control = content as Control ?? throw new ArgumentException($"A window's content has to be an Avalonia Control, not {content?.GetType().FullName ?? "null"}.");
        var window = new PluginWindow(title, control, options);
        lock (Open) Open.Add(window);
        window.Closed += (_, _) => { lock (Open) Open.Remove(window); };
        window.ShowPlaced();
        return window;
    }
}

/// <summary>A plugin's window (or a chat's of its own), opened and kept as its <see cref="PluginWindowOptions"/> say.</summary>
public class PluginWindow : AppWindow, IPluginWindow
{
    private readonly PluginWindowOptions _options;
    private Action? _rememberSoon;

    public PluginWindow(string title, Control content, PluginWindowOptions options)
    {
        _options = options;
        Icon = AppIcon.Window;
        Title = title;
        Width = options.Width; Height = options.Height; MinWidth = 320; MinHeight = 200;
        Body = content;
        ShowActivated = options.Activate;
        Topmost = options.Topmost;
        // Let go of the content: a plugin may keep it and show it again in a new window.
        Closed += (_, _) => { IsOpen = false; Body = null; WindowClosed?.Invoke(); };
        if (options.RememberAs is { Length: > 0 } key)
        {
            _rememberSoon = Ui.Debounced(() =>
            {
                if (WindowState != WindowState.Normal || !IsOpen) return;
                App.Services.Ui.RememberWindow(key, new Avamux.Core.WindowPlace { X = Position.X, Y = Position.Y, Width = Width, Height = Height });
            }, 500);
            PositionChanged += (_, _) => _rememberSoon?.Invoke();
            SizeChanged += (_, _) => _rememberSoon?.Invoke();
        }
    }

    public bool IsOpen { get; private set; } = true;

    /// <summary>Shows it where its options say: its remembered place, else centred on a screen away from <see cref="PluginWindowOptions.AwayFrom"/>.</summary>
    public void ShowPlaced()
    {
        var main = Ui.Main;
        var screens = (main?.Screens ?? Screens).All;
        var away = _options.AwayFrom;
        bool Clear(PixelRect r) => away is not { } a || !new PluginRect(r.X, r.Y, r.Width, r.Height).Overlaps(a);
        var placed = false;
        if (_options.RememberAs is { Length: > 0 } key && App.Services.Ui.Window(key) is { } at)
        {
            var screen = screens.FirstOrDefault(sc => sc.Bounds.Contains(new PixelPoint(at.X + 20, at.Y + 20)));
            if (screen is not null && Clear(screen.Bounds))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = new PixelPoint(at.X, at.Y);
                if (at.Width > 100 && at.Height > 80) { Width = at.Width; Height = at.Height; }
                placed = true;
            }
        }
        if (!placed && (away is not null || _options.Standalone))
        {
            var choice = screens.Where(sc => Clear(sc.Bounds)).OrderByDescending(sc => sc.WorkingArea.Width * sc.WorkingArea.Height).FirstOrDefault()
                         ?? (main is not null ? main.Screens.ScreenFromWindow(main) : null) ?? screens.FirstOrDefault();
            if (choice is not null)
            {
                var area = choice.WorkingArea;
                var scale = choice.Scaling;
                Width = Math.Min(Width, area.Width / scale - 40);
                Height = Math.Min(Height, area.Height / scale - 40);
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = new PixelPoint(area.X + (int)((area.Width - Width * scale) / 2), area.Y + (int)((area.Height - Height * scale) / 2));
                placed = true;
            }
        }
        if (!placed) WindowStartupLocation = WindowStartupLocation.CenterOwner;
        if (!_options.Standalone && main is not null) Show(main); else Show();
    }

    public void Raise(bool activate = false) => Dispatcher.UIThread.Post(() =>
    {
        if (!IsOpen) return;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!IsVisible) Show();
        if (activate) Activate();
        else
        {
            // Above the others for a moment, without the keyboard: what a raise is where focus cannot be left alone.
            var was = Topmost;
            Topmost = true;
            if (!was) Dispatcher.UIThread.Post(() => Topmost = _options.Topmost, DispatcherPriority.Background);
        }
    });

    private event Action? WindowClosed;
    event Action? IPluginWindow.Closed { add => WindowClosed += value; remove => WindowClosed -= value; }
    void IPluginWindow.Close() => Dispatcher.UIThread.Post(Close);
}
