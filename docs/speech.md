# Speech

avamux can read text aloud: a reply in AI Chat (its speaker button, or every reply as it is written), plugins (AI
Actions' Summarize window, a plugin's `context.SpeakAsync`), and `avamux speech say`. Text is spoken sentence by
sentence; code blocks are skipped, and so is anything after a line that is only `---`.

Speech is **off by default**. The first time something is to be spoken, avamux asks whether to switch it on, or says
what is missing if the engine is not set up. Everything about it is under **Settings → Speech**: the engine, its voice,
speed and volume, and Kokoro's files. **Test Voice** says a sentence with what is set, and **Detect Again** looks for
engines and voices installed since.

## Engines

**Kokoro** is the default: natural voices from a small local model, run by avamux. The others are programs avamux
finds on the computer, and the engine list offers only those that are there, then the
[speech servers under AI Workloads](#speech-servers):

| Engine | `speech.engine` | Where | Voices |
|---|---|---|---|
| [Kokoro](https://github.com/thewh1teagle/kokoro-onnx) | `kokoro` | Anywhere, once set up (below) | `af_nova`, `af_heart`, `bf_emma`, `bm_george` … (from its voices file) |
| macOS speech | `say` | macOS | The Mac's voices, including **Enhanced** and **Premium** ones you download under System Settings → Accessibility → Spoken Content → System voice → Manage Voices. They are listed first. |
| Windows speech (SAPI) | `sapi` | Windows | The voices installed for Windows (Settings → Time & language → Speech adds more). |
| speech-dispatcher | `speech-dispatcher` | Linux | Whatever the desktop's speech service is set up with (`spd-say`). |
| [eSpeak NG](https://github.com/espeak-ng/espeak-ng) | `espeak-ng` | Linux, macOS | Over a hundred languages; small, quick and robotic. |
| [Piper](https://github.com/rhasspy/piper) | `piper` | Linux, macOS | Natural neural voices, fast on a CPU: each an `.onnx` file with its `.onnx.json`, found in `~/.local/share/piper` (or `piper-voices`), `/usr/share/piper-voices`, and AI Workloads' model folders. |
| [Flite](http://cmuflite.org) | `flite` | Linux | A few English voices. |
| Pico (SVOX) | `pico` | Linux | Six languages (`pico2wave`); its speed cannot be changed. |
| [Festival](http://www.cstr.ed.ac.uk/projects/festival/) | `festival` | Linux | The voices installed for Festival (`text2wave`). |
| A speech server | `workload:<profile id>` | Wherever AI Workloads has one | Clips of the voice to copy, and the server's own voices if it lists them. |

Each engine but speech-dispatcher writes a sound file per sentence, which avamux plays (with `pw-play`, `paplay` or
`aplay` on Linux, `afplay` on macOS), so `speech.volume` applies and the next sentence is made while one plays.
speech-dispatcher speaks by itself: its own volume applies, and it cannot speak into a file (Media's Speech mode needs
another engine). Stopping it cancels what speech-dispatcher was saying, from any program.

The voice list follows the engine. Choosing another engine sets the voice back to the engine's own when the voice set is
not one of its, and a voice an engine does not have (a plugin's Kokoro voice, with eSpeak chosen) is passed over for the
one set, or the engine's own. A Piper voice can also be set by typing its `.onnx` file's path.

## Speech servers

An [AI Workloads](ai-workloads.md) profile that serves **speech** over OpenAI's `POST /v1/audio/speech` is offered as an
engine under its own name (marked "AI Workloads"). Examples are Chatterbox, XTTS or Kokoro-FastAPI, set up by hand or
imported by a plugin. These voices are larger models, usually on the graphics card.

- **Starting.** When something is to be spoken and the server does not answer, avamux starts its profile. It does
  this only when the start stops nothing else (a chat model on the card, something on its port) and no game is using
  the card. Otherwise it says why and leaves it, and you can start it under AI Workloads yourself. A server that is
  loading its model is waited for, and the sentences given meanwhile are spoken once it answers.
- **Stopping.** avamux leaves the server running after speaking. The profile's idle minutes stop it when nothing
  has been said for that long, as for any workload.
- **Voices.** A server copies a voice from a short clip (a few seconds of someone speaking, as `.wav`, `.flac`,
  `.mp3` or `.ogg`). The voice list shows the clips in avamux's voices folder (`voices` in avamux's data folder) and
  in a `voices` folder beside the server's model, or in its model folder. A clip elsewhere can be set by typing its
  path. A server that lists voices of its own (`GET /v1/audio/voices`, as Kokoro-FastAPI does) offers those too.
  Empty is the server's own voice. XTTS has none, so the first clip found is used.
- **Speaking.** Each sentence is one request, so the next is made while one plays, and `speech.volume` applies.
  Media's Speech mode talks to the same servers on its own, as before.

## Kokoro

Point avamux at a Python with `kokoro_onnx` installed and at the model and voices files, under Settings → Speech or in
`~/avamux.local.json`:

```json
{ "speech": { "kokoro": {
  "python": "/path/to/venv/bin/python",
  "model": "/path/to/kokoro-v1.0.onnx",
  "voices": "/path/to/voices-v1.0.bin"
} } }
```

A small helper keeps the model loaded and unloads it after `speech.kokoro.idleMinutes` without speaking. Switching
speech off, choosing another engine, or quitting ends it and anything playing.

## Settings

| Setting | Default | What it does |
|---|---|---|
| `speech.enabled` | false | Speech at all. Nothing starts until it is on. |
| `speech.engine` | `kokoro` | Which engine speaks (the ids above; a speech server's is `workload:` and its profile's id). |
| `speech.voice` | empty | The engine's voice; empty is the engine's own (Kokoro's is `af_nova`). For a speech server, a voice clip's path. |
| `speech.speed` | 1.05 | 1 is normal. |
| `speech.volume` | 0.85 | 0 to 1. |
| `speech.autoSpeak` | false | Read every reply in AI Chat as it is written. |
| `speech.kokoro.python` | empty | The Python that has `kokoro_onnx` (and onnxruntime). |
| `speech.kokoro.model` | empty | `kokoro-v1.0.int8.onnx` or `kokoro-v1.0.onnx`. |
| `speech.kokoro.voices` | empty | `voices-v1.0.bin`. |
| `speech.kokoro.idleMinutes` | 10 | Unload the model after this long without speaking; 0 keeps it loaded. |

These were `ai.tts.*` before (`ai.tts.python` is now `speech.kokoro.python`, `ai.tts.enabled` is `speech.enabled`
and so on). Settings files that use the old names still work, and a file is changed to the new names the next time a
setting is saved into it; `avamux settings set ai.tts.enabled true` still works too.

## From the command line

```sh
avamux speech status                    # on or off, the engine and voice, what is missing
avamux speech engines                   # Kokoro, the engines found here, and the speech servers
avamux speech engine espeak-ng          # use another (back to its own voice if the one set is not its)
avamux speech engine workload:my-tts    # a speech server under AI Workloads
avamux speech voices                    # the engine's voices (--again after installing some)
avamux speech on && avamux speech say "Build finished"
avamux speech stop && avamux speech off
```

`avamux ai tts …` (status, on, off, stop, say) are the old names of these.
