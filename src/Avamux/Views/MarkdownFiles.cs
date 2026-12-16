using Avalonia.Controls;
using Avamux.Core;
using Avamux.Core.Wiki;

namespace Avamux.Views;

/// <summary>
/// Opening a file from a link: a markdown or HTML file can go to avamux's own editor and preview (the wiki's, in a
/// window of its own for a file outside the wiki) or to the system's default app, as Settings → Wiki → "Open
/// markdown links in" and "Open HTML links in" say; "ask" asks, with a box to remember the answer. Anything else
/// goes to the default app.
/// </summary>
public static class MarkdownFiles
{
    /// <summary>A local file path from a link: a path, a ~/ path or a file: URL. Null for anything else.</summary>
    public static string? LocalPath(string link)
    {
        var t = link.Trim();
        if (t.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(t, UriKind.Absolute, out var u) && u.IsFile ? u.LocalPath : null;
        if (t.StartsWith("~/", StringComparison.Ordinal)) return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), t[2..]);
        if (Path.IsPathRooted(t) && !t.StartsWith("//", StringComparison.Ordinal)) return Uri.UnescapeDataString(t);
        return null;
    }

    /// <summary>Whether avamux can open this file itself: a markdown or HTML file.</summary>
    public static bool Handles(string path) => WikiService.IsMarkdown(path) || WikiService.IsHtml(path);

    /// <summary>Opens a file that a link pointed at: a markdown or HTML one as its setting says, anything else in its default app.</summary>
    public static async Task OpenAsync(Control from, string fullPath)
    {
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath)) { Ui.Toast(from, "File not found", fullPath); return; }
        if (!File.Exists(fullPath) || !Handles(fullPath)) { Shell.Open(fullPath); return; }
        var html = WikiService.IsHtml(fullPath);
        var wiki = App.Services.Config.Settings.Wiki;
        var choice = (html ? wiki.OpenHtmlLinks : wiki.OpenMarkdownLinks).Trim().ToLowerInvariant();
        if (choice is not ("avamux" or "app"))
        {
            var remember = new CheckBox { Content = $"Always do this for {(html ? "HTML" : "markdown")} files (Settings → Wiki can change it)" };
            var picked = await Ui.ChoiceAsync(Ui.Owner(from), html ? "Open an HTML file" : "Open a markdown file",
                html
                    ? $"Open {Path.GetFileName(fullPath)} in avamux (its source beside the page it makes), or in the system's default app?\n{fullPath}"
                    : $"Open {Path.GetFileName(fullPath)} in avamux's markdown editor and preview, or in the system's default app?\n{fullPath}",
                remember, ("Cancel", false), ("Default App", false), ("avamux", true));
            if (picked is not (1 or 2)) return;
            choice = picked == 2 ? "avamux" : "app";
            if (remember.IsChecked == true)
                Ui.Try(from, () => App.Services.Config.Set(html ? "wiki.openHtmlLinks" : "wiki.openMarkdownLinks", System.Text.Json.Nodes.JsonValue.Create(choice)), "Could not save the choice");
        }
        if (choice == "app") Shell.Open(fullPath);
        else if (!OpenInAvamux(fullPath, from)) App.Services.Recent.Note(fullPath, Core.OpenWith.FileKinds.Of(fullPath)?.Id, "editor");
    }

    /// <summary>
    /// A markdown or HTML file in avamux: a page of the wiki opens on the Wiki page; a file elsewhere in a window of its own,
    /// with the same editor and preview (saving writes the file where it is).
    /// </summary>
    /// <returns>True when it opened on the Wiki page as one of the wiki's own pages.</returns>
    public static bool OpenInAvamux(string fullPath, Control? near = null)
    {
        var wiki = App.Services.Wiki;
        var path = wiki.External(fullPath);
        if (!WikiService.IsExternal(path) && Ui.Main is { } main)
        {
            main.Navigate("wiki");
            main.Page<WikiPage>("wiki")?.Open(path);
            main.Activate();
            return true;
        }
        WikiWindow.Show(path, near);
        return false;
    }
}
