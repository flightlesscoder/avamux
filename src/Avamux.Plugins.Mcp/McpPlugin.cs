using System.Text.Json.Nodes;
using Avamux.Plugins;
using Avamux.Plugins.Mcp.Packs;

namespace Avamux.Plugins.Mcp;

/// <summary>
/// MCP tools: avamux's own tools for models, and the switches that decide which a chat gets. It hands tools to models
/// (it is the <see cref="IAiToolHost"/>): its own packs, and those other plugins add. Without it, avamux offers no tools.
/// </summary>
public sealed class McpPlugin : IAvamuxPlugin
{
    private IPluginContext? _context;
    private ToolHost? _host;
    private External.ExternalServers? _servers;

    public string Id => "mcp";
    public string Name => "MCP tools";
    public string Description => "Tools for models in AI Chat's avamux harness: files and a shell (as pi has them), the web, AI workloads, avamux's terminals, wiki and browser, questions to you, and the tools other plugins add; each on, ask or off.";

    internal ToolHost? Host => _host;

    public void Activate(IPluginContext context)
    {
        _context = context;
        _host = new ToolHost(context.DataDirectory, () => [.. context.ToolPacks, .. _servers?.Packs() ?? []]);
        _servers = new External.ExternalServers(_host, context.Processes.Start, context.Version);
        context.ToolPacksChanged += _host.RaiseChanged;
        context.AddToolPack(FilesPack.Create());
        context.AddToolPack(ShellPack.Create());
        context.AddToolPack(WebPack.Create(_host.Option));
        context.AddToolPack(WorkloadsPack.Create(context));
        context.AddToolPack(MediaPack.Create(context));
        context.AddToolPack(AvamuxPacks.Terminals(context));
        context.AddToolPack(AvamuxPacks.Wiki(context));
        context.AddToolPack(AvamuxPacks.Browser(context));
        context.AddToolPack(ConversationPack.Create(context));
        context.SetToolHost(_host);
        context.AddSettingsView(() => new SettingsView(_host, context, _servers));
        AddCommands(context, _host);
        External.ServerCommands.Add(context, _host, _servers);
    }

    internal External.ExternalServers? Servers => _servers;

