# Dock

What is pinned to your dock or taskbar, where it sits, how big it is and whether it hides, changed in one place, with
a backup before every change; and launchers, so any command can sit there like an app. It is a plugin that ships
with avamux (Settings → Plugins switches it off) and adds the **Dock** page and the `avamux dock` commands.

## Desktops

| Desktop | What it edits |
|---|---|
| KDE Plasma | The launchers pinned to each task manager, on every panel and screen; each panel's position, thickness and hiding. Through plasmashell's scripting interface, as Plasma's own tools do, so the change shows at once. Apps, folders and files can be pinned. |
| GNOME | The dash's favourite apps. With Dash to Dock or Ubuntu Dock: its position, icon size and hiding too. |
| macOS (best effort: written without a Mac to test on) | The Dock's apps side and its folders side, spaces and small spaces, position, size and hiding. The Dock restarts to take a change (it disappears for a moment), so avamux asks first; `avamux dock …` wants `--yes`. |

Other desktops (Cinnamon, Xfce, others) are not supported yet; the page says so.

## The page

**Pinned** lists each panel or side of the dock with its settings and what is pinned to it. Reorder, unpin, pin an
installed app (**App…**), a folder or a file, add spaces (macOS), change the position, size and hiding: nothing
happens until **Apply**, and **Discard** forgets the changes.

**Launchers** are the apps of your own: desktop files in `~/.local/share/applications` on Linux, small apps in
`~/Applications` that run a command line on macOS. They show in menus and app lists, and **Pin** puts one on the
dock. Make one for any command line (**New Launcher…**: name, command, icon, comment, folder, in a terminal or not,
menu categories), or **Customize an App…** to change an installed app's launcher for you alone (a copy in your folder
replaces it; removing the copy gives the app's own back).

**Backups** has one for every change made here, and for each restore (the last 50 are kept), in the plugin's data
folder. **Restore** puts the dock back as one has it; **Back Up Now** takes one by hand.

## From the command line

```sh
avamux dock show                                  # areas (panels, sides) with their items and settings
avamux dock apps firefox                          # installed apps that can be pinned
avamux dock pin org.mozilla.firefox.desktop --at 1
avamux dock pin ~/Downloads                       # a folder (Plasma, macOS)
avamux dock unpin Firefox
avamux dock move Konsole 2
avamux dock set --position left --size 48 --autohide on
avamux dock space --small --yes                   # macOS
avamux dock backups && avamux dock restore latest
avamux dock launcher add "Notes" --command "code ~/notes" --icon accessories-text-editor
avamux dock launchers
```

`--area` picks a panel or side by its id or number in `dock show` (the first by default).
