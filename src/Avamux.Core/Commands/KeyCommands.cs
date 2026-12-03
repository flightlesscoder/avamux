using System.Text.Json.Nodes;

namespace Avamux.Core.Commands;

public sealed partial class CommandRegistry
{
    /// <summary>The app's actions (what the palette and which-key run) and the which-key keys over them.</summary>
    private void AddKeyCommands(AppServices s)
    {
        Add("action list", "Every action the palette and which-key panel offer: id, title, topic and which-key keys.", [P("filter", "Only actions whose id, title or topic contain this.")], a =>
        {
            var list = s.Host.Actions() as JsonArray ?? throw new InvalidOperationException("Actions need the running app.");
            if (a.Str("filter") is not { Length: > 0 } filter) return list;
            return new JsonArray(list.OfType<JsonObject>()
                .Where(o => new[] { "id", "title", "topic" }.Any(k => o[k]?.GetValue<string>().Contains(filter, StringComparison.OrdinalIgnoreCase) == true))
                .Select(o => o.DeepClone()).ToArray());
        });
        Add("action run", "Run an action as the palette would, over the main window. One that needs a choice takes it with --pick (the choice's title, or a part of it).",
            [P("id", "Action id (see action list).", true), O("pick", "The choice, for actions that ask for one.")],
            async a => await s.Host.RunActionAsync(a.Require("id"), a.Str("pick")));

        Add("key list", "The which-key map: each key path, the action it runs and where it comes from (default, file, plugin, auto).", [], _ =>
            s.Host.KeyMap() is JsonObject map ? map["keys"]?.DeepClone() : throw new InvalidOperationException("The key map needs the running app."));
        Add("key conflicts", "Key paths that could not be placed: two actions wanting one path, or a path running into a group.", [], _ =>
            s.Host.KeyMap() is JsonObject map ? map["conflicts"]?.DeepClone() : throw new InvalidOperationException("The key map needs the running app."));
        Add("key set", "Make a which-key path run an action, in ~/avamux.keys.json (it wins over the built-in keys).",
            [P("path", "Keys with spaces between them, quoted: \"w g p\".", true), P("action", "Action id (see action list).", true)], a =>
        {
            var id = a.Require("action");
            if (s.Host.Actions() is JsonArray actions && !actions.OfType<JsonObject>().Any(o => o["id"]?.GetValue<string>() == id))
                throw new ArgumentException($"There is no action \"{id}\". See avamux action list.");
            s.Keys.SetSequence(a.Require("path"), id);
            return Keys.KeyPath.Normalize(a.Require("path")) + " → " + id;
        });
        Add("key disable", "Take a built-in which-key path away (it then does nothing, or is free for another action).",
            [P("path", "Keys with spaces between them, quoted: \"t x\".", true)], a =>
        {
            s.Keys.SetSequence(a.Require("path"), null);
            return Keys.KeyPath.Normalize(a.Require("path")) + " → (nothing)";
        });
        Add("key unset", "Take your own entry for a path out of ~/avamux.keys.json, so the built-in one applies again.",
            [P("path", "Keys with spaces between them, quoted.", true)], a =>
        {
            s.Keys.SetSequence(a.Require("path"), null, remove: true);
            return "removed";
        });
        Add("key reset", "Take every which-key path out of ~/avamux.keys.json (group names and anything else in it stay).", [], _ =>
        {
            s.Keys.ResetSequences();
            return "reset";
        });
        Add("key files", "The key files, in order (the local one wins), whether each exists, and the last error reading them.", [], _ => new JsonObject
        {
            ["files"] = new JsonArray(new[] { s.Keys.MainFile, s.Keys.LocalFile }.Select(f => (JsonNode)new JsonObject { ["path"] = f, ["exists"] = File.Exists(f) }).ToArray()),
            ["error"] = s.Keys.Error,
        });
    }
}
