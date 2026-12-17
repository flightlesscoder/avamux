using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Avamux.Views;

/// <summary>
/// The key that opens the command palette (Settings → Window → Command palette key): a modifier pressed twice in
/// quick succession ("Shift Shift", "Ctrl Ctrl", "Alt Alt", "Cmd Cmd") or an ordinary shortcut ("Ctrl+Shift+P"). A press only
/// counts as a tap when nothing else was pressed while it was down, so Shift held for capitals never opens it.
/// </summary>
public sealed class PaletteKey
{
    public enum Mod { None, Shift, Ctrl, Alt, Meta }

    private string? _spec;
    private Mod _tap;
    private KeyGesture? _gesture;
    private Mod _held;
    private bool _clean;
    private long _downAt, _lastTap = long.MinValue / 2;

    /// <summary>How quickly the second tap has to follow the first, in milliseconds.</summary>
    public int TapMs { get; set; } = 400;

    /// <summary>A double tap of this modifier opens the palette (None for a shortcut, or when off).</summary>
    public Mod Tap => _tap;
    public KeyGesture? Gesture => _gesture;

    public void Configure(string? spec)
    {
        spec = (spec ?? "").Trim();
        if (spec == _spec) return;
        _spec = spec;
        _tap = Mod.None;
        _gesture = null;
        var words = spec.ToLowerInvariant().Replace("+", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 2 && (words[0] == words[1] || words[0] == "double"))
            _tap = words[1] switch
            {
                "shift" => Mod.Shift, "ctrl" or "control" => Mod.Ctrl, "alt" or "option" or "opt" => Mod.Alt,
                "cmd" or "command" or "meta" or "super" or "win" => Mod.Meta, _ => Mod.None,
            };
        if (_tap == Mod.None && spec.Length > 0)
            try { _gesture = KeyGesture.Parse(spec); } catch { _gesture = null; }
    }

    public static Mod ModOf(Key key) => key switch
    {
        Key.LeftShift or Key.RightShift => Mod.Shift,
        Key.LeftCtrl or Key.RightCtrl => Mod.Ctrl,
        Key.LeftAlt or Key.RightAlt => Mod.Alt,
        Key.LWin or Key.RWin => Mod.Meta,
        _ => Mod.None,
    };

    /// <summary>A key went down (<paramref name="mod"/> None for any other key). True when this opens the palette.</summary>
    public bool Down(Mod mod, long ms)
    {
        if (_tap == Mod.None) return false;
        if (mod == _tap)
        {
            if (_held == mod) return false; // auto-repeat
            _held = mod;
            _clean = true;
            _downAt = ms;
            return false;
        }
        // Anything else pressed in between: not a tap, and not a double tap.
        _clean = false;
        _lastTap = long.MinValue / 2;
        return false;
    }

    /// <summary>A key came up. True when this completes a double tap.</summary>
    public bool Up(Mod mod, long ms)
    {
        if (_tap == Mod.None || mod != _tap || _held != mod) return false;
        _held = Mod.None;
        if (!_clean || ms - _downAt > 500) { _lastTap = long.MinValue / 2; return false; }
        if (ms - _lastTap <= TapMs) { _lastTap = long.MinValue / 2; return true; }
        _lastTap = ms;
        return false;
    }

    public bool Matches(Key key, KeyModifiers modifiers) => _gesture is { } g && g.Key == key && g.KeyModifiers == modifiers;

    /// <summary>For keys reported by name (GDK's or AppKit's: "p", "P", "F5", "1"), with their modifiers.</summary>
    public bool Matches(string keyName, bool ctrl, bool shift, bool alt, bool meta = false)
    {
        if (_gesture is not { } g) return false;
        var want = g.Key.ToString();
        var name = keyName.Length == 1 && char.IsDigit(keyName[0]) ? "D" + keyName : keyName;
        return string.Equals(want, name, StringComparison.OrdinalIgnoreCase)
               && g.KeyModifiers.HasFlag(KeyModifiers.Control) == ctrl && g.KeyModifiers.HasFlag(KeyModifiers.Shift) == shift && g.KeyModifiers.HasFlag(KeyModifiers.Alt) == alt && g.KeyModifiers.HasFlag(KeyModifiers.Meta) == meta;
    }
}

