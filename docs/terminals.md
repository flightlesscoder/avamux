# Terminals

Tabbed terminals: xterm.js on a real pty, one tab per shell or program, with split panes, tabs that move to their
own windows, and a browser that can sit beside each tab.

## Tabs

A tab shows what is running in it, or a name you give it (double-click the tab, Enter to keep it, Esc to cancel), and
a marker for what the terminal is doing:

| Marker | Meaning |
|---|---|
| idle | At the prompt. |
| running | A command is running. |
| agent working | An AI agent is running and printing. |
| agent waiting | An AI agent has gone quiet: it is probably waiting for you. |
| ended | The program has exited (seen when `terminal.closeTabOnExit` is off). |

An agent is any program named in `terminal.agentProcesses` (Claude Code, Codex, Gemini, aider, opencode, goose, pi
and others to begin with). One that has printed nothing for `terminal.agentIdleSeconds` (3) is taken to be waiting
for input. Unless that tab is the one in front of you, avamux then plays the theme's `agent-waiting` sound and shows
a notification (`terminal.notifyAgentWaiting`), so you can work elsewhere and come back when the agent needs you.

Tabs can be moved to their own window and back: right-click the tab, or use the button at the end of the tab strip.

When a program ends, its tab closes (`terminal.closeTabOnExit`), and its scrollback is saved to the
[Logs](logs.md) page (`terminal.preserveDeadSessions`), so nothing it printed is lost.

## Profiles

A profile is a way to start a tab: a shell (zsh, pwsh, fish), ssh to a host, a container, any program. The arrow
beside the new-tab button lists them, Ctrl+Shift+1…9 starts the first nine, and the command palette has a "New
Terminal: …" for each. Ctrl+Shift+T and + start the default one (`terminal.defaultProfile`, else the first). With no
profiles, tabs start your shell, as they always did.

Settings → Terminal → Profiles adds, edits, reorders and removes them, and **Add Found…** turns a shell installed here
(from `/etc/shells` and the `PATH`), a distrobox or toolbox container, or a coding agent into a profile. The new-tab
menu offers those by itself too (`terminal.detectProfiles`): the shells and containers under "Found on this
computer", and the coding agents installed (Claude Code, Codex, Gemini CLI, opencode, Aider and others, from the
`PATH` or where their installers put them, such as `~/.local/bin`) under "Coding agents".

| Field | What it is |
|---|---|
| `name` | Shown in the menu; what `--profile` takes. |
| `shell` | The program to start. Empty: `terminal.shell`, else `$SHELL`. |
| `args` | Its arguments. Empty for bash, zsh and fish: a login shell. |
| `command` | A command line the program runs (`program -c "…"`, a login shell for bash, zsh and fish): `ssh me@host`. The tab ends when it does. |
| `cwd` | Folder to start in; `~` is the home folder. |
| `env` | Environment variables for the tab. `$NAME`, `${NAME}` and a leading `~` are expanded. |
| `color` | A colour that marks its tabs (`#3fb950`). |
| `fontFamily`, `fontSize`, `background`, `foreground` | A look of its own. Empty follows the terminal settings and the theme. |
| `platform` | `linux` or `macos` to offer it on one system only, so a shared settings file can hold both. |

Profiles are settings, so a folder's `avamux.json` can have profiles of its own:

```json
{
  "terminal": {
    "defaultProfile": "Zsh",
    "profiles": [
      { "name": "Zsh", "shell": "/usr/bin/zsh" },
      { "name": "Work server", "command": "ssh me@example.com", "color": "#d29922", "background": "#1a1206" },
      { "name": "PowerShell", "shell": "pwsh", "args": ["-NoLogo"], "env": { "POWERSHELL_TELEMETRY_OPTOUT": "1" } },
      { "name": "Dev box", "command": "distrobox enter dev", "cwd": "~/projects", "platform": "linux" }
    ]
  }
}
```

## Split panes

Right-click → **Split Right** / **Split Down** starts a terminal beside or below the one you are typing in, in the same
folder, as a pane of the same tab.

- Drag the dividers between panes to resize them; double-click one to even them out.
- Panes without the keyboard are dimmed. The tab shows the pane you last typed in and how many panes it has.
- The tab's menu can even the panes out, move one to a tab of its own, or close one.
- Closing the tab closes all its panes; Ctrl+Shift+W in a pane closes just that pane.

`avamux terminal split [id] [--down]` does the same from the command line. Run inside a terminal, it splits that one.

## Keys

| Keys | What they do |
|---|---|
| Ctrl+Shift+T | New tab (the default profile) |
| Ctrl+Shift+1…9 | New tab from that profile of the new-tab menu |
| Ctrl+Shift+W | Close the tab (in a split tab: the pane you are typing in) |
| Ctrl+PageUp / Ctrl+PageDown | Previous / next tab |
| Ctrl+Shift+C, Ctrl+Insert | Copy |
| Ctrl+Shift+V, Shift+Insert | Paste |
| Ctrl+Shift+L | Open the browser beside this tab, or show and hide it |
| Ctrl+Click on a link | Open it in the tab's browser pane (or the other way round, see [Browser panes](browser-panes.md#links-from-terminals)) |

