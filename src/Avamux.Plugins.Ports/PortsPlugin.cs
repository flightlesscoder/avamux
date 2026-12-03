using System.Text.Json.Nodes;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Ports;

/// <summary>The Ports page and <c>avamux ports …</c>: what listens on which port, which program, who can reach it.</summary>
public sealed class PortsPlugin : IAvamuxPlugin
{
    private IPluginContext? _context;
    internal PortCatalog Catalog { get; set; } = new(OperatingSystem.IsMacOS() ? new MacPorts() : new LinuxPorts());

    public string Id => "ports";
    public string Name => "Ports";
    public string Description => "What is listening on which port: the program, who started it, its service, and who can reach it. Look it up, kill it (or everything it started), stop its service, or ask AI about it.";

    public void Activate(IPluginContext context)
    {
        _context = context;
        var look = new Look(context);
        var actions = new PortsActions(look, Catalog);
        var catalog = Catalog;
        context.AddPage(new PluginPage
        {
            Id = "ports", Name = "Ports", Icon = PathIcons.Lan, Tip = "What is listening on which port, and why",
            CreateView = () => new PortsPage(look, catalog, actions),
        });
        foreach (var c in Commands(actions)) context.AddCommand(c);
        context.AddAction(new PluginAction { Id = "reload", Title = "Read the Ports Again", Keys = "p r", Icon = "refresh", Page = "ports", Run = () => On(context, p => p.Reload()) });
        context.AddAction(new PluginAction { Id = "filter", Title = "Filter the Ports", Keys = "p f", Icon = "magnify", Page = "ports", Run = () => On(context, p => { p.FocusFilter(); return Task.CompletedTask; }) });
        context.AddAction(new PluginAction { Id = "owners", Title = "Find the Owners…", Keys = "p o", Icon = "shield", Page = "ports", Run = () => On(context, p => p.FindOwners()) });
    }

    /// <summary>Shows the page, then does something on it (an action of the palette or which-key).</summary>
    private static Task On(IPluginContext context, Func<PortsPage, Task> act)
    {
        context.Navigate("ports");
        return PortsPage.Last is { } page ? act(page) : Task.CompletedTask;
    }

    public void Deactivate() => _context = null;

    private static JsonObject Json(PortRow r) => new()
    {
        ["port"] = r.Port, ["proto"] = r.Proto, ["state"] = r.State.ToLowerInvariant(), ["addresses"] = string.Join(" ", r.Addresses),
        ["reach"] = r.Listening ? r.Reach.ToString().ToLowerInvariant() : null, ["usually"] = r.Known,
        ["pid"] = r.Pid, ["program"] = r.Container is { } c ? c + " (container)" : r.Who, ["user"] = r.User,
        ["service"] = Lookup.IsService(r.Process?.Unit) ? r.Process!.Unit : null, ["remote"] = r.Remote.Length > 0 ? r.Remote : null, ["command"] = r.Process?.CommandLine,
    };

    private IEnumerable<PluginCommand> Commands(PortsActions actions)
    {
        yield return new PluginCommand
        {
            Name = "ports list", Help = "What is listening on which port: the program, its user and service, and who can reach it (this computer, one network, every network).",
            Params =
            [
                PluginCommandParam.Switch("connections", "The connections too (established and the like)."),
                PluginCommandParam.Switch("network", "Only what a network can reach (not this computer only)."),
            ],
            Run = async a =>
            {
                var rows = await actions.ReadAsync(a.Flag("connections"));
                if (a.Flag("network")) rows = rows.Where(r => !r.Listening || r.Reach != Reach.Local).ToList();
                return new JsonArray(rows.Select(r => (JsonNode)Json(r)).ToArray());
            },
        };
        yield return new PluginCommand
        {
            Name = "ports who", Help = "What is on a port: the program, its command line, who started it, its service and package.",
            Params = [PluginCommandParam.Arg("port", "The port number.", true)],
            Run = async a =>
            {
                var port = a.Int("port") ?? throw new ArgumentException("Give a port number.");
                var rows = await actions.ReadAsync(connections: false);
                var on = rows.Where(r => r.Port == port).ToList();
                if (on.Count == 0) return $"Nothing is listening on port {port}.";
                var texts = new List<string>();
                foreach (var r in on) texts.Add((await actions.DescribeAsync(r, rows)).Text.TrimEnd());
                return string.Join("\n\n", texts);
            },
        };
        yield return new PluginCommand
        {
            Name = "ports kill",
            Help = "Kill what is listening on a port (or a process by --pid), asking it to quit; --tree also kills what it started, --force does not ask.",
            Params =
            [
                PluginCommandParam.Arg("port", "The port whose programs to kill."), PluginCommandParam.Option("pid", "A process to kill instead."),
                PluginCommandParam.Switch("tree", "Also the processes it started."), PluginCommandParam.Switch("force", "SIGKILL instead of asking it to quit."),
                PluginCommandParam.Switch("admin", "For other users' processes: ask for an administrator's password."),
            ],
            Run = async a =>
            {
                var source = Catalog.Source;
                List<int> pids;
                if (a.Int("pid") is { } one) pids = [one];
                else
                {
                    var port = a.Int("port") ?? throw new ArgumentException("Give a port, or --pid.");
                    var rows = (await actions.ReadAsync(connections: false)).Where(r => r.Port == port).ToList();
                    if (rows.Count == 0) return $"Nothing is listening on port {port}.";
                    if (rows.Any(r => r.Pid is null) && rows.All(r => r.Pid is null))
                        throw new InvalidOperationException($"Port {port} belongs to {rows[0].User}; which program holds it is not known without an administrator (the Ports page's Find Owners).");
                    pids = rows.Select(r => r.Pid).OfType<int>().Distinct().ToList();
                }
                var keep = await Lookup.AvamuxAndParentsAsync(source);
                foreach (var pid in pids)
                    if (Signals.Refusal(pid, keep) is { } why) throw new InvalidOperationException($"Not killing {pid}: {why}");
                var all = new List<int>();
                foreach (var pid in pids)
                {
                    if (a.Flag("tree")) all.AddRange((await source.DescendantsAsync(pid)).Where(c => Signals.Refusal(c, keep) is null).Reverse());
                    all.Add(pid);
                }
                var outcome = Signals.Send(all, a.Flag("force"));
                if (outcome.Denied.Count > 0 && a.Flag("admin")) { await Signals.SendAsAdminAsync(outcome.Denied, a.Flag("force")); outcome = outcome with { Sent = [.. outcome.Sent, .. outcome.Denied], Denied = [] }; }
                return new JsonObject
                {
                    ["killed"] = new JsonArray(outcome.Sent.Select(p => (JsonNode)p).ToArray()),
                    ["notAllowed"] = outcome.Denied.Count > 0 ? new JsonArray(outcome.Denied.Select(p => (JsonNode)p).ToArray()) : null,
                    ["alreadyGone"] = outcome.Gone.Count > 0 ? new JsonArray(outcome.Gone.Select(p => (JsonNode)p).ToArray()) : null,
                    ["signal"] = a.Flag("force") ? "SIGKILL" : "SIGTERM",
                    ["note"] = outcome.Denied.Count > 0 ? "Some belong to another user: run again with --admin." : null,
                };
            },
        };
        yield return new PluginCommand
        {
            Name = "ports owners", Help = "Ask for an administrator's password and find which programs hold other users' ports (the system's services); later lists show them.",
            Run = async _ => $"{await Catalog.LookUpOwnersAsync()} sockets with their programs.",
        };
    }
}
