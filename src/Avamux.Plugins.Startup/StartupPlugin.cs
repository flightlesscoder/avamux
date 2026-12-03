using System.Text.Json.Nodes;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Startup;

/// <summary>The Startup page and <c>avamux startup …</c>: what runs when the user logs in, switched on and off, added, edited and removed.</summary>
public sealed class StartupPlugin : IAvamuxPlugin
{
    private IPluginContext? _context;
    internal StartupCatalog Catalog { get; set; } = new(StartupEnv.Current());
    internal SnapshotStore? Snapshots { get; set; }
    internal DailyCheck? Daily { get; private set; }

    public string Id => "startup";
    public string Name => "Startup";
    public string Description => "What runs when you log in: autostart entries, systemd user services, Plasma scripts and cron @reboot on Linux; launch agents and login items on macOS. Switch them on and off, add your own, and start avamux at login.";

    public void Activate(IPluginContext context)
    {
        _context = context;
        Snapshots ??= new SnapshotStore(Path.Combine(context.DataDirectory, "snapshots"));
        var snapshots = Snapshots;
        var daily = Daily = new DailyCheck(Path.Combine(context.DataDirectory, "state.json"), () => Catalog, snapshots, (title, message) =>
        {
            context.Notify(title, message);
            if (context.GetSetting("events.desktopNotifications") != "false") _ = DesktopNotification.SendAsync(title, message);
        });
        daily.Start(TimeSpan.FromMinutes(2));
        var look = new Look(context);
        context.AddPage(new PluginPage
        {
            Id = "startup", Name = "Startup", Icon = PathIcons.Rocket, Tip = "What runs when you log in",
            CreateView = () => new StartupPage(look, Catalog, snapshots, daily),
        });
        context.AddSettingsView(() => new DailyCheckSettings(look, daily));
        foreach (var c in Commands()) context.AddCommand(c);
        context.AddAction(new PluginAction { Id = "add", Title = "Run Something at Login…", Keys = "u n", Icon = "plus", Page = "startup", Run = () => On(context, p => p.Add()) });
        context.AddAction(new PluginAction { Id = "reload", Title = "Read Them Again", Keys = "u r", Icon = "refresh", Page = "startup", Run = () => On(context, p => p.Reload()) });
    }

    /// <summary>Shows the page, then does something on it (an action of the palette or which-key).</summary>
    private static Task On(IPluginContext context, Func<StartupPage, Task> act)
    {
        context.Navigate("startup");
        return StartupPage.Last is { } page ? act(page) : Task.CompletedTask;
    }

    public void Deactivate()
    {
        Daily?.Dispose();
        Daily = null;
        _context = null;
    }

    private DailyCheck Check => Daily ?? throw new InvalidOperationException("The Startup plugin is off.");

    private static JsonObject Json(StartupItem i) => new()
    {
        ["id"] = i.Id, ["name"] = i.Name, ["enabled"] = i.Enabled, ["source"] = i.Source, ["scope"] = i.Scope,
        ["running"] = i.Running, ["command"] = i.Command, ["note"] = i.Note, ["file"] = i.Location,
    };

    private static bool OnOff(string state) =>
        state.ToLowerInvariant() switch { "on" or "true" or "yes" => true, "off" or "false" or "no" => false, _ => throw new ArgumentException("on or off") };

    private SnapshotStore Store => Snapshots ?? throw new InvalidOperationException("The Startup plugin is off.");

    private string Title(string kind) => Catalog.Sources.FirstOrDefault(s => s.Kind == kind)?.Title ?? kind;

    private static JsonObject Json(SnapshotItem i) => new()
    {
        ["id"] = i.Id, ["name"] = i.Name, ["enabled"] = i.Enabled, ["source"] = i.Source, ["scope"] = i.Scope, ["command"] = i.Command, ["file"] = i.Location,
    };

    private static JsonObject Header(Snapshot s) => new()
    {
        ["id"] = s.Id, ["taken"] = s.Taken, ["note"] = s.Note, ["entries"] = s.Items.Count, ["on"] = s.Items.Count(i => i.Enabled),
        ["unread"] = s.Failed.Count > 0 ? string.Join(", ", s.Failed) : null,
    };

