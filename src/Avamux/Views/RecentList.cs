using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avamux.Core;
using Avamux.Core.OpenWith;

namespace Avamux.Views;

/// <summary>
/// The recent list: files and folders opened in avamux (pinned first, then newest first), then, under a divider,
/// the wiki pages opened last; which of them show is up to Settings → Open and Recent. A click (or Enter) opens one
/// again the way it was opened last; its right-click menu opens it another way, pins it or takes it off. Shown in
/// the Open menu and in the wiki's Recent view.
/// </summary>
public sealed class RecentList : UserControl
{
    private readonly ListBox _list = new() { Background = Brushes.Transparent, SelectionMode = SelectionMode.Single };
    private readonly WikiPage? _wiki;
    private readonly Action? _opened;
    private readonly Action _rebuild;

    /// <param name="wiki">The wiki whose sidebar it is in: wiki pages open there.</param>
    /// <param name="opened">Runs after something is opened from the list (the Open menu closes).</param>
    public RecentList(WikiPage? wiki = null, Action? opened = null)
    {
        _wiki = wiki;
        _opened = opened;
        Content = _list;
        ListKeys.Attach(_list, new ListActions
        {
            Selected = () => (_list.SelectedItem as ListBoxItem)?.Tag,
            Open = o => { if (o is RecentItem i) Open(i); },
            Delete = o => { if (o is RecentItem i) App.Services.Recent.Remove(i.Path, i.Group); }, DeleteLabel = "Remove from the list",
            Toggle = o => { if (o is RecentItem i) App.Services.Recent.Pin(i.Path, !i.Pinned, i.Group); }, ToggleLabel = "Pin or unpin",
            Applies = (o, _) => o is RecentItem,
            Name = o => (o as RecentItem)?.Name,
        });
        _rebuild = Ui.Debounced(Build, 60);
        AttachedToVisualTree += (_, _) => { App.Services.Recent.Changed += _rebuild; App.Services.Config.Changed += _rebuild; Build(); };
        DetachedFromVisualTree += (_, _) => { App.Services.Recent.Changed -= _rebuild; App.Services.Config.Changed -= _rebuild; };
    }

    /// <summary>The rows shown now, for tests: each item, in order.</summary>
    internal IReadOnlyList<RecentItem> Shown => _list.Items.OfType<ListBoxItem>().Select(i => i.Tag).OfType<RecentItem>().ToList();

    /// <summary>Gives the keyboard to the first entry.</summary>
    public bool FocusFirst()
    {
        if (_list.Items.OfType<ListBoxItem>().FirstOrDefault(i => i.Tag is RecentItem) is not { } first) return false;
        _list.SelectedItem = first;
        return first.Focus(NavigationMethod.Directional);
    }

    private void Build()
    {
        var (outside, wiki) = App.Services.Recent.Shown();
        _list.Items.Clear();
        foreach (var item in outside) _list.Items.Add(Row(item));
        if (wiki.Count > 0)
        {
            if (outside.Count > 0) _list.Items.Add(Divider("Wiki pages"));
            foreach (var item in wiki) _list.Items.Add(Row(item));
        }
        if (_list.Items.Count == 0)
            _list.Items.Add(new ListBoxItem
            {
                Focusable = false, IsHitTestVisible = false,
                Content = new TextBlock { Text = App.Services.Config.Settings.Recent.Enabled ? "Nothing opened yet. What you open shows here." : "The recent list is off (Settings → Open and Recent).", TextWrapping = TextWrapping.Wrap, Foreground = Ui.Dim, FontSize = 12.5 },
            });
    }

