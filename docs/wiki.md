# Wiki

A folder of markdown pages (and any other files) with an editor, a live preview, links, tags, daily notes and its
own history in git. It lives in `wiki/` in the [data folder](configuration.md#the-data-folder); `avamux app paths`
prints where that is.

## Pages

- **Editor**: coloured to match the theme (markdown and plain text as markdown; HTML, JSON, scripts and other code
  as their language), with undo and redo. Down on the last line goes to the end of the page,
  and Up on the first line to its start (Shift selects to there). With the editor and the preview side by side,
  scrolling one scrolls the other to the same place (`wiki.syncScroll`).
- **Formatting bar**: above the editor of a markdown page: bold, italic, underline (`<u>…</u>`), strikethrough,
  highlight (`==…==`), inline code, link, headings 1 to 3, bulleted and numbered lists, checkboxes (task lists), quotes,
  code blocks and tables. A button works on the selection, or with none on the word at the caret (inline styles) or the
  caret's line (headings, lists, quotes); pressed again it takes its formatting away, and one Undo takes back one
  button. Ctrl+B, Ctrl+I, Ctrl+U and Ctrl+K do bold, italic, underline and link from the keyboard, even with the bar
  hidden (`wiki.formattingBar`).
- **In the editor**, `==highlighted==` text has the highlight's colour behind it, as in the preview, and a divider
  line (`---`, `***` or `___` alone on a line) is drawn as a line across the editor. A `---` right under a line of text
  is that line's heading underline, not a divider, and the front matter's `---` lines are left as they are.
- **Tables**: a pipe table (`| a | b |` over `|---|---|`) is drawn in the editor as a table: a light frame, the header
  row shaded and bold, every other row striped, the pipes in the accent colour and the delimiter's alignment colons
  picked out. With the caret in it, its column is tinted and its cell more so. Only what the preview draws as a table
  counts (not one in code, and not one with a line of text straight after it, which makes the lot a paragraph).
  `wiki.tableStyling` (Settings → Wiki → Table styling in the editor) turns the drawing off; the rest stays.
  - **Right-click** a table for **Add Row Before** / **After** (above or below), **Duplicate Row**, **Delete Row**,
    **Add Column Before** / **After** (to the left or right), **Delete Column**, **Align Column** (left, center,
    right or default), **Sort by Column** (numbers by value, empty cells last), **Move** (a row up or down, a column
    left or right), **Reformat Table** (pad the cells so the pipes line up), **Select Table**, **Copy Table As**
    (markdown, CSV, or tab-separated to paste into a spreadsheet) and **Delete Table**. The editing items (cut, copy,
    paste …) stay below them. Each change is one step of undo, and lines the table up.
  - **Tab** and **Shift+Tab** in a table go to the next or previous cell, selecting what is in it (and lining the
    table up on the way); Tab in the last cell adds a row. Outside a table, or with a selection over several lines,
    Tab indents as usual.
  - **The table button** on the formatting bar puts in a new table (after the table the caret is in, if any), or
    makes the selection into one: comma- or tab-separated lines (as copied from a spreadsheet, the first line the
    header), or JSON or YAML of a table's shape: a list of objects (a column for each key), a list of lists (the
    first the header), an object of objects (a row for each, its key first), an object (its keys and values) or a
    list of values. An object holding just one list (`{"items": […]}`) is that list; values that are lists or
    objects themselves are written into their cell as compact JSON.
- **Checkboxes**: clicking a task's checkbox in the preview ticks or unticks it in the page (`- [ ]` ↔ `- [x]`), as an
  edit that can be undone.
- **Saving**: edits are saved automatically after `wiki.autoSaveSeconds` (2) without a change (`wiki.autoSave`), and
  Ctrl+S saves at once.
- **Preview**: live, with `[[Page]]` links, front matter, syntax-highlighted code blocks with a copy button, and
  pictures.
- **Edit, Split, Preview**: the choice is remembered, between runs too, and used by new tabs and wiki windows. Code
  and other text whose preview would only show the same text again (not markdown, HTML or CSV) opens in Edit; a mode
  picked for such a file is for that file alone.
- **HTML in markdown**: tags and `<!-- comments -->` are coloured in the editor, and the preview renders them, HTML
  tables included (nested ones too, and a markdown table inside an HTML cell when blank lines surround it).
- **Explorer**: the page in front is selected in the sidebar's tree, wherever it was opened from (Search, a link, a
  command), and folders holding it open to show it. Enter on a page in the tree opens it and puts the keyboard in its
  editor.
