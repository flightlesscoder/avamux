using System.Text.Json.Nodes;
using Avamux.Core;
using Avamux.Core.Commands;
using Avamux.Core.Ipc;

namespace Avamux;

/// <summary>Command-line client: parses arguments, sends the command to the running instance, prints the result.</summary>
internal static class Cli
{
    public static async Task<int> RunAsync(string[] args)
    {
        var registry = CommandRegistry.Build(null);
        if (args is ["--version"] or ["-v"] or ["version"])
        {
            Console.WriteLine("avamux " + typeof(AppServices).Assembly.GetName().Version?.ToString(3));
            return 0;
        }
        // An MCP server on stdin/stdout for another agent; it talks to the running avamux for each request.
        if (args is ["mcp", "serve", .. var serveArgs])
        {
            string? chat = null;
            for (var i = 0; i < serveArgs.Length; i++)
                if (serveArgs[i] is "--chat" && i + 1 < serveArgs.Length) chat = serveArgs[++i];
                else if (serveArgs[i] is "-h" or "--help" or "/?")
                {
                    Console.WriteLine("avamux mcp serve [--chat <id>]\n\nAn MCP server on stdin and stdout, for another agent to start: it offers the tools the running avamux lets\nother agents have (avamux mcp clients on) and runs them there. Add it to an agent as a stdio server:\n  claude mcp add avamux -- avamux mcp serve");
                    return 0;
                }
            await McpServe.RunConsoleAsync(new AppPaths().SocketPath, chat, typeof(AppServices).Assembly.GetName().Version?.ToString(3) ?? "0");
            return 0;
        }
        var parsed = CliParser.Parse(registry, args);
        // A command or group avamux does not have may be a plugin's, which only the running app knows: ask it, then
        // parse again. Help over everything asks too, so it lists plugin commands.
        if (parsed.Error is not null || parsed.Help && parsed.Command is null && (parsed.HelpTopic is null || !registry.Groups.Contains(parsed.HelpTopic, StringComparer.OrdinalIgnoreCase)))
        {
            try
            {
                if (await IpcClient.SendAsync(new AppPaths().SocketPath, "app commands", new JsonObject(), TimeSpan.FromSeconds(3)) is { } known
                    && known["ok"]?.GetValue<bool>() == true && known["result"] is JsonArray described)
                {
                    registry.AddDescribed(described);
                    parsed = CliParser.Parse(registry, args);
                }
            }
            catch { /* not running: say what the local commands say */ }
        }
        if (parsed.Error is not null)
        {
            Console.Error.WriteLine(parsed.Error);
            Console.Error.WriteLine();
            Console.Error.Write(CliParser.Help(registry, parsed.HelpTopic));
            return 2;
        }
        if (parsed.Help || parsed.Command is null)
        {
            Console.Write(CliParser.Help(registry, parsed.HelpTopic));
            return 0;
        }

        var cmd = parsed.Command;
        var a = parsed.Args;
        // Paths are relative to where the CLI was run, not to the app's working folder.
        foreach (var key in new[] { "cwd", "file", "out", "dir" })
            if (a[key] is JsonValue v && v.TryGetValue<string>(out var p)) a[key] = Path.GetFullPath(p);
        if (cmd.Name is "media run" && a["file"] is JsonArray mediaFiles)
            a["file"] = new JsonArray(mediaFiles.Select(f => f!.GetValue<string>()).Where(f => f.Length > 0).Select(f => (JsonNode)Path.GetFullPath(f)).ToArray());
        if (cmd.Name is "open" && a["paths"] is JsonArray openPaths)
            a["paths"] = new JsonArray(openPaths.Select(f => f!.GetValue<string>()).Where(f => f.Length > 0).Select(f => (JsonNode)Path.GetFullPath(f)).ToArray());
        // A path given to the recent commands is relative to here too (a number or a name is left as it is).
        if (cmd.Name.StartsWith("recent ", StringComparison.Ordinal) && a["which"] is JsonValue wv && wv.TryGetValue<string>(out var which)
            && !Path.IsPathRooted(which) && !which.StartsWith('~')
            && (which.StartsWith("./", StringComparison.Ordinal) || which.StartsWith("../", StringComparison.Ordinal) || which.Contains('/') && (File.Exists(which) || Directory.Exists(which))))
            a["which"] = Path.GetFullPath(which);
        if (cmd.Name is "browser upload" && a["files"] is JsonArray files)
            a["files"] = new JsonArray(files.Select(f => (JsonNode)Path.GetFullPath(f!.GetValue<string>())).ToArray());
        // The terminal tab this runs in, so browser commands act on the pane beside it.
        if (cmd.Group == "browser" && Environment.GetEnvironmentVariable("AVAMUX_TERMINAL_ID") is { Length: > 0 } tab) a["callerTerminal"] = tab;
        // A split from inside a terminal splits that terminal (its pane), in its folder.
        if (cmd.Name is "terminal split" && Environment.GetEnvironmentVariable("AVAMUX_TERMINAL_ID") is { Length: > 0 } pane) a["callerTerminal"] = pane;
        if (cmd.Name is "repo add" && a["path"] is JsonValue rp && rp.TryGetValue<string>(out var repoPath) && !repoPath.StartsWith('~'))
            a["path"] = Path.GetFullPath(repoPath);
        if (cmd.Name is "terminal new" && !a.ContainsKey("cwd")) a["cwd"] = Environment.CurrentDirectory;
        if (cmd.Name is "wiki write" && !a.ContainsKey("content") && !a.ContainsKey("file") && Console.IsInputRedirected)
            a["content"] = new JsonArray(await Console.In.ReadToEndAsync());

        var paths = new AppPaths();
        JsonObject? response;
        // Media jobs, starts and agent runs can take far longer than the usual five minutes.
        var wait = cmd.Name is "media run" or "ai workloads start" or "ai workloads swap" or "mcp call" or "ai run" or "ai chat send" ? TimeSpan.FromHours(6)
            // `avamux edit --wait` (EDITOR, GIT_EDITOR) waits as long as the editing does.
            : cmd.Name is "edit" && a["wait"] is JsonValue w && w.TryGetValue<bool>(out var waits) && waits ? Timeout.InfiniteTimeSpan
            : (TimeSpan?)null;
        try { response = await IpcClient.SendAsync(paths.SocketPath, cmd.Name, a, wait); }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Could not talk to avamux: " + ex.Message);
            return 3;
        }
        if (response is null && cmd.Name is "open" && a["paths"] is JsonArray toOpen)
        {
            // Not running: start it with the files, as the desktop's "Open with" does.
            var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath ?? "avamux") { UseShellExecute = false };
            start.ArgumentList.Add("--open");
            if (a["as"] is JsonValue how && how.TryGetValue<string>(out var asWhat)) { start.ArgumentList.Add("--as"); start.ArgumentList.Add(asWhat); }
            foreach (var f in toOpen) start.ArgumentList.Add(f!.GetValue<string>());
            System.Diagnostics.Process.Start(start);
            Console.WriteLine("Starting avamux to open " + (toOpen.Count == 1 ? toOpen[0]!.GetValue<string>() : $"{toOpen.Count} files") + ".");
            return 0;
        }
        if (response is null)
        {
            Console.Error.WriteLine("avamux is not running. Start it with `avamux` and try again.");
            return 3;
        }
        if (response["ok"]?.GetValue<bool>() != true)
        {
            Console.Error.WriteLine("Error: " + (response["error"]?.GetValue<string>() ?? "unknown error"));
            return 1;
        }
        var result = response["result"];
        var text = parsed.Json ? JsonUtil.Pretty(result) : CliParser.Format(result);
        if (text.Length > 0) Console.WriteLine(text);
        return 0;
    }
}