/// <summary>One thing the palette can do.</summary>
public sealed record PaletteCommand(string Title, string Group, Geometry? Icon, Action Run, string? Detail = null)
{
    /// <summary>Its which-key path, shown beside it.</summary>
    public string? Keys { get; init; }
    /// <summary>More words it is found by.</summary>
    public string[] Words { get; init; } = [];
    /// <summary>Why it can't run now; null when it can.</summary>
    public string? Disabled { get; init; }
    /// <summary>The choices it needs (shown in the palette's list in its place), or null when it runs straight away.</summary>
    public Func<IReadOnlyList<PaletteCommand>?>? Pick { get; init; }
    public string? PickTitle { get; init; }
}

/// <summary>Typing narrows the list: every word typed has to be found in the title, in order, as one piece or letter by letter.</summary>
public static class PaletteMatch
{
    /// <summary>A score (higher is better) and the matched character positions, or null when the text does not match.</summary>
    public static (int Score, List<int> Hits)? Match(string query, string text)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var hits = new List<int>();
        var score = 0;
        foreach (var word in words)
        {
            if (Word(word, text) is not { } m) return null;
            score += m.Score;
            hits.AddRange(m.Hits);
        }
        hits.Sort();
        return (score - text.Length / 8, hits);
    }

    private static bool Start(string text, int i) => i == 0 || !char.IsLetterOrDigit(text[i - 1]) || char.IsUpper(text[i]) && char.IsLower(text[i - 1]);

    private static (int Score, List<int> Hits)? Word(string word, string text)
    {
        var at = text.IndexOf(word, StringComparison.OrdinalIgnoreCase);
        if (at >= 0)
            return (1000 + word.Length * 10 - at + (Start(text, at) ? 300 : 0), Enumerable.Range(at, word.Length).ToList());
        // Letter by letter: each letter later than the last, preferring the start of a word.
        var hits = new List<int>();
        var from = 0;
        var score = 300;
        foreach (var c in word)
        {
            var next = -1;
            for (var i = from; i < text.Length; i++)
            {
                if (char.ToLowerInvariant(text[i]) != char.ToLowerInvariant(c)) continue;
                if (next < 0) next = i;
                if (Start(text, i)) { next = i; break; }
            }
            if (next < 0) return null;
            score += Start(text, next) ? 25 : 0;
            score -= next - from;
            hits.Add(next);
            from = next + 1;
        }
        return (score, hits);
    }
}

/// <summary>
/// The command palette and the which-key panel, opened with the palette key from anywhere, the terminals and the wiki's
/// preview included. Keys typed into a web view never reach the window, so they are watched where they can be seen: on
/// macOS an AppKit monitor sees every key of the app (<see cref="MacKeyMonitor"/>); elsewhere a class handler sees every
/// window's keys and, on Linux, each web view's GTK key events are watched too (<see cref="FromWebView"/>).
/// <c>ui.commandPaletteMode</c> says which of the two the key opens; <c>ui.commandPaletteOtherKey</c> opens the other.
/// </summary>
public static class CommandPalette
{
    private static readonly PaletteKey Key = new();
    private static readonly PaletteKey OtherKey = new();
    private static Window? _open;
    private static bool _installed;

