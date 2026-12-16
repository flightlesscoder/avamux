using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace Avamux.Views;

/// <summary>
/// The Open menu (the Open entry in the navigation bar): Open File…, Open Folder…, a place to drop files and
/// folders, and the recent list. Everything opens the way its kind is set to (Settings → Open with avamux).
/// </summary>
public static class OpenMenu
{
    /// <summary>The menu open now, if one is.</summary>
    internal static Flyout? Current { get; private set; }

    /// <summary>Shows the menu beside <paramref name="anchor"/>.</summary>
    public static void Show(Control anchor)
    {
        Current?.Hide();
        var flyout = new Flyout { Placement = PlacementMode.RightEdgeAlignedTop, ShowMode = FlyoutShowMode.Standard };
        var content = Build(() => flyout.Hide(), TopLevel.GetTopLevel(anchor));
        flyout.Content = content.Panel;
        flyout.Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!content.List.FocusFirst()) content.First.Focus(); });
        flyout.Closed += (_, _) => { if (ReferenceEquals(Current, flyout)) Current = null; };
        Current = flyout;
        flyout.ShowAt(anchor);
    }

    /// <summary>Settings, at Open and Recent.</summary>
    public static void ShowSettings()
    {
        if (Ui.Main is not { } main) return;
        main.Navigate("settings");
        main.Page<SettingsPage>("settings")?.ShowSection("recent");
        main.Activate();
    }

    internal static (Control Panel, RecentList List, Control First) Build(Action close, TopLevel? owner)
    {
        TopLevel Owner() => owner ?? Ui.Main!;
        var openFile = Ui.IconButton(Icons.File, "Pick files to open in avamux, each the way its kind is set to (Settings → Open with avamux)",
            () => { close(); _ = OpenFiles.PickFilesAsync(Owner()); }, "Open File…");
        var openFolder = Ui.IconButton(Icons.FolderOpen, "Pick a folder to open: a terminal tab in it, its repository, or a disk map, as Settings → Open with avamux says",
            () => { close(); _ = OpenFiles.PickFolderAsync(Owner()); }, "Open Folder…");
        var dropText = new TextBlock { Text = "Drop files or folders here to open them", FontSize = 12, Foreground = Ui.Dim, HorizontalAlignment = HorizontalAlignment.Center };
        var drop = new Border
        {
            BorderBrush = Ui.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 12),
            Background = Brushes.Transparent, Child = dropText,
        };
        OpenFiles.AcceptDrops(drop, close, on =>
        {
            drop.BorderBrush = on ? Ui.Tk("accent") : Ui.Line;
            dropText.Text = on ? "Drop to open in avamux" : "Drop files or folders here to open them";
        });
        var list = new RecentList(opened: close);
        var footer = new DockPanel
        {
            Children =
            {
                Ui.IconButton(Icons.Cog, "Settings → Open and Recent: what the list shows, and this button", () => { close(); ShowSettings(); }).Dock(Dock.Right),
                Ui.IconButton(Icons.Delete, "Empty the recent list (pinned items stay)", () =>
                {
                    close();
                    var n = App.Services.Recent.Clear();
                    Ui.Toast(null, "Recent list cleared", n == 1 ? "1 item went; pinned ones stayed." : $"{n} items went; pinned ones stayed.");
                }, "Clear List"),
            },
        };
        var panel = new DockPanel
        {
            Width = 380, Margin = new Thickness(2),
            Children =
            {
                Ui.Row(6, openFile, openFolder).Dock(Dock.Top),
                Ui.Apply(drop, d => d.Margin = new Thickness(0, 8)).Dock(Dock.Top),
                new TextBlock { Text = "Recent", FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = Ui.Dim, Margin = new Thickness(8, 2, 0, 2) }.Dock(Dock.Top),
                Ui.Apply(footer, f => f.Margin = new Thickness(0, 6, 0, 0)).Dock(Dock.Bottom),
                new ScrollViewer { MaxHeight = 440, Content = list, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
            },
        };
        return (panel, list, openFile);
    }
}
