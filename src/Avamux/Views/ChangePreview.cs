using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Avamux.Views;

/// <summary>
/// What the Repositories page shows in place of a diff for files a diff says little about: a picture, before and after
/// side by side; a markdown file, rendered.
/// </summary>
internal static class ChangePreview
{
    private static readonly HashSet<string> PictureExtensions = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".ico" };
    private static readonly HashSet<string> MarkdownExtensions = new(StringComparer.OrdinalIgnoreCase) { ".md", ".markdown", ".mdown", ".mkd" };

    public static bool IsPicture(string path) => PictureExtensions.Contains(Path.GetExtension(path.TrimEnd('/')));
    public static bool IsMarkdown(string path) => MarkdownExtensions.Contains(Path.GetExtension(path.TrimEnd('/')));

    /// <summary>One version of a picture: its bytes (null when the file is not there in that version), and the picture made from them.</summary>
    public sealed record Side(string Label, byte[]? Bytes, Bitmap? Bitmap)
    {
        public static Side Load(string label, byte[]? bytes)
        {
            if (bytes is null) return new Side(label, null, null);
            try { return new Side(label, bytes, new Bitmap(new MemoryStream(bytes))); }
            catch (Exception) { return new Side(label, bytes, null); } // not a picture Avalonia can read
        }

        public string Facts => Bitmap is { } b ? $"{b.PixelSize.Width} × {b.PixelSize.Height} · {Ui.Size(Bytes!.Length)}" : Ui.Size(Bytes?.Length ?? 0);
    }

    /// <summary>
    /// The versions of a picture side by side (a side that is null is left out), over a line saying what changed.
    /// A click on one zooms in on it.
    /// </summary>
    public static Control Pictures(Side? before, Side? after, Action<Side> zoom)
    {
        // A version that is not there (added, deleted) is left out; the line above the pictures says so.
        var sides = new[] { before, after }.Where(s => s?.Bytes is not null).Select(s => s!).ToList();
        var summary = (before, after) switch
        {
            ({ Bytes: null }, { Bytes: not null }) => "Added",
            ({ Bytes: not null }, { Bytes: null }) => "Deleted",
            ({ Bytes: { } a }, { Bytes: { } b }) when a.AsSpan().SequenceEqual(b) => "The same bytes in both",
            ({ Bitmap: { } a }, { Bitmap: { } b }) => a.PixelSize == b.PixelSize
                ? $"{a.PixelSize.Width} × {a.PixelSize.Height}, {Ui.Size(before.Bytes!.Length)} → {Ui.Size(after.Bytes!.Length)}"
                : $"{a.PixelSize.Width} × {a.PixelSize.Height} → {b.PixelSize.Width} × {b.PixelSize.Height}, {Ui.Size(before.Bytes!.Length)} → {Ui.Size(after.Bytes!.Length)}",
            _ => null,
        };
        var grid = new Grid { ColumnSpacing = 16 };
        for (var i = 0; i < sides.Count; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            grid.Children.Add(Picture(sides[i], zoom).At(0, i));
        }
        var panel = new StackPanel { Spacing = 12, Margin = new Thickness(16) };
        if (summary is not null) panel.Children.Add(Ui.Text(summary, "dim"));
        if (sides.Count > 0) panel.Children.Add(grid);
        else if (summary is null) panel.Children.Add(Ui.Text("This picture is not there in either version.", "dim"));
        return new ScrollViewer { Content = panel, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    }

    private static Control Picture(Side side, Action<Side> zoom)
    {
        Control body;
        if (side.Bitmap is { } bitmap)
        {
            var image = new Image { Source = bitmap, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, MaxHeight = 560 };
            var frame = new Border
            {
                Background = Checks, BorderBrush = Ui.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(8),
                HorizontalAlignment = HorizontalAlignment.Left, Cursor = new Cursor(StandardCursorType.Hand), Child = image, Tag = "picture",
            };
            ToolTip.SetTip(frame, "Click to zoom");
            frame.PointerReleased += (_, e) =>
            {
                if (e.InitialPressMouseButton != MouseButton.Left) return;
                e.Handled = true;
                zoom(side);
            };
            body = frame;
        }
        else
        {
            body = new Border
            {
                BorderBrush = Ui.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(16, 28),
                Child = Ui.Text("This picture cannot be shown here.", "dim"),
            };
        }
        return new StackPanel
        {
            Spacing = 6,
            Children =
            {
                Ui.Row(8, Ui.Text(side.Label, "h3"), Ui.Text(side.Facts, "dim", 12)),
                body,
            },
        };
    }

    /// <summary>A checkerboard behind pictures, so that see-through parts show as such.</summary>
    private static readonly IBrush Checks = new VisualBrush
    {
        TileMode = TileMode.Tile, SourceRect = new RelativeRect(0, 0, 16, 16, RelativeUnit.Absolute), DestinationRect = new RelativeRect(0, 0, 16, 16, RelativeUnit.Absolute),
        Visual = new Canvas
        {
            Width = 16, Height = 16, Background = new SolidColorBrush(Color.FromRgb(40, 42, 50)),
            Children =
            {
                new Border { Width = 8, Height = 8, Background = new SolidColorBrush(Color.FromRgb(52, 55, 64)) },
                Ui.Apply(new Border { Width = 8, Height = 8, Background = new SolidColorBrush(Color.FromRgb(52, 55, 64)) }, b => { Canvas.SetLeft(b, 8); Canvas.SetTop(b, 8); }),
            },
        },
    };

    /// <summary>A markdown file rendered, with its pictures from the working tree when they are there.</summary>
    public static Control Markdown(string text, string? folder)
    {
        var options = new MarkdownOptions
        {
            Selectable = true,
            Picture = (alt, src) =>
            {
                if (folder is null || src.Contains("://", StringComparison.Ordinal) || src.StartsWith("data:", StringComparison.Ordinal)) return null;
                try
                {
                    var file = Path.GetFullPath(Path.Combine(folder, Uri.UnescapeDataString(src.Split('#', '?')[0])));
                    if (!IsPicture(file) || !File.Exists(file) || new FileInfo(file).Length > 16 * 1024 * 1024) return null;
                    var image = new Image { Source = new Bitmap(file), Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, MaxHeight = 420, HorizontalAlignment = HorizontalAlignment.Left };
                    ToolTip.SetTip(image, alt.Length > 0 ? alt : src);
                    return image;
                }
                catch (Exception) { return null; }
            },
        };
        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new Border { Padding = new Thickness(24, 18), MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Left, Child = MarkdownView.Build(text, 14, options) },
        };
    }
}