    /// <summary>Starts listening to every window's keys. Call once.</summary>
    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        // On macOS the monitor sees every key, Avalonia's included: listening to the windows as well would count each twice.
        if (OperatingSystem.IsMacOS() && MacKeyMonitor.Start(OnMacKey)) return;
        InputElement.KeyDownEvent.AddClassHandler<Window>((w, e) => OnKey(w, e, down: true), RoutingStrategies.Tunnel, handledEventsToo: true);
        InputElement.KeyUpEvent.AddClassHandler<Window>((w, e) => OnKey(w, e, down: false), RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    /// <summary>The two keys, set up from the settings.</summary>
    private static (PaletteKey Main, PaletteKey Other) Keys
    {
        get
        {
            var ui = App.Services.Config.Settings.Ui;
            Key.Configure(ui.CommandPaletteKey);
            OtherKey.Configure(ui.CommandPaletteOtherKey);
            return (Key, OtherKey);
        }
    }

    /// <summary>Whether the palette key opens the which-key panel (otherwise the palette).</summary>
    public static bool WhichKeyMode => string.Equals(App.Services.Config.Settings.Ui.CommandPaletteMode?.Trim(), "whichKey", StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(App.Services.Config.Settings.Ui.CommandPaletteMode?.Trim(), "which-key", StringComparison.OrdinalIgnoreCase);

    private static void OnKey(Window window, KeyEventArgs e, bool down)
    {
        var (main, other) = Keys;
        var now = Environment.TickCount64;
        var mod = PaletteKey.ModOf(e.Key);
        foreach (var (key, whichKey) in new[] { (main, WhichKeyMode), (other, !WhichKeyMode) })
        {
            if (down && key.Matches(e.Key, e.KeyModifiers)) { e.Handled = true; Toggle(window, null, whichKey); return; }
            if (down ? key.Down(mod, now) : key.Up(mod, now)) { Toggle(window, null, whichKey); return; }
        }
    }

    /// <summary>A key anywhere in the app on macOS (on the main thread). True swallows it: the shortcut that opens the palette.</summary>
    private static bool OnMacKey(MacKeyMonitor.KeyEvent e)
    {
        // The one monitor serves the window keys (⌘`) too.
        if (AppWindows.FromMac(e)) return true;
        var (main, other) = Keys;
        var now = Environment.TickCount64;
        foreach (var (key, whichKey) in new[] { (main, WhichKeyMode), (other, !WhichKeyMode) })
        {
            if (e.IsKey)
            {
                if (!e.Down) continue;
                if (key.Gesture is not null && key.Matches(e.Name, e.Ctrl, e.Shift, e.Alt, e.Meta))
                {
                    Dispatcher.UIThread.Post(() => ToggleOverActive(whichKey));
                    return true;
                }
                key.Down(PaletteKey.Mod.None, now);
                continue;
            }
            if (e.Down ? key.Down(e.Mod, now) : key.Up(e.Mod, now)) { Dispatcher.UIThread.Post(() => ToggleOverActive(whichKey)); return false; }
        }
        return false;
    }

    /// <summary>Opens the palette over the window in front (the main one when none of ours is).</summary>
    private static void ToggleOverActive(bool whichKey)
    {
        var windows = (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Windows ?? [];
        var owner = windows.FirstOrDefault(w => w.IsActive && w is not CommandPaletteWindow && w is not WhichKeyWindow) ?? Ui.Main;
        if (owner is not null) Toggle(owner, null, whichKey); else _open?.Close();
    }

    /// <summary>
    /// Feeds the keys typed into a web view (Linux, GTK) to the palette key. Called on the GLib thread; the result is
    /// handled on the UI thread.
    /// </summary>
    public static void FromWebView(Avalonia.Controls.NativeWebView web, uint keyval, string keyName, uint state, bool down)
    {
        var now = Environment.TickCount64;
        Dispatcher.UIThread.Post(() =>
        {
            var (main, other) = Keys;
            var window = TopLevel.GetTopLevel(web) as Window;
            if (window is null) return;
            const uint shiftMask = 1, ctrlMask = 4, altMask = 8, superMask = 1 << 26;
            // F6 and Shift+F6 move between the window's regions from inside a web view too (a terminal, the preview).
            if (down && keyName == "F6" && (state & (ctrlMask | altMask | superMask)) == 0)
            {
                Regions.Step(window, (state & shiftMask) != 0 ? -1 : 1, web);
                return;
            }
            var mod = keyval switch
            {
                0xffe1 or 0xffe2 => PaletteKey.Mod.Shift, 0xffe3 or 0xffe4 => PaletteKey.Mod.Ctrl, 0xffe9 or 0xffea => PaletteKey.Mod.Alt,
                0xffeb or 0xffec => PaletteKey.Mod.Meta, _ => PaletteKey.Mod.None,
            };
            foreach (var (key, whichKey) in new[] { (main, WhichKeyMode), (other, !WhichKeyMode) })
            {
                if (down && key.Gesture is not null && key.Matches(keyName, (state & ctrlMask) != 0, (state & shiftMask) != 0, (state & altMask) != 0, (state & superMask) != 0))
                {
                    Toggle(window, web, whichKey);
                    return;
                }
                if (down ? key.Down(mod, now) : key.Up(mod, now)) { Toggle(window, web, whichKey); return; }
            }
        });
    }

    /// <summary>Opens the palette (or which-key panel) over <paramref name="owner"/>, or closes the one that is open.</summary>
    public static void Toggle(Window owner, Avalonia.Controls.NativeWebView? from) => Toggle(owner, from, WhichKeyMode);

    public static void Toggle(Window owner, Avalonia.Controls.NativeWebView? from, bool whichKey)
    {
        if (_open is { } open) { open.Close(); return; }
        if (owner is CommandPaletteWindow or WhichKeyWindow) return;
        var ctx = new CommandContext(owner, TopLevel.GetTopLevel(owner)?.FocusManager?.GetFocusedElement(), from);
        if (whichKey) Show(new WhichKeyWindow(ctx), w => w.ShowOver(owner));
        else Show(new CommandPaletteWindow(Commands(ctx), owner, from), w => w.ShowOver(owner));
    }

    private static void Show<T>(T window, Action<T> show) where T : Window
    {
        _open = window;
        window.Closed += (_, _) => { if (ReferenceEquals(_open, window)) _open = null; };
        show(window);
    }

    public static bool IsOpen => _open is not null;
    /// <summary>The palette or panel that is open, if any.</summary>
    public static Window? Current => _open;

    /// <summary>Opens the palette over the window a command came from (Space in the which-key panel).</summary>
    public static void OpenPalette(CommandContext ctx, string text = "")
    {
        // The new window first, then the old one goes: closed first, the keyboard would not follow to the new one.
        var before = _open;
        var palette = new CommandPaletteWindow(Commands(ctx), ctx.Window, ctx.WebView);
        Show(palette, w => w.ShowOver(ctx.Window));
        if (text.Length > 0) palette.Filter.Text = text;
        before?.Close();
    }

    /// <summary>Opens the list of every key path, searchable by keys or name.</summary>
    public static void OpenKeys(CommandContext ctx)
    {
        var before = _open;
        var all = CommandCatalog.All();
        var map = CommandCatalog.Map(all);
        var byId = all.ToDictionary(c => c.Id);
        var rows = map.Root.Leaves()
            .Where(n => byId.ContainsKey(n.CommandId!))
            .Select(n => Row(byId[n.CommandId!], ctx, n.Path))
            .ToList();
        var palette = new CommandPaletteWindow(rows, ctx.Window, ctx.WebView, keysMode: true);
        Show(palette, w => w.ShowOver(ctx.Window));
        before?.Close();
    }

    /// <summary>A command as a row of the palette: running it asks for its choice first, when it needs one.</summary>
    private static PaletteCommand Row(AppCommand c, CommandContext ctx, string? keys) =>
        new(c.Title, c.Topic, c.Icon, () => _ = CommandCatalog.RunAsync(c, ctx))
        {
            Keys = keys, Words = c.Words, Disabled = c.Disabled?.Invoke(ctx), PickTitle = c.PickTitle,
            Pick = c.Pick is null ? null : () => c.Pick(ctx)?.Select(item => new PaletteCommand(item.Title, item.Detail ?? "", item.Icon ?? c.Icon, () =>
            {
                ctx.Picked = item;
                _ = CommandCatalog.RunAsync(c, ctx);
            })).ToList(),
        };

    /// <summary>What the palette offers: every command, then terminal profiles and the wiki's pages (as soon as you type).</summary>
    public static List<PaletteCommand> Commands(CommandContext? ctx = null)
    {
        var list = new List<PaletteCommand>();
        if (Ui.Main is not { } main) return list;
        ctx ??= new CommandContext(main);
        var all = CommandCatalog.All();
        var map = CommandCatalog.Map(all);
        foreach (var c in all.Where(c => !c.HiddenInPalette)) list.Add(Row(c, ctx, map.PathOf(c.Id)));
        foreach (var profile in App.Services.Terminals.Profiles().Where(p => p != Core.Terminal.TerminalProfiles.Fallback))
            list.Add(new PaletteCommand("New Terminal: " + profile.Name, "Terminal", Icons.Console, () => (ctx.Terminals() ?? main.Terminals).NewTerminal(profile)));
        foreach (var page in App.Services.Wiki.Pages())
            list.Add(new PaletteCommand(page, "Wiki page", Icons.File, () => ctx.Wiki()?.Open(page)));
        return list;
    }
}

/// <summary>The palette's window: a filter box, the matching commands, and a line of hints.</summary>
public sealed class CommandPaletteWindow : Window
{
    /// <summary>The most rows shown; typing narrows the rest down.</summary>
    public const int MaxRows = 200;

    private List<PaletteCommand> _commands;
    private readonly List<PaletteCommand> _all;
    private readonly bool _keysMode;
    private readonly Window _owner;
    private readonly Avalonia.Controls.NativeWebView? _from;
    private readonly IInputElement? _focusBefore;
    private readonly TextBox _filter = new()
    {
        PlaceholderText = "Type a page, an action or a wiki page…", FontSize = 15, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
        Padding = new Thickness(4, 8), VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly ListBox _list = new() { Classes = { "plain" }, MaxHeight = 380, Background = Brushes.Transparent };
    private readonly TextBlock _count = new() { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
    private string? _picking;
    private bool _ran;

    public CommandPaletteWindow(List<PaletteCommand> commands, Window owner, Avalonia.Controls.NativeWebView? from, bool keysMode = false)
    {
        _commands = _all = commands;
        _keysMode = keysMode;
        _owner = owner;
        _from = from;
        _focusBefore = TopLevel.GetTopLevel(owner)?.FocusManager?.GetFocusedElement();
        if (keysMode) _filter.PlaceholderText = "Type keys (w v) or a name…";
        Title = PageTitle.Compose(null, keysMode ? "Keys" : "Command palette");
        Icon = AppIcon.Window;
        Width = 640;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowDecorations = WindowDecorations.None;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        _count.Foreground = Ui.Dim;
        Content = new Border
        {
            Background = Ui.Tk("panel"), BorderBrush = Ui.Tk("lineStrong"), BorderThickness = new Thickness(1), CornerRadius = Ui.R(10),
            Padding = new Thickness(10, 6, 10, 8),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new DockPanel
                    {
                        Children =
                        {
                            new PathIcon { Data = keysMode ? Icons.Key : Icons.Magnify, Width = 16, Height = 16, Foreground = Ui.Dim, Margin = new Thickness(4, 0, 6, 0) }.Dock(Dock.Left),
                            _filter,
                        },
                    },
                    new Border { Height = 1, Background = Ui.Line, Margin = new Thickness(-10, 0) },
                    _list,
                    new DockPanel
                    {
                        Margin = new Thickness(4, 2, 4, 0),
                        Children =
                        {
                            _count.Dock(Dock.Right),
                            new TextBlock { Text = "↑ ↓ choose   Enter run   Esc close", FontSize = 11.5, Foreground = Ui.Dim, VerticalAlignment = VerticalAlignment.Center },
                        },
                    },
                },
            },
        };
        _filter.TextChanged += (_, _) => Fill();
        _filter.AddHandler(KeyDownEvent, OnFilterKey, RoutingStrategies.Tunnel);
        // Esc closes it wherever the keyboard is in it.
        AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Avalonia.Input.Key.Escape && !e.Handled) { e.Handled = true; Close(); } }, RoutingStrategies.Bubble);
        // Typing goes to the filter even when the window itself has the keyboard.
        Activated += (_, _) => { if (!_filter.IsFocused) _filter.Focus(); };
        _list.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left && (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(true) is { Tag: PaletteCommand c }) Run(c);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        // Clicking elsewhere puts it away, as a menu would.
        Deactivated += (_, _) => { if (IsVisible) Close(); };
        Closed += (_, _) => GiveFocusBack();
        Opened += (_, _) => { _filter.Focus(); Fill(); };
        Fill();
    }

