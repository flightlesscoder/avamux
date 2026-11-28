# Media

Media chats make and read media instead of talking with an agent: pictures, short videos, speech, transcripts,
descriptions of pictures and receipts read. They run on your own models, through [AI Workloads](ai-workloads.md):
nothing is downloaded, and nothing runs until a job needs it.

## Modes

| Mode | Makes or reads | Runs on a profile that serves |
|---|---|---|
| Image | Pictures from a description; attach a picture to change it | `image` (sd-server) |
| Video | Short videos from a description, or from a first frame you attach | `video` (sd-server with Wan, LTX …) |
| Speech | Speech from text; attach a clip to copy a voice (Chatterbox, XTTS) | `speech` (an OpenAI-style speech server), or Kokoro |
| Transcription | Text from the speech in audio or video you attach | `transcription` (whisper-server, or an audio model such as Voxtral) |
| Vision | Descriptions of pictures you attach, the text in them, answers about them | `vision` (a chat model with a projector) |
| Receipts | The shop, date, items, prices and total of a receipt you attach, also as JSON | `vision` |
| Music | Songs from a description and lyrics | `music` (on a machine that has a music model) |

`avamux media modes` lists them, with the profiles that serve each. What a profile serves is worked out from what it
runs, or set on it (see [What a profile serves](ai-workloads.md#what-a-profile-serves)); profiles a plugin imports from
another program are offered by themselves.

## Media chats

In AI Chat, the button at the top (what the chat runs on) opens the model picker. Its **Media** side makes the next
chat a media chat: choose a mode, then one of its presets. Beside the list, each preset says what it runs on (and
whether that runs now, with **Start it now**), how much of the card it takes, its model family as a tag ("SDXL ·
Pony"), and **how to write for it**: tags or sentences, quality tags and what to leave out for that family, its native
sizes, and what the preset adds to every prompt. **Settings** has the chat's own settings for its mode:

- **Runs on**: the best workload for the mode (one that is running first; whisper before audio models, since it keeps
  off the card), or one you choose.
- The mode's settings: size, steps, guidance, sampler, what to leave out and what every prompt starts with (image and
  video); frames (video); voice, speed and language (speech); language and times (transcription); detail (vision).

Each message is one job. While it runs, the reply says how it is going ("Starting Chroma…", "Making the picture,
14 s"); Stop cancels it. A workload that is not running is started first, as **AI Workloads → Start** does: what
shares its card or port is stopped, unless it is answering someone. The job shows under AI Workloads → Tasks.

What a job makes is kept with the chat (in its folder, under `media/`) and shown in the reply: pictures as pictures,
audio with a player (play, pause, drag to move), video as its first frame that opens a player, transcripts and receipts
as text with their files.

## This PC's card, and other machines

**One job at a time on the card.** Media jobs on workloads that use this PC's graphics card take turns; one on the CPU
(whisper, Kokoro) never waits. While a job has the card, others that use it hold off: a plugin can add such a queue
(`Workloads.CardHolds`), which finishes what it is running and starts nothing new until the job is done. Starting a
server on the card holds them off too, while it loads. A game on the card makes a job wait (or go elsewhere, below).

**Other machines.** A plugin can add another machine that runs media work (`Media.Runners`): its offers are presets
too (`<machine>-<id>`, "Music (Workstation)"), and a job sent there waits its turn in that machine's own queue. Where a
mode runs is the **placement**: avamux's (`ai.placement`), a preset's or a chat's own (the setting `placement`, or
**Where** in a chat's Settings):

| Placement | Where a job runs |
|---|---|
| `local-first` (the default) | Here when something here serves the mode; there when nothing does, when a game is on the card, or when what it needs here is busy. |
| `remote-first` | There when the other machine offers the mode, else here. |
| `local-only` | Here, never elsewhere. |
| `remote-only` | There, never here. |

```sh
avamux media runners --fresh                 # the other machines and what each offers now
avamux settings set ai.placement remote-first
avamux media run music "a sea shanty about a lost sock" --setting seconds=60
```

## Presets

A preset is a mode with its own name, workload and settings: "Chroma Fine" is Image on Chroma at 30 steps. The plain
modes are presets too. **Settings → Save as a preset…** in a chat keeps its settings as one; plugins can add their own
(a machine's cast of image models, say).

```sh
avamux media presets
avamux media preset add "Chroma Fine" --mode image --profile chroma --setting steps=30 --setting size=1024x1024
avamux media preset set "Chroma Fine" --setting cfg=3.5
avamux media preset add "Tagged" --mode image --prompt-helper avamux   # a chat model writes the tags first
avamux media preset remove "Chroma Fine"
```

A **prompt helper** (image and video) is an AI Chat provider whose model rewrites the description first, as the tags
an image model knows. It is used when its server is answering (it is not started for this).

## From the command line

```sh
avamux media run image "a red lighthouse at sunset" --setting steps=20 --setting size=832x1216
avamux media run transcription --file talk.m4a --setting timestamps=yes
avamux media run vision "What does the sign say?" --file photo.jpg
avamux media run speech "Good evening." --setting voice=af_nova --out ~/Speech
avamux media chat "Chroma Fine" "a fox in the snow"   # opens a media chat in AI Chat
```

`media run` prints what the job said and the files it made (in `ai/media` in the data folder, or `--out`).

## For models

With the [MCP tools](mcp.md) plugin, models get the **Media** pack: `generate_image`, `generate_video`, `speak`,
`transcribe_audio`, `describe_image` and `read_receipt`. Each runs a media job and hands back what it made (pictures as
pictures). Making things asks first, by default; reading pictures and transcribing do not.

## How each runs

| Runtime | How avamux talks to it |
|---|---|
| sd-server | Its job API (`/sdcpp/v1/img_gen`, `vid_gen`, polled), starting from the defaults the server was launched with; video as webm when the server can write it. Older servers: `/sdapi/v1/txt2img`. |
| whisper-server | `/inference` (or the path it was given), after ffmpeg makes the recording 16 kHz mono WAV. |
| Audio chat models | The recording as an `input_audio` part before the words, which are not "Transcribe this audio" (models trained on that refuse it). |
| Speech servers | `/v1/audio/speech` (OpenAI style), with a voice name or a reference clip. |
| Kokoro | avamux's own voice ([AI Chat](ai-chat.md#speaking-replies-kokoro)), into a file. |
| Vision models | `/v1/chat/completions` with the pictures, streamed. |

Audio plays through `ffplay`; video in a window with a web player (webm, mp4), or ffplay's own for other formats.
