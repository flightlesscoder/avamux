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
                plan.Add(new JsonObject { ["path"] = p, ["kind"] = kind?.Id ?? "other", ["as"] = action?.Id ?? "preview" });
            }
            s.Host.OpenFiles(paths, a.Str("as"));
            s.Host.Activate();
            return plan;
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

        static IEnumerable<string> Kinds(IReadOnlyList<string> words) =>
            words.Any(w => w.Equals("all", StringComparison.OrdinalIgnoreCase)) ? FileKinds.All.Select(k => k.Id)
                : words.SelectMany(w => w.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
