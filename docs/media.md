# Media

Media chats make and read media instead of talking with an agent: pictures, short videos, speech, transcripts,
descriptions of pictures and receipts read. They run on your own models, through [AI Workloads](ai-workloads.md):
nothing is downloaded, and nothing runs until a job needs it.

## Modes

| Mode | Makes or reads | Runs on a profile that serves |
|---|---|---|
| Image | Pictures from a description; attach a picture to change it | `image` (sd-server) |
| Edit | A picture changed: by instruction, in a marked area, things removed, made larger ([below](#editing-pictures)) | `image` (sd-server) |
| Video | Short videos from a description, or from a first frame you attach; with LTX-2, their sound too | `video` (sd-server with Wan, LTX …) |
| Speech | Speech from text; attach a clip to copy a voice (Chatterbox, XTTS) | `speech` (an OpenAI-style speech server), or Kokoro |
| Transcription | Text from the speech in audio or video you attach | `transcription` (whisper-server, or an audio model such as Voxtral) |
| Vision | Descriptions of pictures you attach, the text in them, answers about them | `vision` (a chat model with a projector) |
| Receipts | The shop, date, items, prices and total of a receipt you attach, also as JSON | `vision` |
| Music | Songs from a description and lyrics | `music` (on a machine that has a music model) |

**Modes from plugins.** A plugin can add a mode of its own (`MediaModes.Added`, a `MediaMode` with its settings, an
icon, and its presets through `Media.PresetSources`; a preset's `Group` is the heading it is listed under in the model
picker). A mode with `Converse` set holds conversations: each chat in it gets a session the plugin makes, given the
conversation so far, and its replies can be edited, as an avamux harness chat's can. `Plain = false` leaves the mode
out of the presets when only its own presets make sense. While the plugin is off its mode and presets are not there.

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

Each message is one job. While it runs, the reply says how it is going, with a bar: a server being started says
what it is doing as it loads ("Starting Chroma: loading the model, 40 s"), and sd-server's jobs their stage and steps
("Making the video: drawing, step 3 of 8, 1 min 12 s"; then turning it into frames, making the sound, writing the
file). Stop cancels it. A workload that is not running is started first, as **AI Workloads → Start** does: what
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

## Editing pictures

The **Edit** mode changes a picture. In an Edit chat, a message without a picture of its own edits the chat's last
picture (the last one made, or attached), so each message carries on from the one before: "give him a red jacket",
then "make it night".

| Operation (`operation`) | What it does | Best on |
|---|---|---|
| `instruct` | Does what you say to the picture, keeping the rest | An edit model: FLUX Kontext, Qwen-Image-Edit, FLUX.2 |
| `inpaint` | Repaints the marked area from a description of what goes there | An inpainting model (FLUX Fill, SDXL inpainting), or any |
| `remove` | Fills the marked area in to match what is around it | Any; an edit model is told to remove it, others what goes there instead |
| `outpaint` | Makes the picture larger (`expand`), painting the new margins | An inpainting model, or any |
| `vary` | Redraws the whole picture loosely (Change sets how much) | Any |
| `auto` (the default) | `outpaint` when `expand` is set; `remove` or `inpaint` with a mask; else `instruct` | |

Without a preset's own workload, an edit goes to the model best at it: an instruction to an edit model, a marked area to an
inpainting model. A model that cannot follow instructions redraws the picture instead, and says so. The model picker tags
each Edit preset with how its model edits ("Edits by instruction", "Inpainting model", "Repaints marked areas"), and
gives hints for writing to it.

**What changes.** `mask` is a picture of it (white changes, black stays); a PNG with see-through parts is its own mask.
avamux grows the mask (`grow`, 8 px), and afterwards lays what the model made over the original through a softened copy
of it (`feather`), so everything outside the mask stays exactly as it was. A small marked area is worked on by itself at
the model's own size (`focus`: `auto`, `masked` or `whole`), which gives it far more detail, then scaled back.

**Finding it by words.** `find` ("the horse", "his shirt") has a vision model mark it: it is asked for boxes, and each
box (or the oval in it, `find-shape`) becomes the mask. `finder` names the vision workload to ask (an AI Workloads
profile); without it, the best one that serves vision. A model that will not mark something says why, in its own
words: pick another finder then. `avamux media find` writes the mask as a file:

```sh
avamux media find field.jpg "the horse" --out horse.png --grow 12
avamux media run edit "remove the horse" --file field.jpg --setting find="the horse"
```

**How each kind of model is given the work.** A model that paints from a description gets the picture with the mask
on its noise (only the marked part is repainted). An instruction model is instead shown the area (with room around it) as
a reference and edits it whole, and the soft mask keeps its change to what is marked; a description ("a red barn") is
told to it as an instruction ("Add a red barn"). To make a picture larger, Qwen-Image-Edit is shown plain grey margins and
told to extend the scene into them; FLUX.2 and Kontext repaint blurred margins under a mask.

**Larger.** `expand` is `256` (all round), `left,top,right,bottom` (`0,0,512,0`), a shape (`16:9`, grown out from the
middle) or a factor (`1.5x`). The new margins start as the picture's edges stretched and blurred; describe the whole
scene.

**More pictures.** Pictures attached after the first are references for models that take several (Qwen-Image-Edit 2509
and 2511, FLUX.2): "put the jacket from picture 2 on the man in picture 1".

**LoRAs** (`loras`, also for Image): `name:0.8, other:1`, by the names the server lists (it is started with
`--lora-model-dir`), or by path.

avamux sends the pictures at a size the model was trained for (about a megapixel; 512 px for SD 1.5), each side a
multiple of 64, and gives back a picture the size of yours (bigger when made larger).

```sh
avamux media run edit "give him a red leather jacket" --file photo.jpg
avamux media run edit "a red leather jacket" --file photo.jpg --setting mask=jacket-mask.png --preset "Pony"
avamux media run edit "remove the horse" --file field.jpg --setting mask=horse.png
avamux media run edit "a beach at sunset" --file photo.jpg --setting expand=16:9
```

## The picture editor

**Edit…** on a picture in a chat (its pencil, or right-click), **Edit a Picture…** in the command palette, or
`avamux media edit <picture>` opens it in the picture editor:

- **Mark what to change**: Brush (B; right button or Alt erases, `[` and `]` size it), Eraser (E), Box (R), Lasso (L),
  or **Find…** by name (a vision model marks it). Invert (I), Grow, Shrink, Clear (Delete), All. Nothing marked: the
  whole picture is the model's.
- **Say what to change**, choose **How** (Auto, Edit by instruction, Repaint, Remove, Make larger, Redraw) and **With**
  (an Edit preset in the model picker; an Image preset works too, for its workload and what it adds to every prompt).
- **Make it larger**: a shape (1:1, 4:3, 3:2, 16:9, 9:16), a factor (1.5x, 2x), +256, or pixels for each side; the frame
  shows the new size.
- **More pictures** for models that take several; **More settings**: Change, Pictures (several to choose from), Work on,
  Steps, Guidance, Seed, Grow mask, Soft edge, Leave out, LoRAs, Finds with.
- **Change it** (Ctrl+Enter) runs the edit; Stop (Escape) cancels it. Each edit is a new **version**; with several
  pictures, **Choose** puts another in its place. Undo and redo (Ctrl+Z, Ctrl+Shift+Z) take back mask strokes, then
  versions; hold **Before** (or `\`) to see the version before. Crop (C, then Enter), Turn and Flip make versions too.
- Move about with the wheel (zoom), Move (H), Space or the middle button (pan), Fit (F) and 1:1 (0).
- **Save as…** (PNG, JPEG or WebP), Copy, and **Send to the chat** (it goes in the message box of the chat the picture
  came from). Every version is kept in the edits' folder (`ai/edits` in the data folder).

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

### Options: Fast, Balanced, High quality

A preset can have **options**, ways to run it from lightest to best: each its own workload (a bigger quant of the
model, or a bigger model) and settings, and about how much memory it needs (RAM and card together). Choose one in the
model picker's **Option** row, under the list, or in the chat's **Settings**; the chat keeps it (as its effort), and
the header shows it ("Video · Wan 2.2 · Balanced"). The picker marks options that need more memory than is free now
with ⚠. **Auto** (offered when two or more options say what they need) picks the best that fits when the job starts,
counting idle model servers avamux would stop as free. A preset without options runs as it is.

Plugins give options in `MediaPreset.Options` (`MediaPresetOption`: `Id`, `Name`, `Description`, `Profile`,
`ImageProfile`, `Settings`, `MemoryGb`). The usual ids are `fast`, `balanced` and `quality` (and `default`, which a
chat gets when it has chosen none; else the first); any other id works too.

```sh
avamux media run wan "a heron lands on a pond" --option balanced
avamux media run wan "a heron lands on a pond" --option auto
avamux media presets --mode video        # each preset's options, with their workloads and memory
```

### Video length

A video preset can be given a **length** in seconds (the setting `length`; over `frames`). avamux fits it to the model
with these settings, which a preset or its option gives:

| Setting | Meaning |
|---|---|
| `fps` | The model's frame rate (Wan 2.2 A14B 16, TI2V-5B and LTX 24). |
| `frame-step` | Frame counts the model takes are step × n + 1 (Wan 4, LTX 8). |
| `max-frames` | The longest clip the model makes well in one go; none: no limit. |
| `min-fps` | The lowest frame rate one clip may be made at to hold more seconds (default: never lower). |
| `extend` | `no`: one clip only (the length is cut to it). Otherwise longer videos are clips that each start from the last frame of the one before, joined (ffmpeg); a preset's `ImageProfile` (an image-to-video model) makes the clips after the first. |
| `max-length` | Seconds a video may be at most (default 60). |

The reply says what was changed to fit ("2 clips of up to 5 s, each from the last frame of the one before").

LoRAs for the high-noise model of a two-model video model (Wan 2.2 A14B) are written `high:name:weight`; the rest go
to its low-noise model. The setting `high-steps` is that model's steps (on top of `steps`, the low-noise model's).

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

With the [MCP tools](mcp.md) plugin, models get the **Media** pack: `generate_image`, `edit_image`, `generate_video`, `speak`,
`transcribe_audio`, `describe_image` and `read_receipt`. Each runs a media job and hands back what it made (pictures as
pictures). `generate_video` takes `seconds` (its length) and the media tools take `option` (fast, balanced, quality, auto). Making things asks first, by default; reading pictures and transcribing do not.

## How each runs

| Runtime | How avamux talks to it |
|---|---|
| sd-server | Its job API (`/sdcpp/v1/img_gen`, `vid_gen`, polled), starting from the defaults the server was launched with; video as webm when the server can write it. A model that makes sound (an audio VAE is loaded: LTX-2) is asked for avi, the only container sd-server writes sound into, and ffmpeg makes that a webm (VP9 and Opus) that plays with its sound (setting `sound`: `no` leaves it out). Older servers: `/sdapi/v1/txt2img`. |
| whisper-server | `/inference` (or the path it was given), after ffmpeg makes the recording 16 kHz mono WAV. |
| Audio chat models | The recording as an `input_audio` part before the words, which are not "Transcribe this audio" (models trained on that refuse it). |
| Speech servers | `/v1/audio/speech` (OpenAI style), with a voice name or a reference clip. |
| Kokoro | avamux's own voice ([AI Chat](ai-chat.md#speaking-replies-kokoro)), into a file. |
| Vision models | `/v1/chat/completions` with the pictures, streamed. |

Audio plays through `ffplay`; video in a window with a web player (webm, mp4), or ffplay's own for other formats.
