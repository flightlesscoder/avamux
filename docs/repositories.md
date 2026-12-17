# Repositories

The Repositories page shows changes, history, branches and pull requests for one configured git repository, or all
of them at once. Repositories are added on the page or with `avamux repo add <path>`, and kept in
`repositories.json` in the data folder; removing one from the list leaves its files alone.

The window button at the top right opens Repositories in a new window as well, on the repository shown (or all of
them), so two repositories, or the changes and the history, can be side by side. There can be any number of these
windows (`avamux repo window [repo]`).

## Changes

- Stage or unstage whole files, hunks (right-click the coloured strip beside the diff) or single lines (right-click a
  line number).
- See the diff, or the whole file with the changes marked.
- A picture (PNG, JPEG, GIF, BMP, WebP, ICO) is shown as pictures, before and after side by side with their sizes; click
  one to zoom and pan as in the wiki (Esc lets go). A markdown file has a **Preview** beside **Diff** and **File** that
  renders it. Another binary file gets its size before and after under git's "Binary files differ". The same goes for
  the files of a commit in History, and in the commit window.
- The ⊕ and ⊖ at the end of a file's row stage and unstage it; **Stage All** and **Unstage All** do a whole group.
- **Commit** opens the commit window: the changed files on the left (click through them for their diffs, stage and
  unstage files, hunks and lines there too) and, under them, what to commit (**everything that changed** or **only what
  is staged**) and the message. The message is optional: left empty, the commit says what happened to the files
  ("Update Home.md", "Add a.md and b.md", "Update 5 files"), or tick **Leave the message blank** for none at all
  (`repositories.blankCommitMessage` makes that the default). Ctrl+Enter commits.
- With avim chosen for commit messages (Settings → Editors → **Commit messages**, `editor.commit`), the message is
  written in Neovim, as git has it: the message, then `#` lines that say what goes in, which are left out of the commit.
  `:wq` (or Ctrl+Enter) commits, and `:q`, `:q!` or `:cq` closes the window without committing. A commit that fails
  leaves the message in the built-in box to try again. The wiki's **Commit All Changes…** is the same window.
- Open a file in `repositories.editor` (nvim to begin with) in a new terminal tab: `avamux repo edit <repo> <file>`.

When a merge, rebase, cherry-pick or revert stops for conflicts, the conflicted files are listed first and open in the
[merge tool](merge-tool.md).

## History and branches

- Select a commit for its whole diff. **Files** (or a double-click on the commit, or on a line of a file in its diff)
  lists the commit's files on the left, as on the Changes tab: each is shown on its own, as a **Diff** or as the whole
  **File** the commit left (a deleted file as it was before), with its changed lines marked and ↑ ↓ to jump between
  them.
- Cherry-pick, revert, reset (soft, mixed, hard), check out a commit, tag.
- Create, merge, delete and switch branches.
- `repositories.logCount` (50) commits are listed to begin with.

## Pull requests

The Pull Requests tab shows the result of a [watch](watches.md) of kind `repo-pr` for that repository. So the list
refreshes on the watch's interval, notifies you when it changes, plays the theme's `pull-request` sound, and can be
managed on the Watching page like any other watch. `avamux repo prs <repo>` makes that watch on first use.

By default it runs `gh pr list`. Set `repositories.pullRequestCommand` (or the watch's own `command`) to any command
that prints a JSON array of pull requests, to use another forge or your own filtering:

| Field | |
|---|---|
| `number`, `title`, `state`, `isDraft`, `author`, `url`, `headRefName`, `baseRefName`, `updatedAt` | The pull request, as `gh pr list --json` gives it. |
| `mine` (optional) | Marks it as yours, for **Mine** and `--mine`. |
| `active` (optional) | Whether it is still open for review. Left out, a pull request is active when its `state` is open (`opened` and `active` count as open). Inactive ones are hidden unless `--all`. |

The command can also print the usual [watch result object](watches.md#script-watches). It runs in the repository's
folder with `AVAMUX_REPO_PATH` and `AVAMUX_REPO_NAME` set.

The watch's other settings: `limit` (how many pull requests `gh` fetches, 50) and `me` (your user name, to mark yours
when the command does not say; empty asks `gh`).

## The wiki

The wiki can keep its history in git, and opens in this same screen, in a window of its own. See
[The wiki in git](wiki.md#the-wiki-in-git).

## Patches

A `.patch` or `.diff` file opened with avamux can be applied to one of your repositories, as commits (`git am`) or
as changes to commit later (`git apply`). See [Open with avamux](open-with.md#patches).

## From the command line

```sh
avamux repo add . --name avamux
avamux repo list
avamux repo status                     # every repository; or name one
avamux repo changes avamux
avamux repo diff avamux src/App.cs --staged
avamux repo stage avamux src/App.cs && avamux repo commit avamux "Fix the thing"
avamux repo commit avamux              # no message: one is made from the files
avamux repo commit avamux --blank      # no message, and none made up
avamux repo log avamux --count 20
avamux repo show avamux 52ea117 && avamux repo files avamux 52ea117
avamux repo branches avamux --local
avamux repo switch avamux feature/x --create
avamux repo prs avamux --mine          # --all for merged and closed, --refresh to check now
avamux repo remote avamux --open       # the remote's web page
avamux repo select avamux              # show it on the page ("all" for every repository)
avamux repo window avamux              # in a new window (no name: all of them)
```

## Settings

| Setting | Default | What it does |
|---|---|---|
| `repositories.editor` | `nvim` | The editor files open in, in a terminal tab. Also used by the merge tool's **Editor** button. |
| `repositories.logCount` | 50 | Commits listed in the history. |
| `repositories.pullRequestCommand` | empty (`gh pr list`) | Command that lists a repository's pull requests. |
| `repositories.blankCommitMessage` | false | A commit without a message stays blank instead of describing its files. |
