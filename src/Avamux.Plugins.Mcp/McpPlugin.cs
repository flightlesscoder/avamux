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
