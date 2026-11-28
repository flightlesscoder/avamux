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

    public string Id => "mcp";
    public string Name => "MCP tools";
    public string Description => "Tools for models in AI Chat's avamux harness: files and a shell (as pi has them) and the tools other plugins add, with switches by category, pack and tool.";

    internal ToolHost? Host => _host;

    public void Activate(IPluginContext context)
    {
        _context = context;
        _host = new ToolHost(context.DataDirectory, () => context.ToolPacks);
        context.ToolPacksChanged += _host.RaiseChanged;
        context.AddToolPack(FilesPack.Create());
        context.AddToolPack(ShellPack.Create());
        context.SetToolHost(_host);
        context.AddSettingsView(() => new SettingsView(_host, context));
        AddCommands(context, _host);
    }

    public void Deactivate()
    {
        if (_context is not null && _host is not null) _context.ToolPacksChanged -= _host.RaiseChanged;
        _context = null;
        _host = null;
    }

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
                    ["key"] = s.Key, ["name"] = new string(' ', s.Level * 2) + s.Name, ["on"] = s.On, ["risk"] = s.Risk?.ToString().ToLowerInvariant(),
                    ["description"] = s.Description.Length > 90 ? s.Description[..90] + "…" : s.Description,
                }).ToArray();
                return Task.FromResult<JsonNode?>(new JsonArray(list));
            },
        });
        context.AddCommand(new PluginCommand
        {
            Name = "mcp set",
            Help = "Switches a category, pack or tool on or off (or back to its default): avamux-wide, or for a provider or chat.",
            Params =
            [
                PluginCommandParam.Arg("key", "category:<id>, pack:<id> or tool:<name> (see `avamux mcp tools`).", true),
                PluginCommandParam.Arg("value", "on, off or default.", true), provider, chat,
            ],
            Run = a =>
            {
                var key = a.Require("key");
                bool? on = a.Require("value").ToLowerInvariant() switch
                {
                    "on" or "true" or "yes" => true,
                    "off" or "false" or "no" => false,
                    "default" or "reset" or "inherit" => null,
                    var v => throw new ArgumentException($"'{v}' is not on, off or default."),
                };
                if (a.Str("chat") is { Length: > 0 } c) host.SetForChat(c, key, on);
                else if (a.Str("provider") is { Length: > 0 } p) host.SetForProvider(p, key, on);
                else host.SetGlobal(key, on);
                return Task.FromResult<JsonNode?>($"{key}: {(on is null ? "default" : on.Value ? "on" : "off")}");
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
                    ["id"] = p.Id, ["name"] = p.Name, ["tools"] = string.Join(", ", p.On),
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
                PluginCommandParam.Option("tools", "What it turns on, comma separated: tool:<name>, pack:<id> or category:<id> (a bare name is a tool).", true),
                PluginCommandParam.Option("description", "A line about what it is for."),
            ],
            Run = a =>
            {
                var name = a.Require("name");
                var on = a.Require("tools").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(k => k.Contains(':') ? k : "tool:" + k).ToList();
                var existing = host.Profile(name);
                var saved = host.SaveProfile(new AiToolProfile(existing?.Id ?? "", existing is null ? name : existing.Name, a.Str("description") ?? existing?.Description ?? "", on));
                return Task.FromResult<JsonNode?>($"{saved.Name} ({saved.Id}): {string.Join(", ", saved.On)}");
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
