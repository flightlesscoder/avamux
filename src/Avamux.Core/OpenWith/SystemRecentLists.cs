using System.Xml.Linq;

namespace Avamux.Core.OpenWith;

/// <summary>A system's list of recently used files that avamux can add to (and take its own entries off).</summary>
public interface ISystemRecentList
{
    /// <summary>What the list is called, in a sentence: "the system's recent files".</summary>
    string Name { get; }
    void Add(string fullPath, string mimeType, bool folder);
    /// <summary>Takes off what avamux added, and nothing else. Gives how many entries changed.</summary>
    int RemoveOurs();
}

public static class SystemRecentLists
{
    /// <summary>
    /// The list for this system: on Linux the desktop's shared recently-used.xbel (GTK and GNOME read it, and so do
    /// KDE's file dialogs and Dolphin's Recent Files). The Mac's is set by the app (it has to run on the main thread).
    /// </summary>
    public static ISystemRecentList? ForThisSystem()
    {
        if (!OperatingSystem.IsLinux()) return null;
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x
            ? x : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        var program = Environment.ProcessPath ?? "avamux";
        return new XbelRecentList(Path.Combine(data, "recently-used.xbel"), "avamux", $"{program} --open %u");
    }
}

/// <summary>
/// The freedesktop.org recently-used.xbel file (the Desktop Bookmark spec): a bookmark per file, each with the apps
/// that opened it. avamux adds itself to a file's bookmark (making one if there is none) and, to take back, removes
/// itself from each bookmark, and a bookmark only when no other app is left on it. Other apps' entries are never
/// touched. The file is read again just before each change and replaced in one step, as GTK does.
/// </summary>
public sealed class XbelRecentList(string file, string app, string exec, int keep = 1000) : ISystemRecentList
{
    private static readonly XNamespace Bm = "http://www.freedesktop.org/standards/desktop-bookmarks";
    private static readonly XNamespace Mime = "http://www.freedesktop.org/standards/shared-mime-info";
    private static readonly object Gate = new();

    public string Name => "the system's recent files";
    public string File => file;

    public void Add(string fullPath, string mimeType, bool folder)
    {
        lock (Gate)
        {
            var doc = Load() ?? throw new InvalidOperationException($"{file} could not be read as a bookmark file, so avamux left it alone.");
            var root = doc.Root!;
            var href = new Uri(fullPath).AbsoluteUri;
            var now = Stamp(DateTime.UtcNow);
            var mark = root.Elements("bookmark").FirstOrDefault(b => (string?)b.Attribute("href") == href);
            if (mark is null)
            {
                mark = new XElement("bookmark", new XAttribute("href", href), new XAttribute("added", now), new XAttribute("modified", now), new XAttribute("visited", now));
                root.Add(mark);
            }
            mark.SetAttributeValue("modified", now);
            mark.SetAttributeValue("visited", now);
            var meta = Metadata(mark);
            if (meta.Element(Mime + "mime-type") is null) meta.AddFirst(new XElement(Mime + "mime-type", new XAttribute("type", mimeType)));
            var apps = meta.Element(Bm + "applications") ?? Added(meta, new XElement(Bm + "applications"));
            var mine = apps.Elements(Bm + "application").FirstOrDefault(a => (string?)a.Attribute("name") == app);
            if (mine is null)
            {
                mine = new XElement(Bm + "application", new XAttribute("name", app), new XAttribute("exec", Quote(exec)), new XAttribute("count", 0));
                apps.Add(mine);
            }
            mine.SetAttributeValue("modified", now);
            mine.SetAttributeValue("count", (int?)mine.Attribute("count") is { } c ? c + 1 : 1);
            // A file that grows without end slows every app that reads it: the oldest bookmarks go first.
            var marks = root.Elements("bookmark").ToList();
            if (marks.Count > keep)
                foreach (var old in marks.OrderBy(b => (string?)b.Attribute("visited") ?? (string?)b.Attribute("modified") ?? "").Take(marks.Count - keep).Where(b => b != mark))
                    old.Remove();
            Save(doc);
        }
    }

    public int RemoveOurs()
    {
        lock (Gate)
        {
            if (!System.IO.File.Exists(file)) return 0;
            var doc = Load() ?? throw new InvalidOperationException($"{file} could not be read as a bookmark file, so avamux left it alone.");
            var changed = 0;
            foreach (var mark in doc.Root!.Elements("bookmark").ToList())
            {
                var apps = mark.Element("info")?.Elements("metadata").Select(m => m.Element(Bm + "applications")).FirstOrDefault(a => a is not null);
                var mine = apps?.Elements(Bm + "application").Where(a => (string?)a.Attribute("name") == app).ToList();
                if (apps is null || mine is not { Count: > 0 }) continue;
                foreach (var a in mine) a.Remove();
                if (!apps.Elements(Bm + "application").Any()) mark.Remove();
                changed++;
            }
            if (changed > 0) Save(doc);
            return changed;
        }
    }

    /// <summary>The file, or a new empty one when there is none; null when it is there but is not a bookmark file.</summary>
    private XDocument? Load()
    {
        if (!System.IO.File.Exists(file))
            return new XDocument(new XDeclaration("1.0", "UTF-8", null),
                new XElement("xbel", new XAttribute("version", "1.0"), new XAttribute(XNamespace.Xmlns + "bookmark", Bm), new XAttribute(XNamespace.Xmlns + "mime", Mime)));
        try
        {
            var doc = XDocument.Load(file, LoadOptions.PreserveWhitespace);
            if (doc.Root?.Name != "xbel") return null;
            // Older files may not declare the namespaces the entries avamux adds use.
            if (doc.Root.Attribute(XNamespace.Xmlns + "bookmark") is null) doc.Root.SetAttributeValue(XNamespace.Xmlns + "bookmark", Bm.NamespaceName);
            if (doc.Root.Attribute(XNamespace.Xmlns + "mime") is null) doc.Root.SetAttributeValue(XNamespace.Xmlns + "mime", Mime.NamespaceName);
            return doc;
        }
        catch (System.Xml.XmlException) { return null; }
    }

    private void Save(XDocument doc)
    {
        var dir = Path.GetDirectoryName(file)!;
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, $".recently-used.xbel.avamux-{Environment.ProcessId}");
        using (var w = System.Xml.XmlWriter.Create(temp, new System.Xml.XmlWriterSettings { Indent = !System.IO.File.Exists(file), Encoding = new System.Text.UTF8Encoding(false) }))
            doc.Save(w);
        // The list says what the user has been doing: only they may read it, as GTK makes it.
        if (!OperatingSystem.IsWindows())
            System.IO.File.SetUnixFileMode(temp, System.IO.File.Exists(file) ? System.IO.File.GetUnixFileMode(file) : UnixFileMode.UserRead | UnixFileMode.UserWrite);
        System.IO.File.Move(temp, file, overwrite: true);
    }

    private static XElement Metadata(XElement mark)
    {
        var info = mark.Element("info") ?? Added(mark, new XElement("info"));
        return info.Elements("metadata").FirstOrDefault(m => (string?)m.Attribute("owner") == "http://freedesktop.org")
               ?? Added(info, new XElement("metadata", new XAttribute("owner", "http://freedesktop.org")));
    }

    private static XElement Added(XElement parent, XElement child) { parent.Add(child); return child; }

    /// <summary>The time format GLib writes: UTC, with microseconds.</summary>
    private static string Stamp(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>GLib keeps the command line shell-quoted in the file ('prog --open %u').</summary>
    private static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";
}
