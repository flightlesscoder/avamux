# Startup

What runs when you log in, from every place it can be kept, in one list: switch entries on and off, add your own,
edit and remove them, and start avamux itself at login. It is a plugin that ships with avamux (off until you switch
it on under Settings → Plugins, or `avamux plugin enable startup`) and adds the **Startup** page and the `avamux startup` commands.

## What it lists

**Linux**

| Where | What can be done |
|---|---|
| Autostart entries: `~/.config/autostart` (yours) and `/etc/xdg/autostart` (everyone's) | Switch on and off. Yours can be edited and removed. A system entry is switched off for you alone, with a copy in your folder that says `Hidden=true`; switching it on again removes the copy. Entries for another desktop (`OnlyShowIn`) are shown but cannot start here. |
| systemd user services and timers (`systemctl --user`) | Switch on and off (enable, disable), start and stop now. Units you wrote (`~/.config/systemd/user`) can be removed. **Show everything** adds the units that are off and the system's services, read-only. |
| KDE Plasma scripts: `~/.config/plasma-workspace/env` (before Plasma starts), `autostart-scripts`, `plasma-workspace/shutdown` (at logout) | Switch on and off (".disabled" is added to the name), remove. |
| cron `@reboot` lines | Listed; change them with `crontab -e`. |

Flatpak apps that start at login put an autostart entry in your folder, so they are listed (and marked) with the rest.

**macOS** (best effort: written without a Mac to test on)

| Where | What can be done |
|---|---|
| Launch agents: `~/Library/LaunchAgents` | Switch on and off (`launchctl enable`/`disable`), remove; the ones added here can be edited. |
| `/Library/LaunchAgents`, `/Library/LaunchDaemons` (with Show everything) | Read-only. |
| Login items | Listed and removed through System Events (macOS asks once for permission to control it). |

## Adding your own

**Add…** runs a command line when you log in: through `sh`, so pipes, variables and `~` work, in a folder of your
choice, after a wait if it needs the desktop or the network to be ready first. On Linux it is an autostart entry in
`~/.config/autostart`, which every desktop that follows the standard runs; on macOS a launch agent in
`~/Library/LaunchAgents`.

**Start avamux when I log in** (off unless you switch it on) adds an autostart entry, or a launch agent, that starts
avamux.

## Snapshots

The **Snapshots** tab keeps a record of everything set to start at login (switched on or not, the system's entries
included), so you can tell later what changed: something new that starts at login, something switched on, an entry
changed to run something else, one that went away.

- **Take Snapshot…** records it now, with a note if you like ("after installing X"). Each has the time it was taken.
  When nothing changed since the latest snapshot, no copy is kept (the latest takes your note if it had none).
- **Check every day** (off until you switch it on, here or under Settings → Plugins → Startup) takes a snapshot once a day while avamux runs, a couple of minutes
  after it starts and then whenever a day has passed. It is kept only when something differs from the latest
  snapshot, so the list holds one snapshot per change rather than one per day, and a notification says what was
  added, removed or changed (a desktop notification too, unless Settings → Events turns those off). **Check Now** does
  it straight away.
- **Compare** any snapshot with another, or with now. It lists what was **added**, **removed** and **changed**
  (switched on or off, runs something else, renamed, kept in another place). The latest against now is shown first.
- A source that could not be read when one of the two was taken (systemctl failing, say) is left out of the comparison
  and named, instead of all its entries showing as removed.
- **Report** shows a snapshot as text to read, copy or keep; snapshots are JSON files in the plugin's data folder
  (`plugin-data/startup/snapshots`).

## From the command line

```sh
avamux startup list                     # what is on, and yours
avamux startup list --all --json        # everything, for scripts
avamux startup add "Sync notes" --command "rsync -a ~/notes /mnt/backup/" --delay 30
avamux startup disable autostart:sync-notes.desktop    # by id or name
avamux startup enable "Sync notes"
avamux startup stop syncthing.service && avamux startup start syncthing.service
avamux startup remove "Sync notes"
avamux startup avamux on
avamux startup snapshot "after installing the printer driver"
avamux startup snapshots                # newest first, numbered
avamux startup diff                     # the latest snapshot against now
avamux startup diff previous latest     # two snapshots (ids, numbers, latest, previous)
avamux startup snapshot show 2          # a snapshot as a report (--entries for a list)
avamux startup snapshot delete 3
avamux startup check                    # the daily check, now
avamux startup daily on                 # the daily check (off to stop it)
```