    /// <summary>The commands shown now, best first.</summary>
    public IReadOnlyList<PaletteCommand> Shown => _list.Items.OfType<ListBoxItem>().Select(i => (PaletteCommand)i.Tag!).ToList();
    public PaletteCommand? Selected => (_list.SelectedItem as ListBoxItem)?.Tag as PaletteCommand;
    public TextBox Filter => _filter;
    /// <summary>What the list of choices asks, while it shows a command's choices.</summary>
    public string? Picking => _picking;

    /// <summary>Shows the palette near the top of <paramref name="owner"/>, in the middle.</summary>
    public void ShowOver(Window owner)
    {
        var scale = owner.RenderScaling;
        var width = (int)(Width * scale);
        var ownerWidth = (int)(owner.Bounds.Width * scale);
        Position = new PixelPoint(owner.Position.X + Math.Max(0, (ownerWidth - width) / 2), owner.Position.Y + (int)(70 * scale));
        WindowStartupLocation = WindowStartupLocation.Manual;
        Show(owner);
        Activate();
        if (OperatingSystem.IsLinux()) WebViews.FocusWindow(this);
        _filter.Focus();
    }

    /// <summary>How well a command matches what is typed: its title first, then its topic and other words, or its keys.</summary>
    private static (int Score, List<int> Hits)? Score(string query, PaletteCommand c)
    {
        var keys = c.Keys?.Replace(" ", "");
        if (keys is { Length: > 0 } && string.Equals(query.Replace(" ", ""), keys, StringComparison.Ordinal)) return (5000, []);
        if (PaletteMatch.Match(query, c.Title) is { } m) return m;
        var more = c.Title + " · " + c.Group + (c.Words.Length > 0 ? " " + string.Join(' ', c.Words) : "");
        if (PaletteMatch.Match(query, more) is { } w) return (w.Score - 400, w.Hits.Where(h => h < c.Title.Length).ToList());
        return null;
    }