Every other key combination goes to the program, so terminal programs keep their own shortcuts. On macOS ⌘C and ⌘V
copy and paste too.

## Output and flow control

A program that writes faster than the view can show waits for it, as in any terminal. Ctrl+C therefore stops the
screen at once, instead of leaving it scrolling through a backlog for seconds after the program has gone.
`avamux terminal stats <id>` shows how far behind a view is and how long recent key presses took to reach the screen.

## The look

Terminals follow the theme unless `terminal.background` / `terminal.foreground` are set.

**CRT.** `terminal.crt` gives the view an old monitor's look: scanlines, glowing text and darkened corners, at
`terminal.crtIntensity` (0 to 100), with an optional `terminal.crtFlicker`. The glow is `terminal.crtGlow`:

| Value | Look | Cost |
|---|---|---|
| `fast` (default) | One soft halo over the text, in the foreground colour. | Cheap. |
| `colour` | Each character glows in its own colour. | Several times slower to draw: full-screen programs such as nvim lag. |
| `off` | No glow. | None. |

**Pulsing cursor.** `terminal.cursorPulse` replaces the blinking cursor with one that beats like a pulse and glows:
`terminal.cursorPulseShape` (`block`, `outline` or `bar`), `terminal.cursorPulseRate` (beats per minute, 30),
`terminal.cursorPulseDouble` (beat twice, like a heart), `terminal.cursorPulseGlow` (0 to 100) and
`terminal.cursorPulseColor` (empty follows the accent). `terminal.cursorPulseEditors` gives avamux's text editors
(the wiki, the merge tool, C# Interactive, the theme editor) the same cursor, whether or not the terminal uses it.

## Settings

| Setting | Default | What it does |
|---|---|---|
| `terminal.shell` | empty (`$SHELL`) | The shell new tabs start. |
| `terminal.term` | `xterm-256color` | `TERM` for programs in the terminal. |
| `terminal.scrollback` | 10000 | Lines kept per terminal. |
| `terminal.fontFamily` | JetBrainsMono Nerd Font, then fallbacks | Font list, first one installed wins. |
| `terminal.fontSize` | 13 | |
| `terminal.copyOnSelect` | false | Copy as soon as text is selected. |
| `terminal.cursorBlink` | true | |
| `terminal.closeTabOnExit` | true | Close a tab when its program ends. |
| `terminal.preserveDeadSessions` | true | Save an ended terminal's scrollback to Logs. |
| `terminal.agentProcesses` | claude, codex, gemini, aider, … | Programs treated as AI agents. |
| `terminal.agentIdleSeconds` | 3 | Quiet time before an agent counts as waiting. |
| `terminal.notifyAgentWaiting` | true | Notify when an agent starts waiting. |
| `terminal.profiles` | `[]` | Ways to start a tab (above). None: your shell. |
| `terminal.defaultProfile` | empty | The profile Ctrl+Shift+T and + start. Empty: the first. |
| `terminal.detectProfiles` | true | Also offer the shells and containers found here. |
| `terminal.editorEnvironment` | false | `EDITOR`, `VISUAL`, `GIT_EDITOR` and `GIT_SEQUENCE_EDITOR` run `avamux edit --wait`, so `git commit`, `git rebase -i` and `crontab -e` edit in an avamux window ([Editors](editors.md#avamux-edit)). A profile's own `EDITOR` wins. |

The CRT and cursor settings are above. All of them are under Settings, and in [Configuration](configuration.md).

## From the command line

```sh
avamux terminal new --name build -- dotnet watch     # a tab running a command (--cwd, --background)
avamux terminal new --profile "Work server"          # a tab from a profile, by name or number
avamux terminal profiles                             # the profiles offered, and which is the default
avamux terminal list
avamux terminal send build "^C" --keys               # type into it; ^X is Ctrl+X with --keys
avamux terminal send build 'make test\n' --keys      # with --keys, escapes too: \n \r \t \e \xHH
avamux terminal send build "$(cat notes.txt)" --paste  # as a bracketed paste
avamux terminal read build                           # its text, scrollback included, as the tab shows it
avamux terminal split build --down
avamux terminal rename build                         # an empty name goes back to showing what is running
avamux terminal select build && avamux terminal close build
```

Every terminal gets `AVAMUX_TERMINAL_ID` in its environment. Commands run inside a terminal use it to act on their
own tab: `avamux terminal split` with no id, and every `avamux browser …` command (see
[Browser panes](browser-panes.md#for-agents)).

`terminal send` and `terminal read` together let a script, or an agent in another tab, drive a program that only
has an interactive interface.
