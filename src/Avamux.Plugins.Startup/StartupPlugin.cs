using System.Text.Json.Nodes;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Startup;

/// <summary>The Startup page and <c>avamux startup …</c>: what runs when the user logs in, switched on and off, added, edited and removed.</summary>
public sealed class StartupPlugin : IAvamuxPlugin
{
    private IPluginContext? _context;
    internal StartupCatalog Catalog { get; set; } = new(StartupEnv.Current());

    public string Id => "startup";
    public string Name => "Startup";
    public string Description => "What runs when you log in: autostart entries, systemd user services, Plasma scripts and cron @reboot on Linux; launch agents and login items on macOS. Switch them on and off, add your own, and start avamux at login.";

    public void Activate(IPluginContext context)
    {
        _context = context;
        var look = new Look(context);
        context.AddPage(new PluginPage
        {
            Id = "startup", Name = "Startup", Icon = PathIcons.Rocket, Tip = "What runs when you log in",
            CreateView = () => new StartupPage(look, Catalog),
        });
        foreach (var c in Commands()) context.AddCommand(c);
    }

    public void Deactivate() => _context = null;

    private static JsonObject Json(StartupItem i) => new()
    {
        ["id"] = i.Id, ["name"] = i.Name, ["enabled"] = i.Enabled, ["source"] = i.Source, ["scope"] = i.Scope,
        ["running"] = i.Running, ["command"] = i.Command, ["note"] = i.Note, ["file"] = i.Location,
    };

    private IEnumerable<PluginCommand> Commands()
    {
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
                    Catalog.Avamux.Set(state.ToLowerInvariant() switch { "on" or "true" or "yes" => true, "off" or "false" or "no" => false, _ => throw new ArgumentException("on or off") });
                return Task.FromResult<JsonNode?>(new JsonObject { ["startsAtLogin"] = Catalog.Avamux.IsOn });
            },
        };
    }
}
