using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Avamux.Plugins;
using static Avamux.Plugins.Mcp.Packs.ToolKit;

namespace Avamux.Plugins.Mcp.Packs;

/// <summary>
/// avamux itself for models: its terminal tabs, its wiki and its browser panes. Each tool runs the avamux command it is
/// named after, so it does what the command line does, with the same checks.
/// </summary>
internal static class AvamuxPacks
{
    public static AiToolPack Terminals(IPluginContext context) => new()
    {
        Id = "terminals", Name = "Terminals", Category = AiToolCategories.Avamux,
        Description = "avamux's terminal tabs: list them, read what they show, type into them, open new ones.",
        Tools =
        [
            new AiTool
            {
                Name = "terminal_list",
                Description = "List avamux's terminal tabs: each one's id, name, folder and what is running in it.",
                Snippet = "List avamux's terminal tabs",
                InputSchema = Schema(),
                Run = call => Command(context, call, "terminal list", []),
            },
            new AiTool
            {
                Name = "terminal_read",
                Description = "Read the text of a terminal tab as it shows it (the end of its scrollback). Use screen=true for only what is on screen now.",
                InputSchema = Schema(("id", "string", "The terminal's id or name (see terminal_list).", true), ("lines", "number", "How many lines from the end (default 200).", false),
                    ("screen", "boolean", "Only the visible screen.", false)),
                Run = call =>
                {
                    var args = Args(call.Input, "id", "lines", "screen");
                    if (!args.ContainsKey("lines") && !Bool(call.Input, "screen")) args["lines"] = 200;
                    return Command(context, call, "terminal read", args, keepEnd: true);
                },
            },
            new AiTool
            {
                Name = "terminal_send",
                Description = "Type text into a terminal tab, as if the user typed it. enter=true presses Enter afterwards (to run a command). keys=true reads ^C as Ctrl+C and \\n, \\t, \\e, \\xHH as those keys. Read the terminal afterwards to see what happened.",
                Snippet = "Type into one of avamux's terminal tabs",
                InputSchema = Schema(("id", "string", "The terminal's id or name (see terminal_list).", true), ("text", "string", "What to type.", true),
                    ("enter", "boolean", "Press Enter afterwards.", false), ("keys", "boolean", "Read ^X as Ctrl+X and backslash escapes as keys.", false)),
                Risk = AiToolRisk.Execute,
                Run = call => Command(context, call, "terminal send", Args(call.Input, "id", "text", "enter", "keys")),
            },
            new AiTool
            {
                Name = "terminal_new",
                Description = "Open a new terminal tab in avamux (the user's shell, in the chat's folder unless cwd says otherwise), and optionally run a command in it. Returns the tab's id, for terminal_read and terminal_send. The user stays where they are.",
                InputSchema = Schema(("command", "string", "A command to run in it (optional).", false), ("name", "string", "The tab's name (optional).", false),
                    ("cwd", "string", "Its folder (default: the chat's).", false)),
                Risk = AiToolRisk.Execute,
                Run = call => Guard(async () =>
                {
                    var args = Args(call.Input, "name");
                    args["cwd"] = Str(call.Input, "cwd") is { Length: > 0 } cwd ? Resolve(call, cwd) : call.WorkingDirectory;
                    args["background"] = true;
                    var opened = await Command(context, call, "terminal new", args);
                    if (opened.IsError || Str(call.Input, "command") is not { Length: > 0 } command) return opened;
                    var id = Id(opened.Text);
                    if (id is null) return opened;
                    var sent = await Command(context, call, "terminal send", new JsonObject { ["id"] = id, ["text"] = command, ["enter"] = true });
                    return sent.IsError ? sent : AiToolResult.Ok($"{opened.Text}\nRunning: {command}");
                }),
            },
        ],
    };

    /// <summary>The "id" in a command's result as <see cref="Format"/> wrote it ("id: t3").</summary>
    private static string? Id(string text) =>
        text.Split('\n').FirstOrDefault(l => l.StartsWith("id: ", StringComparison.Ordinal)) is { } line ? line[4..].Trim() : null;

