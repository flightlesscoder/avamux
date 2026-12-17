# Editors

Places in avamux that edit text can each use their own editor: avamux's built-in one, or one a plugin adds, such as
[avim](avim.md) (Neovim). **Settings → Editors** chooses:

| Setting | Default | Place |
|---|---|---|
| `editor.default` | `built-in` | Every place that does not choose for itself. |
| `editor.files` | `default` | Files: [`avamux edit`](#avamux-edit) and its editor window. |
| `editor.wiki` | `default` | Wiki pages. |
| `editor.commit` | `default` | Commit messages. |
| `editor.merge` | `default` | The merge tool's result. |
| `editor.data` | `default` | The Data plugin's queries. |
| `editor.chat` | `default` | AI Chat's message box. |
| `editor.interactive` | `default` | C# Interactive. |
| `editor.theme` | `default` | The theme editor. |
| `editor.fields` | `default` | Other multi-line boxes: notes, scripts, lists, prompts. |
| `editor.plugins` | `default` | Plugins' own editors. |

`default` (or empty) follows `editor.default`. An editor whose plugin is switched off or not installed gives way to the
built-in one.

So far `avamux edit`, the wiki ([Editing in avim](wiki.md#editing-in-avim)), the commit window
([Repositories](repositories.md#changes)), the merge tool's result ([Merge tool](merge-tool.md)), the Data plugin's
queries ([Writing queries in avim](data.md#writing-queries-in-avim)), AI Chat's message box ([Writing in
avim](ai-chat.md#writing-in-avim)) and other boxes ([below](#other-multi-line-boxes)) use this setting; C# Interactive,
the theme editor and plugins' own editors follow as they are switched over to it.

## Other multi-line boxes

With **Other boxes** (`editor.fields`) set to avim, every multi-line box that has no editor of its own (an event's notes
and scripts, a terminal profile's arguments and environment, a custom page's script, Watching's and Workloads' folder
lists, prompts) gets a small button at its top right, and **Ctrl+E** in the box does the same: the box's text opens in
avim in a window over it. `:w` puts the text in the box and carries on, `:wq` (or **Done**) puts it in and closes,
`:q!` closes leaving the box as the last `:w` left it, and `:cq` (or **Cancel**) puts back what the box had before.
Event scripts open as shell (`sh`), event notes as Markdown and a custom page's script as JavaScript, so their syntax
colours and language servers work; other boxes are plain text. A profile for small boxes (a lean one, `--clean`) can be
chosen for the `fields` place under Settings → avim → Places.

For plugins: a box with the class `noavim` is left alone, and a class `ft-<type>` (`ft-sh`, `ft-markdown`) names its
file type.

## When an editor stops

If an editor stops working (Neovim not found, crashed, killed), the place carries on in the built-in editor with the
text as it was, and a strip at the top says what happened. **Start It Again** starts that editor again with the text as
it is now. **Carry On Here** hides the strip. The next time the place opens, it tries the chosen editor again.

## Closing from inside

The built-in editor never closes itself: Ctrl+S (⌘S) saves, and the place's own buttons close it. Neovim's quit
commands do close the place, and say how:

| In avim | Means |
|---|---|
| `:w` | Save. |
| `:wq`, `:x`, `ZZ` (or `:w`, then `:q`) | Saved, and closed. |
| `:q` | Closed; nothing changed (with unsaved changes nvim refuses, as usual). |
| `:q!`, `ZQ` | Closed, throwing the changes away. |
| `:cq` | Cancelled. `avamux edit --wait` fails, so git and the like abort. |

## avamux edit

```sh
avamux edit notes.txt               # an editor window; returns at once
avamux edit --line 42 src/App.cs    # starting on line 42
avamux edit --wait msg.txt          # returns when the window closes
```

The window has the file's path, **Save**, and whether it is saved and which editor it uses. Closing it with changes not
saved asks first, and so does quitting avamux while one is open. A file that is not there yet is created when it is
saved. A wiki page opens in the wiki instead, unless `--wait` is given.

`--wait` returns once the window closes: exit code 0, or 1 when editing was cancelled (`:cq`) or the window closed
with changes not saved. That is what `EDITOR` and `GIT_EDITOR` need. With **Set EDITOR in terminals**
(`terminal.editorEnvironment`) on, new terminals get `EDITOR`, `VISUAL`, `GIT_EDITOR` and `GIT_SEQUENCE_EDITOR` set to
a small script that runs `avamux edit --wait` (it takes vi's `+42` for the line), so `git commit`, `git rebase -i`,
`crontab -e`, bash's `Ctrl+X Ctrl+E` and agents' "edit in your editor" keys edit in an avamux window. Git's own files
(`COMMIT_EDITMSG`, `MERGE_MSG`, `TAG_EDITMSG`, a rebase's `git-rebase-todo` …) use the **Commit messages** editor
(`editor.commit`); every other file **Files**. A terminal profile's own `EDITOR` wins, and so does one your shell's
startup files set.

## For plugins

See [Plugins → Editors](plugins.md#editors): `AddEditorProvider` adds an editor, `CreateEditor` gives a plugin the
editor chosen for its place.
