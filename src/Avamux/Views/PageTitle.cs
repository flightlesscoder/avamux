using Avalonia;
using Avalonia.Controls;

namespace Avamux.Views;

/// <summary>
/// What a page is showing right now (the wiki page open, the repository, the weeks in view, the terminal's title),
/// for the title of the window it is in: "avamux — Wiki — Notes/Plan.md". A page sets it; the window follows.
/// </summary>
public sealed class PageTitle
{
    public static readonly AttachedProperty<string?> DetailProperty = AvaloniaProperty.RegisterAttached<PageTitle, Control, string?>("Detail");

    private PageTitle() { }

    public static string? GetDetail(Control page) => page.GetValue(DetailProperty);

    public static void SetDetail(Control page, string? detail) =>
        page.SetValue(DetailProperty, string.IsNullOrWhiteSpace(detail) ? null : detail.ReplaceLineEndings(" ").Trim());

    /// <summary>The page's detail is whatever <paramref name="label"/> says (a heading the page keeps up to date).</summary>
    public static void Follow(Control page, TextBlock label)
    {
        SetDetail(page, label.Text);
        label.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) SetDetail(page, label.Text); };
    }

    /// <summary>A window title: "avamux", then the page's name (if any), then the detail (if any).</summary>
    public static string Compose(string? detail, string? page) =>
        string.Join(" — ", new[] { "avamux", page, detail }.Where(s => !string.IsNullOrWhiteSpace(s)));
}