    private void Fill()
    {
        var query = (_filter.Text ?? "").Trim();
        IEnumerable<(PaletteCommand Command, List<int> Hits)> matches;
        int total;
        if (query.Length == 0)
        {
            // Before anything is typed: everything but the wiki's pages, which come in as soon as you type.
            var top = _commands.Where(c => c.Group != "Wiki page").ToList();
            total = top.Count;
            matches = top.Select(c => (c, new List<int>()));
            var pages = _commands.Count - top.Count;
            _count.Text = _picking is not null ? $"{_commands.Count:N0} to choose from" : pages > 0 ? $"type to search {pages:N0} wiki pages too" : "";
        }
        else
        {
            var scored = _commands.Select(c => (Command: c, M: Score(query, c)))
                .Where(x => x.M is not null)
                .OrderByDescending(x => x.M!.Value.Score).ThenBy(x => x.Command.Group == "Wiki page").ThenBy(x => x.Command.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();
            total = scored.Count;
            matches = scored.Select(x => (x.Command, x.M!.Value.Hits));
            _count.Text = total == 0 ? "nothing matches" : total > MaxRows ? $"{MaxRows} of {total:N0}" : $"{total:N0} of {_commands.Count:N0}";
        }
        _list.Items.Clear();
        foreach (var (command, hits) in matches.Take(MaxRows)) _list.Items.Add(Row(command, hits, _keysMode));
        _list.SelectedIndex = _list.Items.Count > 0 ? 0 : -1;
        _list.IsVisible = _list.Items.Count > 0;
    }

    /// <summary>Keys drawn as key caps: "w v" as two small boxes.</summary>
    internal static Control KeyCaps(string path, double size = 11)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        foreach (var k in path.Split(' '))
            row.Children.Add(new Border
            {
                Background = Ui.Tk("bgDeep"), BorderBrush = Ui.Tk("lineSoft"), BorderThickness = new Thickness(1), CornerRadius = Ui.R(4), Padding = new Thickness(5, 0), MinWidth = 18,
                Child = new TextBlock { Text = Core.Keys.KeyPath.Show(k), FontFamily = Ui.Mono, FontSize = size, Foreground = Ui.Tk("textMute"), HorizontalAlignment = HorizontalAlignment.Center },
            });
        return row;
    }

