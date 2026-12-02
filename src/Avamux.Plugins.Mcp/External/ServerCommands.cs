using System.Text;
using System.Text.Json.Nodes;
using Avamux.Plugins;

namespace Avamux.Plugins.Mcp.External;

/// <summary>
/// The command line for external MCP servers (<c>mcp servers</c>, <c>mcp server add|remove|refresh|stop|import</c>),
/// for calling a tool (<c>mcp call</c>), and what <c>avamux mcp serve</c> asks the app for (<c>mcp client …</c>).
/// </summary>
internal static class ServerCommands
{
    public static void Add(IPluginContext context, ToolHost host, ExternalServers servers)
    {
        context.AddCommand(new PluginCommand
        {
            Name = "mcp servers",
            Help = "The external MCP servers: how each is reached, its tools, and whether it runs now.",
            Run = _ => Task.FromResult<JsonNode?>(new JsonArray(host.Snapshot().Servers.OrderBy(s => s.Key).Select(s => (JsonNode)Describe(s.Key, s.Value, servers)).ToArray())),
        });
        context.AddCommand(new PluginCommand
        {
            Name = "mcp server add",
            Help = "Adds an external MCP server (a program, or an address), starts it once to learn its tools, and offers them under External. It starts again when a chat calls one, and stops when idle.",
            Params =
            [
                PluginCommandParam.Arg("name", "Its name (\"GitHub\").", true),
                PluginCommandParam.Option("command", "The program and its arguments, as on a command line (\"npx -y @modelcontextprotocol/server-everything\")."),
                PluginCommandParam.Option("url", "Its address, for a server reached over HTTP."),
                new PluginCommandParam("env", "An environment variable for it, NAME=value (${VAR} takes avamux's); once for each.", Multi: true),
                new PluginCommandParam("header", "An HTTP header, Name=value (${VAR} takes avamux's); once for each.", Multi: true),
                PluginCommandParam.Option("cwd", "The folder it runs in (default: home)."),
                PluginCommandParam.Switch("no-refresh", "Do not start it now (its tools are learned with `mcp server refresh`)."),
            ],
            Run = async a =>
            {
                var name = a.Require("name");
                var config = new ServerConfig { Name = name, Url = a.Str("url"), Cwd = a.Str("cwd") };
                if (a.Str("command") is { Length: > 0 } line)
                {
                    var words = Split(line);
                    config.Command = words[0];
                    config.Args = words.Skip(1).ToList();
                }
                if (config.Command is null == config.Url is null) throw new ArgumentException("Give --command or --url (one of them).");
                config.Env = Pairs(a.List("env"), "env");
                config.Headers = Pairs(a.List("header"), "header");
                var id = ExternalServers.Slug(name);
                host.EditServers(all => all[id] = config);
                if (a.Flag("no-refresh")) return $"Added {name} ({id}). Learn its tools with `avamux mcp server refresh {id}`.";
                try
                {
                    var tools = await servers.RefreshAsync(id);
                    return $"Added {name} ({id}): {tools.Count} tools ({string.Join(", ", tools.Select(t => t.Name))}).";
                }
                catch (McpException ex) { return $"Added {name} ({id}), but it did not answer: {ex.Message}\nTry again with `avamux mcp server refresh {id}`."; }
            },
        });
        context.AddCommand(new PluginCommand
        {
            Name = "mcp server import",
            Help = "Adds the servers an mcp.json lists ({\"mcpServers\": {…}}, as Claude Code's .mcp.json and ~/.claude.json have them), and learns their tools.",
            Params = [PluginCommandParam.Arg("file", "The file.", true), PluginCommandParam.Switch("no-refresh", "Do not start them now.")],
            Run = async a =>
            {
                var file = ExternalServers.Expand(a.Require("file"));
                var found = Import(JsonNode.Parse(await File.ReadAllTextAsync(file)) as JsonObject);
                if (found.Count == 0) throw new ArgumentException($"{file} lists no MCP servers (mcpServers).");
                host.EditServers(all => { foreach (var (id, s) in found) all[id] = s; });
                var report = new JsonArray();
                foreach (var (id, s) in found)
                {
                    string state;
                    if (a.Flag("no-refresh")) state = "added";
                    else try { state = $"{(await servers.RefreshAsync(id)).Count} tools"; } catch (McpException ex) { state = "did not answer: " + ex.Message.Split('\n')[0]; }
                    report.Add((JsonNode)$"{s.Name} ({id}): {state}");
                }
                return report;
            },
        });
        context.AddCommand(new PluginCommand
        {
            Name = "mcp server refresh",
            Help = "Starts an external MCP server (if it is not running) and learns its tools again.",
            Params = [PluginCommandParam.Arg("server", "Its id or name.", true)],
            Run = async a =>
            {
                var id = Find(host, a.Require("server"));
                var tools = await servers.RefreshAsync(id);
                return $"{tools.Count} tools: {string.Join(", ", tools.Select(t => t.Name))}";
            },
        });
        context.AddCommand(new PluginCommand
        {
            Name = "mcp server set",
            Help = "Switches an external MCP server on or off (off: its tools are not offered and it is not started).",
            Params = [PluginCommandParam.Arg("server", "Its id or name.", true), PluginCommandParam.Arg("value", "on or off.", true)],
            Run = async a =>
            {
                var id = Find(host, a.Require("server"));
                var on = a.Require("value").ToLowerInvariant() switch { "on" or "true" or "yes" => true, "off" or "false" or "no" => false, var v => throw new ArgumentException($"'{v}' is not on or off.") };
                host.EditServers(all => all[id].Enabled = on);
                if (!on) await servers.StopAsync(id);
                return $"{id}: {(on ? "on" : "off")}";
            },
        });
        context.AddCommand(new PluginCommand
        {
            Name = "mcp server stop",
            Help = "Stops an external MCP server that runs now (it starts again when a tool of it is called).",
            Params = [PluginCommandParam.Arg("server", "Its id or name.", true)],
            Run = async a => { var id = Find(host, a.Require("server")); await servers.StopAsync(id); return "stopped"; },
        });
        context.AddCommand(new PluginCommand
        {
            Name = "mcp server remove",
            Help = "Removes an external MCP server (stopping it).",
            Params = [PluginCommandParam.Arg("server", "Its id or name.", true)],
            Run = async a =>
            {
                var id = Find(host, a.Require("server"));
                await servers.StopAsync(id);
                host.EditServers(all => all.Remove(id));
                return "removed";
            },
        });

        context.AddCommand(new PluginCommand
        {
            Name = "mcp call",
            Help = "Runs one of the tools (as a model would, without asking) and prints what it gave back.",
            Params =
            [
                PluginCommandParam.Arg("tool", "The tool's name (see `avamux mcp tools`).", true),
                PluginCommandParam.RestOf("input", "Its input as JSON ('{\"path\":\"README.md\"}'); none is {}."),
                PluginCommandParam.Option("cwd", "The folder it works in (default: where this runs)."),
                PluginCommandParam.Option("chat", "As in this chat (its id)."),
            ],
            Run = async a =>
            {
                var name = a.Require("tool");
                var tool = host.Every().FirstOrDefault(t => t.Name == name).Tool ?? throw new ArgumentException($"There is no tool '{name}' (see `avamux mcp tools`).");
                var result = await Run(context, tool, Input(a.Str("input")), a.Str("cwd"), a.Str("chat"), CancellationToken.None);
                if (result.IsError) throw new InvalidOperationException(result.Text);
                return result.Files.Count == 0 ? result.Text : result.Text + "\n" + string.Join('\n', result.Files.Select(f => "file: " + f.Path));
            },
        });
        context.AddCommand(new PluginCommand
        {
            Name = "mcp clients",
            Help = "Whether other agents get avamux's tools through `avamux mcp serve` (Claude Code chats with \"Use avamux tools\" among them): on or off; nothing shows it. Which tools: `avamux mcp set … --provider mcp-clients`.",
            Params = [PluginCommandParam.Arg("value", "on or off.")],
            Run = a =>
            {
                if (a.Str("value") is { Length: > 0 } v)
                    host.SetClientsAllowed(v.ToLowerInvariant() switch { "on" or "true" or "yes" => true, "off" or "false" or "no" => false, _ => throw new ArgumentException($"'{v}' is not on or off.") });
                return Task.FromResult<JsonNode?>(host.ClientsAllowed
                    ? $"on: {host.ToolsFor(new AiToolScope(ToolHost.ClientsScope, null, "")).Count} tools (change which with `avamux mcp set <key> on|ask|off --provider {ToolHost.ClientsScope}`)"
                    : "off");
            },
        });
        context.AddCommand(new PluginCommand
        {
            Name = "mcp client tools",
            Help = "The tools other agents get (for `avamux mcp serve`): name, description, input schema, and whether the agent should ask first.",
            Params = [PluginCommandParam.Option("chat", "For this chat's agent (its id).")],
            Run = a =>
            {
                // A chat of avamux's own (Claude Code with "Use avamux tools") was opted in by its provider's setting.
                if (!host.ClientsAllowed && a.Str("chat") is not { Length: > 0 }) return Task.FromResult<JsonNode?>(new JsonArray());
                host.SeedClients();
                var tools = host.ToolsFor(new AiToolScope(ToolHost.ClientsScope, a.Str("chat"), ""));
                return Task.FromResult<JsonNode?>(new JsonArray(tools.Select(t => (JsonNode)new JsonObject
                {
                    ["name"] = t.Tool.Name, ["description"] = t.Tool.Description, ["inputSchema"] = t.Tool.InputSchema.DeepClone(),
                    ["ask"] = t.Ask, ["risk"] = t.Tool.Risk.ToString().ToLowerInvariant(), ["pack"] = t.Pack.Name,
                }).ToArray()));
            },
        });
        context.AddCommand(new PluginCommand
        {
            Name = "mcp client call",
            Help = "Runs a tool for another agent (`avamux mcp serve`), if other agents may have it. Prints {text, isError, files}.",
            Params =
            [
                PluginCommandParam.Arg("tool", "The tool's name.", true), PluginCommandParam.Option("input", "Its input (a JSON object)."),
                PluginCommandParam.Option("cwd", "The agent's folder."), PluginCommandParam.Option("chat", "The chat the agent runs in."),
            ],
            Run = async a =>
            {
                if (!host.ClientsAllowed && a.Str("chat") is not { Length: > 0 }) throw new InvalidOperationException("Other agents may not use avamux's tools (`avamux mcp clients on`).");
                var name = a.Require("tool");
                var offered = host.ToolsFor(new AiToolScope(ToolHost.ClientsScope, a.Str("chat"), a.Str("cwd") ?? "")).FirstOrDefault(t => t.Tool.Name == name)
                    ?? throw new ArgumentException($"avamux does not offer '{name}' to other agents.");
                var input = a.Raw.FirstOrDefault(p => p.Key == "input").Value is JsonObject o ? (JsonObject)o.DeepClone() : Input(a.Str("input"));
                var result = await Run(context, offered.Tool, input, a.Str("cwd"), a.Str("chat"), CancellationToken.None);
                return new JsonObject
                {
                    ["text"] = result.Text, ["isError"] = result.IsError,
                    ["files"] = new JsonArray(result.Files.Select(f => (JsonNode)new JsonObject { ["path"] = f.Path, ["mimeType"] = f.MimeType }).ToArray()),
                };
            },
        });
    }

