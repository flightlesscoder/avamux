# Troubleshooting

Where to look when avamux, one of its plugins or a model server does not do what it should. `avamux app paths`
prints the folders named here; the data folder is `~/.local/share/avamux` on Linux and
`~/Library/Application Support/avamux` on macOS. You can also ask a [Help chat](ai-chat.md#help-chats): it knows
these places and what the logs mean, though it cannot open them for you. Paste what a log says into it.

## avamux crashed

1. **Look for a crash report.** When avamux stops on an error of its own, it writes one before it goes. It is in
   the `crashes` category of the [Logs](logs.md) page, which is `logs/crashes/crash-YYYYMMDD-HHMMSS-PID.log` in the
   data folder. It holds:
   - the error and its stack trace;
   - the version, the OS and the .NET runtime;
   - the last 200 lines of the app log.

   The first lines of the stack trace that name `Avamux.` say where it happened.

   ```sh
   avamux logs list --category crashes
   avamux logs show <name>
   ```

   These need a running avamux. With avamux down, open the file itself:
   `ls -t ~/.local/share/avamux/logs/crashes | head`.
2. **Read the app log from just before.** It is in `logs/app/avamux-YYYYMMDD.log` (one a day, a new one past
   `logs.maxFileSizeMb`). The last lines before the crash usually say what avamux was doing. Each line has its time, its level
   (`[ERROR]`, `[WARN ]`, `[INFO ]`, `[DEBUG]`) and what it is about (`ai`, `plugin`, `media` …). Errors that reached no handler, but did not bring avamux down, are logged there too
   ("Unobserved task exception").
3. **No crash report?** Then avamux was brought down from outside its own code, and it had no chance to write one:
   - a crash in native code: WebKitGTK (web views, browser panes, the dashboard), the graphics driver, or SkiaSharp;
   - killed for running out of memory;
   - killed from outside.

   On Linux:

   ```sh
   coredumpctl list avamux               # native crashes (SIGSEGV, SIGABRT …), newest last
   coredumpctl info <PID>                # the signal and the native stack
   journalctl --user -b | grep -i avamux # what it wrote to stderr this boot, when it was started from the menu
   journalctl -k -b | grep -i -E "oom|killed process"   # the kernel ended it for memory
   ```

   Started from a terminal, avamux prints what it writes to stderr there: run `avamux` from a terminal to watch.
4. **Web views blank or crashing on NVIDIA.** avamux switches WebKitGTK's DMA-BUF renderer off on Linux, because it
   shows blank views on NVIDIA's driver. `AVAMUX_WEBKIT_GPU=1 avamux` turns it back on, to try whether a problem
   comes from that.
5. **It happens again.** Set `logs.level` to `debug` to log more:

   ```sh
   avamux settings set logs.level debug
   ```

   Then repeat what led to the crash, and read the crash report and the app log again.

## avamux does not start, or starts slowly

- **A second start only brings the first window forward.** If no window shows, an instance may be running hidden or
  minimized: `avamux app status` answers when one runs, and `avamux app activate` brings it forward.
- **A stale control socket.** The socket is `avamux.sock` in the data folder (or `/tmp/avamux-<user>-<hash>.sock`
  when that path is too long). If one is left after a crash, delete it and start again.
- **Slow starts.** `avamux app timeline` lists when the running instance reached each milestone: first frame,
  plugins loaded, wiki rendered. With `AVAMUX_TIMELINE_FILE=/some/file avamux`, it writes them to that file as it
  quits, shutdown steps included.
- **A plugin is suspected.** Plugins can be switched off without starting avamux. `plugins.json` in the data folder
  lists the ones switched off under `"disabled"`: add the plugin's id there. While it is off, its DLL is not loaded.
  With avamux running, use `avamux plugin disable <id>` or Settings → Plugins.

## A plugin does not work

- **Settings → Plugins** shows each plugin. Look for its error ("failed to load: …"), what it adds, and whether it
  needs a restart to finish. `avamux plugin list` says the same.
- **Plugins built for another avamux** fail to load when avamux changed underneath them. Rebuild and reinstall the
  plugin, then `avamux plugin reload <id>`.
- **A plugin's own settings and data** are in `plugin-data/<id>/` in the data folder, its `config.json` among them.

## A model server does not start, or a reply never comes

- **The [AI Workloads](ai-workloads.md) page** shows each server's state. When one failed, it says why: missing
  file, port taken, out of memory on the card, exited. Open the workload for its log, or read it from the CLI:

  ```sh
  avamux ai workloads list
  avamux ai workloads logs <id> --lines 200
  ```

  Servers avamux starts itself log to `ai/workloads/run/<profile>.log`, and their start output goes to
  `<profile>.launch.log` beside it. Start scripts keep their own log file: the one the script names.
- **Out of memory on the card (CUDA out of memory, failed to allocate)?** Another server holds the card. Servers in
  the same group (`gpu`) are swapped one for another, but outside programs (games, other apps) are not seen. Stop
  something, choose a smaller quantization, or give the model a smaller context.
- **A chat says it cannot reach its model.** The bar above the chat offers to start the model's server when it is
  one of your profiles. Its log says why it stopped.
- **Media jobs fail.** The chat shows the error the server gave. The server's own log is on the AI Workloads page.
  `avamux media run <mode> "…" --setting …` runs the same job from the CLI, with its progress printed.

## Other places

| What | Where |
|---|---|
| Terminals that ended | `logs/terminals` (when `terminal.preserveDeadSessions` is on) |
| Event scripts' output | `logs/scripts` |
| A chat's files (its messages, pictures it made) | `ai/chats/<chat id>/` |
| What pi or Claude Code logged | their own folders (`~/.pi`, `~/.claude`) |
| The startup snapshots | the [Startup](startup.md) page |
