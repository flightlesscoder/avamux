# avamux

Terminals, watches, events, a dashboard, logs, a wiki and git repositories in one Avalonia window, with a CLI
that can do everything the window can. Runs on Linux and macOS.

![avamux: terminals with a browser pane, the wiki, Git Activity and the disk map, in three of its themes](docs/screenshots/avamux-overview.png)

## Build and run

```sh
dotnet build
dotnet run --project src/Avamux          # start the app (a second start just brings the first to the front)
dotnet test                              # core tests, and UI tests run headless
```

`scripts/install-linux.sh` installs a release build with a menu entry; on a Mac, `scripts/install-mac.sh` builds and
installs `avamux.app`.

Linux needs WebKitGTK 4.1 (`libwebkit2gtk-4.1`). macOS uses the system WKWebView.

The built executable is `src/Avamux/bin/Debug/net10.0/avamux`. Put it (or a `dotnet publish` output) on your `PATH`
to use the CLI as `avamux`. The load tests, the startup suite and the other opt-in tests are described in
[Development](docs/development.md).

## What is in it

| Page | What it does |
|---|---|
| [Terminals](docs/terminals.md) | Tabbed terminals on a real pty, with split panes, tabs in their own windows, and a marker on each tab for what it is doing, down to an AI agent waiting for input. |
| [Browser panes](docs/browser-panes.md) | A real web view beside any terminal tab, with an inspector, for you and for the agent in that terminal, which drives it with `avamux browser …`. |
| [Wiki](docs/wiki.md) | Markdown pages with a live preview, `[[links]]`, `#tags`, pictures, daily notes, previews of almost any file, and the wiki's own history in git. |
| [Repositories](docs/repositories.md) | Changes, history, branches and pull requests for your git repositories. Stage files, hunks or single lines. |
| [Merge tool](docs/merge-tool.md) | Resolve merge, rebase, cherry-pick and revert conflicts in a three-way view, or in your own editor. |
| [Git Activity](docs/git-activity.md) | Heatmaps, leaderboards and AI use across hundreds of repositories: GitHub and Azure DevOps organisations, folders of clones. |
| [Events](docs/events.md) | Timers, scheduled scripts and a calendar of repeating events, each able to run a script when it starts and ends. |
| [Watching](docs/watches.md) | Periodic checks (pull requests, work items, pipelines, any script) with a status, a summary and a list of items. |
| [Dashboard](docs/dashboard.md) | Your own HTML, CSS and JavaScript page, which can run any avamux command. |
| [Search](docs/search.md) | One box over wiki pages, tags, events, watches, terminals, repositories, logs and settings. |
| [Logs](docs/logs.md) | App logs, crash reports, the scrollback of ended terminals and script output, kept within size and age limits. After a crash, the next start shows the report, to [report on GitHub](docs/troubleshooting.md#the-crash-dialog) or save. |
| [System](docs/system.md) | CPU, memory, GPUs, network and volumes, and a treemap of what takes the space on any disk. |
| [Caffeine](docs/caffeine.md) | Keeps the computer awake: until you stop it, for a while, or while terminals are busy. |
| [C# Interactive](docs/csharp-interactive.md) | A C# prompt inside the running app, beside a screen of live controls built from your code and XAML. |
| [AI Chat](docs/ai-chat.md) | Conversations with coding agents (Claude Code, pi and others): thinking, tool calls, permission requests, pictures, and replies read aloud. Help chats answer questions about avamux itself, on a model of yours. |
| [Speech](docs/speech.md) | Replies and text read aloud: Kokoro, or a voice already on the computer (the Mac's `say` with its Premium voices, Windows' voices, speech-dispatcher, eSpeak NG, Piper …). |
| [AI recipes](docs/ai-recipes.md) | How to get things done with the AI features: pictures from a description, edits, removing things, making pictures larger, reference pictures, transcripts, voices, music, choosing a chat model. |
| [Media](docs/media.md) | Media chats in AI Chat: pictures, video, speech, transcription, vision and receipts on your own models (sd-server, whisper, speech servers, vision models), with players for what they make. |
| [AI Workloads](docs/ai-workloads.md) | Every model server, coding agent and AI job on the machine: start, stop and swap model servers and see why one failed. |
| [AI Actions](docs/ai-actions.md) | Right-click actions in the wiki and terminals: add tags, summarise, rewrite, ask about a page or folder. |
| [Startup](docs/startup.md) | What runs when you log in, on Linux (autostart entries, systemd services, Plasma scripts, cron) and macOS (launch agents, login items): switch entries on and off, add your own, start avamux at login, and take snapshots to see later what was added or changed. |
| [Dock](docs/dock.md) | What is pinned to the dock or taskbar (KDE Plasma, GNOME, macOS), with its icons: reorder, edit, replace, where it sits, its size and hiding, with a backup before every change; launchers for any command. |
| [Ports](docs/ports.md) | What is listening on which port: the program, who started it, its service or container, and whether the network can reach it. Look it up, kill it or its whole tree, stop its service, or ask AI about it. |
| [MCP tools](docs/mcp.md) | Tools for models in AI Chat's avamux harness: files and a shell (as pi has them), the web, AI workloads, avamux's terminals, wiki and browser, questions to you, and tools from other plugins; each on, ask or off, avamux-wide, per provider, per chat or by profile. A plugin to install when you want it. |
| [Data](docs/data.md) | Database connections (SQLite, PostgreSQL, SQL Server, MySQL, MongoDB, Redis), a query editor beside the schema, C# snippets against a connection, results to sort, copy and export. A plugin to install when you want it. |
| [avim](docs/avim.md) | Neovim on a page of its own, with your config and plugins (LazyVim included), drawn as a GUI draws it: colours, undercurl, cursor shapes, fonts, the mouse, and pictures (`vim.ui.img`, snacks.nvim, pets.nvim); your keys go to nvim. A plugin to install when you want it. |
| [Editors](docs/editors.md) | Which editor each place that edits text uses: the built-in one, or avim (Neovim) once installed; `avamux edit --wait` as your `EDITOR` and `GIT_EDITOR`, in avamux's terminals too. |
| [Opening files](docs/opening-files.md) | Open any file or folder from inside avamux (the Open button, the palette, files dropped on it), each the way its kind opens, and a list of what you opened lately, wiki pages included; optionally on the system's recent files too. |
| [Open with avamux](docs/open-with.md) | avamux in your file manager's (or Finder's) Open with, for the kinds of file you choose, each opened the way you choose: folders in a terminal, patches applied to a repository, calendar files imported into Events, and more. |
| [Custom pages](docs/custom-pages.md) | Your own entries in the navigation: a terminal running one command, a web page, or a .NET plugin. |
| [Themes](docs/themes.md) | Built-in themes, theme files in YAML or JSON, a live theme editor, a neon glow and sounds. |

When something goes wrong: [Troubleshooting](docs/troubleshooting.md). Also: the [window itself](docs/window.md) (navigation, the boss screen), [the command palette and which-key](docs/command-palette.md) and every
[keyboard shortcut](docs/keyboard-shortcuts.md).

## The CLI

Everything the window does can be done from a shell, a script, the dashboard or an agent:

```sh
avamux /?                                         # help; also per group (avamux terminal /?) and per command
avamux terminal new --name build -- dotnet watch
avamux event timer 25m Focus --run "notify-send done"
avamux wiki today
avamux browser open localhost:3000 && avamux browser snapshot -i
avamux settings list --json                       # --json on any command for machine-readable output
```

See [CLI](docs/cli.md) for how it reaches the running app and what each group of commands covers.

## Configuration

Settings are JSON files layered from `~/avamux.json` down to `./avamux.local.json` in the folder avamux was started
in; a file only needs the keys it changes. Settings in the app shows every key and where its value comes from.
[Configuration](docs/configuration.md) has the layering, every setting with its default, and what lives in the data
folder.

## Extending avamux

- [Plugins](docs/plugins.md): .NET class libraries that add menu items, watch kinds, AI providers, workload sources
  and settings panels.
- [Custom pages](docs/custom-pages.md): pages built by a plugin, a web page or a terminal command.
- [Watches](docs/watches.md#script-watches): any script that prints a little JSON.
- [Dashboard](docs/dashboard.md): HTML and JavaScript that calls `avamux.command(…)`.

## License

avamux is licensed under the [Mozilla Public License 2.0](LICENSE). Copyright (c) 2026 Flightless Coder.

In short: you may use, change and share avamux, also inside other software. If you distribute a changed copy,
the files of avamux you changed stay under the MPL and their source must be available. Your own files (a plugin, a
program that uses avamux) can use any licence. avamux comes as is, without any warranty; see the licence for the
exact terms. Third-party components and their licences are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
