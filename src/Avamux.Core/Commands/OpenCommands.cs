using System.Text.Json.Nodes;
using Avamux.Core.OpenWith;

namespace Avamux.Core.Commands;

public sealed partial class CommandRegistry
{
    private void AddOpenCommands(AppServices s)
    {
        Add("open", "Open files or folders in avamux, the way Settings → Open with avamux says for each kind (this is what the system's Open with runs).",
            [Rest("paths", "Files or folders.", true), O("as", "How to open them: one of the kind's ways (see `avamux openwith kinds`), or choose to ask.")], a =>
        {
            var paths = a.List("paths").Where(p => p.Length > 0).Select(Path.GetFullPath).ToList();
            foreach (var p in paths)
                if (!File.Exists(p) && !Directory.Exists(p)) throw new FileNotFoundException($"There is no file or folder '{p}'.");
            var handlers = s.Plugins.FileHandlers().Select(h => h.Handler).ToList();
            var plan = new JsonArray();
            foreach (var p in paths)
            {
                var kind = FileKinds.Of(p);
                var action = kind is null ? null : FileKinds.Pick(kind, FileKinds.ActionsFor(kind, handlers), a.Str("as") ?? s.Config.Settings.OpenWith.For(kind.Id));
                // A file no kind covers: the wiki's preview for audio, video and archives; else a window saying what it is.
                var other = Wiki.WikiService.KindOf(p) is Wiki.WikiKind.Audio or Wiki.WikiKind.Video or Wiki.WikiKind.Archive ? "preview" : "none";
                plan.Add(new JsonObject { ["path"] = p, ["kind"] = kind?.Id ?? "other", ["as"] = action?.Id ?? other });
            }
            s.Host.OpenFiles(paths, a.Str("as"));
            s.Host.Activate();
            return plan;
        });

        Add("edit", "Edit a text file in an editor window: avim or the built-in editor, as Settings → Editors says for files. A wiki page opens in the wiki unless --wait is given. " +
                    "With --wait it returns once the window closes, for EDITOR and GIT_EDITOR (terminal.editorEnvironment sets them): it fails (exit 1) when editing was cancelled (Neovim's :cq) or the window closed with changes not saved.",
            [P("file", "The file (created when it is saved, if it is not there yet).", true), F("wait", "Return only once the window closes."), O("line", "The line to start on.")], async a =>
        {
            var path = Path.GetFullPath(a.Require("file"));
            if (Directory.Exists(path)) throw new ArgumentException($"{path} is a folder: `avamux open` opens folders.");
            if (!Directory.Exists(Path.GetDirectoryName(path))) throw new FileNotFoundException($"There is no folder {Path.GetDirectoryName(path)}.");
            var wait = a.Flag("wait");
            var root = Path.GetFullPath(s.Wiki.Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!wait && path.StartsWith(root, StringComparison.Ordinal) && File.Exists(path) && Wiki.WikiService.KindOf(path) == Wiki.WikiKind.Markdown)
            {
                var page = path[root.Length..].Replace(Path.DirectorySeparatorChar, '/');
                s.Host.OpenWikiPage(page);
                s.Host.Activate();
                return $"Opened {page} in the wiki.";
            }
            var outcome = await s.Host.EditFileAsync(path, a.Int("line") ?? 0, wait);
            return outcome switch
            {
                EditOutcome.Open => $"Editing {path}.",
                EditOutcome.Done => null,
                EditOutcome.Cancelled => throw new InvalidOperationException("Editing was cancelled (:cq)."),
                _ => throw new InvalidOperationException("The editor was closed without saving the changes."),
            };
        });
        Add("openwith status", "Whether avamux is in the system's Open with lists, for which kinds of file, and what adding or removing means on this system.", [], _ =>
        {
            var st = s.OpenWith.Status();
            return new JsonObject
            {
                ["supported"] = st.Supported, ["canRemove"] = st.CanRemove,
                ["kinds"] = new JsonArray(st.Kinds.Select(k => (JsonNode)k).ToArray()),
                ["missing"] = new JsonArray(st.Missing.Select(k => (JsonNode)k).ToArray()),
                ["target"] = st.Target, ["program"] = st.Program, ["about"] = st.About,
            };
        });
        Add("openwith kinds", "The kinds of file avamux can be offered for, the ways each can be opened, and the one chosen (openWith.<kind>).", [], _ =>
        {
            var handlers = s.Plugins.FileHandlers().Select(h => h.Handler).ToList();
            var listed = s.OpenWith.Status().Kinds;
            return new JsonArray(FileKinds.All.Select(k =>
            {
                var actions = FileKinds.ActionsFor(k, handlers);
                return (JsonNode)new JsonObject
                {
                    ["id"] = k.Id, ["name"] = k.Name, ["help"] = k.Help, ["listed"] = listed.Contains(k.Id),
                    ["extensions"] = new JsonArray(k.Extensions.Select(e => (JsonNode)e).ToArray()),
                    ["mimeTypes"] = new JsonArray(k.MimeTypes.Select(e => (JsonNode)e).ToArray()),
                    ["opensWith"] = FileKinds.Pick(k, actions, s.Config.Settings.OpenWith.For(k.Id)).Id,
                    ["ways"] = new JsonArray(actions.Select(x => (JsonNode)new JsonObject { ["id"] = x.Id, ["title"] = x.Title, ["help"] = x.Help }).ToArray()),
                };
            }).ToArray());
        });
        Add("openwith add", "Add avamux to the system's Open with for these kinds of file (on top of those it is listed for already).",
            [Rest("kinds", "Kinds (see `avamux openwith kinds`), or all.", true)], async a =>
        {
            var wanted = Kinds(a.List("kinds"));
            return J(await s.OpenWith.ApplyAsync(s.OpenWith.Status().Kinds.Union(wanted)));
        });
        Add("openwith set", "List avamux in the system's Open with for exactly these kinds of file (none: only on systems that can take it back out).",
            [Rest("kinds", "Kinds (see `avamux openwith kinds`), or all.")], async a => J(await s.OpenWith.ApplyAsync(Kinds(a.List("kinds")))));
        Add("openwith remove", "Take avamux out of the system's Open with: everything avamux added, and nothing else. Not possible on macOS (see `avamux openwith status`).",
            [], async _ => J(await s.OpenWith.RemoveAsync()));

        // ---- recent ----

        JsonObject Item(RecentItem i, int n) => new()
        {
            ["n"] = n, ["path"] = i.Path, ["group"] = i.Group, ["name"] = i.Name, ["kind"] = i.Kind, ["as"] = i.Action,
            ["opened"] = i.Opened.ToString("yyyy-MM-dd HH:mm:ss"), ["count"] = i.Count, ["pinned"] = i.Pinned,
            ["exists"] = RecentFiles.Exists(i, p => s.Wiki.Resolve(p)),
        };
        // The numbers `recent list` gives are what `recent open 3` and the others take.
        IReadOnlyList<RecentItem> Listed(string? group) => s.Recent.Items(group);
        RecentItem Pick(string which, string? group)
        {
            var list = Listed(group);
            if (int.TryParse(which, out var n)) return n >= 1 && n <= list.Count ? list[n - 1] : throw new ArgumentException($"There is no item {n}: the list has {list.Count}.");
            var full = which.StartsWith('~') || Path.IsPathRooted(which) || which.StartsWith('.') ? Path.GetFullPath(which.StartsWith("~/") ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), which[2..]) : which) : null;
            return list.FirstOrDefault(i => i.Path == which || full is not null && i.Path == Path.TrimEndingDirectorySeparator(full))
                   ?? list.FirstOrDefault(i => i.Name.Equals(which, StringComparison.OrdinalIgnoreCase))
                   ?? throw new ArgumentException($"'{which}' is not on the recent list (`avamux recent list` shows it).");
        }
        static string? Group(string? g) => g?.Trim().ToLowerInvariant() switch
        {
            null or "" or "all" => null, "file" or "files" => RecentFiles.Files, "folder" or "folders" => RecentFiles.Folders,
            "wiki" or "pages" or "page" => RecentFiles.Wiki, var other => throw new ArgumentException($"No group '{other}': files, folders or wiki."),
        };
        var groupOption = O("group", "Only this group: files, folders or wiki.");

        Add("recent list", "What was opened recently in avamux: files, folders and wiki pages, pinned first, then newest first. The numbers are what the other recent commands take.",
            [groupOption], a => new JsonArray(Listed(Group(a.Str("group"))).Select((i, n) => (JsonNode)Item(i, n + 1)).ToArray()));
        Add("recent open", "Open an item of the recent list again, the way it was opened last (a wiki page on the Wiki page).",
            [P("which", "Its number in `avamux recent list` (with the same --group), its path, or its name.", true), groupOption,
             O("as", "Open it another way: one of its kind's ways (see `avamux openwith kinds`), or choose to ask.")], a =>
        {
            var item = Pick(a.Str("which")!, Group(a.Str("group")));
            if (!RecentFiles.Exists(item, p => s.Wiki.Resolve(p))) throw new FileNotFoundException($"{item.Path} is not there any more (`avamux recent remove` takes it off the list).");
            if (item.Group == RecentFiles.Wiki) s.Host.OpenWikiPage(item.Path);
            else s.Host.OpenFiles([item.Path], a.Str("as") ?? item.Action);
            s.Host.Activate();
            return Item(item, 0);
        });
        Add("recent add", "Put a file or folder at the top of the recent list, as opened by another program (avim notes the files it opens this way).",
            [P("path", "The file or folder.", true), O("as", "How opening it again opens it: one of its kind's ways (`avim` for avim), or empty for the kind's setting.")], a =>
        {
            var path = Path.GetFullPath(a.Str("path")!);
            if (!File.Exists(path) && !Directory.Exists(path)) throw new FileNotFoundException($"{path} was not found.");
            s.Recent.Note(path, FileKinds.Of(path)?.Id, a.Str("as") is { Length: > 0 } way ? way : null);
            return s.Recent.Find(path) is { } item ? Item(item, 1) : "The recent list is off (Settings → Open and Recent).";
        });
        Add("recent remove", "Take an item off the recent list (the file stays where it is).",
            [P("which", "Its number in `avamux recent list`, its path, or its name.", true), groupOption], a =>
        {
            var item = Pick(a.Str("which")!, Group(a.Str("group")));
            s.Recent.Remove(item.Path, item.Group);
            return $"Took {item.Name} off the recent list.";
        });
        Add("recent pin", "Pin an item of the recent list: it stays at the top, and clearing the list leaves it.",
            [P("which", "Its number in `avamux recent list`, its path, or its name.", true), groupOption], a =>
        {
            var item = Pick(a.Str("which")!, Group(a.Str("group")));
            s.Recent.Pin(item.Path, true, item.Group);
            return $"Pinned {item.Name}.";
        });
        Add("recent unpin", "Unpin an item of the recent list.",
            [P("which", "Its number in `avamux recent list`, its path, or its name.", true), groupOption], a =>
        {
            var item = Pick(a.Str("which")!, Group(a.Str("group")));
            s.Recent.Pin(item.Path, false, item.Group);
            return $"Unpinned {item.Name}.";
        });
        Add("recent clear", "Empty the recent list (pinned items stay unless --pinned).",
            [groupOption, F("pinned", "Take pinned items off too."), F("system", "Also take what avamux added off the system's recent files.")], a =>
        {
            var n = s.Recent.Clear(Group(a.Str("group")), a.Flag("pinned"));
            var said = n == 1 ? "Took 1 item off the recent list." : $"Took {n} items off the recent list.";
            return a.Flag("system") ? said + " " + s.Recent.RemoveFromSystem() : said;
        });

        static IEnumerable<string> Kinds(IReadOnlyList<string> words) =>
            words.Any(w => w.Equals("all", StringComparison.OrdinalIgnoreCase)) ? FileKinds.All.Select(k => k.Id)
                : words.SelectMany(w => w.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