    public static AiToolPack Wiki(IPluginContext context) => new()
    {
        Id = "wiki", Name = "Wiki", Category = AiToolCategories.Avamux,
        Description = "avamux's wiki: search, read, list and write pages.",
        Tools =
        [
            new AiTool
            {
                Name = "wiki_search",
                Description = "Search the text of the user's wiki pages. Returns each match's page, line and text.",
                Snippet = "Search the user's wiki",
                InputSchema = Schema(("query", "string", "Text to find.", true)),
                Run = call => Command(context, call, "wiki search", Args(call.Input, "query")),
            },
            new AiTool
            {
                Name = "wiki_read",
                Description = "Read a wiki page's markdown.",
                InputSchema = Schema(("path", "string", "The page's path, e.g. Notes/Todo.md (\".md\" optional).", true)),
                Run = call => Command(context, call, "wiki read", Args(call.Input, "path")),
            },
            new AiTool
            {
                Name = "wiki_list",
                Description = "List the wiki's pages and files.",
                InputSchema = Schema(),
                Run = call => Command(context, call, "wiki list", []),
            },
            new AiTool
            {
                Name = "wiki_write",
                Description = "Create or replace a wiki page with markdown, or add to its end with append=true.",
                InputSchema = Schema(("path", "string", "The page's path, e.g. Notes/Todo.md.", true), ("content", "string", "The markdown.", true),
                    ("append", "boolean", "Add to the end instead of replacing.", false)),
                Risk = AiToolRisk.Write,
                Run = call => Guard(async () =>
                {
                    // Through a file, so the text arrives exactly as written (the command reads \n in typed text as a new line).
                    var dir = Path.Combine(call.StateDirectory ?? Path.GetTempPath(), "tool-input");
                    Directory.CreateDirectory(dir);
                    var file = Path.Combine(dir, $"wiki-{Guid.NewGuid():N}.md");
                    await File.WriteAllTextAsync(file, Require(call.Input, "content"), call.Cancel);
                    try
                    {
                        var args = Args(call.Input, "path", "append");
                        args["file"] = file;
                        return await Command(context, call, "wiki write", args);
                    }
                    finally { try { File.Delete(file); } catch (IOException) { } }
                }),
            },
        ],
    };

