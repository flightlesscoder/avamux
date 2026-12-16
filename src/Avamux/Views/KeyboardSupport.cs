using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Avamux.Views;

/// <summary>
/// What the keys of a list do to the entry selected in it: Enter, Delete, F2 and Space, the same in every list. The
/// which-key panel shows them for the list that had the keyboard (and runs Delete and F2 from there too).
/// </summary>
public sealed class ListActions
{
    public Action<object>? Open { get; init; }
    public string OpenLabel { get; init; } = "Open";
    public Action<object>? Delete { get; init; }
    public string DeleteLabel { get; init; } = "Delete";
    public Action<object>? Rename { get; init; }
    public string RenameLabel { get; init; } = "Rename";
    /// <summary>Space: switches something about the entry (stage it, switch it on).</summary>
    public Action<object>? Toggle { get; init; }
    public string ToggleLabel { get; init; } = "Switch";
    /// <summary>The entry's name, for the which-key panel ("With Home.md selected").</summary>
    public Func<object, string?>? Name { get; init; }
    /// <summary>The entry the keys act on, for things that aren't lists (a tab acts on itself). Null: the list's selection.</summary>
    public Func<object?>? Selected { get; init; }
    /// <summary>Whether a key applies to the entry (a folder can't be opened in a tab, a header row can't be deleted).</summary>
    public Func<object, string, bool>? Applies { get; init; }

    /// <summary>What a key does to this entry, when that depends on the entry ("Switch to it" for a branch); null: it does nothing to it.</summary>
    public Func<object, string, string?>? Label { get; init; }

    public bool Can(object item, string key) => Label is not null ? Label(item, key) is not null : Applies?.Invoke(item, key) ?? true;

    /// <summary>The keys that do something to an entry, with what each does.</summary>
    public IEnumerable<(string Key, string Label)> For(object item)
    {
        foreach (var (key, action, fallback) in new (string, Delegate?, string)[] { ("Enter", Open, OpenLabel), ("Space", Toggle, ToggleLabel), ("F2", Rename, RenameLabel), ("Delete", Delete, DeleteLabel) })
        {
            if (action is null || !Can(item, key)) continue;
            yield return (key, Label?.Invoke(item, key) ?? fallback);
        }
    }
}

/// <summary>
/// Keys for lists and trees: Enter, Delete, F2 and Space as <see cref="ListActions"/> says, and typing jumps to the
/// first entry starting with what was typed.
/// </summary>
public static class ListKeys
{
    private static readonly AttachedProperty<ListActions?> ActionsProperty =
        AvaloniaProperty.RegisterAttached<Control, ListActions?>("ListActions", typeof(ListKeys));

    public static ListActions? Get(Control c) => c.GetValue(ActionsProperty);