    private static JsonObject Input(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
        try { return JsonNode.Parse(text) as JsonObject ?? throw new ArgumentException("The input must be a JSON object."); }
        catch (System.Text.Json.JsonException ex) { throw new ArgumentException("The input is not JSON: " + ex.Message); }
    }

    private static Task<AiToolResult> Run(IPluginContext context, AiTool tool, JsonObject input, string? cwd, string? chat, CancellationToken ct) =>
        tool.Run(new AiToolCall
        {
            Input = input, WorkingDirectory = cwd is { Length: > 0 } && Directory.Exists(cwd) ? cwd : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ChatId = chat, StateDirectory = Path.Combine(context.DataDirectory, "client-output"), Cancel = ct,
        });

    private static string Find(ToolHost host, string idOrName)
    {
        var all = host.Snapshot().Servers;
        if (all.ContainsKey(idOrName)) return idOrName;
        return all.FirstOrDefault(s => s.Value.Name.Equals(idOrName, StringComparison.OrdinalIgnoreCase)).Key
            ?? (all.ContainsKey(ExternalServers.Slug(idOrName)) ? ExternalServers.Slug(idOrName) : throw new ArgumentException($"There is no MCP server '{idOrName}' (see `avamux mcp servers`)."));
    }

    private static JsonObject Describe(string id, ServerConfig s, ExternalServers servers) => new()
    {
        ["id"] = id, ["name"] = s.Name, ["on"] = s.Enabled,
        // Never the environment's or headers' values: they are often tokens.
        ["runs"] = s.Url ?? $"{s.Command} {string.Join(' ', s.Args)}".Trim(),
        ["env"] = s.Env.Count == 0 ? null : string.Join(", ", s.Env.Keys),
        ["tools"] = s.Tools.Count, ["running"] = servers.Running(id), ["error"] = servers.Error(id)?.Split('\n')[0],
    };