    public static AiToolPack Browser(IPluginContext context)
    {
        // The pane each chat last opened: what its browser tools act on when they name none.
        var panes = new ConcurrentDictionary<string, string>();
        JsonObject With(AiToolCall call, params string[] keys)
        {
            var args = Args(call.Input, keys);
            if (Str(call.Input, "surface") is { Length: > 0 } s) args["surface"] = s;
            else if (call.ChatId is { } chat && panes.TryGetValue(chat, out var mine)) args["surface"] = mine;
            return args;
        }
        // After acting on the page, a fresh list of what can be clicked or typed into, unless the model says not to.
        JsonObject Acting(AiToolCall call, params string[] keys)
        {
            var args = With(call, keys);
            args["snapshot-after"] = call.Input["snapshot_after"] is null || Bool(call.Input, "snapshot_after");
            return args;
        }
        var surface = ("surface", "string", "The browser pane (b1, b2 …; default: the one this chat opened last).", false);
        var target = ("target", "string", "The element: a ref from browser_snapshot (e5), a CSS selector, text=…, or an XPath.", true);
        var after = ("snapshot_after", "boolean", "Then return a fresh snapshot of what can be clicked or typed into (default true).", false);
        return new AiToolPack
        {
            Id = "browser", Name = "Browser", Category = AiToolCategories.Avamux,
            Description = "avamux's browser panes: open pages, read them as an accessibility tree, click, type, take screenshots.",
            Tools =
            [
                new AiTool
                {
                    Name = "browser_open",
                    Description = "Open a page in a new avamux browser pane and wait for it to load. Returns the pane's id; the other browser tools act on it from then on.",
                    Snippet = "Open a web page in an avamux browser pane (then browser_snapshot, browser_click …)",
                    Guidelines = ["Browser tools: browser_snapshot gives refs (e1, e2 …) to pass to browser_click, browser_fill and the others; take a new snapshot when the page changes"],
                    InputSchema = Schema(("url", "string", "The address (example.com, localhost:3000, a file path, or words to search for).", true),
                        ("window", "boolean", "In a window of its own instead of beside a terminal tab.", false)),
                    Risk = AiToolRisk.Network,
                    Run = call => Guard(async () =>
                    {
                        var result = await Command(context, call, "browser open", Args(call.Input, "url", "window"));
                        if (!result.IsError && Id(result.Text) is { } id && call.ChatId is { } chat) panes[chat] = id;
                        return result;
                    }),
                },
                new AiTool
                {
                    Name = "browser_goto",
                    Description = "Go to an address in a browser pane and wait for it to load.",
                    InputSchema = Schema(("url", "string", "The address.", true), surface, after),
                    Risk = AiToolRisk.Network,
                    Run = call => Command(context, call, "browser goto", Acting(call, "url")),
                },
                new AiTool
                {
                    Name = "browser_list",
                    Description = "List the open browser panes: id, address and title.",
                    InputSchema = Schema(),
                    Run = call => Command(context, call, "browser list", []),
                },
                new AiTool
                {
                    Name = "browser_snapshot",
                    Description = "The page as an accessibility tree, with refs (e1, e2 …) to act on. By default only what can be clicked or typed into; full=true for all of it (text included).",
                    InputSchema = Schema(("full", "boolean", "The whole tree, text included.", false), ("selector", "string", "Only this part of the page (CSS selector or ref).", false), surface),
                    Run = call =>
                    {
                        var args = With(call, "selector");
                        if (!Bool(call.Input, "full")) args["interactive"] = true;
                        return Command(context, call, "browser snapshot", args);
                    },
                },
                new AiTool
                {
                    Name = "browser_click",
                    Description = "Click an element in the page.",
                    InputSchema = Schema(target, surface, after),
                    Risk = AiToolRisk.Execute,
                    Run = call => Command(context, call, "browser click", Acting(call, "target")),
                },
                new AiTool
                {
                    Name = "browser_fill",
                    Description = "Set the text of a field, replacing what is there (no text clears it).",
                    InputSchema = Schema(target, ("text", "string", "The text.", false), surface, after),
                    Risk = AiToolRisk.Execute,
                    Run = call => Command(context, call, "browser fill", Acting(call, "target", "text")),
                },
                new AiTool
                {
                    Name = "browser_type",
                    Description = "Type text key by key into an element (or the focused one), for fields that react to each key.",
                    InputSchema = Schema(("target", "string", "Where to type (default: the focused element).", false), ("text", "string", "The text.", true),
                        ("clear", "boolean", "Empty the field first.", false), surface, after),
                    Risk = AiToolRisk.Execute,
                    Run = call => Command(context, call, "browser type", Acting(call, "target", "text", "clear")),
                },
                new AiTool
                {
                    Name = "browser_press",
                    Description = "Press keys in the page: Enter, Tab, Escape, ArrowDown, Control+a, or several separated by spaces (\"Tab Tab Enter\").",
                    InputSchema = Schema(("key", "string", "The key or keys.", true), ("target", "string", "Focus this element first (optional).", false), surface, after),
                    Risk = AiToolRisk.Execute,
                    Run = call => Command(context, call, "browser press", Acting(call, "key", "target")),
                },
                new AiTool
                {
                    Name = "browser_get",
                    Description = "Read something from the page: text, html, value, attr (with attr), count, box, styles, url or title, of an element or of the whole page.",
                    InputSchema = Schema(("what", "string", "text, html, value, attr, count, box, styles, url or title.", true), ("target", "string", "The element (default: the whole page).", false),
                        ("attr", "string", "For attr: the attribute's name.", false), surface),
                    Run = call => Command(context, call, "browser get", With(call, "what", "target", "attr")),
                },
                new AiTool
                {
                    Name = "browser_screenshot",
                    Description = "A picture of the page, to look at. full=true for the whole page rather than what is in view.",
                    InputSchema = Schema(("full", "boolean", "The whole page, not just what is in view.", false), surface),
                    Run = call => Guard(async () =>
                    {
                        var dir = Path.Combine(call.StateDirectory ?? Path.GetTempPath(), "tool-output");
                        Directory.CreateDirectory(dir);
                        var args = With(call, "full");
                        args["out"] = Path.Combine(dir, $"browser-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.png");
                        var result = await Command(context, call, "browser screenshot", args);
                        if (result.IsError) return result;
                        var file = result.Text.Trim();
                        return File.Exists(file)
                            ? new AiToolResult { Text = $"Screenshot of the page [{file}]", Files = [new AiAttachment(file, "image/png", Path.GetFileName(file))] }
                            : AiToolResult.Error("The screenshot was not saved.");
                    }),
                },
            ],
        };
    }
}
