# Open with avamux

File managers (Dolphin, Files, Finder) can offer avamux under **Open with** for the kinds of file you choose, and
avamux opens each kind the way you choose. Both are in **Settings → Open with avamux**. The same choices apply to
`avamux open <file>` from a shell.

## The kinds and the ways to open them

Tick a kind to have Open with offer avamux for it. Where avamux can open a kind in more than one way, a dropdown
says which; **Ask each time** asks when a file arrives, with a box to remember the answer.

| Kind | Files | Ways to open them (the first is the default) |
|---|---|---|
| Folders | folders | **Terminal tab** started in the folder · **Repositories**: the folder's git repository, added if it is not there yet (a folder outside git gets a terminal tab) · **Disk usage map** of the folder |
| Markdown | `.md`, `.markdown` | The wiki's editor with the preview beside it, in a window of its own (a page of the wiki opens on the Wiki page) |
| Text and code | text, logs, CSV, JSON, YAML, XML, scripts, source code | The editor (CSV and TSV files get a table) |
| C# | `.cs`, `.csx` | **Editor** · **C# Interactive**, with the code in its input; nothing runs until you press Enter |
| SQL | `.sql` | **Editor** · **Data page** (with the [Data](data.md) plugin): in the editor of the connection open there, not run |
| HTML pages | `.html`, `.htm` | **Editor**, with the page beside it · **Copy to the Dashboard**: into the [Dashboard](dashboard.md)'s folder |
| CSS and JavaScript | `.css`, `.js`, `.mjs` | **Editor** · **Copy to the Dashboard** · **Load on every Dashboard page**: copied, then added as a source |
| Pictures | PNG, JPEG, GIF, WebP, SVG, BMP, AVIF, icons | **Picture viewer** · **Image editor** |
| PDF documents | `.pdf` | The viewer the wiki uses for PDFs |
| Calendar files | `.ics` | **Import into Events**: a list of the events in the file to tick and import · **Editor**, as text |
| Patches | `.patch`, `.diff` | **Editor**, coloured · **Apply to a repository**: pick one of your [repositories](repositories.md); see [below](#patches) |

Copying to the Dashboard asks first when it would replace a different file of the same name. Other files avamux
is handed (audio, video, archives) open in the wiki's preview window, with a button for their default app.

Plugins can add ways of their own; they show in the dropdowns while the plugin is on (see
[Plugins](plugins.md#what-the-context-offers)). [avim](avim.md#opening-files-in-avim) adds **avim** to folders and every
kind that is text: markdown, text and code, C#, SQL, HTML, CSS and JavaScript, calendar files and patches.

### Calendar files

Importing an `.ics` file lists its events with when they happen and how they repeat. Times become this computer's
time zone. avamux's repeats cover daily, weekly on chosen days, monthly on the same date, yearly, and every N
minutes or hours, until a date or for a number of times, with skipped dates. A rule it cannot express (the second
Tuesday of each month, say) is imported as the nearest it can, and the event's notes say what was different, as
they do for cancelled events and extra dates. Events imported before are recognised (by their UID) and left
unticked.

### Patches

A patch of mailed commits (what `git format-patch` makes, and what GitHub gives for a commit or pull request when
you add `.patch` to its address) can go in **as commits**, keeping their authors and messages (`git am`); if one
does not apply, the repository is put back as it was. A plain diff goes in **as changes** to the working tree, to
look over and commit (`git apply`); **Check** tries it first without changing anything. The repository the patch
file is in comes first in the list.

## Adding avamux to Open with

**Add to Open With** (or **Update Open With**, once avamux is listed) makes the system offer avamux for exactly the
kinds ticked. avamux never makes itself the default app for anything: it is one of the apps offered, and
double-clicking a file still opens what it opened before. The info box under the buttons says what adding does on
your system and whether it can be taken back.

### Linux

avamux lists the kinds' MIME types in its desktop file, `~/.local/share/applications/avamux.desktop` (made if there
is none; `scripts/install-linux.sh` makes one, and keeps what was added when you run it again), whose `Exec` line
ends in `--open %F`. Then it refreshes the desktop's lists (`update-desktop-database`, and `kbuildsycoca6` on KDE).

A desktop file in your own folder can win over the system's apps for a type nobody chose a default for: folders,
or `.patch` and `.cs` files that open in the text editor only because they are text. So before adding a type,
avamux asks the desktop which app opens it now (`gio mime`, else `xdg-mime`) and writes that app down as the
type's default in `~/.config/mimeapps.list`. A type that nothing opened before will open in avamux, and avamux says
so.

**Remove from Open With** takes back exactly what avamux wrote: the types it added to the desktop file (or the whole
file, if avamux made it), its change to the `Exec` line, and the defaults it wrote down, where they still say what
avamux wrote. Anything else is yours and stays, and avamux tells you what it found: avamux made the default for a
type in your file manager or System Settings, a default you changed since, types the desktop file listed before.
`~/.local/share/avamux/open-with.json` is the record of what avamux wrote.

### macOS

Finder's Open With lists apps by what their `Info.plist` says they can open, so avamux needs to run from
`avamux.app`: build and install it with `scripts/install-mac.sh` (into `~/Applications`, with the `avamux` command
in `~/.local/bin`). Adding a kind writes it into `avamux.app/Contents/Info.plist`, ranked as an alternative,
signs the app again for this Mac only (ad hoc), and has Launch Services read it again; Finder can take a moment to
show it.

It cannot be undone from avamux. macOS keeps its own record of which apps open what, along with choices made in
Finder (**Change All…**), and taking a kind back out of an app is not something avamux can do reliably. So on a Mac
a kind, once added, stays ticked, and there is no Remove. To take avamux out of Open With, build it again with
`scripts/install-mac.sh --no-open-with` (a normal rebuild keeps the kinds), or delete `avamux.app`.

### Windows

Not yet: the dropdowns still apply to `avamux open`.

## From the command line

```sh
avamux open notes.md ~/src/project            # each the way its kind is set to open
avamux open fix.patch --as apply              # one of the kind's ways, or --as choose to ask
avamux openwith kinds                         # the kinds, their ways, and which one each uses
avamux openwith status                        # which kinds avamux is listed for, and what that means here
avamux openwith add folders markdown          # add these kinds (all: every kind)
avamux openwith set markdown                  # exactly these
avamux openwith remove                        # everything avamux added (Linux)
avamux settings set openWith.patches choose   # how a kind opens: openWith.folders, .csharp, .sql, .html, .styles, .pictures, .calendar, .patches
```

Inside avamux, the Open entry in the navigation bar, `o o` and files dropped on it open files the same way, and what
opens goes on a recent list: see [Opening files and the recent list](opening-files.md).

`avamux open` starts avamux if it is not running. `avamux --open <files…>` (what the desktop file runs) does the
same.