    /// <summary>Gives a list (ListBox, TreeView, any SelectingItemsControl) the usual keys and type-to-find.</summary>
    public static T Attach<T>(T list, ListActions actions) where T : Control
    {
        list.SetValue(ActionsProperty, actions);
        var typed = "";
        var typedAt = 0L;
        list.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Handled || InText(e.Source) || e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift)) return;
            if (Selected(list) is not { } item) return;
            var key = e.Key switch { Key.Enter => "Enter", Key.Delete => "Delete", Key.F2 => "F2", Key.Space => "Space", _ => null };
            if (key is null || !actions.Can(item, key)) return;
            var run = key switch { "Enter" => actions.Open, "Delete" => actions.Delete, "F2" => actions.Rename, _ => actions.Toggle };
            if (run is null) return;
            e.Handled = true;
            run(item);
        }, RoutingStrategies.Tunnel);
        list.AddHandler(InputElement.TextInputEvent, (_, e) =>
        {
            if (e.Handled || InText(e.Source) || string.IsNullOrWhiteSpace(e.Text)) return;
            var now = Environment.TickCount64;
            var run = typed.Length > 1 && typed.All(ch => char.ToLowerInvariant(ch) == char.ToLowerInvariant(typed[0]));
            typed = now - typedAt > 900 || run && !string.Equals(e.Text, typed[..1], StringComparison.OrdinalIgnoreCase) ? e.Text : typed + e.Text;
            typedAt = now;
            // The same letter again and again steps through the entries starting with it.
            var prefix = typed.Length > 1 && typed.All(ch => char.ToLowerInvariant(ch) == char.ToLowerInvariant(typed[0])) ? typed[..1] : typed;
            if (Find(list, prefix) is { } container)
            {
                e.Handled = true;
                Select(list, container);
            }
        }, RoutingStrategies.Bubble);
        return list;
    }

    private static bool InText(object? source) => source is TextBox || (source as Visual)?.FindAncestorOfType<TextBox>() is not null;

    /// <summary>The entry selected in a list, as its actions take it (the item, or its container's Tag).</summary>
    public static object? Selected(Control list) => Get(list)?.Selected is { } own ? own() : list switch
    {
        TreeView t => t.SelectedItem,
        SelectingItemsControl s => s.SelectedItem,
        _ => null,
    };

    /// <summary>The text an entry is known by: the first words shown in it.</summary>
    public static string TextOf(Control container) =>
        TextSearch.GetText(container) is { Length: > 0 } t ? t
        : container.GetVisualDescendants().OfType<TextBlock>().Select(b => b.Text).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "";

    private static IEnumerable<Control> Containers(Control list) =>
        list.GetVisualDescendants().OfType<Control>().Where(c => c is ListBoxItem or TreeViewItem && c.IsEffectivelyVisible);

    private static Control? Find(Control list, string prefix)
    {
        var all = Containers(list).ToList();
        if (all.Count == 0) return null;
        var current = all.FindIndex(c => c is ListBoxItem { IsSelected: true } or TreeViewItem { IsSelected: true });
        // A single letter typed again moves on to the next match; more letters stay on the first that fits.
        var start = prefix.Length == 1 ? current + 1 : Math.Max(0, current);
        for (var i = 0; i < all.Count; i++)
        {
            var c = all[(start + i) % all.Count];
            if (TextOf(c).TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return c;
        }
        return null;
    }

    private static void Select(Control list, Control container)
    {
        switch (container)
        {
            case TreeViewItem ti: ti.IsSelected = true; break;
            case ListBoxItem li when list is SelectingItemsControl s: s.SelectedIndex = s.IndexFromContainer(li); break;
        }
        container.BringIntoView();
        container.Focus(NavigationMethod.Directional);
    }

    /// <summary>The list with actions that <paramref name="focused"/> is in, and its selected entry.</summary>
    public static (Control List, ListActions Actions, object Item)? Around(IInputElement? focused)
    {
        for (var v = focused as Visual; v is not null; v = v.GetVisualParent())
            if (v is Control c && Get(c) is { } a)
                return Selected(c) is { } item ? (c, a, item) : null;
        return null;
    }
}

/// <summary>Things drawn to be clicked (cards, swatches, tiles) that the keyboard can reach: Tab stops there, Enter or Space click it.</summary>
public static class Clickable
{
    public static T Make<T>(T c, Action click, string? name = null) where T : Control
    {
        c.Focusable = true;
        c.FocusAdorner = new FuncTemplate<Control>(() => new Border { BorderBrush = Ui.Tk("accent"), BorderThickness = new Thickness(2), CornerRadius = Ui.R(6), Margin = new Thickness(-2) });
        if (name is not null) AutomationProperties.SetName(c, name);
        c.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Handled || e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Enter or Key.Space) || !ReferenceEquals(e.Source, c)) return;
            e.Handled = true;
            click();
        });
        return c;
    }
}

/// <summary>
/// Tabs drawn as borders (terminal, wiki and browser tabs) that take the keyboard: an outline while they have it,
/// ← → Home End between the tabs of the strip, Enter or Space to pick one, Delete to close it, F2 to rename it, and
/// the menu key for its menu.
/// </summary>
public static class TabKeys
{
    public static void Make(Control tab, object id, Action pick, Action? close = null, Action? rename = null, string closeLabel = "Close")
    {
        tab.Focusable = true;
        tab.FocusAdorner = new FuncTemplate<Control>(() => new Border { BorderBrush = Ui.Tk("accent"), BorderThickness = new Thickness(2), CornerRadius = Ui.R(6), Margin = new Thickness(-1) });
        ListKeys.Attach(tab, new ListActions
        {
            Selected = () => id, Open = _ => pick(), OpenLabel = "Show", Delete = close is null ? null : _ => close(), DeleteLabel = closeLabel,
            Rename = rename is null ? null : _ => rename(), Toggle = _ => pick(), ToggleLabel = "Show", Name = _ => ListKeys.TextOf(tab),
        });
        tab.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.None || tab.GetVisualParent() is not Panel strip) return;
            var tabs = strip.Children.Where(c => c.Focusable && c.IsVisible).ToList();
            var at = tabs.IndexOf(tab);
            var to = e.Key switch { Key.Right => at + 1, Key.Left => at - 1, Key.Home => 0, Key.End => tabs.Count - 1, _ => int.MinValue };
            if (to == int.MinValue) return;
            e.Handled = true;
            if (to >= 0 && to < tabs.Count) { tabs[to].Focus(NavigationMethod.Directional); tabs[to].BringIntoView(); }
        }, RoutingStrategies.Tunnel);
    }

    /// <summary>Gives the keyboard to a strip's tab with this id (after the strip was drawn again), or its first.</summary>
    public static bool FocusIn(Panel strip, object? id)
    {
        var tab = strip.Children.FirstOrDefault(c => c.Focusable && Equals(ListKeys.Get(c)?.Selected?.Invoke(), id)) ?? strip.Children.FirstOrDefault(c => c.Focusable);
        return tab?.Focus(NavigationMethod.Directional) ?? false;
    }
}