    private static ListBoxItem Divider(string title) => new()
    {
        Focusable = false, IsHitTestVisible = false, Padding = new Thickness(8, 8, 8, 2),
        Content = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new Border { Height = 1, Background = Ui.Line },
                new TextBlock { Text = title, FontSize = 11.5, Foreground = Ui.Dim, FontWeight = FontWeight.SemiBold },
            },
        },
    };

    private ListBoxItem Row(RecentItem item)
    {
        var exists = RecentFiles.Exists(item, p => App.Services.Wiki.Resolve(p));
        var icon = item.Group switch
        {
            RecentFiles.Folders => Icons.Folder, RecentFiles.Wiki => Icons.BookOpenVariant,
            _ => item.Kind switch { "pictures" => Icons.Image, "calendar" => Icons.CalendarClock, "patches" => Icons.SourcePull, "csharp" or "sql" or "styles" or "html" => Icons.CodeBraces, _ => Icons.File },
        };
        var where = item.Group == RecentFiles.Wiki ? (item.Where.Length > 0 ? item.Where : "Wiki") : Home(item.Where);
        var text = new StackPanel
        {
            Spacing = 0,
            Children =
            {
                new TextBlock { Text = item.Name, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = exists ? where : "Not there any more · " + where, FontSize = 11, Foreground = Ui.Dim, TextTrimming = TextTrimming.PathSegmentEllipsis },
            },
        };
        var row = new DockPanel { Opacity = exists ? 1 : 0.55 };
        row.Children.Add(new PathIcon { Data = icon, Width = 15, Height = 15, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = Ui.Dim }.Dock(Dock.Left));
        if (item.Pinned) row.Children.Add(new PathIcon { Data = Icons.Pin, Width = 11, Height = 11, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = Ui.Dim }.Dock(Dock.Right));
        row.Children.Add(text);
        var entry = new ListBoxItem { Tag = item, Content = row, Padding = new Thickness(8, 4) };
        ToolTip.SetTip(entry, $"{item.Path}\n{Opened(item)}");
        Avalonia.Automation.AutomationProperties.SetName(entry, item.Name);
        entry.Tapped += (_, _) => Open(item);
        entry.ContextMenu = Menu(item);
        return entry;
    }

    private static string Home(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length > 0 && (path == home || path.StartsWith(home + "/", StringComparison.Ordinal)) ? "~" + path[home.Length..] : path;
    }

    private static string Opened(RecentItem item)
    {
        var how = item.Group == RecentFiles.Wiki ? "" : item.Action is { } a && FileKinds.Find(item.Kind ?? "") is { } k && k.Actions.FirstOrDefault(x => x.Id == a) is { } way ? $" ({way.Title})" : "";
        return $"Opened {item.Opened:g}{how}" + (item.Count > 1 ? $", {item.Count} times" : "");
    }

    private void Open(RecentItem item, string? action = null)
    {
        _opened?.Invoke();
        _ = OpenFiles.OpenRecentAsync(item, action, _wiki);
    }

    private ContextMenu Menu(RecentItem item)
    {
        var recent = App.Services.Recent;
        var full = item.Group == RecentFiles.Wiki ? App.Services.Wiki.Resolve(item.Path) : item.Path;
        var items = new List<Control> { Ui.Item("Open", () => Open(item)) };
        if (item.Group != RecentFiles.Wiki && OpenFiles.WaysFor(item.Path) is { Count: > 1 } ways)
        {
            var asMenu = new MenuItem { Header = "Open As" };
            foreach (var w in ways) asMenu.Items.Add(Ui.Item(w.Title, () => Open(item, w.Id)));
            items.Add(asMenu);
        }
        if (item.Group != RecentFiles.Folders) items.Add(Ui.Item("Open in Default App", () => Shell.Open(full)));
        items.Add(Ui.Item("Show in Folder", () => Shell.ShowInFolder(full)));
        items.Add(Ui.Item("Copy Path", async () => { if (TopLevel.GetTopLevel(this)?.Clipboard is { } c) await c.SetTextAsync(full); }));
        items.Add(new Separator());
        items.Add(Ui.Item(item.Pinned ? "Unpin" : "Pin to the Top", () => recent.Pin(item.Path, !item.Pinned, item.Group)));
        items.Add(Ui.Item("Remove from the List", () => recent.Remove(item.Path, item.Group)));
        var menu = new ContextMenu();
        foreach (var c in items) menu.Items.Add(c);
        return menu;
    }
}