    private IEnumerable<PluginCommand> SnapshotCommands()
    {
        yield return new PluginCommand
        {
            Name = "startup snapshot", Help = "Take a snapshot of everything set to start at login (on or off, the system's too), to compare with later.",
            Params = [PluginCommandParam.RestOf("note", "A note to remember it by.")],
            Run = async a =>
            {
                var (s, same) = await Store.TakeAsync(Catalog, a.Str("note") ?? "");
                return same is null ? Header(s) : $"Nothing changed since the snapshot of {same.Taken:yyyy-MM-dd HH:mm} ({same.Id}), so no new one was kept.";
            },
        };
        yield return new PluginCommand
        {
            Name = "startup check", Help = "Do the daily check now: take a snapshot, keep it only if something changed since the latest, and say what.",
            Run = async _ =>
            {
                var r = await Check.CheckAsync();
                return new JsonObject
                {
                    ["result"] = Check.State.LastResult, ["kept"] = r.Kept?.Id, ["since"] = r.Against?.Id,
                    ["changes"] = new JsonArray(r.Changes.Select(c => (JsonNode)new JsonObject { ["change"] = c.Kind.ToString().ToLowerInvariant(), ["name"] = c.Item.Name, ["source"] = c.Item.Source }).ToArray()),
                };
            },
        };
        yield return new PluginCommand
        {
            Name = "startup daily", Help = "Whether a snapshot is taken every day (kept only when something changed, with a notification saying what); on or off changes it.",
            Params = [PluginCommandParam.Arg("state", "on or off (leave out to see).")],
            Run = a =>
            {
                if (a.Str("state") is { } state) Check.SetDaily(OnOff(state));
                return Task.FromResult<JsonNode?>(new JsonObject { ["daily"] = Check.State.Daily, ["lastCheck"] = Check.State.LastCheck, ["lastResult"] = Check.State.LastResult });
            },
        };
        yield return new PluginCommand
        {
            Name = "startup snapshots", Help = "The snapshots taken, newest first.",
            Run = _ => Task.FromResult<JsonNode?>(new JsonArray(Store.List().Select((s, i) => (JsonNode)Header(s).With(o => o["number"] = i + 1)).ToArray())),
        };
        yield return new PluginCommand
        {
            Name = "startup snapshot show", Help = "What a snapshot holds, as a report (or as a list of entries, with --entries).",
            Params = [PluginCommandParam.Arg("id", "Its id, its number in startup snapshots, latest or previous.", true), PluginCommandParam.Switch("entries", "The entries as a list (with --json, for scripts).")],
            Run = a =>
            {
                var s = Store.Get(a.Require("id"));
                return Task.FromResult<JsonNode?>(a.Flag("entries")
                    ? Header(s).With(o => o["items"] = new JsonArray(s.Items.Select(i => (JsonNode)Json(i)).ToArray()))
                    : JsonValue.Create(s.Report(Title)));
            },
        };
        yield return new PluginCommand
        {
            Name = "startup snapshot delete", Help = "Delete a snapshot.",
            Params = [PluginCommandParam.Arg("id", "Its id, its number, latest or previous.", true)],
            Run = a => { var s = Store.Get(a.Require("id")); Store.Delete(s.Id); return Task.FromResult<JsonNode?>("deleted " + s.Id); },
        };
        yield return new PluginCommand
        {
            Name = "startup diff", Help = "What was added, removed or changed between two snapshots, or between one and now (default: the latest and now).",
            Params = [PluginCommandParam.Arg("from", "The older side: an id, a number, latest (default) or previous."), PluginCommandParam.Arg("to", "The newer side: an id, a number, or now (default).")],
            Run = async a =>
            {
                var from = Store.Get(a.Str("from") ?? "latest");
                var to = (a.Str("to") ?? "now") is "now" ? await Snapshot.NowAsync(Catalog) : Store.Get(a.Str("to")!);
                var changes = SnapshotStore.Compare(from, to, out var skipped);
                foreach (var k in skipped) _context?.Log($"Startup diff: {Title(k)} could not be read on one side, so it was not compared.");
                if (changes.Count == 0 && skipped.Count == 0) return $"No differences between {from.Id} and {to.Id}.";
                return new JsonArray(changes.Select(c => (JsonNode)new JsonObject
                {
                    ["change"] = c.Kind.ToString().ToLowerInvariant(), ["name"] = c.Item.Name, ["source"] = c.Item.Source,
                    ["details"] = c.What.Count > 0 ? string.Join("; ", c.What) : c.Item.Command, ["id"] = c.Item.Id,
                }).Concat(skipped.Select(k => (JsonNode)new JsonObject { ["change"] = "not compared", ["name"] = Title(k), ["source"] = k, ["details"] = "could not be read on one side" })).ToArray());
            },
        };
    }

