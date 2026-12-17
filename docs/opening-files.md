# Opening files and the recent list

Open any file or folder on the computer from inside avamux, and get back to what you opened lately. Everything opens
the way its kind is set to under [Settings → Open with avamux](open-with.md#the-kinds-and-the-ways-to-open-them):
markdown and text in the editor, `.cs` in the editor or C# Interactive, `.sql` in the editor or the Data page, PDFs
and pictures in their viewers, `.ics` imported into Events, patches applied to a repository, folders in a terminal
tab, and so on. A kind set to **Ask each time** asks.

## Ways to open

- **The Open entry** in the navigation bar: a menu with **Open File…**, **Open Folder…**, a place to drop files, and
  the recent list. Drop files or folders on the entry itself to open them without the menu.
- **The palette and which-key**: `o o` Open File…, `o d` Open Folder…, `o r` Open Recent… (type to find one).
- **On a Mac**, the menu bar's **File** menu: Open File… (⌘O), Open Folder… (⇧⌘O) and Open Recent.
- From outside: the file manager's Open with, and `avamux open` (see [Open with avamux](open-with.md)). What opens
  that way goes on the recent list too.

Open File… takes several files at once; each opens by its own kind.

### A file avamux cannot open

Audio, video and zip archives open in the wiki's preview. For anything else avamux has no way to open (a disk image,
an office document, a program), a window says so and what the file is: what the system calls it, its type, size,
when it changed, its folder and the app the system opens it with. **Open in Default App** hands it to that app;
**Show in Folder** shows it in the file manager.

### When opening fails

A file that went away, or that avamux may not read (its permissions), is not opened: a notification says why, with
**Show in Folder** where there is a folder to show. One that is on the recent list but gone offers **Remove from
Recent**. When several files are opened at once, one failing does not stop the others.

## The recent list

Files and folders opened in avamux go on it, newest first, each once, with the way it was opened. Opening one from
the list opens it that way again (a patch you applied is applied again, not shown); its right-click menu has
**Open As** for the kind's other ways, **Open in Default App**, **Show in Folder**, **Copy Path**, **Pin to the Top**
and **Remove from the List**. In the list Enter opens, Space pins or unpins, Delete takes an entry off.

Wiki pages opened go on a list of their own, shown under the files and folders behind a divider (the first 8 by
default). They follow pages that are renamed or moved, and go when a page is deleted.

- **Pinned** entries stay at the top, are kept beyond the limit, and stay when the list is cleared.
- **Gone**: a file that is not there any more (deleted, or on a drive that is not plugged in) stays on the list,
  dimmed, until you take it off.
- **Clear List** (in the Open menu, and in Settings) empties it, pinned entries apart.

The list is kept in `recent.json` in the data folder. It stays on this computer.

### The Recent view in the wiki

`recent.wikiSidebar` (off by default) adds **Recent** beside **Explorer** and **Tags** in the wiki's sidebar: the same
list, with wiki pages opening in that wiki (a wiki window's sidebar opens them in the window). `w R` shows it.

### The system's recent files

`recent.addToSystem` (off by default) also puts the files and folders opened in avamux on the system's own recent
list. Wiki pages stay avamux's own.

- **Linux**: `~/.local/share/recently-used.xbel` (or under `$XDG_DATA_HOME`), the list GTK and GNOME apps, the file
  dialogs and KDE's Recent Files read. avamux adds itself to a file's entry and changes nothing else in it; other
  apps' entries are never touched.
- **macOS**: Apple menu → Recent Items and avamux's menu in the Dock. macOS lists only the kinds avamux is in Open
  with for (`scripts/install-mac.sh` and Settings → Open with avamux).

**Remove from System's Recent** (Settings → Open and Recent, or `avamux recent clear --system`) takes back what avamux
added: on Linux its own entries in the file (a file another app also opened keeps that app's entry); on a Mac avamux's
list of recent documents, which holds nothing else.

## Settings

Settings → Open and Recent:

| Setting | Default | What it does |
|---|---|---|
| `recent.enabled` | true | Keep the list. Off, nothing new goes on it (what is there stays until cleared). |
| `recent.limit` | 30 | How many files, and how many folders, it keeps (pinned ones besides). |
| `recent.navButton` | true | The Open entry in the navigation bar. |
| `recent.showFiles` | true | List files (the Open menu, Open Recent…, the wiki's Recent view). |
| `recent.showFolders` | true | List folders. |
| `recent.wikiPages` | 8 | How many wiki pages to list below them; 0 for none. |
| `recent.wikiSidebar` | false | The Recent view in the wiki's sidebar. |
| `recent.addToSystem` | false | Also add to the system's recent files (above). |

## From the command line

```sh
avamux recent list                     # numbered: files and folders, then wiki pages
avamux recent list --group wiki        # files, folders or wiki
avamux recent open 3                   # by number, path or name; the way it was opened last
avamux recent open fix.patch --as editor
avamux recent pin ~/notes/plan.md      # unpin, remove take the same
avamux recent clear                    # pinned entries stay; --pinned takes them too, --system the system's list
avamux recent add ~/notes/plan.md --as avim   # as opened by another program (avim does this for what nvim reads)
```