    private static Dictionary<string, string> Pairs(List<string> items, string what)
    {
        var pairs = new Dictionary<string, string>();
        foreach (var item in items.Where(i => i.Length > 0))
        {
            var eq = item.IndexOf('=');
            if (eq <= 0) throw new ArgumentException($"--{what} takes NAME=value, not '{item}'.");
            pairs[item[..eq].Trim()] = item[(eq + 1)..];
        }
        return pairs;
    }

    /// <summary>The servers an mcp.json lists: { "mcpServers": { "name": { "command", "args", "env", "cwd" } or { "url", "headers" } } }.</summary>
    internal static List<(string Id, ServerConfig Server)> Import(JsonObject? root)
    {
        var found = new List<(string, ServerConfig)>();
        if ((root?["mcpServers"] ?? root?["servers"]) is not JsonObject list) return found;
        foreach (var (name, node) in list)
        {
            if (node is not JsonObject o) continue;
            var s = new ServerConfig
            {
                Name = name, Command = o["command"]?.ToString(), Url = o["url"]?.ToString(), Cwd = o["cwd"]?.ToString(),
                Args = (o["args"] as JsonArray)?.Select(x => x?.ToString() ?? "").ToList() ?? [],
                Env = (o["env"] as JsonObject)?.ToDictionary(p => p.Key, p => p.Value?.ToString() ?? "") ?? [],
                Headers = (o["headers"] as JsonObject)?.ToDictionary(p => p.Key, p => p.Value?.ToString() ?? "") ?? [],
            };
            if (s.Command is null && s.Url is null) continue;
            if (s.Url is not null && o["type"]?.ToString() == "sse") continue; // the old SSE transport is not supported
            found.Add((ExternalServers.Slug(name), s));
        }
        return found;
    }

    /// <summary>A command line split as a shell would, on spaces, with quotes keeping spaces.</summary>
    internal static List<string> Split(string text)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        var any = false;
        foreach (var c in text)
        {
            if (quote is { } q) { if (c == q) quote = null; else current.Append(c); }
            else if (c is '"' or '\'') { quote = c; any = true; }
            else if (char.IsWhiteSpace(c)) { if (current.Length > 0 || any) { words.Add(current.ToString()); current.Clear(); any = false; } }
            else current.Append(c);
        }
        if (current.Length > 0 || any) words.Add(current.ToString());
        if (words.Count == 0) throw new ArgumentException("The command is empty.");
        return words;
    }
}