    private IEnumerable<PluginCommand> Commands()
    {
        foreach (var c in SnapshotCommands()) yield return c;
        yield return new PluginCommand
        {
            Name = "startup list", Help = "What starts when you log in: autostart entries, services, scripts (and with --all, services not switched on and the system's).",
            Params = [PluginCommandParam.Switch("all", "Everything, not only what is switched on or yours.")],
            Run = async a =>
            {
                var (items, problems) = await Catalog.ListAsync(a.Flag("all"));
                foreach (var p in problems) _context?.Log(p);
                return new JsonArray(items.Select(i => (JsonNode)Json(i)).ToArray());
            },
        };
        foreach (var (verb, on) in new[] { ("enable", true), ("disable", false) })
            yield return new PluginCommand
            {
                Name = "startup " + verb, Help = on ? "Switch a startup entry on." : "Switch a startup entry off (a system one only for you).",
                Params = [PluginCommandParam.Arg("id", "Its id or name (see startup list).", true)],
                Run = async a =>
                {
                    var item = await Catalog.FindAsync(a.Require("id"));
                    if (!item.CanToggle) throw new InvalidOperationException($"{item.Name} cannot be switched {(on ? "on" : "off")} here{(item.Note.Length > 0 ? $" ({item.Note})" : "")}.");
                    await Catalog.SourceOf(item).SetEnabledAsync(item, on);
                    return Json(await Catalog.FindAsync(item.Id));
                },
            };
        foreach (var (verb, start) in new[] { ("start", true), ("stop", false) })
            yield return new PluginCommand
            {
                Name = "startup " + verb, Help = start ? "Start a service now." : "Stop a service now.",
                Params = [PluginCommandParam.Arg("id", "Its id or name.", true)],
                Run = async a =>
                {
                    var item = await Catalog.FindAsync(a.Require("id"));
                    await Catalog.SourceOf(item).RunAsync(item, start);
                    return Json(await Catalog.FindAsync(item.Id));
                },
            };
        yield return new PluginCommand
        {
            Name = "startup add", Help = "Run a command when you log in (an autostart entry on Linux, a launch agent on macOS).",
            Params =
            [
                PluginCommandParam.Arg("name", "What to call it.", true), PluginCommandParam.Option("command", "The command line to run.", true),
                PluginCommandParam.Option("cwd", "Folder to run it in."), PluginCommandParam.Option("delay", "Seconds to wait after logging in."),
            ],
            Run = async a =>
            {
                var id = await Catalog.AddAsync(new StartupSpec(a.Require("name"), a.Require("command"), a.Str("cwd") ?? "", a.Int("delay") ?? 0));
                return Json(await Catalog.FindAsync(id));
            },
        };
        yield return new PluginCommand
        {
            Name = "startup remove", Help = "Remove one of your own startup entries.",
            Params = [PluginCommandParam.Arg("id", "Its id or name.", true)],
            Run = async a =>
            {
                var item = await Catalog.FindAsync(a.Require("id"));
                await Catalog.SourceOf(item).RemoveAsync(item);
                return "removed " + item.Name;
            },
        };
        yield return new PluginCommand
        {
            Name = "startup avamux", Help = "Whether avamux starts when you log in; on or off changes it.",
            Params = [PluginCommandParam.Arg("state", "on or off (leave out to see).")],
            Run = a =>
            {
                if (a.Str("state") is { } state)
                    Catalog.Avamux.Set(OnOff(state));
                return Task.FromResult<JsonNode?>(new JsonObject { ["startsAtLogin"] = Catalog.Avamux.IsOn });
            },
        };
    }
}

internal static class JsonObjectExtensions
{
    public static JsonObject With(this JsonObject o, Action<JsonObject> change) { change(o); return o; }
}