/// <summary>
/// The regions of a window that F6 and Shift+F6 move the keyboard between (the navigation bar, a sidebar, a list, an
/// editor, a preview). A control marked with a region name is one; the keyboard goes to the first thing in it that
/// takes it, or where <see cref="SetFocus"/> says.
/// </summary>
public static class Regions
{
    private static readonly AttachedProperty<string?> NameProperty = AvaloniaProperty.RegisterAttached<Control, string?>("RegionName", typeof(Regions));
    private static readonly AttachedProperty<Func<bool>?> FocusProperty = AvaloniaProperty.RegisterAttached<Control, Func<bool>?>("RegionFocus", typeof(Regions));

    public static T Mark<T>(T control, string name, Func<bool>? focus = null) where T : Control
    {
        control.SetValue(NameProperty, name);
        if (focus is not null) control.SetValue(FocusProperty, focus);
        return control;
    }

    public static void SetFocus(Control control, Func<bool> focus) => control.SetValue(FocusProperty, focus);
    public static string? NameOf(Control c) => c.GetValue(NameProperty);

    /// <summary>The regions on screen in a window, in the order they are laid out (depth first).</summary>
    public static List<Control> In(TopLevel window)
    {
        var all = window.GetVisualDescendants().OfType<Control>()
            .Where(c => NameOf(c) is not null && c.IsEffectivelyVisible && c.Bounds.Width > 1 && c.Bounds.Height > 1).ToList();
        // A region with regions inside it (the page, when the page has parts of its own) gives way to them.
        return all.Where(c => !all.Any(inner => !ReferenceEquals(inner, c) && inner.GetVisualAncestors().Contains(c))).ToList();
    }

    /// <summary>The region the keyboard is in now.</summary>
    public static Control? Current(TopLevel window, IReadOnlyList<Control> regions, Visual? from = null)
    {
        var focused = from ?? window.FocusManager?.GetFocusedElement() as Visual;
        for (var v = focused; v is not null; v = v.GetVisualParent())
            if (v is Control c && regions.Contains(c)) return c;
        return null;
    }

    /// <summary>Moves the keyboard to the next (or previous) region of the window. False when there is none.</summary>
    /// <param name="from">Where the keyboard really is when Avalonia can't tell (a web view has it).</param>
    public static bool Step(TopLevel window, int by, Visual? from = null)
    {
        var regions = In(window);
        if (regions.Count == 0) return false;
        var at = Current(window, regions, from) is { } current ? regions.IndexOf(current) : (by > 0 ? -1 : 0);
        var next = regions[((at + by) % regions.Count + regions.Count) % regions.Count];
        return Enter(next);
    }

    /// <summary>Gives the keyboard to a region, and shows which one it is.</summary>
    /// <summary>When the keyboard was last moved to a region (pages that pull it back into a web view on activation leave it alone just after).</summary>
    public static long MovedAt { get; private set; } = long.MinValue / 2;

    public static bool Enter(Control region)
    {
        MovedAt = Environment.TickCount64;
        // Out of a web view (a terminal, a preview): the window takes the keyboard back from it first, or keys keep
        // going to the web view whatever Avalonia thinks has the focus.
        if (region is not NativeWebView && !region.GetSelfAndVisualDescendants().OfType<NativeWebView>().Any(w => w.IsEffectivelyVisible)
            && TopLevel.GetTopLevel(region) is Window window)
            WebViews.FocusWindow(window);
        var done = region.GetValue(FocusProperty) is { } focus ? focus() : FocusFirst(region);
        if (done) Flash(region);
        return done;
    }

