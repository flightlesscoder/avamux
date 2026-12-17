# Keyboard shortcuts

Every key avamux itself handles, by where it works. Settings → Hotkeys shows the same list, filled in from your
settings, and its search box finds a shortcut by its keys or by what it does. On macOS ⌘ works wherever Ctrl is shown
for copy, paste, cut, select all and save, and in browser panes.

## Everywhere

| Keys | What they do |
|---|---|
| Ctrl+Shift+B | The boss screen, and back (`ui.bossKey`; see [The window](window.md#the-boss-screen)) |
| Esc | Leave the boss screen |
| Super+`, Super+Shift+` | The next or previous avamux window, from anywhere in avamux (⌘` and ⇧⌘` on macOS; `ui.windowCycleKeys`; see [The window](window.md#moving-between-avamuxs-windows)) |
| Shift Shift (pressed twice) | The command palette, or which-key (`ui.commandPaletteKey`, `ui.commandPaletteMode`; see [The command palette and which-key](command-palette.md)) |
| ↑ ↓, Enter, Esc | Command palette: choose, run, close |
| Space, Backspace, Esc | Which-key: search instead (the palette), back up a level, close |
| `.` | Which-key: the actions of the page in front |
| 1–9 | Which-key, when it asks for a choice: take that one (or type to narrow, Enter takes the first) |
| Del, F2, Enter, Shift+F10 | Which-key, opened over a list or a tab: act on its selected entry (the panel's bottom row says what each does) |
| ⌘O, ⇧⌘O | macOS: open a file, a folder in avamux (the File menu; elsewhere which-key `o o`, `o d`, and the Open entry; see [Opening files](opening-files.md)) |
| ⌘M | macOS: minimize the window (the Window menu, which also lists avamux's windows) |

## Without the mouse

These work across the app. A tooltip shows when the keyboard (rather than the pointer) reaches a control.

| Keys | What they do |
|---|---|
| F6, Shift+F6 | Move the keyboard to the next or previous region of the window: the navigation bar, a sidebar, tabs, a list, an editor, a preview, a terminal. The region gets a brief outline. Works from inside terminals and web pages too (not from [avim](#avim), where they go to Neovim). |
| Shift+F10, Menu key | Open the right-click menu of what has the keyboard |
| Ctrl+Tab, Ctrl+Shift+Tab | Leave an editor where Tab indents (the wiki editor, C# Interactive, Data) for the next or previous control |
| Ctrl+E | In a multi-line box: edit it in avim, when Settings → Editors → Other boxes is avim ([Editors](editors.md#other-multi-line-boxes)) |
| Esc | Close a window that shows something (wiki history, disk map, theme editor), as well as dialogs |

**Navigation bar** (F6 to it, or `f n` in which-key): ↑ ↓ Home End move without opening each page; Enter or Space opens
the one with the keyboard and gives the page the keyboard (the terminal, the open document, the prompt), as going to a
page from which-key does.

**Lists and trees** (the wiki explorer, repository changes, history and branches, chats, watches, logs, the model
picker, Git Activity's commits):

| Keys | What they do |
|---|---|
| Enter | What a double-click does: open, view the commit, switch to the branch |
| Space | Switch something about the entry: stage or unstage a change, switch a watch on or off, open a page in a new tab |
| F2 | Rename (a page, a chat) or edit (a watch) |
| Del | Delete or discard, asking first where it can't be undone |
| Letters | Jump to the first entry starting with what was typed; the same letter again moves on to the next |

In the wiki explorer, the arrows move without opening each page on the way; Enter opens.

**Tabs** (terminal, wiki and browser tabs): ← → Home End move between them, Enter or Space shows the one with the
keyboard, Del closes it, F2 renames it (a terminal tab, or the wiki page), Shift+F10 opens its menu.

**Cards, tiles and swatches** (System's cards, theme tiles, accent colours, event colours, the merge tool's buttons):
Tab reaches them, Enter or Space clicks.

## Terminals

Every other key goes to the program running in the tab.

| Keys | What they do |
|---|---|
| Ctrl+Shift+T | New terminal tab (the default profile) |
| Ctrl+Shift+1…9 | New tab from that profile of the new-tab menu |
| Ctrl+Shift+W | Close the current tab (in a split tab: the pane you are typing in) |
| Ctrl+PageUp | Previous tab |
| Ctrl+PageDown | Next tab |
| Ctrl+Shift+C, Ctrl+Insert | Copy the selection |
| Ctrl+Shift+V, Shift+Insert | Paste |
| Ctrl+Shift+L | Open the browser beside this tab, or show and hide it |
| Ctrl+Click | Open a link in the browser beside the tab; a plain click opens the system browser (`browser.terminalLinksInPane` swaps them) |
| Enter / Esc | Renaming a tab (double-click it): keep the name / cancel |

## Browser panes

While the page has the keyboard.

| Keys | What they do |
|---|---|
| Ctrl+L | Go to the address bar |
| Enter | Address bar: go there |
| Esc | Address bar: put the address back and return to the page |
| F5, Ctrl+R | Reload |
| Shift+F5, Ctrl+Shift+R, Ctrl+F5 | Reload, ignoring the cache |
| Alt+Left, mouse back button | Back |
| Alt+Right, mouse forward button | Forward |
| Ctrl+=, Ctrl++ | Zoom in |
| Ctrl+- | Zoom out |
| Ctrl+0 | Actual size |
| Ctrl+Shift+C | Design mode: pick an element on the page |
| Esc | Stop picking |
| F12, Ctrl+Shift+I | Web Inspector (when `browser.developerTools` is on) |
| Ctrl+Shift+L | Hide the browser and go back to its terminal tab |
| Enter | A page's prompt dialog: OK |

## Wiki

| Keys | What they do |
|---|---|
| Ctrl+S | Save |
| Ctrl+V, Shift+Insert | Paste; a picture or a copied file is saved next to the page and linked |
| Ctrl+X / Ctrl+C / Ctrl+A | Cut / copy / select all |
| Ctrl+Z / Ctrl+Y | Undo / redo |
| Ctrl+B / Ctrl+I / Ctrl+U | Bold / italic / underline the selection or the word at the caret (again: take it off) |
| Ctrl+K | Make the selection a link |
| Ctrl+Shift+E | Fold the sidebar (folders and tags) away, or bring it back |
| Ctrl+T / Ctrl+W | New tab / close the tab |
| Ctrl+PageUp / Ctrl+PageDown | Previous / next tab of the group |
| Ctrl+\\ / Ctrl+Shift+\\ | Split the page in front to the right / below |
| Ctrl+Shift+click, middle click on a link | Open the page it links to in a new tab |
| Down on the last line / Up on the first | To the end / the start of the page (with Shift: select to there) |
| Tab / Shift+Tab in a table | Next / previous cell, its text selected (Tab in the last cell adds a row) |
| Right-click | Undo, redo, cut, copy, paste, delete, select all (editor menu); in a table also rows, columns, sorting, reformat |
| Alt+Left, mouse back button | Back through visited pages |
| Alt+Right, mouse forward button | Forward through visited pages |

### Wiki pictures

In the preview, while a picture is shown in its viewer or enlarged.

| Keys | What they do |
|---|---|
| + or = | Zoom in |
| - | Zoom out |
| 0 | Fit |
| 1 | Actual size |
| ← → ↑ ↓ | Move around |
| Esc | Close the enlarged picture or the menu |

## Search

| Keys | What they do |
|---|---|
| Enter | Search |
| Esc | Clear the search |
| ↓ | From the search box to the results |
| Enter | Open the selected result |

## C# Interactive

| Keys | What they do |
|---|---|
| Enter | Run (or a new line, while the statement is unfinished) |
| Ctrl+Enter | Always run |
| Shift+Enter | Always a new line |
| ↑ | Earlier line from the history (on the prompt's first line) |
| ↓ | Later line from the history (on the prompt's last line) |
| Esc | Empty the prompt |
| Ctrl+L | Empty the terminal |
| Ctrl+Enter | XAML tab: apply |

## AI Chat

| Keys | What they do |
|---|---|
| Enter | Send the message |
| Shift+Enter | New line in the message |
| Ctrl+V, Shift+Insert | Paste; copied pictures and files become attachments |
| Esc | Stop the reply being written |
| Ctrl+N | New chat |
| Enter | Model box: use the model name typed |
| Ctrl+Enter | Editing a message or reply: send or save it |
| Esc | Editing a message or reply: cancel |
| Esc | Close an enlarged picture |

## Repositories

| Keys | What they do |
|---|---|
| Esc | Merge tool: stop editing the result |

## Disk map

The window opened from [System](system.md).

| Keys | What they do |
|---|---|
| Enter | Open the selected folder or file |
| Backspace | Up one folder |
| Alt+Left, mouse back button | Back |
| Alt+Right, mouse forward button | Forward |
| F5 | Scan again |

## Theme editor

| Keys | What they do |
|---|---|
| Ctrl+S | Save the theme |
| Enter | Name, font or colour field: apply |
| Esc | Colour field: put it back |

## Settings

| Keys | What they do |
|---|---|
| Esc | Clear the settings search |
| Enter | Text setting: save it |
| Esc | Text setting: put it back |

## Events

While the calendar has the keyboard (F6 to it, or Tab):

| Keys | What they do |
|---|---|
| ← → | A day back or forward |
| ↑ ↓ | A week back or forward |
| Page Up, Page Down | A month back or forward (a week or a day in those views) |
| Home | Today |
| Enter | Add an event on the selected day |
| Space | Edit one of the selected day's events (a menu when there are several) |

## avim

On the [avim](avim.md) page (a plugin, `g v` in which-key), every key goes to Neovim, F6, Ctrl+Tab, Shift+F10, the
Menu key and Tab included, except the palette key, the boss key, and the keys in avim's **Keys avamux keeps**
(Ctrl+PageUp and Ctrl+PageDown at first). Leave the page with one of those, or the mouse.

## Other pages

| Keys | What they do |
|---|---|
| Enter | Caffeine: start the custom time |
| Enter | Dashboard: add the source |
| Enter | Watching: save the link |
