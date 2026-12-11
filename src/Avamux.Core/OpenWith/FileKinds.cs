using Avamux.Core.Wiki;

namespace Avamux.Core.OpenWith;

/// <summary>One way avamux can open a kind of file: its id (what settings and <c>avamux open --as</c> name) and how it is shown.</summary>
public sealed record OpenAction(string Id, string Title, string Help);

/// <summary>
/// A kind of file the system's "Open with" can offer avamux for: the extensions it covers (to tell what a file
/// is), the MIME types a Linux desktop file lists, the Uniform Type Identifiers and extensions a Mac app's
/// Info.plist declares, and the ways avamux can open it (the first is the default).
/// </summary>
public sealed record FileKind(
    string Id, string Name, string Help, string[] Extensions, string[] MimeTypes, string[] MacTypes, string[] MacExtensions,
    OpenAction[] Actions, string MacRole = "Viewer")
{
    /// <summary>The setting that says which action opens it: openWith.&lt;id&gt;.</summary>
    public string SettingKey => "openWith." + Id;

    /// <summary>The name as it reads inside a sentence: "folders", "calendar files", but "C#", "SQL", "HTML pages".</summary>
    public string InText => Name.Length > 1 && char.IsLower(Name[1]) ? char.ToLowerInvariant(Name[0]) + Name[1..] : Name;
}

public static class FileKinds
{
    /// <summary>The action that asks which of the others to use, each time.</summary>
    public const string Choose = "choose";
    public static readonly OpenAction ChooseAction = new(Choose, "Ask each time", "Ask which way to open it, with a box to remember the answer.");

    private static OpenAction Editor(string help = "avamux's editor, with a preview beside it where the file has one.") => new("editor", "Editor", help);

    public static readonly IReadOnlyList<FileKind> All =
    [
        new("folders", "Folders", "Folders, from the file manager.", [], ["inode/directory"], ["public.folder"], [],
        [
            new("terminal", "Terminal tab", "A new terminal tab, started in the folder."),
            new("repository", "Repositories", "The folder's git repository on the Repositories page (added to it if it is not there yet). A folder that is not in a repository gets a terminal tab."),
            new("diskmap", "Disk usage map", "A map of what takes up the space in the folder."),
        ]),
        new("markdown", "Markdown", ".md and .markdown files.", [".md", ".markdown", ".mdown", ".mkd"], ["text/markdown", "text/x-markdown"],
            ["net.daringfireball.markdown"], ["md", "markdown"], [Editor("avamux's markdown editor, with the preview beside it.")], "Editor"),
        new("text", "Text and code", "Plain text, logs, CSV, JSON, YAML, XML, shell scripts and source code (the kinds below have more choices).",
            [], [
                "text/plain", "text/x-log", "text/csv", "text/tab-separated-values", "application/json", "application/x-yaml", "application/yaml", "application/xml", "text/xml",
                "application/toml", "application/x-shellscript", "text/x-python", "text/x-python3", "text/x-csrc", "text/x-chdr", "text/x-c++src", "text/x-c++hdr",
                "text/x-java", "text/rust", "text/x-go", "text/x-lua", "application/x-ruby", "application/x-php", "text/x-makefile", "text/x-cmake",
            ],
            ["public.plain-text", "public.source-code", "public.json", "public.xml", "public.yaml", "public.shell-script", "public.comma-separated-values-text", "public.log"], [],
            [Editor("avamux's editor (CSV and TSV files get a table preview).")], "Editor"),
        new("csharp", "C#", ".cs and .csx files.", [".cs", ".csx"], ["text/x-csharp"], [], ["cs", "csx"],
        [
            Editor(),
            new("interactive", "C# Interactive", "C# Interactive, with the code in its input, ready to run (it does not run until you press Enter)."),
        ], "Editor"),
        new("sql", "SQL", ".sql files.", [".sql"], ["application/sql", "text/x-sql"], [], ["sql"], [Editor()], "Editor"),
        new("html", "HTML pages", ".html and .htm files.", [".html", ".htm", ".xhtml"], ["text/html", "application/xhtml+xml"], ["public.html"], [],
        [
            Editor("avamux's editor, with the page beside it."),
            new("dashboard", "Copy to the Dashboard", "Copy it into the Dashboard's folder (asking first if that replaces a file of the same name), then show the Dashboard."),
        ], "Editor"),
        new("styles", "CSS and JavaScript", ".css, .js and .mjs files.", [".css", ".js", ".mjs"], ["text/css", "text/javascript", "application/javascript", "application/x-javascript"],
            [], ["css", "js", "mjs"],
        [
            Editor(),
            new("dashboard", "Copy to the Dashboard", "Copy it into the Dashboard's folder (asking first if that replaces a file of the same name). Its pages use it where they link to it."),
            new("dashboard-source", "Load on every Dashboard page", "Copy it into the Dashboard's folder and add it as a source, so every Dashboard page loads it."),
        ], "Editor"),
        new("pictures", "Pictures", "PNG, JPEG, GIF, WebP, SVG, BMP, AVIF and icons.", [".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg", ".bmp", ".avif", ".ico", ".apng"],
            ["image/png", "image/jpeg", "image/gif", "image/webp", "image/svg+xml", "image/bmp", "image/avif", "image/x-icon", "image/vnd.microsoft.icon", "image/apng"],
            ["public.image"], [],
        [
            new("viewer", "Picture viewer", "avamux's viewer: zoom, pan, and the file's details."),
            new("imageeditor", "Image editor", "The image editor: crop, resize, and AI edits."),
        ]),
        new("pdf", "PDF documents", ".pdf files.", [".pdf"], ["application/pdf"], ["com.adobe.pdf"], [],
            [new("viewer", "Viewer", "avamux's viewer, as the wiki shows PDFs.")]),
        new("calendar", "Calendar files", ".ics files (iCalendar): invitations and exported calendars.", [".ics", ".ical", ".ifb"], ["text/calendar"],
            ["com.apple.ical.ics"], ["ics"],
        [
            new("import", "Import into Events", "Show the events it holds and add the ones you pick to the Events page."),
            Editor("Show it as text in avamux's editor."),
        ]),
        new("patches", "Patches", ".patch and .diff files, like the ones GitHub gives for a pull request or commit.", [".patch", ".diff"], ["text/x-patch", "text/x-diff"],
            [], ["patch", "diff"],
        [
            Editor("Show it, coloured, in avamux's editor."),
            new("apply", "Apply to a repository", "Pick one of your repositories and apply it there: as commits when it is a series of mailed commits (git am), otherwise as changes to commit yourself (git apply)."),
        ], "Editor"),
    ];