- **Recent**: with `recent.wikiSidebar` on, a Recent view beside Explorer and Tags lists the files, folders and wiki
  pages opened lately ([Opening files](opening-files.md#the-recent-view-in-the-wiki)).
- **Sidebar**: drag the line between the folder tree and the editor to make it wider or narrower; the chevron at its
  top right (or Ctrl+Shift+E) folds it away, and the sidebar button at the start of the top-left tabs brings it back.
  Its width and whether it is folded are remembered.

## Editing in avim

With the [avim](avim.md) plugin, pages can be edited in Neovim, with your config, in the editor's place: **Settings →
Editors → Wiki pages** (`editor.wiki`) for every tab, or one tab at a time from its tab's right-click menu (**Edit in
avim** / **Edit in the Built-in Editor**) or **Switch the Tab's Editor** (which-key `w V`). Each tab has an nvim of its
own, which follows the tab from page to page.

- The page is its file in nvim (file type, language servers and your plugins see it as such), but avamux writes it:
  `:w` saves it as Ctrl+S does, and autosave keeps working. What you type reaches the preview, other tabs of the page
  and plugins as you type, and what they change (a checkbox ticked in the preview, AI Actions) reaches nvim.
- With the preview beside it, the preview follows nvim's scrolling, and nvim follows the preview's.
- `gf` or Enter on a `[[link]]` or `[text](link)` follows it in the tab, with Back and Forward as usual; elsewhere
  they do what they always do.
- `<localleader>` (usually `\`) followed by `b`, `i`, `u`, `s`, `h`, `c` or `k` makes the selection (or the word under
  the cursor) bold, italic, underlined, struck through, highlighted, code or a link; `1` to `3` headings, `-` a bulleted
  list, `n` numbered, `x` a checkbox, `q` a quote and `C` a code block (`:AvamuxFormat bold` and so on). The formatting
  bar's buttons work on nvim's selection too. Undo is nvim's own (`u`); the Undo and Redo buttons are off.
- `<localleader>m` (`:AvamuxMenu`) shows the menu plugins add to the editor (AI Actions …) for the selection.
- `:q` and `:wq` close the tab; `:q!` and `:cq` close it after putting the page back as it was last saved.
- If nvim stops, the tab carries on in the built-in editor with the text, and **Start It Again** starts it again.
- The explorer's right-click menu has **Open in avim**, **Open Folder in avim** and **Open the Wiki in avim**: those
  open on the avim page.

## Tabs and splits

- **Tabs**: each tab shows one file, with its own toolbar and back / forward history. The sidebar, Search, the tags
  and the command line open pages in the tab in front of the group last worked in. A new tab (the **+** button, or
  Ctrl+T) starts on the Home page; Ctrl+W closes the tab, Ctrl+PageUp / Ctrl+PageDown go through a group's tabs, and a
  middle click on a tab closes it. A `●` on a tab means edits not saved yet.
- **Opening in a new tab**: right-click a page in the sidebar for **Open in New Tab**, **Open to the Side** (a group
  to the right), **Open Below** or **Open in New Window**; a middle click in the sidebar opens a page in a new tab. In
  the editor, Ctrl+Shift+click or a middle click on a `[[link]]` opens it in a new tab, and its right-click menu has
  both ways too. In the preview, Ctrl+click or a middle click on a link to a page does the same.
- **Splits**: the split buttons beside a group's tabs (or Ctrl+\ and Ctrl+Shift+\) put the page in front into a new
  group to the right or below. Splits can be split again, either way, halving the group split, as long as both
  halves still have room (a group is at least 160 wide and 90 high). Drag a divider to share out the room (a group
  split further inside keeps room for all its groups), use **Make This Split Bigger / Smaller** (`w +` / `w -` in
  which-key), or **Even Out Splits** from a tab's menu. **Next Split** / **Previous Split** (`w j` / `w k`) move the
  keyboard round every split, those in wiki windows included. The same page in two groups is one document: typing in one
  shows in the other at once, and Undo works across both.
- **Moving tabs**: drag a tab along its strip to reorder it, or onto another group to move it there. A tab's
  right-click menu also moves it to another group, closes the tabs beside it, or copies its file's path.
- **Detaching**: drag a tab out of the window, or press the window button beside the tabs (or **Move to New
  Window** in its menu), and it opens in a window of its own, keeping its unsaved edits, its undo history and its
  back / forward history. A wiki window has tabs and splits too, and its own sidebar (folded away to begin with,
  Ctrl+Shift+E to bring it). Its tabs can be moved back with **Move to Main Window**, or to another wiki window; the
  window button in a window with one tab takes that tab back. A window closes when its last tab goes.
- **Remembered**: the Wiki page's tabs, splits and which tab is in front come back next time (pages since deleted
  are left out; files outside the wiki are not kept). Wiki windows are not reopened.
- **HTML pages**: an `.html` or `.htm` file is edited as text, and the preview shows the page it makes, live as you
  type, with its pictures, style sheets and scripts from beside it. It runs in a sandbox: its scripts cannot reach
  avamux or the rest of the preview.
- **Markdown files elsewhere**: a markdown file opened from a link (a `file:` link or a path in a page, a link in an
  AI chat, an event's attached file, a file on a disk map) can open in avamux or in the system's default app:
  `wiki.openMarkdownLinks` is `ask` (a question with a box to remember the answer), `avamux` or `app`. In avamux a
  page of the wiki opens on the Wiki page, and a file elsewhere in a window of its own with the same editor, preview
  and formatting bar, saving to the file where it is. Pictures and links next to it work; it is not in the wiki's
  tags or git. Right-click a link to a markdown file in the editor for both ways, whatever the setting says.
- **HTML files elsewhere**: the same goes for an HTML file opened from a link, with a setting of its own,
  `wiki.openHtmlLinks` (`ask`, `avamux` or `app`, usually the browser).
- **Back and Forward**: the buttons, Alt+Left and Alt+Right, and the mouse's side buttons walk through the last 50
  pages and files viewed.
- **Folders**: the tree remembers which folders you opened and closed, between runs too, and keeps that when a
  folder is renamed or moved. The Tags view remembers whether it includes nested tags and how it sorts.
  Right-click an entry for its menu, or the empty space below the entries for a new page or folder at the top of
  the wiki.
- **Scroll positions**: the last position in each of the `wiki.rememberedPositions` (500) most recent files is
  remembered, in `ui-state.json` in the data folder.

## Pictures and files

Paste a picture or drop any file onto a page: it is saved next to the page and linked.

**In the editor**, a page's pictures are shown too, each under the line that embeds it. That covers
`![alt](file.png)`, reference pictures and `<img>` tags, from the wiki, the web or `data:` addresses (not inside
code blocks), drawn at most `wiki.editorPictureHeight` (220) pixels tall. The text stays exactly as written: the
arrow keys step over a picture. Click one to zoom and pan it over the editor, as in the preview (below); Shift+click
selects its markdown to cut, copy or delete. Right-click it for the preview's items (Show in Folder, Copy, Copy Path,
Open in Default App, Open in Wiki, Zoom…) above the editing ones. `wiki.editorPictures` switches this off.

**In the preview**, click a picture to zoom and pan (`+`, `-`, `0` to fit, `1` for actual size, the arrow keys to
move, Esc to close). Right-click it for Show in Folder, Copy and Copy Path.

**Other files** in the wiki are previewed too:

| Kind | Shown as |
|---|---|
| Pictures, PDFs | The file itself. |
| Audio, video | A player. Nothing is loaded until it is played. |
| Text files | Text. |
| CSV, TSV | A table. |
| Zip archives | A listing. |
| Anything else | Opened in its default app. |

Pictures, PDFs and recordings over `wiki.clickToPreviewMegabytes` (20) wait behind a "Load preview" button; 0 loads
everything at once.

## Tags

Write `#tag` anywhere in a page, or `tags: [a, b]` in its front matter, to tag it. `/` nests tags:
`#avamux/browser` is under `#avamux`.

The **Tags** switch above the folder tree lists every tag with its page count, nested ones under their parent. Click
one for its pages: filter them, sort them by name or newest, include nested tags or not, and click a page to open it
at the tag's line. Tags in the preview are links to that list, and the editor colours them.

What does not count as a tag: anything in code, links and URLs, and headings (`# Title`).

The index is kept in `wiki-tags.json` in the data folder and follows changes made outside avamux too, so a wiki of
tens of thousands of pages starts in a fraction of a second.

[AI Actions](ai-actions.md) can suggest tags for a page, and `avamux wiki tags add <page> <tags…>` adds them from the
command line: into the front matter's `tags:` when the page has one, else onto a `Tags:` line at the end.

## Daily notes

The **Today** page (and `avamux wiki today`) opens today's note, creating it if needed. **Today** opens it in the wiki
you used last: a wiki window of its own, when that is where you were, comes to the front with it (`avamux wiki
today` always uses the Wiki page).

| Setting | Default | What it does |
|---|---|---|
| `wiki.dailyNoteFormat` | `yyyy-MM-dd dddd` | .NET date format of the file name: `2026-11-12 Thursday.md`. |
| `wiki.dailyNoteFolder` | `Daily` | Folder inside the wiki. Empty is the wiki's top. |
| `wiki.dailyNoteTemplate` | `# {title}\n\n` | What a new note starts with. `{date}` and `{title}` are replaced. |

## Big wikis

Folders of more than 300 entries start closed (until you open them once) and list their entries 500 at a time ("Show more"), so wikis of tens of
thousands of files stay quick. The load tests check startup over a 20,000-file wiki (see
[Development](development.md#load-tests)).

## The wiki in git

The wiki folder can be a git repository of its own. The **Git** button in the wiki's toolbar shows the branch and how
many files changed since the last commit, and opens a menu:

- **Start Keeping History with Git** runs `git init` in the wiki folder (only offered until it is a repository).
- **Commit All Changes…** opens the commit window, the same one the Repositories page uses (see
  [Repositories](repositories.md#changes)), set to commit everything that changed.
- **Review Changes…**, **History…** and **Branches…** open the wiki in the Repositories screen, in a window of its
  own and showing the wiki alone. Everything that screen does works here: stage files, hunks or lines; view a commit
  file by file; revert, cherry-pick, reset (soft, mixed, hard), check out a commit, tag; create, merge, delete and
  switch branches; resolve conflicts in the [merge tool](merge-tool.md).
- **Switch Branch** lists the branches and makes new ones.
- **History of *page*…** lists the commits that changed the open page and shows the page as each left it.
  **Restore This Version** puts the page back that way, as a change to commit, so nothing is lost.
- **Discard Changes to *page*…** puts the open page back the way the last commit has it.

Unsaved edits are saved before git looks, and when git changes files (a branch switch, a revert, a restore) the tree,
the editor and the preview follow.

Before a commit, avamux points out files that are big or not text (pictures excepted), because git keeps them
forever: `wiki.commitWarning`, with "big" meaning `wiki.commitWarningMegabytes` (5) or more.

From the command line the wiki is the repository called `wiki`:

```sh
avamux repo status wiki
avamux repo log wiki
avamux repo switch wiki drafts --create
avamux repo commit wiki "Notes from today"
avamux repo select wiki                      # opens its window
```

## From the command line

```sh
avamux wiki list
avamux wiki read "Notes/Ideas.md"
avamux wiki write "Inbox.md" "- [ ] call back"     # create or replace a page
make report | avamux wiki write "Reports/today.md" # the content from standard input
avamux wiki render "Inbox.md"                      # as HTML
avamux wiki search release notes
avamux wiki open "Inbox.md"                        # show it in the tab in front
avamux wiki open "Inbox.md" --in tab               # a new tab; also side, below or window
avamux wiki import ~/Pictures/diagram.png          # copy a file into the wiki
avamux wiki mkdir Archive && avamux wiki move "Old.md" "Archive/Old.md"
avamux wiki tags && avamux wiki tag avamux --exact # tags with page counts; the pages carrying one
avamux wiki today
```

## Settings

| Setting | Default | What it does |
|---|---|---|
| `wiki.autoSave` | true | Save automatically. |
| `wiki.autoSaveSeconds` | 2 | Seconds without a change before saving. |
| `wiki.syncScroll` | true | Scroll the editor and preview together. |
| `wiki.editorPictures` | true | Show pictures in the editor. |
| `wiki.editorPictureHeight` | 220 | Tallest an editor picture is drawn, in pixels. |
| `wiki.clickToPreviewMegabytes` | 20 | Bigger files wait for a click before previewing. |
| `wiki.rememberedPositions` | 500 | Files whose scroll position is remembered. |
| `wiki.commitWarning` | true | Warn about big or binary files before a commit. |
| `wiki.commitWarningMegabytes` | 5 | What counts as big. |
| `wiki.formattingBar` | true | Show the formatting bar above the editor (its shortcuts work either way). |
| `wiki.tableStyling` | true | Draw tables in the editor as tables (frame, shaded header, stripes, the caret's cell); off, plain text. |
| `wiki.openMarkdownLinks` | `ask` | Where a markdown file opened from a link goes: `ask`, `avamux` or `app`. |
| `wiki.openHtmlLinks` | `ask` | Where an HTML file opened from a link goes: `ask`, `avamux` or `app`. |

The daily note settings are [above](#daily-notes).
