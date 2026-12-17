# avim

avim is Neovim inside avamux: a page with one `nvim`, run with your own config and plugins (LazyVim included), drawn
by avamux the way a Neovim GUI draws it rather than in a terminal. It has nvim's colours, undercurl, cursor shapes,
floating windows and fonts. Your keys go to nvim, apart from a few that avamux keeps, and the mouse works as in a GUI.
It is a port of [FVim](https://github.com/yatli/fvim) to C#, see [Licence](#licence).

It is **not installed with avamux**. It comes ready to install: **Settings → Plugins → Ready to install**, or

```sh
avamux plugin install avim
```

It needs Neovim 0.10 or later. avim looks for `nvim` on your `PATH` (on macOS, your login shell's) and in the usual
places (Homebrew, MacPorts, Nix, `/usr/local/bin`, `~/.local/bin`, `/usr/bin`, `/snap/bin`, the release archive in
`/opt`; Program Files on Windows), or uses the one you set under
[Settings → avim](#settings). Until it is installed and switched on, none of it is loaded.

## The page

**avim** in the navigation (`g v` with [which-key](keyboard-shortcuts.md)) shows the page. nvim starts the first
time the page is shown, in your home folder (or the [start folder](#settings)), and keeps running while you use other
pages. It is not brought back after avamux restarts.

The window's title follows nvim's when your config sets `'title'` (`avamux — avim — notes.md`).

When nvim cannot start or exits, the page says why: the error, the last lines nvim wrote to its error output and, when
something printed text where nvim's protocol was expected (an `echo` in a shell wrapper, say), that text. **Start
Again** starts it again; **Settings** opens [its settings](#settings).

To open a file, or a folder, from outside:

```sh
avamux avim open notes.md        # shows the page and edits the file (nvim starts if needed)
avamux avim open ~/projects/app  # changes to the folder and opens it (LazyVim shows its explorer)
```

The palette has **avim: Open File…**, **Restart avim** and **avim: Settings**.

## Keys

Every key goes to nvim except:

- the [palette key](command-palette.md) (Shift twice by default) and the [boss key](window.md), always;
- the keys listed in **Keys avamux keeps** (`hostKeys`): `Ctrl+PageUp` and `Ctrl+PageDown` at first, so you can still
  switch pages with them;
- on Linux and Windows, `Ctrl+Shift+V` and `Shift+Insert`, which paste the clipboard as in a terminal: in every mode,
  the `:` command line included, through nvim's own paste (so nvim needs no clipboard tool for it). Turn off
  **Ctrl+Shift+V pastes** (`pasteKeys`) to have them go to nvim, for mappings of your own. Inside nvim, `Ctrl+R` then
  `+` pastes the clipboard register on the command line too, when nvim has a clipboard tool.

F6, Shift+F6, Ctrl+Tab, Ctrl+Shift+Tab, Shift+F10, the Menu key and Tab, which move between regions, open menus or
leave editors elsewhere in avamux, all go to nvim on this page. Leave the page with the palette, the mouse, or a key in
`hostKeys`. Super+` and Super+Shift+` (⌘` and ⇧⌘` on macOS) still move between avamux's windows; set
`ui.windowCycleKeys` to false to have them reach nvim (see [The window](window.md#moving-between-avamuxs-windows)).

On macOS, Cmd goes to nvim as `<D-…>`, apart from what the menu bar takes first: Cmd+O and Cmd+Shift+O
(avamux's File menu), Cmd+Q, Cmd+H, Cmd+M and, while `ui.windowCycleKeys` is on, Cmd+` (the Window menu). Unless
your config maps them, Cmd+C and Cmd+X copy and cut a selection to the system clipboard, Cmd+V pastes it (in every mode, through nvim's own paste) and Cmd+A selects everything. Option
types what the Mac gives it (Option+a is å, Option+e then e is é); turn on **Option is Alt (Meta)** in the settings
to have Option+j arrive as `<M-j>` instead, for mappings such as LazyVim's `<A-j>`. Option with the arrows, Return
and the function keys is always `<M-…>`.

Text from input methods (IBus, Fcitx, dead keys, emoji pickers) arrives as typed. While an input method composes, the
text being composed is shown at the cursor, underlined, and goes to nvim when committed.

## The mouse

Clicks, drags, double clicks and the wheel go to nvim (`:set mouse=a` is nvim's default). The pointer shows the I-beam
while nvim takes the mouse, and the arrow when nvim has switched it off (`:set mouse=`). **Mouse** in the settings
turns it off for avim: avamux then keeps the mouse, and nvim gets none of it.

## Fonts

avim uses avamux's [terminal font](terminals.md) and size, with the Nerd Font symbol fonts and emoji fonts as fallback
for glyphs the font does not have. When your config sets `'guifont'` (`set guifont=JetBrainsMono\ Nerd\ Font:h12`),
avim uses that instead, as a GUI does. Neovim's own default `'guifont'` (0.11 and later have one) is not one you set,
and is ignored. **Font** and **Font size** in the settings set the font for avim alone; turn off **Use 'guifont'** to
keep yours whatever nvim says. `'linespace'` adds room between lines.

Block characters (`▀▄█▌░▒▓` and the quadrants) are drawn to fill their cells, as terminals do, so banners such as
LazyVim's have no gaps between rows.

## Settings

**Settings → avim** (a section of its own, below avamux's), saved in `plugin-data/avim/settings.json` in the data
folder:

| Setting | JSON | What it does |
|---|---|---|
| nvim | `path` | The program. Empty: found as above. The line below it says which nvim was found, and its version. |
| Arguments | `args` | Extra arguments, as a list (`["-n"]`). |
| Without config | `clean` | Starts nvim with `--clean`: no config and no plugins. |
| Config name | `configName` | `NVIM_APPNAME`: another config under `~/.config` (`lazyvim`, `nvim-test`). |
| Environment | `env` | More environment variables for nvim, as an object. |
| Start folder | `startFolder` | Where nvim starts. Empty: your home folder. |
| Mouse | `mouse` | `on` or `off`. |
| Font, Font size | `font`, `fontSize` | avim's own font (a list of families, the first one found is used). Empty and 0: the terminal's. |
| Use 'guifont' | `useGuifont` | Whether nvim's `'guifont'` changes the font. |
| Option is Alt (Meta) | `macOptionIsMeta` | macOS: Option + a key goes to nvim as `<M-…>` instead of typing a character. Shown on macOS only. |
| Ctrl+Shift+V pastes | `pasteKeys` | Linux and Windows: Ctrl+Shift+V and Shift+Insert paste the clipboard into nvim (see [Keys](#keys)). On by default. |
| Keys avamux keeps | `hostKeys` | Keys that do not go to nvim (`["Ctrl+PageUp", "Ctrl+PageDown"]`). |
| Pictures from terminal plugins | `images` | avim acts as a terminal for what nvim and plugins send it: see [Pictures](#pictures). On by default. |
| Terminal name | `terminalName` | What avim answers when asked which terminal it is (XTVERSION). Default `avim`. |
| snacks.nvim: treat avim as kitty | `snacksAsKitty` | Sets `SNACKS_KITTY=1` for nvim, unless **Environment** sets it. On by default. |
| hologram.nvim: use avim's copy | `hologramShim` | Loads avim's copy of hologram.nvim in place of yours: see [Pictures](#pictures). Off by default. |
| Files opened go on Recent | `noteRecent` | Files nvim reads go on avamux's [recent list](#opening-files-in-avim). On by default. |
| Colours | `colors` | `own` (your config's colour scheme, the default), `avamux` (avamux's theme) or `clean` (avamux's theme for nvims started `--clean`, such as a lean profile's; your config's for the rest). See [Colours](#colours). |

Changes to the font, the mouse and the keys apply at once. The rest apply when nvim starts again: **Restart nvim**
does that (unsaved changes are lost), as does `avamux avim restart`, which also reads the file again after you edit it
by hand. **Open :checkhealth** and **Show log** are there too.

nvim gets avamux's environment, with a few changes. When avamux has no `TERM` (it was started from the desktop),
nvim gets `TERM=xterm-256color` and `COLORTERM=truecolor`, so `:checkhealth` and the programs nvim runs find a
terminal type. On macOS, where an app started from the Dock or Finder has almost no `PATH`, avim asks your login shell
for its `PATH` (as Neovide does) and puts it first, so nvim and what it runs (git, rg, node, language servers) are
found as in your terminal. **Environment** in the settings comes after all of this.

### Colours

With **Colours** set to avamux's theme, nvim is coloured to match the rest of avamux once your config has run: the
editor, its line numbers, status line, menus and floating windows in the theme's colours; code in the theme's
accent colours; Markdown as the wiki shows it; diffs and commit messages as the Repositories page shows them; and the
terminal's 16 colours. `'background'` is set to `dark` or `light` to suit. When the theme changes (Settings → Theme),
every such nvim follows at once. Changing the setting colours nvims that use it now; one that no longer does keeps the
colours until it starts again. A config can colour itself with the theme whatever the setting says:
`require("avamux").theme()`. Plugins that react to a new colour scheme get a `ColorScheme` event with the pattern
`avamux`.

Your config can tell it runs in avim: `g:avim` is 1 from the start (`if vim.g.avim then … end`), and `g:avim_channel`
is the RPC channel avim talks to nvim on.

## Pictures

avim shows pictures that nvim and its plugins send, in two ways.

**As a terminal.** Plugins that draw pictures in a terminal use the kitty graphics protocol, and since nvim 0.12 they
can send it to the UI with `nvim_ui_send()`. avim tells nvim it is a terminal (it attaches with `stdout_tty`), answers
the questions nvim and plugins ask a terminal (the background colour, the cursor position, the terminal's name, the
cell size in pixels), and shows what the kitty graphics protocol sends: pictures placed at the cursor and Unicode
placeholders, PNG or raw pixels, sent directly, in chunks or as a file. This is what nvim 0.13's `vim.ui.img` uses,
and `:checkhealth vim.health` then says "Graphics protocol: supported". Switch **Pictures from terminal plugins** off
and nvim treats avim as a GUI again (no terminal output, no pictures from terminal plugins).

**As GUI events.** nvim's pull request [#41287](https://github.com/neovim/neovim/pull/41287) proposes `ext_images`:
`vim.ui.img` sends a GUI the picture and where it goes (`img_data`, `img_set`, `img_del`) instead of kitty codes. avim
supports it, and asks for it when nvim offers it, so an nvim built from that branch draws its pictures through it.
Released nvims do not have it yet.

Plugins:

- **`vim.ui.img`** (nvim 0.13 and later): works either way.
- **[snacks.nvim](https://github.com/folke/snacks.nvim)'s images** (pictures in markdown and other files, image
  files, previews in the picker): snacks recognises terminals by name, so **snacks.nvim: treat avim as kitty** sets
  `SNACKS_KITTY=1` for nvim. snacks asks the terminal for its cell size only through the terminal device, so it
  assumes 9×18 pixels in avim; pictures are sized for that.
- **[hologram.nvim](https://github.com/edluffy/hologram.nvim)**, and what draws with it, such as
  [pets.nvim](https://github.com/giusgad/pets.nvim): hologram writes to the terminal device directly, which a GUI
  does not have, and fails. Switch on **hologram.nvim: use avim's copy**: avim then loads its own copy of hologram
  (see `src/Avamux.Plugins.Avim/Shims/`) before your config, in place of yours. It sends its pictures with
  `nvim_ui_send`, or with `vim.ui.img` when avim takes them as `ext_images` events. That needs nvim 0.12 or later.

### What it looks like

Taken in avim with the plugins as their authors ship them (snacks.nvim, pets.nvim and hologram.nvim, through avim's
copy of hologram); the pictures were made for the purpose.

| | |
|---|---|
| ![vim.ui.img pictures over :checkhealth, which says "Graphics protocol: supported"](screenshots/avim/01-vim-ui-img-and-checkhealth.png)<br>nvim 0.13: three `vim.ui.img` pictures, and `:checkhealth` finds the graphics protocol. | ![snacks.nvim drawing a markdown file's pictures below their links](screenshots/avim/02-snacks-markdown-pictures.png)<br>nvim 0.13: snacks.nvim draws a markdown file's pictures inline, with Unicode placeholders. |
| ![snacks.nvim's file picker previewing a picture](screenshots/avim/03-snacks-picker-preview.png)<br>nvim 0.13: snacks.nvim's picker previews a picture. Its dimmed backdrop hides the pictures behind it (see below). | ![Five pets.nvim pets walking along the bottom of the window](screenshots/avim/04-pets-nvim.png)<br>nvim 0.13: pets.nvim, unchanged, with **hologram.nvim: use avim's copy** on. |
| ![vim.ui.img pictures placed in a buffer, in the editor and on the screen](screenshots/avim/05-ext-images-placements.png)<br>nvim built from PR #41287: `vim.ui.img` pictures sent as `ext_images` events, in a buffer (it scrolls with the text), in the editor and on the screen. | ![snacks.nvim's markdown pictures and pets.nvim's pets on one screen](screenshots/avim/06-both-routes-at-once.png)<br>nvim built from PR #41287: both ways at once. snacks.nvim sends kitty codes, pets.nvim's pets come as `ext_images` events. |

`avamux avim stats` has an `images` part: how many pictures avim holds, how many are placed, their size, and the
last error. `AVIM_TRACE_UI_SEND=<file>` in avamux's environment writes what nvim sends as a terminal, and avim's
answers, to that file.

## Opening files in avim

- **Open with avamux**: avim is one of the ways to open folders and every kind of text file (Settings → Open with
  avamux, `avamux open --as avim <path>`, and **Ask each time** lists it). A file opens on the avim page; a folder
  becomes nvim's folder and is opened, so your file explorer shows it.
- **Recent**: files nvim reads (`:e`, your file explorer, a picker) go on avamux's [recent list](opening-files.md),
  and open in avim again from there. Every recent file's **Open as** menu offers avim too. **Files opened go on
  Recent** turns it off.

## avim in avamux's places

avim is also an **editor** that avamux's places can use: choose it under **Settings → Editors** (`editor.default`, or
one place, such as `editor.files`). Each such editor is an nvim of its own, with your config, inside the place: the
editor window of `avamux edit`, the wiki's tabs ([Editing in avim](wiki.md#editing-in-avim)), the commit window's
message ([Repositories](repositories.md#changes)), the merge tool's result ([Merge tool](merge-tool.md)), the Data
page's queries ([Writing queries in avim](data.md#writing-queries-in-avim)), AI Chat's message box ([Writing in
avim](ai-chat.md#writing-in-avim)) and, with Ctrl+E, any other multi-line box ([Other multi-line
boxes](editors.md#other-multi-line-boxes)); the rest as they are switched over. How it fits together is in [Editors](editors.md); what is avim's own:

- **Quitting is how you finish.** `:w` saves through avamux, `:wq` (`ZZ`, `:x`) saves and closes, `:q` closes,
  `:q!` (`ZQ`) closes without saving, and `:cq` cancels (`avamux edit --wait` then fails, as git expects).
- **Profiles** (Settings → avim → Editors and profiles): other ways to start nvim, each with its own program,
  arguments, `--clean`, config (`NVIM_APPNAME`), environment and start folder. **Places** picks the profile each place
  starts (the avim page is `page`); a place not listed starts the settings above, the profile called `default`. A lean
  profile (`--clean`) suits small boxes.
- **Keep a spare nvim ready** (`spare`, off by default): an nvim is started ahead for each profile in use, so the next
  editor opens at once. A spare nobody used for 10 minutes is stopped.
- If an editor's nvim crashes or is killed, the place carries on in the built-in editor with the text as it was, and
  says so, with **Start It Again**.

In the settings file these are `profiles` (a list of `{ "name", "path", "args", "clean", "configName", "env",
"startFolder" }`), `places` (`{ "fields": "lean" }`) and `spare`.

### The avamux Lua module

Every nvim avim starts loads avamux's Lua module before your config:

- `vim.g.avamux` is `{ version = "…", place = "files" }` (the place is `page` on the avim page). Test it in your
  config to do something only inside avamux. A spare learns its place when it is taken, after your config has run.
- `require("avamux").command("wiki", "list")` runs any avamux command, as on the command line, and returns its result
  as Lua values. `:Avamux wiki list` does the same and shows it; Tab completes command words.
- The rest of the module binds buffers to the text avamux edits: `on_lines` keeps avamux's copy in step, `:w` hands
  the text to avamux, and quitting says how. A buffer for a real file is that file (its file type, language servers
  and folder are right), but avamux writes it. Text with no file is an `acwrite` buffer called `avamux://<place>/…`.

In places that offer them, the module maps keys in the buffer that ask the place to act: `gf` and Enter follow a
link, `<localleader>` plus a letter formats markdown (`:AvamuxFormat`), `<localleader>m` shows the place's menu
(`:AvamuxMenu`), and Ctrl+Enter runs (`:AvamuxRun`). `require("avamux").range()` gives the selection,
`select(...)` and `scroll(...)` move it.

The module is loaded through `package.preload`, so it works with lazy.nvim, which resets `'runtimepath'`.

## Quitting

If nvim has buffers with unsaved changes, quitting avamux asks first and names them, together with the question about
[AI servers](ai-workloads.md) still running: **Show avim** goes to the page instead, **Discard and Quit** quits. Switching the
plugin off asks the same. nvim is ended with `:qa!` and, if it has not exited two seconds later, killed.

## Commands

| Command | What it does |
|---|---|
| `avim open <path>` | Shows the page and opens a file, or changes to a folder. Starts nvim when needed. |
| `avim restart` | Ends nvim (unsaved changes are lost) and starts it again, with the settings file read again. |
| `avim status` | Which nvim runs, its version, process, grid size, mode, title, folder, mouse and font; why it ended. |
| `avim input <keys>` | Sends keys in nvim's notation (`"ihello<Esc>"`, `"<C-w>v"`). |
| `avim exec <lua>` | Runs Lua in nvim and prints what it returns (`"return vim.fn.getcwd()"`). |
| `avim screen [--json]` | The screen as text, with the cursor, mode and size. |
| `avim stats [--reset]` | Key-to-screen times in milliseconds (median, 95th percentile, longest): from the key to its redraw applied, to the frame drawn, and how long drawing a frame took. |
| `avim editors` | The avim editors open in avamux's places (id, place, title, profile, process, whether the text is in nvim yet, unsaved), and the spares. |
| `avim text <id> [--set <text>]` | The text an editor holds as avamux has it, or `--set` replaces it as a place would (`\n` for a line break). |

`input`, `exec`, `screen` and `stats` take `--editor <id>` to act on an editor instead of the page's nvim.

## How fast it is

avim draws each changed row once, on the UI thread, into a picture, and the render thread only plays the pictures
back, so a key that changes one line redraws one line. `avamux avim stats` measures it as you type. On a test machine,
with real key presses, a key reached the screen in about 9 ms (95th percentile 16 ms) with `--clean`, and in about
14 ms (23 ms) with LazyVim. That is up to the frame drawn; the compositor and the display add their own time after it.

## What it does not do yet

- One nvim on the page: no tabs of avims, no nvim in a terminal tab's place, and no attaching to a running nvim
  (`--server`). Editors in avamux's places each have their own.
- nvim's externalised UI (`ext_cmdline`, `ext_popupmenu`, `ext_messages`, `ext_multigrid`): nvim draws its command
  line, completion menu, messages and windows itself, in the grid.
- Ligatures: each character is drawn in its cell, so `->` stays two characters.
- Pictures behind a blended float (`winblend`, such as snacks.nvim's picker backdrop) are not shown, as in a
  terminal: blending changes the colour of their placeholder cells, and that colour names the picture.
- Pictures: no sixel or iTerm2 image protocol, no kitty animation frames, and no shared-memory transfers. Pictures
  placed with kitty codes stay where they were drawn until they are moved or deleted, as in a terminal.
- avim is not restored after avamux restarts, and the session is not saved for you (`:mksession` and session plugins
  still work).

## Licence

avim's drawing and input code is a port of FVim (© Yatao Li, MIT licence) to C#. FVim's notice is in
`THIRD-PARTY-NOTICES.md`, with MessagePack-CSharp's (MIT), which avim uses to talk to nvim.
