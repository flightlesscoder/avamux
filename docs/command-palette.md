# The command palette and which-key

The palette key (`ui.commandPaletteKey`, **Shift pressed twice** by default) opens one of two things from anywhere,
terminals and the wiki preview included:

- **the palette**: type to find a page, an action or a wiki page, then Enter;
- **which-key**: a panel along the bottom of the window that runs actions by keys typed one after another, showing at
  every step what each next key does. Typing `w` then `v` splits the wiki to the right.

`ui.commandPaletteMode` picks which one the key opens (`palette` or `whichKey`). A second key,
`ui.commandPaletteOtherKey` (none by default), opens the other one: for example Shift Shift for which-key and
Ctrl+Shift+P for the palette.

A tap only counts when nothing else was pressed while the key was down, so holding Shift for capitals never opens
either. Other double taps (`Ctrl Ctrl`, `Alt Alt`, `Cmd Cmd`) or an ordinary shortcut (`Ctrl+Shift+P`) work too; empty
switches the key off. `avamux app palette [--which-key|--palette]` opens them from the command line, for a desktop-wide
shortcut say.

## Which-key

The panel lists every key of the level you're on: `key → what it does`, with groups of more keys marked `+Name`.

- A key that opens a group goes one level deeper; the line at the top shows the way there (`Shift Shift › w › Wiki git`).
- A key that runs an action runs it and closes the panel.
- **Backspace** goes back up a level; **Esc** closes.
- A key that does nothing gives the panel a little shake (`ui.whichKeyShake`) and says so.
- **Space**, at any level, switches to the palette, to search every action by name: the way out when you don't know the key.
- **`/`** filters the level you're on instead, in the panel: it lists every action under it (with its keys from
  there, so `/` inside `w` shows `g c` for Commit), typing narrows them by name, the arrow keys and Enter run one. Backspace
  takes back what was typed, then leaves the filter.
- **`.`** opens the actions of the page in front: on the Wiki page it is the same as `w`, on Terminals `t`.
- Next and previous (tabs, panes, back and forward) **keep the panel open** to press again: `t ] ] ]` moves three tabs
  on. Any other key, or Esc, ends it, and so does a pause: the panel closes `ui.whichKeyRepeatCloseMs` (1200 ms) after
  the last press. 0 keeps it open until another key.
- An action that needs a choice (a terminal profile, a repository, a wiki page) lists the choices: **1–9** take one
  straight away, typing narrows the list (digits too, once something is typed), the arrow keys and Enter choose. Backspace
  takes back what was typed, then goes back to the group.
- The panel waits `ui.whichKeyDelayMs` (250 ms) before it shows itself. Keys typed before then work all the same, so
  a quick `w v` never flickers. 0 shows it at once.