    /// <summary>
    /// The ways a kind can be opened: avamux's own, then those switched-on plugins add, then "Ask each time" when
    /// there is more than one to pick from.
    /// </summary>
    public static IReadOnlyList<OpenAction> ActionsFor(FileKind kind, IEnumerable<Avamux.Plugins.PluginFileHandler> handlers)
    {
        var list = kind.Actions.Concat(handlers.Where(h => h.Kind == kind.Id).Select(h => new OpenAction(h.Id, h.Title, h.Help))).ToList();
        if (list.Count > 1) list.Add(ChooseAction);
        return list;
    }

    /// <summary>The action a kind is opened with: <paramref name="wanted"/> (an --as, else the setting) if it is one of its ways now, else the first.</summary>
    public static OpenAction Pick(FileKind kind, IReadOnlyList<OpenAction> actions, string? wanted) =>
        actions.FirstOrDefault(a => string.Equals(a.Id, wanted?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? actions[0];

    public static FileKind? Find(string id) => All.FirstOrDefault(k => string.Equals(k.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// What kind a file or folder is, by its name (and, for a name nothing claims, a look inside for text). Null for
    /// anything else: audio, video, archives and other files the wiki's preview shows but "Open with" does not offer.
    /// </summary>
    public static FileKind? Of(string path)
    {
        if (Directory.Exists(path)) return Find("folders");
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext.Length > 0 && All.FirstOrDefault(k => k.Extensions.Contains(ext)) is { } byName) return byName;
        return WikiService.KindOf(path) switch
        {
            WikiKind.Markdown => Find("markdown"),
            WikiKind.Image => Find("pictures"),
            WikiKind.Pdf => Find("pdf"),
            WikiKind.Text => Find("text"),
            WikiKind.Other when LooksLikeText(path) => Find("text"),
            _ => null,
        };
    }

    /// <summary>Whether a file's first block has no NUL byte, as the wiki judges text.</summary>
    private static bool LooksLikeText(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            var buf = new byte[4096];
            var n = f.Read(buf, 0, buf.Length);
            return Array.IndexOf(buf, (byte)0, 0, n) < 0;
        }
        catch { return false; }
    }
}
