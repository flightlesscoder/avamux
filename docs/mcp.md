# MCP tools

MCP tools gives models tools in AI Chat's [avamux](ai-chat.md#avamux) harness: files and a shell, as
[pi](https://github.com/badlogic/pi-mono) has them, and any tools other plugins add. It decides which tools each chat
gets, and the chat asks you before risky ones run.

It is **not installed with avamux**. It comes ready to install: **Settings → Plugins → Ready to install**, or

```sh
avamux plugin install mcp
```

Until it is installed and switched on, none of it is loaded and models get no tools from avamux. avamux chats are then
plain conversations.

## The tools

| Pack | Tools | |
|---|---|---|
| Files | `read`, `write`, `edit`, `ls`, `find`, `grep` | `read` pages through long files (2000 lines or 50 KB at a time) and hands pictures to the model as pictures. `edit` makes exact replacements, several in one call; each must match one place in the file. `find` and `grep` use ripgrep and respect `.gitignore`. |
| Shell | `bash` | Runs in the chat's folder, with errors and output together. It keeps the last 2000 lines or 50 KB, and saves the whole output to a file when it cuts any. `timeout` is in seconds. |

They take the same inputs and keep the same limits as pi's tools, with the same descriptions, so prompts and models
that do well with pi do well here.

Other plugins add packs of their own (see [For plugins](#for-plugins)).

## Asking first

Every tool says how much it can change:

| Risk | Tools | What happens |
|---|---|---|
| Read | `read`, `ls`, `find`, `grep` | Runs. |
| Write, execute, network, admin | `write`, `edit`, `bash`, … | Asks in the chat: **Allow**, **Allow for this chat**, or **Deny** with a reason the model is told. Runs without asking when the provider has full access (`avamux ai provider set avamux --full-access true`). |
| Destructive | a reboot, deleting a rule … | Asks every time, even with full access. |

`avamux ai chat requests <chat>` lists what a chat waits for, and `avamux ai chat answer <chat> <request> allow |
allow-chat | deny [--reason …]` answers it.

## Which tools a chat gets

Tools come in **categories** (files, shell, web, media, workloads, avamux, conversation, network, external), each
category in **packs**, and each pack has **tools**. Any of these can be switched off or on at three levels:

- **avamux-wide**: Settings → Plugins → MCP tools.
- **For a provider**: `avamux mcp set <key> on|off --provider <id>`.
- **For one chat**: the **Tools** button in the chat's header (avamux chats only).

For each tool, the narrowest level that says anything decides: the chat, then the provider, then avamux-wide. Within a
level, the most specific switch decides: the tool, then its pack, then its category. So "shell off avamux-wide, but
`bash` on for this chat" works. Anything nobody switched is on.

```sh
avamux mcp status                          # packs, how many tools are on, what is switched
avamux mcp tools [--provider p] [--chat c] # every category, pack and tool, and whether it is on
avamux mcp set category:shell off          # avamux-wide
avamux mcp set tool:bash on --chat 20261127-211538-2dc236
avamux mcp set pack:files default --provider avamux   # back to what avamux-wide says
```

The switches are kept in `plugin-data/mcp/config.json` in the data folder.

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

- A tool gets its input as JSON, the chat's working folder, a folder for files it makes, a cancellation token, and a
  way to report progress.
- It returns text, and optionally files. Pictures among the files are shown to the model.
- When two packs have a tool of the same name, the later one is offered as `<pack>_<name>`.