- Letters count with their case: `r p` pulls, `r P` pushes.
- Opened over a list or a tab (the wiki explorer, a repository's changes, a terminal tab…), its bottom row says what
  Enter, Space, F2, Del and Shift+F10 do to the selected entry ("With Home.md: Enter Open · F2 Rename or move · Del
  Delete · Shift+F10 Its menu"). Del, F2, Enter and Shift+F10 work from the panel too; Space still searches there, so
  its entry says "(in the list)".

Actions work on the window the panel was opened over: `w v` in a wiki window splits that window's wiki, `t ]` in a
terminal window moves through its tabs.

### The keys

The top level is topics. Every page lives under `g`, and a page's actions sit under the same letter at the top: `g e`
shows Events, `e n` adds an event; `g W` shows Watching, `W c` checks every watch. (Git Activity is the exception:
`g g` shows it, `G` holds its actions.)

| Keys | | Keys | |
|---|---|---|---|
| `Space` | Search every action (the palette) | `.` | This page's actions |
| `/` | Filter the actions of this level | | |
| `g` | Go to a page | `?` | Every key, searchable |
| `t` | Terminals | `w` | Wiki |
| `r` | Repositories | `G` | Git Activity |
| `e` | Events | `W` | Watching |
| `b` | Dashboard | `l` | Logs |
| `a` | AI Chat | `A` | AI Workloads |
| `i` | C# Interactive | `y` | System |
| `c` | Caffeine | `S` | Settings |
| `s` | Search | `B` | Browser panes |
| `o` | Open, options and windows | `d` `k` `p` `u` | Data, Dock, Ports, Startup (when their plugins are on) |
| `f` | Focus: where the keyboard is | `n` | Notifications |
| `m` | The merge tool | | |

**`g`: go to a page.**
`t` Terminals, `s` Search, `S` Settings, `w` Wiki, `W` Watching, `e` Events, `b` Dashboard, `l` Logs, `r` Repositories,
`g` Git Activity, `i` C# Interactive, `c` Caffeine, `y` System, `a` AI Chat, `A` AI Workloads, `d` Data, `k` Dock,
`p` Ports, `u` Startup, `n` today's note, `-` the page shown before. Custom pages and other plugins' pages get a free
letter of their own name, which stays theirs.

Going to a page also gives it the keyboard, at what the page is for: the terminal, the open wiki document (its
preview when only that shows), the C# prompt, the chat's message box, the search box on Search and Settings, the
calendar on Events. Other pages get their first region, or the first thing in them.

**`t`: terminals.**
`n` new terminal, `p` new terminal from a profile…, `x` close the pane (or tab), `]` `[` next and previous tab,
`r` rename the tab, `f` find a terminal…, `v` split right, `s` split down, `h` `j` `k` `l` the pane to the left,
below, above, right, `=` even out the panes, `m` move the pane to its own tab, `W` move the tab to a new window (or
back to the main one), `b` the browser beside the tab, `c` show what is running (clear the name), `X` close the whole
tab (every pane), `N` a new terminal in a new window, `+` `-` make the pane bigger or smaller, `(` `)` the browser beside
the tab narrower or wider.

**`w`: wiki.**
`f` find a page…, `F` find a page and open it in a new tab…, `n` new page…, `t` today's note, `w` save, `r` rename or
move the page…, `D` delete the page…, `T` new tab, `x` close the tab, `]` `[` next and previous tab, `h` `l` back and
forward, `v` split right, `s` split down, `=` even out splits, `W` move the tab to a new window, `e` edit, `b` edit and
preview side by side, `p` preview, `E` show or hide the explorer, `R` the Recent view (when `recent.wikiSidebar` is on), `#` pages with a tag…, `y` copy the page's path,
`Y` show it in its folder, `i` insert a picture or file…, `o` `O` follow the link at the caret (here, or in a new tab),
`+` `-` make the split in front bigger or smaller, `(` `)` the sidebar narrower or wider.

**`w m`: formatting** (the formatting bar's buttons). `b` bold, `i` italic, `u` underline, `s` strikethrough, `h`
highlight, `c` inline code, `k` link, `1` `2` `3` headings, `-` bulleted list, `n` numbered list, `t` task, `q` quote,
`C` code block.

**`w M`: move the tab.** `h` `l` one place left or right, `g` to another group…, `w` to a new window.
**`w c`: close tabs.** `o` the others, `r` those to the right.

**`w g`: the wiki's git.**
`c` commit all changes…, `r` review changes…, `h` history…, `b` branches…, `n` new branch…, `s` start keeping history
with git.

**`r`: repositories.** They work on the repository the Repositories page shows, or ask which.
`o` open a repository…, `c` commit…, `p` pull, `P` push, `f` fetch, `s` stage all, `u` unstage all, `b` change
branch…, `B` new branch…, `t` a terminal there, `e` its folder, `R` its remote in the browser, `W` Repositories in a
new window; `v` then `c` `h` `b` `p` shows the changes, history, branches or pull requests; `]` `[` the next or
previous entry of the list; `z` fold the repository's list away, or back.

**`G`: Git Activity.** `r` read every repository now, `x` stop reading, `s` its settings, `f` the figures.

**`e`: events.** `n` new event…, `s` schedule a script…, `t` start a timer…, `]` `[` next and previous month, week or
day, `T` today, `m` `w` `d` month, week or day view, `f` find an event….

**`W`: watching.** `n` add a watch…, `c` check every watch now, `C` check one now…, `f` find a watch…, `o` open a
watch's link…, `e` edit the watch shown….

**`b`: dashboard.** `r` reload, `d` developer tools, `s` the extra sources, `o` open it in the browser, `f` its
folder, `e` edit it.

**`l`: logs.** `r` reload the log shown, `f` the logs folder, `a` apply the retention limits now.

**`a`: AI.** `c` new chat, `h` ask about avamux…, `f` find a chat…, `m` choose the model…, `x` stop the reply,
`r` rename the chat…, `A` attach files…, `p` edit a picture…, `C` copy the last reply; when the chat shown asks for
permission: `y` allow, `Y` allow for this chat, `n` deny.

**`A`: AI Workloads.** `r` running, `p` profiles, `t` tasks, `m` models.

**`i`: C# Interactive.** `l` empty the screen, `r` reset (forget every variable), `x` stop the running code, `y` copy
everything.

**`y`: system.** `p` processes by CPU, `m` processes by memory, `o` the overview, `s` map a folder's space…, `d` map
a disk….

**`c`: caffeine.** `a` keep awake, `x` let it sleep, `t` keep awake while terminals are busy, `f` keep awake for a
while….

**`S`: settings.** `f` find a setting, `h` hotkeys, `t` the theme editor, `k` edit the key file, `o` the folder
the settings files are in.

**`s`: search.** `s` everything (the Search page), `w` wiki pages…, `t` open terminals…, `r` repositories…, `c` every
action (the palette), `k` every key.

**`B`: browser panes.** They work on the pane with the keyboard, or the one beside the terminal tab in front.
`n` a new pane beside the tab, `b` show or hide it, `a` the address bar, `r` reload, `R` reload ignoring the cache,
`h` `l` back and forward, `+` `-` `0` zoom in, out and back, `d` developer tools, `p` pick an element, `y` copy the
address, `o` open in the system browser, `x` close the pane, `]` `[` the next or previous pane beside the tab.

**`o`: open, options and windows.** `o` open a file…, `d` open a folder…, `r` open one opened recently… (see
[Opening files](opening-files.md)), `b` boss screen, `c` caffeine on or off, `t` theme…, `n` compact navigation,
`f` the wiki's formatting bar, `k` the palette key and mode (Settings), `a` the accent colour…, `m` minimize the window, `M` maximize or
restore it, `F` full screen, `w` close this window (not the main one), `]` `[` the next and previous avamux window.

**`d`: Data.** `n` add a connection…, `r` run the query, `x` stop it, `s` save it to the wiki, `R` read the schema
again. **`k`: Dock.** `r` read it again, `p` pin an app…, `a` apply the changes, `d` discard them. **`p`: Ports.**
`r` read them again, `f` filter, `o` find the owners…. **`u`: Startup.** `n` run something at login…, `r` read them
again.

**`f`: focus.** `]` `[` the next or previous region (F6, Shift+F6), `f` a region by name…, `n` the navigation bar,
`p` the page, `m` the menu of what has the keyboard (Shift+F10).

**`n`: notifications.** `a` do what the newest notification offers (its button), `x` dismiss them, `l` the recent
ones… (Enter on one with a button does what it offers).

**`m`: the merge tool** (a file being merged on the Repositories page). `]` `[` the next or previous conflict, `y`
take yours, `t` take theirs, `b` both with yours first, `B` both with theirs first, `n` neither, `e` edit the result
here…, `r` reset the change, `m` its menu.

`avamux key list` always has the full list.

## Your own keys

Keys are yours to change in **`~/avamux.keys.json`**, beside `~/avamux.json` (and `~/avamux.keys.local.json` over it,
for one machine). The file is watched; a change applies the next time the panel opens.

```jsonc
{
  // Which-key: keys with spaces between them → the action. null takes a built-in key away.
  "sequences": {
    "g D": "page.plugin.data",
    "w V": "wiki.split.right",
    "t x": null
  },
  // Names for groups: your own, or new names for avamux's.
  "groups": { "x": "Extras" }
}
```

- Your keys win over avamux's. An action can have more than one path.
- `avamux action list` gives every action's id. Pages are `page.<name>` (`page.wiki`), plugin pages
  `page.plugin.<id>`, custom pages `page.custom.<id>`.
- A key that can't be placed (an action that isn't there, a path running into a group) is skipped:
  `avamux key conflicts` says which and why.
- A `shortcuts` section is kept for what comes next: ordinary shortcuts (Ctrl+T and friends) made changeable the same
  way.

```sh
avamux key list                         # every path, its action and where it comes from (default, file, plugin, auto)
avamux key set "w V" wiki.split.right   # written to ~/avamux.keys.json
avamux key disable "t x"                # take a built-in key away
avamux key unset "t x"                  # take your entry out again: the built-in one applies
avamux key reset                        # every which-key path out of the file
avamux key conflicts
avamux action list wiki                 # actions whose id, title or topic has "wiki"
avamux action run wiki.split.right
avamux action run terminal.newFromProfile --pick fish
```

## The palette

It lists every action (with its which-key keys beside it, to learn them as you go), the terminal profiles, and as soon
as you type, the wiki's pages. Type to narrow the list: every word typed has to be found in the title, in order, either
as one piece or letter by letter (`nt` finds New Terminal). Words of the action's topic count too (`wiki split`), and
so do its keys (`wv` finds Split Right). ↑ ↓ choose, Enter runs, Esc closes. An action that needs a choice shows the
choices in the same list; Backspace with nothing typed goes back.

`?` in which-key (or `s k`) opens the same list as keys first: every key path, searchable by keys or name.

## For plugins

A plugin adds actions with `AddAction` (see [Plugins](plugins.md#actions)). An action asks for a key path; it gets it
when nothing else has it, or else a free letter beside it, and `~/avamux.keys.json` can give it any other.

## Settings

| Setting | Default | What it does |
|---|---|---|
| `ui.commandPaletteKey` | `Shift Shift` | Opens the palette or which-key, as `ui.commandPaletteMode` says. Empty turns it off. |
| `ui.commandPaletteMode` | `palette` | `palette` or `whichKey`. |
| `ui.commandPaletteOtherKey` | (none) | Opens the other one. |
| `ui.whichKeyDelayMs` | 250 | How long the panel waits before showing itself. |
| `ui.whichKeyRepeatCloseMs` | 1200 | After next/previous and other repeatable actions, the panel closes once this many milliseconds pass without another key. 0 keeps it open. |
| `ui.whichKeyShake` | true | Shake when a key does nothing. |