    private static ListBoxItem Row(PaletteCommand c, List<int> hits, bool keysFirst)
    {
        var title = new TextBlock { FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        if (c.Disabled is not null) title.Opacity = 0.5;
        // The letters that matched stand out.
        var hit = new HashSet<int>(hits);
        var i = 0;
        while (i < c.Title.Length)
        {
            var on = hit.Contains(i);
            var j = i;
            while (j < c.Title.Length && hit.Contains(j) == on) j++;
            var run = new Run(c.Title[i..j]);
            if (on) { run.FontWeight = FontWeight.Bold; run.Foreground = Ui.Tk("accent"); }
            title.Inlines!.Add(run);
            i = j;
        }
        var row = new DockPanel();
        row.Children.Add(new PathIcon { Data = c.Icon ?? Icons.ChevronRight, Width = 14, Height = 14, Foreground = Ui.Dim, Margin = new Thickness(0, 0, 10, 0) }.Dock(Dock.Left));
        if (keysFirst && c.Keys is { } first) row.Children.Add(Ui.Apply(new Border { Width = 92, Child = KeyCaps(first) }, b => b.Margin = new Thickness(0, 0, 8, 0)).Dock(Dock.Left));
        row.Children.Add(new TextBlock { Text = c.Group, FontSize = 11.5, Foreground = Ui.Dim, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) }.Dock(Dock.Right));
        if (!keysFirst && c.Keys is { } keys) row.Children.Add(Ui.Apply(KeyCaps(keys), k => k.Margin = new Thickness(10, 0, 0, 0)).Dock(Dock.Right));
        row.Children.Add(title);
        var item = new ListBoxItem { Tag = c, Padding = new Thickness(8, 5), Content = row };
        if (c.Disabled is { } why) ToolTip.SetTip(item, why);
        return item;
    }

