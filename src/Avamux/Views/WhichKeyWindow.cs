using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avamux.Core.Keys;

namespace Avamux.Views;

/// <summary>
/// The which-key panel: opened with the palette key, it runs commands by keys typed one after another (w, then v,
/// splits the wiki right) and shows, along the bottom of the window, what every next key does. A group of keys opens
/// the next level; Backspace goes back up; Esc closes. A command that needs a choice lists the choices (1–9 pick one
/// straight away; typing narrows the list). Space, at any level, searches every command in the palette instead; / filters
/// the commands under the level shown, in the panel.
/// <para>It is a window of its own, not a layer of the window it is opened over: the web views there (terminals, the
/// wiki's preview) are drawn on top of anything inside the window. It takes the keyboard straight away and stays
/// see-through for <c>ui.whichKeyDelayMs</c>, so quick typing goes to it without it flickering into view.</para>
/// </summary>
public sealed class WhichKeyWindow : Window
{
    private readonly CommandContext _ctx;
    private readonly Window _owner;
    private readonly IInputElement? _focusBefore;
    private readonly List<AppCommand> _all;
    private readonly Dictionary<string, AppCommand> _byId;
    private readonly KeyMap _map;
    private readonly List<KeyNode> _stack = [];
    private readonly Border _panel;
    private readonly StackPanel _crumbs = new() { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _hint = new() { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _note = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Grid _body = new();
    /// <summary>What the keys of the list (or tab) that had the keyboard do to its selected entry.</summary>
    private readonly WrapPanel _selection = new() { Margin = new Thickness(0, 8, 0, 0), ItemSpacing = 14 };
    private readonly Border _focusTarget = new() { Focusable = true, Width = 0, Height = 0 };
    private readonly TranslateTransform _shake = new();
    private readonly DispatcherTimer _reveal = new();
    private bool _repeating, _ran, _closing;
    // Choosing: the command, its choices, and what has been typed to narrow them.
    private AppCommand? _picking;
    private List<PickItem> _choices = [];
    private string _filter = "";
    private int _chosen;
    // Filtering (/): the commands under the level shown, narrowed by what is typed (_filter, _chosen).
    private bool _filtering;

    public WhichKeyWindow(CommandContext ctx)
    {
        _ctx = ctx;
        _owner = ctx.Window;
        _focusBefore = ctx.Focused;
        _all = CommandCatalog.All();
        _byId = _all.ToDictionary(c => c.Id);
        _map = CommandCatalog.Map(_all);
        _stack.Add(_map.Root);

        Title = PageTitle.Compose(null, "Keys");
        Icon = AppIcon.Window;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowDecorations = WindowDecorations.None;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        _hint.Foreground = Ui.Dim;
        _note.Foreground = Ui.Tk("warn");

        _panel = new Border
        {
            Background = Ui.Tk("panel"), BorderBrush = Ui.Tk("lineStrong"), BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 8, 16, 12), RenderTransform = _shake,
            Child = new DockPanel
            {
                Children =
                {
                    new DockPanel
                    {
                        Margin = new Thickness(0, 0, 0, 8),
                        Children = { _hint.Dock(Dock.Right), _crumbs.Dock(Dock.Left), _note, _focusTarget },
                    }.Dock(Dock.Top),
                    _selection.Dock(Dock.Bottom),
                    _body,
                },
            },
        };
        Content = _panel;
        // Keys typed before it shows itself count all the same; it just isn't seen yet.
        var delay = Math.Clamp(App.Services.Config.Settings.Ui.WhichKeyDelayMs, 0, 5000);
        if (delay > 0)
        {
            _panel.Opacity = 0;
            _reveal.Interval = TimeSpan.FromMilliseconds(delay);
            _reveal.Tick += (_, _) => { _reveal.Stop(); _panel.Opacity = 1; };
        }

        AddHandler(TextInputEvent, OnText, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        Deactivated += (_, _) => { if (IsVisible && !_closing) Close(); };
        Closing += (_, _) => _closing = true;
        Closed += (_, _) => { _reveal.Stop(); GiveFocusBack(); };
        Opened += (_, _) => { _focusTarget.Focus(); if (delay > 0) _reveal.Start(); };
        Fill();
    }

    // ---- for tests ----

    /// <summary>The keys typed so far, as a path ("w g").</summary>
    public string Path => string.Join(' ', _stack.Skip(1).Select(n => n.Key));
    /// <summary>What the panel lists now: each key and what it does ("+Wiki" for a group).</summary>
    public IReadOnlyList<(string Key, string Title)> Entries { get; private set; } = [];
    public bool Picking => _picking is not null;
    /// <summary>Whether / is filtering the commands of the level shown.</summary>
    public bool Filtering => _filtering;
    public bool Repeating => _repeating;
    public bool Revealed => _panel.Opacity > 0;
    /// <summary>The keys the bottom row offers for the selected entry of the list that had the keyboard ("Enter", "Del", …).</summary>
    public IReadOnlyList<string> SelectionKeys => _selection.IsVisible
        ? _selection.Children.Skip(1).Select(c => c.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.Text ?? "").ToList() : [];
    /// <summary>The choices listed while choosing.</summary>
    public IReadOnlyList<PickItem> Choices => Narrowed();

    /// <summary>Lays the panel along the bottom of <paramref name="owner"/>, as wide as it, and gives it the keyboard.</summary>
    public void ShowOver(Window owner)
    {
        Width = Math.Max(420, owner.Bounds.Width);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Place();
        SizeChanged += (_, _) => Place();
        Show(owner);
        Activate();
        if (OperatingSystem.IsLinux()) WebViews.FocusWindow(this);
        _focusTarget.Focus();
    }

    private void Place()
    {
        var scale = _owner.RenderScaling;
        var height = (int)(Math.Max(Bounds.Height, DesiredSize.Height) * scale);
        // The window's content, on the screen: its Position is the frame's corner, above any title bar.
        var top = _owner.PointToScreen(new Point(0, 0));
        var bottom = _owner.PointToScreen(new Point(0, _owner.Bounds.Height)).Y;
        Position = new PixelPoint(top.X, Math.Max(top.Y, bottom - height));
    }

    // ---- keys ----

    private void OnText(object? sender, TextInputEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text)) return;
        e.Handled = true;
        foreach (var ch in e.Text) Press(ch == ' ' ? "space" : ch.ToString());
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: e.Handled = true; Close(); break;
            // The list's own keys, from here too: Del and F2 act on its selected entry, the menu key opens its menu.
            case Key.Delete or Key.F2 when _picking is null && !_filtering && _stack.Count == 1 && ListKeys.Around(_ctx.Focused) is not null:
            {
                e.Handled = true;
                var sel = ListKeys.Around(_ctx.Focused)!.Value;
                var key = e.Key == Key.Delete ? "Delete" : "F2";
                var act = e.Key == Key.Delete ? sel.Actions.Delete : sel.Actions.Rename;
                if (act is not null && sel.Actions.Can(sel.Item, key)) RunOnSelection(() => act(sel.Item));
                else Shake("The selected entry has nothing on " + (key == "Delete" ? "Del" : "F2"));
                break;
            }
            case Key.Enter when _picking is null && !_filtering && _stack.Count == 1 && OpenOfSelection() is { } open:
                e.Handled = true;
                RunOnSelection(open);
                break;
            case Key.Apps or Key.F10 when (e.Key == Key.Apps || e.KeyModifiers == KeyModifiers.Shift) && _picking is null && !_filtering:
                e.Handled = true;
                RunOnSelection(() => AppKeys.OpenMenu(_ctx.Focused));
                break;
            case Key.Back: e.Handled = true; Back(); break;
            case Key.Tab: e.Handled = true; Press("tab"); break;
            case Key.Enter: e.Handled = true; if (_picking is not null) Choose(_chosen); else if (_filtering) RunFiltered(_chosen); else Press("enter"); break;
            case Key.Down when _picking is not null || _filtering: e.Handled = true; MoveChoice(1); break;
            case Key.Up when _picking is not null || _filtering: e.Handled = true; MoveChoice(-1); break;
            case Key.Right when _picking is not null || _filtering: e.Handled = true; MoveAcross(1); break;
            case Key.Left when _picking is not null || _filtering: e.Handled = true; MoveAcross(-1); break;
            // Keys that are typed (letters, Space) come as text: that follows the keyboard's layout.
        }
    }

    /// <summary>One key typed: into a group, a command run, a choice made, or a shake when it does nothing.</summary>
    public void Press(string key)
    {
        if (_closing) return;
        if (_picking is not null) { PressWhileChoosing(key); return; }
        if (_filtering) { PressWhileFiltering(key); return; }
        var here = _stack[^1];
        var node = here.Find(key);
        // Space, at any level: search every command in the palette. / : filter the commands under this level here.
        if (node is null && key == "space" && _byId.TryGetValue("palette.search", out var search)) { _repeating = false; Run(search); return; }
        if (node is null && key == "/")
        {
            _repeating = false;
            _filtering = true;
            _filter = "";
            _chosen = 0;
            Reveal();
            Fill();
            return;
        }
        // "." at the top: the actions of the page in front.
        if (node is null && key == "." && _stack.Count == 1 && CommandCatalog.PageGroup(_ctx, _map, _all) is { } pageGroup)
        {
            _repeating = false;
            _stack.AddRange(Chain(pageGroup));
            Fill();
            return;
        }
        if (node is null)
        {
            // In a group kept open to repeat a command, another key ends it.
            if (_repeating) { Close(); return; }
            Shake($"Nothing on {KeyPath.Show(key)} here");
            return;
        }
        if (node.IsGroup)
        {
            _repeating = false;
            _stack.Add(node);
            Fill();
            return;
        }
        if (!_byId.TryGetValue(node.CommandId!, out var command)) { Shake("That command isn't there any more"); return; }
        if (command.Disabled?.Invoke(_ctx) is { } why) { Shake(why); return; }
        if (command.Pick?.Invoke(_ctx) is { } choices)
        {
            if (choices.Count == 0) { Shake("Nothing to choose from"); return; }
            _picking = command;
            _choices = [.. choices];
            _filter = "";
            _chosen = 0;
            Reveal();
            Fill();
            return;
        }
        Run(command);
    }

    /// <summary>The groups from the top down to <paramref name="group"/>.</summary>
    private List<KeyNode> Chain(KeyNode group)
    {
        var chain = new List<KeyNode>();
        var node = _map.Root;
        foreach (var k in group.Path.Split(' '))
        {
            node = node.Find(k)!;
            chain.Add(node);
        }
        return chain;
    }

    private void Back()
    {
        if (_filtering)
        {
            if (_filter.Length > 0) { _filter = _filter[..^1]; _chosen = 0; }
            else _filtering = false;
            Fill();
            return;
        }
        if (_picking is not null)
        {
            if (_filter.Length > 0) { _filter = _filter[..^1]; _chosen = 0; Fill(); return; }
            _picking = null;
            Fill();
            return;
        }
        if (_stack.Count <= 1) { Close(); return; }
        _stack.RemoveAt(_stack.Count - 1);
        _repeating = false;
        Fill();
    }

    private void Run(AppCommand command)
    {
        _ran = true;
        if (command.Repeat)
        {
            // Stays on this group, to press again.
            _repeating = true;
            _ = CommandCatalog.RunAsync(command, _ctx, activate: false);
            Fill();
            CloseAfterRepeat();
            return;
        }
        _closing = true;
        CommandCatalog.WhenActive(_owner, Close, () => _ = CommandCatalog.RunAsync(command, _ctx));
    }

    /// <summary>Counts repeats, so a wait for the panel to close is cancelled by the next key.</summary>
    private int _repeatWait;

    /// <summary>
    /// After a repeatable command, the panel closes by itself once <c>ui.whichKeyRepeatCloseMs</c> passes without
    /// another press of it (another key, or leaving the group, ends the wait too). A task and not a DispatcherTimer,
    /// so headless tests see it.
    /// </summary>
    private void CloseAfterRepeat()
    {
        var wait = ++_repeatWait;
        var ms = App.Services.Config.Settings.Ui.WhichKeyRepeatCloseMs;
        if (ms <= 0) return;
        _ = Task.Delay(Math.Min(ms, 60_000)).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
        {
            if (wait == _repeatWait && _repeating && !_closing && IsVisible) Close();
        }), TaskScheduler.Default);
    }

    // ---- choosing ----

    private List<PickItem> Narrowed()
    {
        if (_filter.Length == 0) return _choices;
        return _choices.Select(c => (Item: c, M: PaletteMatch.Match(_filter, c.Title)))
            .Where(x => x.M is not null).OrderByDescending(x => x.M!.Value.Score).Select(x => x.Item).ToList();
    }

    private void PressWhileChoosing(string key)
    {
        // With nothing typed, 1–9 choose; after that, digits narrow like any other key (dates in page names).
        if (_filter.Length == 0 && key.Length == 1 && key[0] is >= '1' and <= '9')
        {
            var index = key[0] - '1';
            if (index < Narrowed().Count) Choose(index); else Shake($"No choice {key}");
            return;
        }
        _filter += key == "space" ? " " : key.Length == 1 ? key : "";
        _chosen = 0;
        Fill();
    }

    // ---- filtering the level shown ----

    /// <summary>A command under the level shown, with its keys from there ("v", "g x").</summary>
    public sealed record LevelCommand(string Keys, KeyNode Node, AppCommand Command);

    /// <summary>While filtering: the commands under the level shown that match what is typed, best first.</summary>
    public IReadOnlyList<LevelCommand> Filtered => _filtering ? LevelMatches() : [];

    private List<LevelCommand> LevelMatches()
    {
        var here = _stack[^1];
        var skip = here.Path.Length == 0 ? 0 : here.Path.Split(' ').Length;
        var all = here.Leaves()
            .Where(n => _byId.TryGetValue(n.CommandId!, out var c) && !c.HiddenInPanel)
            .Select(n => new LevelCommand(string.Join(' ', n.Path.Split(' ').Skip(skip)), n, _byId[n.CommandId!]))
            .ToList();
        if (_filter.Trim().Length == 0) return all;
        var query = _filter.Trim();
        return all.Select(c => (Item: c, Score: FilterScore(query, c)))
            .Where(x => x.Score is not null).OrderByDescending(x => x.Score).Select(x => x.Item).ToList();
    }

    private static int? FilterScore(string query, LevelCommand c)
    {
        if (string.Equals(query.Replace(" ", ""), c.Keys.Replace(" ", ""), StringComparison.Ordinal)) return 5000;
        if (PaletteMatch.Match(query, c.Command.Title) is { } m) return m.Score;
        var more = c.Command.Title + " " + c.Command.Topic + (c.Command.Words.Length > 0 ? " " + string.Join(' ', c.Command.Words) : "");
        return PaletteMatch.Match(query, more) is { } w ? w.Score - 400 : null;
    }

    private void PressWhileFiltering(string key)
    {
        _filter += key == "space" ? " " : key.Length == 1 ? key : "";
        _chosen = 0;
        Fill();
    }

    /// <summary>Runs a filtered command as if its keys had been typed from the level shown (so its choices still come up).</summary>
    private void RunFiltered(int index)
    {
        var list = LevelMatches();
        if (index < 0 || index >= list.Count) { Shake("Nothing matches"); return; }
        var keys = list[index].Node.Path.Split(' ');
        _filtering = false;
        _filter = "";
        _stack.RemoveRange(1, _stack.Count - 1);
        var node = _map.Root;
        foreach (var k in keys[..^1])
        {
            node = node.Find(k)!;
            _stack.Add(node);
        }
        Press(keys[^1]);
        if (!_closing && _picking is null && !_repeating) Fill();
    }

    private void MoveChoice(int by)
    {
        var count = Math.Min(_filtering ? LevelMatches().Count : Narrowed().Count, MaxChoices);
        if (count == 0) return;
        _chosen = ((_chosen + by) % count + count) % count;
        Fill();
    }

    /// <summary>Left and Right: to the same row of the next or previous column, round to the other side at the ends.</summary>
    private void MoveAcross(int by)
    {
        var count = Math.Min(_filtering ? LevelMatches().Count : Narrowed().Count, MaxChoices);
        var rows = _body.RowDefinitions.Count;
        if (count == 0 || rows == 0) return;
        var columns = (count + rows - 1) / rows;
        var row = _chosen % rows;
        var column = ((_chosen / rows + by) % columns + columns) % columns;
        // The last column can be shorter: land on its last entry.
        _chosen = Math.Min(column * rows + row, count - 1);
        Fill();
    }

    /// <summary>The entry chosen while choosing or filtering, counted top to bottom then left to right.</summary>
    public int Chosen => _chosen;

    private void Choose(int index)
    {
        var list = Narrowed();
        if (_picking is not { } command || index < 0 || index >= list.Count) { Shake("Nothing matches"); return; }
        _ctx.Picked = list[index];
        _picking = null;
        Run(command);
    }

    // ---- looks ----

    private const int MaxChoices = 36;

    private void Reveal()
    {
        _reveal.Stop();
        _panel.Opacity = 1;
    }

    private void Shake(string why)
    {
        _note.Text = why;
        Reveal();
        if (!App.Services.Config.Settings.Ui.WhichKeyShake) return;
        var steps = new[] { 8.0, -7, 5, -4, 2, 0 };
        var i = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(28) };
        timer.Tick += (_, _) =>
        {
            _shake.X = steps[i++];
            if (i >= steps.Length) timer.Stop();
        };
        timer.Start();
    }

    private void Fill()
    {
        _note.Text = "";
        _crumbs.Children.Clear();
        _crumbs.Children.Add(new TextBlock { Text = PaletteKeyName(), FontSize = 12, Foreground = Ui.Dim, VerticalAlignment = VerticalAlignment.Center });
        foreach (var n in _stack.Skip(1))
        {
            _crumbs.Children.Add(new TextBlock { Text = "›", Foreground = Ui.Dim, VerticalAlignment = VerticalAlignment.Center });
            _crumbs.Children.Add(CommandPaletteWindow.KeyCaps(n.Key, 11.5));
            _crumbs.Children.Add(new TextBlock { Text = n.Name ?? n.Key, FontSize = 12, Foreground = Ui.Strong, VerticalAlignment = VerticalAlignment.Center });
        }
        if (_picking is not null) { _selection.IsVisible = false; }
        if (_picking is { } picking)
        {
            _crumbs.Children.Add(new TextBlock { Text = "›", Foreground = Ui.Dim, VerticalAlignment = VerticalAlignment.Center });
            _crumbs.Children.Add(new TextBlock { Text = picking.PickTitle ?? picking.Title, FontSize = 12, Foreground = Ui.Strong, VerticalAlignment = VerticalAlignment.Center });
            if (_filter.Length > 0) _crumbs.Children.Add(new TextBlock { Text = "“" + _filter + "”", FontSize = 12, Foreground = Ui.Tk("accent"), VerticalAlignment = VerticalAlignment.Center });
            _hint.Text = _filter.Length == 0 ? "1–9 choose · type to narrow · Backspace back · Esc close" : "↑ ↓ Enter choose · Backspace · Esc close";
            FillChoices();
            return;
        }
        if (_filtering)
        {
            _selection.IsVisible = false;
            _crumbs.Children.Add(new TextBlock { Text = "›", Foreground = Ui.Dim, VerticalAlignment = VerticalAlignment.Center });
            _crumbs.Children.Add(CommandPaletteWindow.KeyCaps("/", 11.5));
            _crumbs.Children.Add(new TextBlock { Text = _filter.Length > 0 ? "“" + _filter + "”" : "type to filter", FontSize = 12, Foreground = _filter.Length > 0 ? Ui.Tk("accent") : Ui.Dim, VerticalAlignment = VerticalAlignment.Center });
            _hint.Text = "↑ ↓ Enter run · Backspace " + (_filter.Length > 0 ? "erase" : "back") + " · Esc close";
            FillFiltered();
            return;
        }
        _hint.Text = _repeating ? "press again to repeat · another key or Esc: done" : _stack.Count > 1 ? "Space search all · / filter these · Backspace up · Esc close" : "Space search all · / filter these · Esc close";
        var entries = new List<(string Key, string Title, bool Group, bool Off, string? Tip)>();
        var here = _stack[^1];
        foreach (var child in here.Children.Values)
        {
            if (child.IsGroup)
            {
                var name = child.Name ?? string.Join(", ", child.Leaves().Take(2).Select(l => _byId.GetValueOrDefault(l.CommandId!)?.Title));
                entries.Add((child.Key, "+" + name, true, false, null));
                continue;
            }
            if (!_byId.TryGetValue(child.CommandId!, out var c) || c.HiddenInPanel) continue;
            var off = c.Disabled?.Invoke(_ctx);
            entries.Add((child.Key, c.Title, false, off is not null, off));
        }
        if (_stack.Count == 1 && CommandCatalog.PageGroup(_ctx, _map, _all) is { } pageGroup && here.Find(".") is null)
            entries.Add((".", "+This page (" + (pageGroup.Name ?? pageGroup.Path) + ")", true, false, null));
        Entries = entries.Select(e => (e.Key, e.Title)).ToList();
        FillSelection();
        Columns(entries.Select(e => Entry(e.Key, e.Title, e.Group, e.Off, e.Tip)).ToList());
    }

    private Action? OpenOfSelection() =>
        ListKeys.Around(_ctx.Focused) is { } sel && sel.Actions.Open is { } open && sel.Actions.Can(sel.Item, "Enter") ? () => open(sel.Item) : null;

    /// <summary>Closes the panel and does something to the selected entry once its window has the keyboard back.</summary>
    private void RunOnSelection(Action run)
    {
        _ran = true;
        _closing = true;
        CommandCatalog.WhenActive(_owner, Close, run);
    }

    /// <summary>At the top: "With Home.md:" and what Enter, Space, F2 and Del do to it (and the menu key, when it has a menu).</summary>
    private void FillSelection()
    {
        _selection.Children.Clear();
        _selection.IsVisible = false;
        if (_stack.Count != 1 || _picking is not null || ListKeys.Around(_ctx.Focused) is not { } sel) return;
        var name = sel.Actions.Name?.Invoke(sel.Item);
        _selection.Children.Add(new TextBlock { Text = name is { Length: > 0 } ? $"With {name}:" : "With the selected entry:", FontSize = 12, Foreground = Ui.Dim, VerticalAlignment = VerticalAlignment.Center });
        foreach (var (key, label) in sel.Actions.For(sel.Item))
        {
            var shown = key == "Delete" ? "Del" : key;
            _selection.Children.Add(Ui.Row(6, CommandPaletteWindow.KeyCaps(shown, 11),
                new TextBlock { Text = label + (key == "Space" ? " (in the list)" : ""), FontSize = 12.5, Foreground = Ui.Strong, VerticalAlignment = VerticalAlignment.Center }));
        }
        _selection.Children.Add(Ui.Row(6, CommandPaletteWindow.KeyCaps("Shift+F10", 11), new TextBlock { Text = "Its menu", FontSize = 12.5, Foreground = Ui.Strong, VerticalAlignment = VerticalAlignment.Center }));
        _selection.IsVisible = true;
    }

    private void FillChoices()
    {
        var list = Narrowed();
        var cells = new List<Control>();
        for (var i = 0; i < Math.Min(list.Count, MaxChoices); i++)
        {
            var label = _filter.Length == 0 && i < 9 ? (i + 1).ToString() : "";
            var cell = Entry(label, list[i].Title, false, false, list[i].Detail);
            if (i == _chosen && _filter.Length > 0) cell.Classes.Add("chosen");
            if (i == _chosen && _filter.Length > 0 && cell is Border b) b.Background = Ui.Tk("bgDeep");
            var index = i;
            cell.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left) Choose(index); };
            cells.Add(cell);
        }
        Entries = list.Take(MaxChoices).Select((c, i) => (_filter.Length == 0 && i < 9 ? (i + 1).ToString() : "", c.Title)).ToList();
        if (list.Count > MaxChoices) _note.Text = $"{list.Count - MaxChoices:N0} more: type to narrow";
        else if (list.Count == 0) _note.Text = "Nothing matches";
        Columns(cells);
    }

    private void FillFiltered()
    {
        var list = LevelMatches();
        var cells = new List<Control>();
        for (var i = 0; i < Math.Min(list.Count, MaxChoices); i++)
        {
            var c = list[i];
            var off = c.Command.Disabled?.Invoke(_ctx);
            var cell = Entry(c.Keys, c.Command.Title, false, off is not null, off);
            if (i == _chosen && cell is Border b) b.Background = Ui.Tk("bgDeep");
            var index = i;
            cell.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left) RunFiltered(index); };
            cells.Add(cell);
        }
        Entries = list.Take(MaxChoices).Select(c => (c.Keys, c.Command.Title)).ToList();
        if (list.Count > MaxChoices) _note.Text = $"{list.Count - MaxChoices:N0} more: type to narrow";
        else if (list.Count == 0) _note.Text = "Nothing matches";
        Columns(cells);
    }

    /// <summary>Lays the entries out in columns, top to bottom then left to right, as many columns as fit.</summary>
    private void Columns(List<Control> cells)
    {
        _body.Children.Clear();
        _body.RowDefinitions.Clear();
        _body.ColumnDefinitions.Clear();
        if (cells.Count == 0) return;
        var width = Math.Max(420, Width is > 0 and var w ? w : _owner.Bounds.Width) - 32;
        var columns = Math.Clamp((int)(width / 250), 1, 6);
        var rows = (int)Math.Ceiling(cells.Count / (double)columns);
        columns = (int)Math.Ceiling(cells.Count / (double)rows);
        for (var c = 0; c < columns; c++) _body.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        for (var r = 0; r < rows; r++) _body.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var i = 0; i < cells.Count; i++)
        {
            Grid.SetColumn(cells[i], i / rows);
            Grid.SetRow(cells[i], i % rows);
            _body.Children.Add(cells[i]);
        }
    }

    private Control Entry(string key, string title, bool group, bool off, string? tip)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new Border
        {
            MinWidth = 26,
            Child = new TextBlock
            {
                Text = string.Join(' ', key.Split(' ').Select(KeyPath.Show)), FontFamily = Ui.Mono, FontSize = 13, FontWeight = FontWeight.Bold,
                Foreground = Ui.Tk("accent"), HorizontalAlignment = HorizontalAlignment.Right,
            },
        });
        row.Children.Add(new TextBlock { Text = "→", Foreground = Ui.Dim, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock
        {
            Text = title, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 300,
            Foreground = group ? Ui.Tk("purple") : off ? Ui.Dim : Ui.Strong,
        });
        var cell = new Border { Padding = new Thickness(4, 2), CornerRadius = Ui.R(4), Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand), Child = row };
        if (tip is not null) ToolTip.SetTip(cell, tip);
        if (key.Length > 0 && _picking is null && !_filtering)
            cell.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left) Press(key); };
        return cell;
    }

    /// <summary>How the palette key is written in the panel's first line.</summary>
    private static string PaletteKeyName()
    {
        var ui = App.Services.Config.Settings.Ui;
        var key = CommandPalette.WhichKeyMode ? ui.CommandPaletteKey : ui.CommandPaletteOtherKey;
        return string.IsNullOrWhiteSpace(key) ? "Keys" : key.Trim();
    }

    /// <summary>
    /// After a command, its window has the keyboard again and the page puts it where it belongs; when nothing ran,
    /// the keyboard goes back to where it was.
    /// </summary>
    private void GiveFocusBack()
    {
        if (_ran) { if (_repeating) _owner.Activate(); return; }
        _owner.Activate();
        if (_ctx.WebView is { } web) Dispatcher.UIThread.Post(() => WebViews.FocusNative(web));
        else (_focusBefore as Control)?.Focus();
    }
}
