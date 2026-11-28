# MCP tools

MCP tools gives models tools in AI Chat's [avamux](ai-chat.md#avamux) harness: files and a shell, as
[pi](https://github.com/badlogic/pi-mono) has them, the web, AI workloads, avamux's own terminals, wiki and browser, a
way to ask you questions, and any tools other plugins add. It decides which tools each chat
gets, and how: each category, pack and tool is on (used freely), ask (you are asked each time) or off.

It is **not installed with avamux**. It comes ready to install: **Settings → Plugins → Ready to install**, or

```sh
avamux plugin install mcp
```

Until it is installed and switched on, none of it is loaded and models get no tools from avamux. avamux chats are then
plain conversations.

## The tools

| Category | Pack | Tools | |
|---|---|---|---|
| Files | Files | `read`, `write`, `edit`, `ls`, `find`, `grep` | `read` pages through long files (2000 lines or 50 KB at a time) and hands pictures to the model as pictures. `edit` makes exact replacements, several in one call; each must match one place in the file. `find` and `grep` use ripgrep and respect `.gitignore`. |
| Shell | Shell | `bash` | Runs in the chat's folder, with errors and output together. It keeps the last 2000 lines or 50 KB, and saves the whole output to a file when it cuts any. `timeout` is in seconds. |
| Web | Web | `fetch`, `web_search` | `fetch` gives a page's main part as markdown (no scripts, menus or footers; links made absolute), text and JSON as they are, and pictures as pictures. Long pages come in parts, like `read` (`offset`). `web_search` asks DuckDuckGo, or your SearXNG server when one is [set](#options). |
| Workloads | Workloads | `workloads`, `workload_info`, `workload_logs`, `model_profiles`, `model_files`, `gpu_memory`, `workload_check`, `workload_start`, `workload_stop` | What runs on the [AI Workloads](ai-workloads.md) page, its logs, the profiles and model files, GPU memory; and starting (a swap) or stopping a server. `workload_check` says what a start would stop, without changing anything. |
| avamux | Terminals | `terminal_list`, `terminal_read`, `terminal_send`, `terminal_new` | avamux's terminal tabs: read what one shows, type into it (`enter` runs it), open a new one in the chat's folder, with a command if given. You stay where you are. |
| avamux | Wiki | `wiki_search`, `wiki_read`, `wiki_list`, `wiki_write` | The [wiki](wiki.md). `wiki_write` replaces a page, or adds to its end with `append`. |
| avamux | Browser | `browser_open`, `browser_goto`, `browser_list`, `browser_snapshot`, `browser_click`, `browser_fill`, `browser_type`, `browser_press`, `browser_get`, `browser_screenshot` | avamux's [browser panes](browser-panes.md). `browser_snapshot` lists what can be clicked or typed into, with refs (`e5`) to act on; acting returns a fresh one. The tools act on the pane the chat opened last unless they name one. `browser_screenshot` hands the model a picture. |
| Media | Media | `generate_image`, `edit_image`, `generate_video`, `speak`, `transcribe_audio`, `describe_image`, `read_receipt` | [Media](media.md) jobs on avamux's workloads; what they make comes back as files (pictures as pictures). |
| Conversation | Conversation | `ask_user`, `notify` | `ask_user` puts a question card in the chat (options as buttons, and room for your own answer) and waits for you. `notify` shows a notification. |

They take the same inputs and keep the same limits as pi's tools where pi has them, with the same descriptions, so
prompts and models that do well with pi do well here. The avamux and workloads tools each run the
[command](cli.md) of the same name, so they do what the command line does, with the same checks.

Other plugins add packs of their own (see [For plugins](#for-plugins)).

## On, ask or off

Every category, pack and tool is **on**, **ask** or **off**, and you decide which:

| Mode | What happens |
|---|---|
| On | The model uses it freely. |
| Ask | Each use waits in the chat for **Allow**, **Allow for this chat**, or **Deny** (with a reason the model is told). Allow for this chat sets the tool to on for that chat, where its Tools list shows it. |
| Off | It is not offered at all. |

Until you choose, reads (`read`, `ls`, `find`, `grep`, the wiki and workload lists, browser snapshots, `ask_user`) are
on and everything else asks: writes, the shell, typing into terminals and pages, the web, and starting or stopping
servers. Destructive tools (a reboot,
deleting a rule) are marked "cannot be undone", whatever you set them to. A provider with full access
(`avamux ai provider set avamux --full-access true`) uses everything that would ask without asking.

`avamux ai chat requests <chat>` lists what a chat waits for, and `avamux ai chat answer <chat> <request> allow |
allow-chat | deny [--reason …]` answers it.

## Which tools a chat gets, and how

Tools come in **categories** (files, shell, web, media, workloads, avamux, conversation, network, external servers), each
category in **packs**, and each pack has **tools**. Any of these can be set to on, ask or off at three levels:

- **avamux-wide**: Settings → Plugins → MCP tools.
- **For a provider**: `avamux mcp set <key> on|ask|off --provider <id>`.
- **For one chat**: the **Tools** button in the chat's header (avamux chats only). It has **All** (Off, Ask, On for
  everything) and **Reset** (back to what the provider and avamux say), and works before the chat's first message.

For each tool, the narrowest level that says anything decides: the chat, then the provider, then avamux-wide (unless a
[profile](#profiles) is in force, which takes the place of the provider and avamux-wide settings). Within a level, the
most specific setting decides: the tool, then its pack, then its category. So "shell off avamux-wide, but `bash` on
ask for this chat" works.

- Setting a category or pack sets all of its tools at that level.
- A category or pack whose tools differ shows as mixed.
- Clicking the chosen mode again on something set at that level goes back to what it would be otherwise.

```sh
avamux mcp status                          # packs, how many tools are offered, what is set
avamux mcp tools [--provider p] [--chat c] # every category, pack and tool, and its mode
avamux mcp set category:shell off          # avamux-wide
avamux mcp set tool:write on               # write freely, without asking
avamux mcp set tool:bash ask --chat 20261127-211538-2dc236
avamux mcp set pack:files default --provider avamux   # back to what avamux-wide says
```

The settings are kept in `plugin-data/mcp/config.json` in the data folder.

## Profiles

A profile is a named set of tools, each on, ask or off: "Read only", "Coding", "Networking and network
troubleshooting". While a profile is in force for a chat, it says exactly which tools the chat gets and how, whatever
the settings above say. The chat's own settings still change single tools on top of it.

A profile names tools (`tool:read`), packs (`pack:files`) or whole categories (`category:network`), each with a mode, or
with none for the tool's own default (reads on, the rest ask). Anything it does not name is off. A profile that names a
category also gets tools added to that category later.

Which profile is in force, from the narrowest level:

1. **The chat's**: chosen at the top of its Tools list. This works before the first message too, and the choice stays
   with the chat. "No profile" there means the settings decide, even when the provider or avamux has a profile.
2. **The provider's**: `avamux mcp use <profile> --provider <id>`.
3. **avamux's default** for new chats: Settings → Plugins → MCP tools ("New chats use"), or `avamux mcp use <profile>`.

New setups start with three profiles, which can be changed or removed: **Read only** (read, ls, find, grep, the web,
reading the wiki, and `ask_user`), **Coding** (files, the shell and `ask_user`) and **No tools**.

To make one:
- **Settings → Plugins → MCP tools → New profile…**: a name, a line about it, and Off / Ask / On for each category,
  pack and tool.
- **Save as profile…** in a chat's Tools list: saves the tools the chat has now, each as on or ask, and gives the chat
  that profile.
- The command line, as below.

```sh
avamux mcp profiles
avamux mcp profile add "Networking and network troubleshooting" \
  --tools category:network=on,bash=ask,read,category:web --description "Routers, gateways, pings and lookups"
avamux mcp use "Read only" --chat 20261127-211538-2dc236   # none: no profile; default: follow the provider, then avamux
avamux mcp use coding --provider avamux
avamux mcp profile remove "No tools"
```

## Options

What the tools themselves are set up with: Settings → Plugins → MCP tools, or the command line.

| Option | What it is |
|---|---|
| `searxngUrl` | A [SearXNG](https://docs.searxng.org) server for `web_search` (`http://localhost:8888`), with JSON output on (`search.formats` in its `settings.yml`). Without one, `web_search` asks DuckDuckGo. |

```sh
avamux mcp option                                   # every option and its value
avamux mcp option searxngUrl http://localhost:8888
avamux mcp option searxngUrl ""                     # back to DuckDuckGo
```

## External MCP servers

Any MCP server can add its tools: a program that speaks MCP on stdin and stdout, or an address (MCP's streamable
HTTP). Its tools are offered under **External**, as a pack of their own, and are on, ask or off like any other. Until
the server says otherwise, each asks first; a tool it marks read-only is on, one it marks destructive is marked
"cannot be undone".

- avamux starts the server once when you add it, to learn its tools, and keeps the list.
- After that it starts only when a chat calls one of its tools, and stops after 10 idle minutes, when it is removed or
  switched off, and when the plugin is switched off.
- It runs among the plugin's programs, so nothing outlives avamux.
- Pictures it returns are shown to the model; other files are saved for the model's other tools.

Add them in **Settings → Plugins → MCP tools → Add server…**, or:

```sh
avamux mcp server add Everything --command "npx -y @modelcontextprotocol/server-everything"
avamux mcp server add GitHub --command "npx -y @modelcontextprotocol/server-github" --env 'GITHUB_TOKEN=${GITHUB_TOKEN}'
avamux mcp server add Docs --url https://example.com/mcp --header 'Authorization=Bearer ${DOCS_TOKEN}'
avamux mcp server import ~/.claude.json      # the servers an mcp.json lists ({"mcpServers": {…}})
avamux mcp servers                           # each one, its tools, whether it runs now
avamux mcp server refresh GitHub             # learn its tools again
avamux mcp server set GitHub off             # or on
avamux mcp server stop GitHub && avamux mcp server remove GitHub
avamux mcp call echo '{"text":"hi"}'         # run any tool from the command line
```

`${NAME}` (or `${NAME:-default}`) takes the value from avamux's environment, so tokens need not be written into the
settings. The settings file (`plugin-data/mcp/config.json`) is readable by you alone, and `mcp servers` shows only the
names of a server's environment variables, never their values. The old SSE transport is not supported.

## Other agents: avamux mcp serve

`avamux mcp serve` is an MCP server on stdin and stdout, for another agent to start. It offers avamux's tools and runs
them in the running avamux, through its socket, so avamux itself listens on nothing new.

- **Claude Code chats in AI Chat**: tick **Use avamux's tools** in the provider's settings, or
  `avamux ai provider set claude-code --avamux-tools true`. Its chats then get avamux's tools, and asks for them come up
  as Claude Code's own permission cards.
- **Any other agent**: switch it on with `avamux mcp clients on`, or **Let other agents use avamux's tools** in
  Settings, then add it to the agent:

```sh
avamux mcp clients on
claude mcp add avamux -- avamux mcp serve
```

Other agents get the tools switched on for the provider `mcp-clients`. They start without files, the shell and the
conversation tools (they have their own files and shell, and avamux cannot ask you for them):

```sh
avamux mcp clients                                   # on or off, and how many tools
avamux mcp set category:avamux on --provider mcp-clients
avamux mcp set pack:browser off --provider mcp-clients
```

## Instructions and skills

When a chat has tools, the harness builds its system prompt the way pi does: the tools with a line each, guidelines,
then the project's instructions and skills.

- **Instructions**: `AGENTS.md` (or `CLAUDE.md` where a folder has no `AGENTS.md`). They are read from avamux's
  `ai/AGENTS.md` in the data folder, from pi's `~/.pi/agent/AGENTS.md`, and from every folder from the root down to the
  chat's folder.
- **Skills**: folders with a `SKILL.md` whose front matter has a `name` and a `description`. They are read from
  `~/.pi/agent/skills`, `~/.agents/skills` and `~/.claude/skills`, and from `.pi/skills`, `.agents/skills` and
  `.claude/skills` in the chat's folder and every folder above it. The model is told each skill's name and description,
  and reads the file when a task matches.

## For plugins

A plugin adds tools with `context.AddToolPack(AiToolPack)` (in `Avamux.Plugin.Abstractions/Tools.cs`). The plugin only
needs the abstractions, never this plugin's DLL. Its packs are offered while MCP tools is installed and on, and cost
nothing otherwise.

```csharp
context.AddToolPack(new AiToolPack
{
    Id = "router", Name = "Router", Category = AiToolCategories.Network,
    Tools =
    [
        new AiTool
        {
            Name = "router_info", Description = "Model, firmware and connection state of the router.",
            InputSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            Risk = AiToolRisk.Read,
            Run = async call => AiToolResult.Ok(await ReadRouterAsync(call.Cancel)),
        },
    ],
});
```

- A tool gets its input as JSON, the chat's working folder, a folder for files it makes, a cancellation token, a
  way to report progress, and `AskUser`, which puts questions in the chat and waits for the answers (null where there
  is no chat).
- It returns text, and optionally files. Pictures among the files are shown to the model.
- When two packs have a tool of the same name, the later one is offered, and switched, as `<pack>_<name>`.