    private void OnFilterKey(object? sender, KeyEventArgs e)
    {
        var count = _list.Items.Count;
        switch (e.Key)
        {
            case Avalonia.Input.Key.Escape: e.Handled = true; Close(); break;
            case Avalonia.Input.Key.Enter: e.Handled = true; if (Selected is { } c) Run(c); break;
            case Avalonia.Input.Key.Down when count > 0: e.Handled = true; Move(1); break;
            case Avalonia.Input.Key.Up when count > 0: e.Handled = true; Move(-1); break;
            case Avalonia.Input.Key.PageDown when count > 0: e.Handled = true; Move(8); break;
            case Avalonia.Input.Key.PageUp when count > 0: e.Handled = true; Move(-8); break;
            // Backspace with nothing typed, while choosing: back to every command.
            case Avalonia.Input.Key.Back when _picking is not null && string.IsNullOrEmpty(_filter.Text):
                e.Handled = true;
                _picking = null;
                _commands = _all;
                _filter.PlaceholderText = "Type a page, an action or a wiki page…";
                Fill();
                break;
        }
    }

    private void Move(int by)
    {
        var count = _list.Items.Count;
        var at = _list.SelectedIndex;
        _list.SelectedIndex = Math.Abs(by) == 1 ? ((at + by) % count + count) % count : Math.Clamp(at + by, 0, count - 1);
        _list.ScrollIntoView(_list.SelectedIndex);
    }

    public void Run(PaletteCommand command)
    {
        if (command.Disabled is { } why) { _count.Text = why; return; }
        // A command that needs a choice shows its choices in the same list.
        if (command.Pick?.Invoke() is { } choices)
        {
            if (choices.Count == 0) { _count.Text = "nothing to choose from"; return; }
            _picking = command.PickTitle ?? command.Title;
            _commands = [.. choices];
            _filter.PlaceholderText = _picking + "  (Backspace: back)";
            _filter.Text = "";
            Fill();
            _filter.Focus();
            return;
        }
        _ran = true;
        CommandCatalog.WhenActive(_owner, Close, () =>
        {
            try { command.Run(); }
            catch (Exception ex) { Ui.Toast(_owner, "Command palette", ex.Message); }
        });
    }

    /// <summary>Back to where the keys were going before, unless a command took them somewhere else.</summary>
    private void GiveFocusBack()
    {
        if (_ran) return;
        _owner.Activate();
        if (_from is not null) Dispatcher.UIThread.Post(() => WebViews.FocusNative(_from));
        else (_focusBefore as Control)?.Focus();
    }
}
