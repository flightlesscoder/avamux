using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace Avamux.Plugins.Shared;

/// <summary>
/// Plain Avalonia pieces in avamux's theme colours, for plugins (which have the contract, not avamux's own helpers).
/// avamux's styles apply to them as to its own controls: the "accent" and "flat" button classes, the "mono" text box.
/// </summary>
internal sealed class Look(IPluginContext context)
{
    public IPluginContext Context => context;

    public IBrush Brush(string token, double opacity = 1) =>
        Color.TryParse(context.ThemeColor(token), out var c) ? new SolidColorBrush(c, opacity) : Brushes.Gray;

    public static IBrush Hex(string hex, IBrush otherwise) => Color.TryParse(hex, out var c) ? new SolidColorBrush(c) : otherwise;

    public static FontFamily Mono => new("JetBrainsMono Nerd Font Mono, JetBrains Mono, Menlo, DejaVu Sans Mono, monospace");

    public TextBlock Text(string text, double size = 13, string? token = null, bool bold = false, bool wrap = true, bool mono = false)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal };
        if (!wrap) t.TextTrimming = TextTrimming.CharacterEllipsis;
        if (mono) t.FontFamily = Mono;
        // Only when asked for: no brush inherits the theme's text colour.
        if (token is not null) t.Foreground = Brush(token);
        return t;
    }

    public Button Button(string text, Action click, bool accent = false, string? tip = null, bool flat = false)
    {
        var b = new Button { Content = text, Padding = new Thickness(flat ? 8 : 12, flat ? 4 : 6), VerticalAlignment = VerticalAlignment.Center };
        if (accent) b.Classes.Add("accent");
        if (flat) b.Classes.Add("flat");
        if (tip is not null) ToolTip.SetTip(b, tip);
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>A small flat button with an icon (SVG path data in a 24x24 box) and an optional label.</summary>
    public Button Icon(string pathData, string tip, Action click, string? label = null)
    {
        var icon = new PathIcon { Data = StreamGeometry.Parse(pathData), Width = 15, Height = 15 };
        var b = new Button
        {
            Classes = { "flat" }, Padding = new Thickness(6, 5), VerticalAlignment = VerticalAlignment.Center,
            Content = label is null ? icon : new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { icon, new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center } } },
        };
        ToolTip.SetTip(b, tip);
        b.Click += (_, _) => click();
        return b;
    }

    public StackPanel Row(params Control[] children) => Row(8, children);

    public StackPanel Row(double spacing, params Control[] children)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing };
        foreach (var c in children) p.Children.Add(c);
        return p;
    }

    public StackPanel Column(double spacing, params Control[] children)
    {
        var p = new StackPanel { Spacing = spacing };
        foreach (var c in children) p.Children.Add(c);
        return p;
    }

    public Border Box(Control child, string token = "bgDeep") => new()
    {
        Background = Brush(token), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 7), Child = child,
    };

    /// <summary>A rounded label in a colour: a kind, a state.</summary>
    public Border Chip(string text, string token)
    {
        return new Border
        {
            Background = Brush(token, 0.16), BorderBrush = Brush(token, 0.5), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(7, 1), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = text, FontSize = 11, Foreground = Brush(token) },
        };
    }

    public ToggleSwitch Toggle(bool on, string tip, Action<bool> changed)
    {
        var t = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, IsChecked = on, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(t, tip);
        t.IsCheckedChanged += (_, _) => changed(t.IsChecked == true);
        return t;
    }

    /// <summary>A page's title bar: a heading, a line under it, and buttons on the right.</summary>
    public Control Header(string title, string subtitle, params Control[] buttons)
    {
        var right = Row(4, buttons);
        right.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(right, Avalonia.Controls.Dock.Right);
        return new DockPanel
        {
            Margin = new Thickness(20, 16, 20, 10),
            Children =
            {
                right,
                Column(2, Text(title, 20, bold: true), Text(subtitle, 12.5, "dim")),
            },
        };
    }

    /// <summary>A labelled form row: the label (and help) above the editor.</summary>
    public StackPanel Field(string label, Control editor, string? help = null)
    {
        var p = Column(4, Text(label, 12.5, bold: true), editor);
        if (!string.IsNullOrEmpty(help)) p.Children.Add(Text(help, 11.5, "dim"));
        return p;
    }

    public TextBox Box(string text, string placeholder = "", bool mono = false, bool multiline = false, double height = 0)
    {
        var b = new TextBox { Text = text, PlaceholderText = placeholder };
        if (mono) b.Classes.Add("mono");
        if (multiline) { b.AcceptsReturn = true; b.TextWrapping = TextWrapping.NoWrap; b.Height = height > 0 ? height : 90; }
        return b;
    }

    /// <summary>
    /// A form in a window of avamux's: the body, an error line and Cancel / Save. <paramref name="save"/> returns a problem
    /// to show (the window stays open) or null to close it. Returns true when it was saved.
    /// </summary>
    public Task<bool> FormAsync(string title, Control body, Func<Task<string?>> save, string saveText = "Save", double width = 560, double height = 560)
    {
        var done = new TaskCompletionSource<bool>();
        var error = Text("", 12.5, "error");
        error.IsVisible = false;
        IPluginWindow? window = null;
        var ok = Button(saveText, () => { }, accent: true);
        ok.IsDefault = true;
        ok.Click += async (_, _) =>
        {
            string? problem;
            try { problem = await save(); }
            catch (Exception ex) { problem = ex.GetBaseException().Message; }
            if (problem is null) { done.TrySetResult(true); window?.Close(); }
            else { error.Text = problem; error.IsVisible = true; }
        };
        var cancel = Button("Cancel", () => window?.Close());
        cancel.IsCancel = true;
        var buttons = Row(cancel, ok);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var footer = Column(10, error, buttons);
        footer.Margin = new Thickness(18, 10, 18, 16);
        DockPanel.SetDock(footer, Avalonia.Controls.Dock.Bottom);
        var content = new DockPanel
        {
            Children = { footer, new ScrollViewer { Content = new Border { Padding = new Thickness(18, 16, 18, 4), Child = body } } },
        };
        window = context.ShowWindow(title, content, width, height);
        window.Closed += () => done.TrySetResult(false);
        return done.Task;
    }

    /// <summary>Runs something that may fail and shows why it did, in a toast.</summary>
    public async Task TryAsync(string what, Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { context.Toast(what, ex.GetBaseException().Message); context.Log($"{what}: {ex.GetBaseException().Message}"); }
    }

    public void Try(string what, Action action)
    {
        try { action(); }
        catch (Exception ex) { context.Toast(what, ex.GetBaseException().Message); context.Log($"{what}: {ex.GetBaseException().Message}"); }
    }
}

