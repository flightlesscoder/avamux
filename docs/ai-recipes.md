# AI recipes

How to get common jobs done with avamux's AI features, step by step. Each recipe names the kind of model that does
the job best. The model picker shows which of yours are that kind: each preset and model is tagged there. The
details are in [Media](media.md), [AI Chat](ai-chat.md) and [AI Workloads](ai-workloads.md). A
[Help chat](ai-chat.md#help-chats) answers the same questions about your own models and presets by name.

## Pictures

### Make a picture from a description

1. In AI Chat, open the model picker (the button at the top of a chat, Ctrl+M). Choose **Media → Image**, then a
   preset.
2. Write the prompt the way that preset's model reads best. **How to write for it** beside the preset says which way:
   - **FLUX, Chroma, Qwen-Image, SD 3, PixArt**: whole sentences, as you would describe the picture to a painter. Give
     the subject and what it does, where it is, the light, then the camera or style. Put text that should appear in
     the picture in quotes.
   - **SDXL**: short phrases and keywords. Give the subject, the setting and the light, then the style.
   - **Illustrious and NoobAI**: Danbooru tags, starting with quality tags (`masterpiece, best quality`), then who,
     how they look, what they do and where, and the framing.
   - **Pony**: its score tags first (`score_9, score_8_up, score_7_up`), then a source tag and a rating tag, then
     Danbooru tags.
   - **SD 1.5**: comma-separated keywords and a good **Leave out** (negative prompt).
3. In the chat's **Settings** (the cog), set **Size** to the model's native size; most are about 1024×1024.
   **Pictures** makes several at once to choose from. A fixed **Seed** gives the same picture again for the same
   prompt.

A preset with a **prompt helper** has a chat model rewrite plain sentences into the tags its model knows, so plain
sentences work there.

From the command line:

```sh
avamux media run image "a red lighthouse on a cliff at sunset, waves below, warm light" --setting size=1216x832
```

### Change something in a picture ("make him wear a jacket")

1. Use an **Edit** preset whose model **edits by instruction**: FLUX Kontext, Qwen-Image-Edit or FLUX.2. The model
   picker tags these "Edits by instruction".
2. In an Edit chat, attach the picture (or edit the chat's last picture, which needs nothing attached). Say what to
   change, and what to keep when it matters: "give him a red leather jacket, keep his face and the background".
3. Go one change at a time. Each message edits the result of the one before.

To change only one part, mark it: open the picture in the **picture editor** (**Edit…** on a picture in a chat, or
**Edit a Picture…** in the command palette). Paint over the part with the Brush, or use **Find…** and name it ("his
shirt"). Then say what to change. The rest of the picture stays exactly as it was.

With a model that does not take instructions (SDXL, Pony, Illustrious …), mark the area and describe what should be
there ("a red leather jacket"). Don't write it as an instruction.

### Remove something ("remove the horse")

- **With an edit model**: "remove the horse". No mask is needed.
- **With any model**: mark the horse (Brush, Box, or **Find…** "the horse") and choose **How → Remove**. With a model
  that paints from a description, **Fill with** says what goes there instead ("grass and fence").
- **From the CLI**, have a vision model find it:

  ```sh
  avamux media run edit "remove the horse" --file field.jpg --setting find="the horse"
  ```

### Make a picture larger, or fill in the background around it

1. In the picture editor, open **Make it larger**. Pick a shape (16:9, 9:16 …), a factor (1.5x) or pixels for each
   side. The frame shows the new size.
2. Describe the whole scene as it should look ("a wide meadow with hills and a fence under a blue sky"), and run it.

Best on an inpainting model (FLUX Fill), Qwen-Image-Edit or FLUX.2; any model works. In a chat, set **Make larger**
in the Edit chat's settings. From the CLI: `--setting expand=16:9`, `expand=256` (all round), `expand=0,0,512,0`
(right side only) or `expand=1.5x`.

### Put a person or thing from one picture into another (reference pictures)

This needs an edit model that takes several pictures: **Qwen-Image-Edit 2509 or 2511**, or **FLUX.2** (klein or
dev). Kontext and the inpainting models take one.

1. In an Edit chat on such a preset, attach the main picture first and the references after it, in one message. In
   the picture editor, the first is the open picture, and you add the references under **More pictures**.
2. Name the pictures by number in the instruction:
   - "put the jacket from picture 2 on the man in picture 1";
   - "the woman from picture 1 sitting on the bench in picture 2, in its evening light";
   - "the dog from picture 2 lying in front of the fireplace in picture 1".
3. Say what to keep ("keep her face and pose from picture 1"). Name things by how they look ("the woman in the blue
   coat") rather than "her".
4. Not quite right? Send the next change as a new message: it edits the result.

From the CLI: `avamux media run edit "put the jacket from picture 2 on the man in picture 1" --file man.jpg --file jacket.jpg`.

### Keep a face or a character the same across pictures

Edit from one picture rather than making new ones. Qwen-Image-Edit is especially good at keeping faces. Each new
message changes the last picture: pose, clothes, background, time of day. To place the character in new scenes,
attach the character as a reference picture (above). For pictures made from a description, a LoRA of the character
does it (`loras` setting: `name:0.8`).

### Use a LoRA

LoRAs work on the sd-server image and edit models. The server must be started with `--lora-model-dir`. The model
picker lists the LoRAs a model's server has. Set **LoRAs** in the chat's settings or a preset: `name:0.8, other:1`.
Some LoRAs also need a trigger word in the prompt; their own page says which.

### Make a short video

Use **Media → Video**. Describe one shot: what moves and how, the setting, then the camera ("slow pan left", "close-up,
tracking"). Attach a picture to start from it as the first frame. **LTX-2** makes the sound with the picture: say what
is heard too (what someone says, in quotes; the sounds; the music). **Sound** in the chat's settings leaves it out. Wan reads a paragraph; LTX-Video likes long, detailed
prompts, and its frame counts are a multiple of 8 plus 1 (17, 33, 49 …).

## Sound

### Transcribe a recording (or make subtitles)

Use **Media → Transcription**. Attach the audio or video, in any format: avamux converts it. Set **Language** when you
know it. **Times** writes when each part was said. whisper-server is the best fit: it runs on the CPU and never waits
for the card.

```sh
avamux media run transcription --file talk.m4a --setting timestamps=yes
```

### Speak text, or copy a voice

Use **Media → Speech**. Write what to say; punctuation sets the pauses.
- **Kokoro** voices are named by language and voice: `af_heart`, `af_nova`, `am_adam`, `bf_emma`, `bm_george` ….
- **Chatterbox and XTTS** copy a voice from a clip you attach: 5–15 seconds of one person speaking clearly.

AI Chat can also read replies aloud with Kokoro: see [AI Chat](ai-chat.md#speaking-replies-kokoro).

### Make music

Use **Media → Music**, on a machine that has a music model. Describe it as tags: genre, mood, instruments, tempo and
voice (`synthwave, dreamy, analog synths, 100 bpm, female vocals`). Put words under **Lyrics** with `[verse]`,
`[chorus]` and `[bridge]` marks; leave Lyrics empty for an instrumental.

## Reading pictures

- **Describe a picture, read the text in it, compare pictures**: use **Media → Vision**. Attach the pictures and ask.
  **Detail** sets how thorough the answer is.
- **Receipts**: use **Media → Receipts**. Attach one receipt, flat and readable. The reply gives the shop, the date,
  each item and its price, and the total, also as JSON.
- **In an agent chat**, a chat model with vision (tagged "Vision" in the picker) reads pictures you paste or attach.

## Chat models

### Which chat model to use

The picker tags each model and says how much of the card it takes and its context. As a guide:
- **Quick questions and small jobs**: a small model (4B–9B) answers fast, even on the CPU.
- **Coding agents and long tool work**: a large model with a long context (32k tokens or more). It needs "Tools" in
  its tags to call tools well.
- **Big mixture-of-experts models (MoE)** run with their experts in RAM ("Experts in RAM") and only the rest on the
  card: big models on a small card, a little slower.
- **Pictures in chat**: a model tagged "Vision".
- **Work that must stay on your machines** (private material): a model that runs on your own computer or another
  machine of yours. Not a hosted API, and not an agent whose model runs elsewhere. In a private chat, avamux keeps
  media jobs' prompt helper to your own machines; which model the chat itself runs on is your choice.
- A model on another machine that "takes the whole machine" waits its turn there, and stops what that machine was
  doing while it answers.

### Make the most of a small context

Start a new chat for a new topic. `/compact` summarises a long conversation so it can go on. A model whose context
is small (under 16k tokens) gets compacted early.

## When something goes wrong

See [Troubleshooting](troubleshooting.md): crash reports, the app log, model server logs, plugins that do not load.