    /// <summary>The first thing in a region that takes the keyboard: a web view, the selected entry of a list, an editor, or a control.</summary>
    public static bool FocusFirst(Control region)
    {
        if (region is NativeWebView web) { WebViews.FocusNative(web); return true; }
        if (region.GetSelfAndVisualDescendants().OfType<NativeWebView>().FirstOrDefault(w => w.IsEffectivelyVisible) is { } inner
            && !region.GetVisualDescendants().OfType<InputElement>().Any(e => e is not NativeWebView && Takes(e) && !inner.GetVisualAncestors().Contains(e)))
        {
            WebViews.FocusNative(inner);
            return true;
        }
        if (region.GetSelfAndVisualDescendants().OfType<AvaloniaEdit.TextEditor>().FirstOrDefault(t => t.IsEffectivelyVisible) is { } editor && ReferenceEquals(editor, region))
            return editor.TextArea.Focus(NavigationMethod.Tab);
        if (region.GetSelfAndVisualDescendants().OfType<SelectingItemsControl>().FirstOrDefault(l => l.IsEffectivelyVisible) is { } list && ReferenceEquals(list, region))
        {
            if (list.SelectedIndex < 0 && list.ItemCount > 0) list.SelectedIndex = 0;
            if (list.ContainerFromIndex(Math.Max(0, list.SelectedIndex)) is Control item) return item.Focus(NavigationMethod.Tab);
            return list.Focus(NavigationMethod.Tab);
        }
        if (region.GetSelfAndVisualDescendants().OfType<TreeView>().FirstOrDefault(l => l.IsEffectivelyVisible) is { } tree && ReferenceEquals(tree, region))
        {
            var item = tree.GetVisualDescendants().OfType<TreeViewItem>().FirstOrDefault(i => i.IsSelected) ?? tree.GetVisualDescendants().OfType<TreeViewItem>().FirstOrDefault();
            return item?.Focus(NavigationMethod.Tab) ?? tree.Focus(NavigationMethod.Tab);
        }
        var first = region.GetSelfAndVisualDescendants().OfType<InputElement>().FirstOrDefault(Takes);
        if (first is AvaloniaEdit.Editing.TextArea area) return area.Focus(NavigationMethod.Tab);
        if (first is NativeWebView w) { WebViews.FocusNative(w); return true; }
        return first?.Focus(NavigationMethod.Tab) ?? false;
    }

    private static bool Takes(InputElement e) => e.Focusable && e.IsEffectivelyEnabled && e.IsEffectivelyVisible && (e as Visual)?.Bounds.Width > 0;

    /// <summary>A short accent outline round the region the keyboard went to.</summary>
    private static void Flash(Control region)
    {
        if (AdornerLayer.GetAdornerLayer(region) is not { } layer) return;
        var mark = new Border { BorderBrush = Ui.Tk("accent"), BorderThickness = new Thickness(2), CornerRadius = Ui.R(4), IsHitTestVisible = false };
        AdornerLayer.SetAdornedElement(mark, region);
        layer.Children.Add(mark);
        DispatcherTimer.RunOnce(() => layer.Children.Remove(mark), TimeSpan.FromMilliseconds(650));
    }
}