    public void Deactivate()
    {
        if (_context is not null && _host is not null) _context.ToolPacksChanged -= _host.RaiseChanged;
        // Its servers' programs are the plugin's, which avamux ends too; this says goodbye properly first.
        try { _servers?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
        _servers = null;
        _context = null;
        _host = null;
    }

    /// <summary>A profile's tools as written on the command line: "tool:read, tool:bash=ask".</summary>
    internal static string ToolsText(AiToolProfile p) =>
        p.Tools.Count == 0 ? "(none)" : string.Join(", ", p.Tools.Select(t => t.Value is { } m ? $"{t.Key}={ToolHost.Name(m)}" : t.Key));

    internal static void AddCommands(IPluginContext context, ToolHost host)
    {
        var provider = PluginCommandParam.Option("provider", "For one AI provider (its id).");
        var chat = PluginCommandParam.Option("chat", "For one chat (its id, from `avamux ai chat list`).");
        context.AddCommand(new PluginCommand
        {
            Name = "mcp tools",
            Help = "The tool categories, packs and tools, and which are on (avamux-wide, or for a provider or chat).",
            Params = [provider, chat],
            Run = a =>
            {
                var scope = new AiToolScope(a.Str("provider") ?? "", a.Str("chat"), Environment.CurrentDirectory);
                var list = host.Switches(scope).Select(s => (JsonNode)new JsonObject
                {
                    ["key"] = s.Key, ["name"] = new string(' ', s.Level * 2) + s.Name, ["mode"] = s.Mixed ? "mixed" : ToolHost.Name(s.Mode), ["risk"] = s.Risk?.ToString().ToLowerInvariant(),
                    ["description"] = s.Description.Length > 90 ? s.Description[..90] + "…" : s.Description,
                }).ToArray();
                return Task.FromResult<JsonNode?>(new JsonArray(list));
            },
        });
        context.AddCommand(new PluginCommand
        {
            Name = "mcp set",
            Help = "Sets a category, pack or tool to on (used freely), ask (asks before each use) or off, or back to default: avamux-wide, or for a provider or chat.",
            Params =
            [
                PluginCommandParam.Arg("key", "category:<id>, pack:<id> or tool:<name> (see `avamux mcp tools`).", true),
                PluginCommandParam.Arg("value", "on, ask, off, or default (follow the next level; nobody chose: reads on, the rest ask).", true), provider, chat,
            ],
            Run = a =>
            {
                var key = a.Require("key");
                var value = a.Require("value");
                AiToolMode? on = value.ToLowerInvariant() is "default" or "reset" or "inherit" ? null
                    : ToolHost.Parse(value) ?? throw new ArgumentException($"'{value}' is not on, ask, off or default.");
                if (a.Str("chat") is { Length: > 0 } c) host.SetForChat(c, key, on);
                else if (a.Str("provider") is { Length: > 0 } p) host.SetForProvider(p, key, on);
                else host.SetGlobal(key, on);
                return Task.FromResult<JsonNode?>($"{key}: {(on is null ? "default" : ToolHost.Name(on.Value))}");
            },
        });
        context.AddCommand(new PluginCommand
        {
            Name = "mcp profiles",
            Help = "The tool profiles (named sets of tools), and which one avamux, each provider and a chat use.",
            Params = [chat],
            Run = a =>
            {
                var settings = host.Snapshot();
                var list = host.Profiles.Select(p => (JsonNode)new JsonObject
                {
                    ["id"] = p.Id, ["name"] = p.Name, ["tools"] = ToolsText(p),
                    ["usedBy"] = string.Join(", ", new[] { settings.DefaultProfile == p.Id ? "avamux (default)" : null }
                        .Concat(settings.ProviderProfiles.Where(x => x.Value == p.Id).Select(x => "provider " + x.Key))
                        .Concat(a.Str("chat") is { } c && host.ChatProfile(c) == p.Id ? ["this chat"] : Array.Empty<string>())
                        .Where(x => x is not null)),
                    ["description"] = p.Description,
                }).ToArray();
                return Task.FromResult<JsonNode?>(new JsonArray(list));
            },
        });
        context.AddCommand(new PluginCommand
        {
            Name = "mcp profile add",
            Help = "Adds a tool profile, or changes the one with that name or id: the tools it turns on (the rest are off while it is in force).",
            Params =
            [
                PluginCommandParam.Arg("name", "Its name (\"Networking and network troubleshooting\").", true),
                PluginCommandParam.Option("tools", "What it offers, comma separated: tool:<name>, pack:<id> or category:<id> (a bare name is a tool), each with =on, =ask or =off, or nothing for the tool's own default (reads on, the rest ask).", true),
                PluginCommandParam.Option("description", "A line about what it is for."),
            ],
            Run = a =>
            {
                var name = a.Require("name");
                var tools = new Dictionary<string, AiToolMode?>();
                foreach (var item in a.Require("tools").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var eq = item.IndexOf('=');
                    var key = eq < 0 ? item : item[..eq].Trim();
                    if (!key.Contains(':')) key = "tool:" + key;
                    tools[key] = eq < 0 ? null : ToolHost.Parse(item[(eq + 1)..]) ?? throw new ArgumentException($"'{item}': write on, ask or off after =.");
                }
                var existing = host.Profile(name);
                var saved = host.SaveProfile(new AiToolProfile(existing?.Id ?? "", existing is null ? name : existing.Name, a.Str("description") ?? existing?.Description ?? "", tools));
                return Task.FromResult<JsonNode?>($"{saved.Name} ({saved.Id}): {ToolsText(saved)}");
            },
        });
        context.AddCommand(new PluginCommand
        {
            Name = "mcp profile remove",
            Help = "Removes a tool profile (whatever used it goes back to the switches).",
            Params = [PluginCommandParam.Arg("profile", "Its id or name.", true)],
            Run = a => { host.RemoveProfile(a.Require("profile")); return Task.FromResult<JsonNode?>("removed"); },
        });
        context.AddCommand(new PluginCommand
        {
            Name = "mcp use",
            Help = "Puts a tool profile in force: for a chat, a provider, or avamux-wide (new chats). 'none' uses no profile; 'default' follows the next level up.",
            Params = [PluginCommandParam.Arg("profile", "A profile id or name; none (no profile: the switches decide); default (follow the provider, then avamux).", true), provider, chat],
            Run = a =>
            {
                var value = a.Require("profile");
                string? id = value.ToLowerInvariant() switch { "default" or "inherit" => null, "none" => "", _ => value };
                if (a.Str("chat") is { Length: > 0 } c) host.SetChatProfile(c, id);
                else if (a.Str("provider") is { Length: > 0 } p) host.SetProviderProfile(p, string.IsNullOrEmpty(id) ? null : id);
                else host.SetDefaultProfile(string.IsNullOrEmpty(id) ? null : id);
                return Task.FromResult<JsonNode?>($"{(a.Str("chat") is { Length: > 0 } ch ? "chat " + ch : a.Str("provider") is { Length: > 0 } pr ? "provider " + pr : "avamux")}: {(id is null ? "follows the next level" : id.Length == 0 ? "no profile" : host.Profile(id)!.Name)}");
            },
        });
        context.AddCommand(new PluginCommand
        {
            Name = "mcp option",
            Help = "Shows the tools' options, or sets one (an empty value removes it): searxngUrl, a SearXNG server for web_search.",
            Params = [PluginCommandParam.Arg("key", "The option (see `avamux mcp option`)."), PluginCommandParam.RestOf("value", "Its value; leave out to show it, \"\" to remove it.")],
            Run = a =>
            {
                if (a.Str("key") is not { Length: > 0 } key)
                    return Task.FromResult<JsonNode?>(new JsonArray(ToolHost.KnownOptions.Select(o => (JsonNode)new JsonObject { ["key"] = o.Key, ["value"] = host.Option(o.Key), ["about"] = o.Value }).ToArray()));
                if (!a.Has("value")) return Task.FromResult<JsonNode?>(host.Option(ToolHost.KnownOptions.Keys.FirstOrDefault(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? key) ?? "(not set)");
                host.SetOption(key, a.Str("value"));
                return Task.FromResult<JsonNode?>($"{key}: {(string.IsNullOrWhiteSpace(a.Str("value")) ? "(not set)" : a.Str("value"))}");
            },
        });
        context.AddCommand(new PluginCommand
        {
            Name = "mcp status",
            Help = "What MCP tools offers: packs, how many tools are on, and what is switched.",
            Run = _ =>
            {
                var packs = context.ToolPacks;
                var settings = host.Snapshot();
                var on = host.ToolsFor(new AiToolScope("", null, Environment.CurrentDirectory)).Count;
                return Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["packs"] = new JsonArray(packs.Select(p => (JsonNode)$"{p.Id} ({p.Category}): {p.Tools.Count} tools").ToArray()),
                    ["toolsOn"] = on,
                    ["switched"] = new JsonObject
                    {
                        ["avamux-wide"] = settings.Switches.Count, ["providers"] = settings.Providers.Count, ["chats"] = settings.Chats.Count,
                    },
                });
            },
        });
    }
}