/// <summary>Icons as SVG path data (Material Design Icons, 24x24).</summary>
internal static class PathIcons
{
    public const string Plus = "M19,13H13V19H11V13H5V11H11V5H13V11H19V13Z";
    public const string Refresh = "M17.65,6.35C16.2,4.9 14.21,4 12,4A8,8 0 0,0 4,12A8,8 0 0,0 12,20C15.73,20 18.84,17.45 19.73,14H17.65C16.83,16.33 14.61,18 12,18A6,6 0 0,1 6,12A6,6 0 0,1 12,6C13.66,6 15.14,6.69 16.22,7.78L13,11H20V4L17.65,6.35Z";
    public const string Pencil = "M20.71,7.04C21.1,6.65 21.1,6 20.71,5.63L18.37,3.29C18,2.9 17.35,2.9 16.96,3.29L15.12,5.12L18.87,8.87M3,17.25V21H6.75L17.81,9.93L14.06,6.18L3,17.25Z";
    public const string Delete = "M19,4H15.5L14.5,3H9.5L8.5,4H5V6H19M6,19A2,2 0 0,0 8,21H16A2,2 0 0,0 18,19V7H6V19Z";
    public const string Folder = "M19,20H4C2.89,20 2,19.1 2,18V6C2,4.89 2.89,4 4,4H10L12,6H19A2,2 0 0,1 21,8H21L4,8V18L6.14,10H23.21L20.93,18.5C20.7,19.37 19.92,20 19,20Z";
    public const string Play = "M8,5.14V19.14L19,12.14L8,5.14Z";
    public const string Stop = "M18,18H6V6H18V18Z";
    public const string ArrowUp = "M13,20H11V8L5.5,13.5L4.08,12.08L12,4.16L19.92,12.08L18.5,13.5L13,8V20Z";
    public const string ArrowDown = "M11,4H13V16L18.5,10.5L19.92,11.92L12,19.84L4.08,11.92L5.5,10.5L11,16V4Z";
    public const string Undo = "M12.5,8C9.85,8 7.45,9 5.6,10.6L2,7V16H11L7.38,12.38C8.77,11.22 10.54,10.5 12.5,10.5C16.04,10.5 19.05,12.81 20.1,16L22.47,15.22C21.08,11.03 17.15,8 12.5,8Z";
    public const string Copy = "M19,21H8V7H19M19,5H8A2,2 0 0,0 6,7V21A2,2 0 0,0 8,23H19A2,2 0 0,0 21,21V7A2,2 0 0,0 19,5M16,1H4A2,2 0 0,0 2,3V17H4V3H16V1Z";
    public const string Download = "M5,20H19V18H5M19,9H15V3H9V9H5L12,16L19,9Z";
    public const string Database = "M12,3C7.58,3 4,4.79 4,7C4,9.21 7.58,11 12,11C16.42,11 20,9.21 20,7C20,4.79 16.42,3 12,3M4,9V12C4,14.21 7.58,16 12,16C16.42,16 20,14.21 20,12V9C20,11.21 16.42,13 12,13C7.58,13 4,11.21 4,9M4,14V17C4,19.21 7.58,21 12,21C16.42,21 20,19.21 20,17V14C20,16.21 16.42,18 12,18C7.58,18 4,16.21 4,14Z";
    public const string Table = "M5,4H19A2,2 0 0,1 21,6V18A2,2 0 0,1 19,20H5A2,2 0 0,1 3,18V6A2,2 0 0,1 5,4M5,8V12H11V8H5M13,8V12H19V8H13M5,14V18H11V14H5M13,14V18H19V14H13Z";
    public const string Save = "M15,9H5V5H15M12,19A3,3 0 0,1 9,16A3,3 0 0,1 12,13A3,3 0 0,1 15,16A3,3 0 0,1 12,19M17,3H5C3.89,3 3,3.9 3,5V19A2,2 0 0,0 5,21H19A2,2 0 0,0 21,19V7L17,3Z";
    public const string Rocket = "M2.81,14.12L5.64,11.29L8.17,10.79C11.39,6.41 17.55,4.22 19.78,4.22C19.78,6.45 17.59,12.61 13.21,15.83L12.71,18.36L9.88,21.19L9.17,17.66C7.76,17.66 7.76,17.66 7.05,16.95C6.34,16.24 6.34,16.24 6.34,14.83L2.81,14.12M5.64,16.95L7.05,18.36L4.39,21.03H2.97V19.61L5.64,16.95M4.22,15.54L5.46,15.71L3,18.16V16.74L4.22,15.54M8.29,18.54L8.46,19.78L7.26,21H5.84L8.29,18.54M13,9.5A1.5,1.5 0 0,0 11.5,11A1.5,1.5 0 0,0 13,12.5A1.5,1.5 0 0,0 14.5,11A1.5,1.5 0 0,0 13,9.5Z";
    public const string Lan = "M10,2C8.89,2 8,2.89 8,4V7C8,8.11 8.89,9 10,9H11V11H2V13H6V15H5C3.89,15 3,15.89 3,17V20C3,21.11 3.89,22 5,22H9C10.11,22 11,21.11 11,20V17C11,15.89 10.11,15 9,15H8V13H16V15H15C13.89,15 13,15.89 13,17V20C13,21.11 13.89,22 15,22H19C20.11,22 21,21.11 21,20V17C21,15.89 20.11,15 19,15H18V13H22V11H13V9H14C15.11,9 16,8.11 16,7V4C16,2.89 15.11,2 14,2H10M10,4H14V7H10V4M5,17H9V20H5V17M15,17H19V20H15V17Z";
    public const string Info = "M11,9H13V7H11M12,20C7.59,20 4,16.41 4,12C4,7.59 7.59,4 12,4C16.41,4 20,7.59 20,12C20,16.41 16.41,20 12,20M12,2A10,10 0 0,0 2,12A10,10 0 0,0 12,22A10,10 0 0,0 22,12A10,10 0 0,0 12,2M11,17H13V11H11V17Z";
    public const string Web = "M16.36,14C16.44,13.34 16.5,12.68 16.5,12C16.5,11.32 16.44,10.66 16.36,10H19.74C19.9,10.64 20,11.31 20,12C20,12.69 19.9,13.36 19.74,14M14.59,19.56C15.19,18.45 15.65,17.25 15.97,16H18.92C17.96,17.65 16.43,18.93 14.59,19.56M14.34,14H9.66C9.56,13.34 9.5,12.68 9.5,12C9.5,11.32 9.56,10.65 9.66,10H14.34C14.43,10.65 14.5,11.32 14.5,12C14.5,12.68 14.43,13.34 14.34,14M12,19.96C11.17,18.76 10.5,17.43 10.09,16H13.91C13.5,17.43 12.83,18.76 12,19.96M8,8H5.08C6.03,6.34 7.57,5.06 9.4,4.44C8.8,5.55 8.35,6.75 8,8M5.08,16H8C8.35,17.25 8.8,18.45 9.4,19.56C7.57,18.93 6.03,17.65 5.08,16M4.26,14C4.1,13.36 4,12.69 4,12C4,11.31 4.1,10.64 4.26,10H7.64C7.56,10.66 7.5,11.32 7.5,12C7.5,12.68 7.56,13.34 7.64,14M12,4.03C12.83,5.23 13.5,6.57 13.91,8H10.09C10.5,6.57 11.17,5.23 12,4.03M18.92,8H15.97C15.65,6.75 15.19,5.55 14.59,4.44C16.43,5.07 17.96,6.34 18.92,8M12,2C6.47,2 2,6.5 2,12A10,10 0 0,0 12,22A10,10 0 0,0 22,12A10,10 0 0,0 12,2Z";
    public const string Close = "M19,6.41L17.59,5L12,10.59L6.41,5L5,6.41L10.59,12L5,17.59L6.41,19L12,13.41L17.59,19L19,17.59L13.41,12L19,6.41Z";
    public const string Dots = "M12,16A2,2 0 0,1 14,18A2,2 0 0,1 12,20A2,2 0 0,1 10,18A2,2 0 0,1 12,16M12,10A2,2 0 0,1 14,12A2,2 0 0,1 12,14A2,2 0 0,1 10,12A2,2 0 0,1 12,10M12,4A2,2 0 0,1 14,6A2,2 0 0,1 12,8A2,2 0 0,1 10,6A2,2 0 0,1 12,4Z";
    public const string Sparkles = "M19,1L17.74,3.75L15,5L17.74,6.26L19,9L20.25,6.26L23,5L20.25,3.75M9,4L6.5,9.5L1,12L6.5,14.5L9,20L11.5,14.5L17,12L11.5,9.5M19,15L17.74,17.75L15,19L17.74,20.25L19,23L20.25,20.25L23,19L20.25,17.75";
    public const string Shield = "M12,1L3,5V11C3,16.55 6.84,21.74 12,23C17.16,21.74 21,16.55 21,11V5L12,1Z";
    public const string Swap = "M21,9L17,5V8H10V10H17V13M7,11L3,15L7,19V16H14V14H7V11Z";
    public const string Dock = "M3,3H21V21H3V3M5,5V15H19V5H5M5,17V19H8V17H5M10,17V19H14V17H10M16,17V19H19V17H16Z";
}
