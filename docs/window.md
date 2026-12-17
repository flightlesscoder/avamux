# The window

## One instance

avamux runs once per data folder. Starting it again brings the running window to the front (`avamux app activate`
does the same), and every `avamux` command talks to that one instance. See [CLI](cli.md).

## Navigation

The navigation bar down the side holds every page, then your [custom pages](custom-pages.md).

- `ui.navStyle`: `standard` (icons with labels) or `mini` (small icons with tooltips).
- `ui.startPage`: the page avamux opens on (`terminals`).
- The AI Chat and AI Workloads pages can be taken out of the navigation with `ai.chat` and `ai.workloads`.
- **Today** opens today's note, and **Open** opens a menu of Open File…, Open Folder… and what was opened lately;
  files dropped on Open open in avamux. `recent.navButton` takes Open out. See [Opening files](opening-files.md).
- A page that wants you gets a dot on its entry, and some show a short badge.
- `avamux app nav <page>` switches page from the command line. Some pages take a part after a colon:
  `avamux app nav workloads:models`.

The window's title says what is on screen: avamux, then the page, then what the page is showing. For example
`avamux — Wiki — Notes/Plan.md`, `avamux — Repositories — avamux2 · History`, `avamux — Events — December 2026`,
`avamux — System — Processes`, or the current terminal's own title (`avamux — Terminals — vim notes.txt`). Wiki,
terminal and browser windows of their own do the same.

When something needs attention while avamux is in the background (an agent waiting, an event starting, a watch that
changed), the taskbar or dock icon flashes or gets a badge (`ui.taskbarAlert`). `avamux app notify <title> [message]`
raises a notification of your own.

One-line text boxes (searches, names, settings) show an × at their right end while they hold text: it empties the box
and leaves the keyboard in it.

## The command palette

The palette key (`ui.commandPaletteKey`: by default **Shift pressed twice** quickly) opens the command palette from
anywhere, terminals and the wiki preview included: type to find a page, an action or a wiki page. With
`ui.commandPaletteMode` set to `whichKey` it opens which-key instead, a panel along the bottom of the window that runs
actions by keys typed one after another (`w` then `v` splits the wiki to the right) and shows at every step what each
next key does. See [The command palette and which-key](command-palette.md), which also covers changing the keys in
`~/avamux.keys.json`.

## Moving between avamux's windows

Super+` (⌘` on macOS) brings avamux's next window forward, wherever the keyboard is: in a terminal, avim, a browser
pane or the wiki preview too. Super+Shift+` (⇧⌘`) goes back. Windows go in the order they were opened, and minimized
ones are passed over. The palette and which-key do the same with Next avamux Window (`o ]`), Previous avamux Window
(`o [`) and Switch to an avamux Window… (`o l`), which lists them all, minimized ones included.

On macOS the menu bar's **Window** menu has Minimize (⌘M), Zoom, the two Cycle Through Windows entries and the windows
themselves, the one in front ticked.

Set `ui.windowCycleKeys` to false to leave the keys to what has the keyboard, so that a terminal program or Neovim
gets them as before.

On Linux the desktop may use the same keys: Plasma's "Walk Through Windows of Current Application" and GNOME's
"Switch windows of an application" are Super+` there. When the desktop takes the key first, its own switcher shows and
avamux never sees the key. avamux catches the key whenever it does arrive, which can happen when the desktop's switcher
doesn't. To have only avamux's, take the key off the desktop's shortcut (System Settings → Keyboard → Shortcuts).

## The boss screen

Ctrl+Shift+B (`ui.bossKey`, empty to switch it off) swaps the window for something that looks like work, in the
spirit of the boss keys of old DOS games: a budget spreadsheet, or with `ui.bossScreen` set to `build`, a build log
that scrolls forever.

- The window title changes to match, and sounds stay quiet.
- avamux's other windows are minimized (`ui.bossHidesWindows`).
- The same key or Esc brings everything back. Terminals keep running underneath.
- It works while a terminal has the keyboard too, but not while typing in the dashboard or the wiki preview.

`avamux app boss` toggles it from the command line (`--on`, `--off`).

## Settings

| Setting | Default | What it does |
|---|---|---|
| `ui.startPage` | `terminals` | The page avamux opens on. |
| `ui.navStyle` | `standard` | `standard` or `mini`. |
| `ui.taskbarAlert` | true | Flash or badge the taskbar icon when something needs attention. |
| `ui.commandPaletteKey` | `Shift Shift` | Opens the command palette (or which-key). Empty turns it off. |
| `ui.commandPaletteMode` | `palette` | What the palette key opens: `palette` or `whichKey`. See [which-key](command-palette.md). |
| `ui.commandPaletteOtherKey` | (none) | A second key that opens the other one. |
| `ui.whichKeyDelayMs` | 250 | How long the which-key panel waits before showing itself. |
| `ui.whichKeyRepeatCloseMs` | 1200 | How long the which-key panel stays open after a next/previous action without another key. 0: until another key. |
| `ui.whichKeyShake` | true | The which-key panel shakes when a key does nothing. |
| `ui.bossKey` | `Ctrl+Shift+B` | Shows and hides the boss screen. Empty turns it off. |
| `ui.windowCycleKeys` | true | Super+` and Super+Shift+` (⌘` and ⇧⌘` on macOS) bring avamux's next and previous window forward, wherever the keyboard is. False leaves the keys to what has the keyboard. See [Moving between avamux's windows](#moving-between-avamuxs-windows). |
| `ui.bossScreen` | `spreadsheet` | `spreadsheet` or `build`. |
| `ui.bossHidesWindows` | true | Minimize avamux's other windows behind the boss screen. |

The window chrome (system or custom title bar) belongs to the theme: see [Themes](themes.md).

## Other commands

```sh
avamux app status                       # version, uptime, current page, counts
avamux app paths                        # where data and configuration live
avamux app screenshot window.png        # a PNG of the main window (or another avamux window)
avamux app ping                         # is avamux running?
avamux app quit
```