/// <summary>
/// Keys that work the same everywhere in the app: Shift+F10 and the Menu key open the right-click menu of what has the
/// keyboard; F6 and Shift+F6 move between regions; Ctrl+Tab and Ctrl+Shift+Tab leave an editor (where Tab indents).
/// Tooltips show when the keyboard (not the pointer) brings focus to a control, and controls known only by their
/// tooltip get it as their name for screen readers.
/// </summary>
public static class AppKeys
{
    private static bool _installed;

    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        InputElement.KeyDownEvent.AddClassHandler<TopLevel>(OnKey, RoutingStrategies.Tunnel);
        InputElement.GotFocusEvent.AddClassHandler<Control>(OnGotFocus);
        InputElement.LostFocusEvent.AddClassHandler<Control>((c, e) => { if (ReferenceEquals(e.Source, c) && ToolTip.GetIsOpen(c)) ToolTip.SetIsOpen(c, false); });
        Control.LoadedEvent.AddClassHandler<Button>((b, _) => Name(b));
        Control.LoadedEvent.AddClassHandler<ToggleSwitch>((b, _) => Name(b));
        ToolTip.TipProperty.Changed.AddClassHandler<Button>((b, _) => Name(b));
    }

    private static readonly AttachedProperty<bool> AutoNamedProperty = AvaloniaProperty.RegisterAttached<Control, bool>("AutoNamed", typeof(AppKeys));

    /// <summary>A button known only by an icon is named by its tooltip, for screen readers.</summary>
    private static void Name(Control c)
    {
        var own = AutomationProperties.GetName(c);
        if (!string.IsNullOrEmpty(own) && !c.GetValue(AutoNamedProperty)) return;
        var name = ToolTip.GetTip(c) as string;
        if (string.IsNullOrWhiteSpace(name) && c is ContentControl { Content: string s }) name = s;
        if (string.IsNullOrWhiteSpace(name)) return;
        var line = name.Split('\n')[0].Trim();
        AutomationProperties.SetName(c, line);
        c.SetValue(AutoNamedProperty, true);
    }

    private static void OnGotFocus(Control c, FocusChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, c) || e.NavigationMethod is not (NavigationMethod.Tab or NavigationMethod.Directional)) return;
        if (ToolTip.GetTip(c) is null || c is TextBox) return;
        ToolTip.SetIsOpen(c, true);
    }

    /// <summary>
    /// Whether the keyboard is inside a control that takes this key itself (an <see cref="Avamux.Plugins.IKeyCapturingView"/>,
    /// such as avim's Neovim): avamux's own keys are then left to it.
    /// </summary>
    public static bool Captured(TopLevel top, string gesture)
    {
        if (top.FocusManager?.GetFocusedElement() is not Visual focused) return false;
        for (Visual? v = focused; v is not null && v is not TopLevel; v = v.GetVisualParent())
            if (v is Avamux.Plugins.IKeyCapturingView capturing)
            {
                try { return capturing.WantsKey(gesture); }
                catch { return false; }
            }
        return false;
    }

    private static void OnKey(TopLevel top, KeyEventArgs e)
    {
        var shift = e.KeyModifiers == KeyModifiers.Shift;
        var plain = e.KeyModifiers == KeyModifiers.None;
        var gesture = e.Key switch
        {
            Key.F10 when shift => "Shift+F10",
            Key.Apps when plain => "Menu",
            _ when e.PhysicalKey == PhysicalKey.ContextMenu && plain => "Menu",
            Key.F6 => shift ? "Shift+F6" : plain ? "F6" : null,
            Key.Tab when e.KeyModifiers.HasFlag(KeyModifiers.Control) => e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? "Ctrl+Shift+Tab" : "Ctrl+Tab",
            _ => null,
        };
        if (gesture is not null && Captured(top, gesture)) return;
        if ((e.Key == Key.F10 && shift) || ((e.Key == Key.Apps || e.PhysicalKey == PhysicalKey.ContextMenu) && plain))
        {
            if (OpenMenu(top.FocusManager?.GetFocusedElement())) e.Handled = true;
            return;
        }
        if (e.Key == Key.F6 && (plain || shift))
        {
            if (Regions.Step(top, shift ? -1 : 1)) e.Handled = true;
            return;
        }
        // Ctrl+Tab out of an editor, where Tab itself indents.
        if (e.Key == Key.Tab && e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Alt)
            && top.FocusManager?.GetFocusedElement() is { } focused && TrapsTab(focused))
        {
            var from = (focused as Visual)?.FindAncestorOfType<AvaloniaEdit.TextEditor>() as Visual ?? focused as Visual;
            var direction = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? NavigationDirection.Previous : NavigationDirection.Next;
            // Step until the keyboard is past whatever is inside the editor.
            for (var i = 0; i < 40 && top.FocusManager is { } fm; i++)
            {
                if (!fm.TryMoveFocus(direction)) break;
                if (fm.GetFocusedElement() is not Visual now || from is null || !(ReferenceEquals(now, from) || now.GetVisualAncestors().Contains(from))) break;
            }
            e.Handled = true;
        }
    }

    private static bool TrapsTab(IInputElement e) => e is AvaloniaEdit.Editing.TextArea || e is TextBox { AcceptsTab: true };

    /// <summary>
    /// Opens the right-click menu of what has the keyboard (or of the nearest thing around it that has one), below
    /// it. False when there is none.
    /// </summary>
    public static bool OpenMenu(IInputElement? focused)
    {
        if (focused is not Control target) return false;
        for (var v = (Visual)target; v is not null; v = v.GetVisualParent()!)
        {
            if (v is Control { ContextMenu: { } menu } owner)
            {
                var placement = menu.Placement;
                menu.Placement = PlacementMode.BottomEdgeAlignedLeft;
                menu.Closed += Restore;
                menu.Open(owner);
                void Restore(object? s, RoutedEventArgs a) { menu.Placement = placement; menu.Closed -= Restore; }
                return true;
            }
            if (v is TopLevel) break;
        }
        // Menus made when asked for (the wiki tree's, a diff's): ask the way a right-click does.
        var args = new ContextRequestedEventArgs();
        target.RaiseEvent(args);
        return args.Handled;
    }
}
