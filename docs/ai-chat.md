# AI Chat

![A permission request waiting in AI Chat](screenshots/ai/05-ai-chat-permission.png)

AI Chat talks to coding agents that bring their own tools. avamux runs their command lines, signed in as you already
are, and shows what they do: thinking, tool calls, permission requests and questions, pictures, and how full the
context is.

## Providers

The providers are under **Settings → AI Chat**, kept in `ai-providers.json` in the data folder. There are four
kinds to begin with, and plugins can add more (`IAiProvider`; see [Plugins](plugins.md)).

### Claude Code

Runs as `claude -p` with stream-json both ways, one process per chat.

Nothing is restricted unless you set it: it asks before editing or running anything, as it does in a terminal. Its
permission requests and its questions (AskUserQuestion) show as cards above the message box: **Allow**, **Allow for
this chat**, or **Deny** with a reason. A question's options are buttons, with room to type your own answer.

Each Claude Code provider can be given:

| Option | Claude Code flag |
|---|---|
| A permission mode (`default`, `acceptEdits`, `plan`…) | `--permission-mode` |
| Tools it may use without asking | `--allowedTools` |
| Tools it may never use | `--disallowedTools` |
| Extra folders it may use | `--add-dir` |
| Full access: no permission prompts at all | `--dangerously-skip-permissions` |
| avamux's tools: its terminals, wiki, browser panes, AI workloads and the tools of avamux plugins (needs the [MCP tools](mcp.md#other-agents-avamux-mcp-serve) plugin) | `--mcp-config` with `avamux mcp serve` |

### pi

Runs in RPC mode with any model pi knows (`avamux ai models <provider>` lists them). avamux loads a small pi extension
of its own that gives the model an `ask_user` tool and, when set to, asks before chosen tools run
(`--confirm-tools`, `*` for all).

### avamux

avamux runs the conversation itself and talks to a model server directly, over the OpenAI-compatible chat API that
llama.cpp, Ollama, LM Studio, vLLM and hosted APIs share. Nothing else is installed or started for it.

The model list shows what avamux knows about, running ones first:

- **AI Workloads profiles** (see [AI Workloads](ai-workloads.md)). A profile that is not running can still be chosen:
  the bar above the message box offers to start it. Several profiles on one port (start scripts often share one) count
  as running only when their own model is loaded there, and a chat never sends to a server that has another model
  loaded.
- **Other servers that are running** on this computer.
- **The models of any server** listed in the provider's `endpoints` option (comma separated base URLs, such as
  `http://my-box:8080`).
- **Other machines' models**, when a plugin adds a machine (`Ai.RemoteChats`): "Gemma 3 12B (Workstation)". The plugin
  reaches the machine its own way (a certificate of its own, a token), and each reply may wait its turn in that
  machine's queue. A model that takes the whole machine while it answers says so in the list, and the chat says it once
  when it starts waiting. The machine's model list is asked for once a minute at most.

With no model chosen, a chat uses the first one in the list. The provider's `url` option sets a server of its own
instead (a bare model name typed in the list is then sent to it). For a hosted API, give the name of the environment
variable that holds its key in `apiKeyEnv`, or use an `api` profile in AI Workloads.

Because avamux holds the conversation, it gives the model all of it on every turn, as it is now:

- **Replies can be edited** and the model sees the edit. **Editing a message**, **Retry** and switching between
  versions each give the model exactly that branch.
- Pictures are sent as pictures. Thinking is shown when the model streams it, and the effort setting can switch it
  **off** (llama.cpp's `enable_thinking`) or ask for **low**, **medium** or **high**.
- llama-server keeps its prompt cache across turns, because the start of the conversation it is sent does not change.
- The context ring uses the profile's context size, or what llama-server reports.

**Tools** come from the [MCP tools](mcp.md) plugin, which is ready to install but not installed with avamux. Once it
is installed, avamux chats get files and a shell, as pi has them, the web, AI workloads, avamux's terminals, wiki and
browser, a way to ask you questions (as cards, like Claude Code's), and the tools other plugins add. They also get
instructions from `AGENTS.md` and `CLAUDE.md`, and skills. The **Tools** button in the chat's header chooses which tools
the chat may use, and how: each is on (used freely), ask (you are asked each time) or off. Until you choose, reads
are on and everything else asks. Without the plugin, an avamux chat is
a plain conversation.

**Long conversations are compacted**, as pi does it:

- When a conversation nears the model's context window, the older part is summarized by the same model into a
  structured checkpoint: goal, constraints, progress, key decisions, next steps, critical context.
- The conversation then goes on from that summary and the most recent part (about 20k tokens, starting at one of your
  messages). A later compaction updates the summary rather than starting over.
- Compaction also happens when the server says a request does not fit; the request is then sent again.
- `/compact [what to focus on]` compacts now.
- The reply notes when it happened, and the summary is kept with the chat: after a restart, or after an edit, the chat
  goes on from it.
- Provider options:
  - `compaction=off` switches it off.
  - `compactReserve` is the room kept free for replies (default 16k, at most a quarter of a small window).
  - `compactKeep` is how much of the end is kept as it is (default 20k tokens).

**Request fields of your own**: the provider option `body` is a JSON object whose fields go into every request, over
avamux's own: samplers such as `{"temperature": 0.9, "min_p": 0.05, "max_tokens": 2000}`, or anything else the server
takes. The messages, tools and streaming stay avamux's.

**Prompt templates**: `/name` expands a Markdown template (`name.md`) with pi's rules for arguments (`$1`, `$@`,
`${1:-default}`, `${@:2}`):

- Templates are read from avamux's `ai/prompts` in the data folder, pi's `~/.pi/agent/prompts` and Claude Code's
  `~/.claude/commands`.
- They are also read from `.pi/prompts` and `.claude/commands` in the chat's folder and the folders above it. Nearer
  ones win.
- Typing `/` lists the ones that match, with their descriptions; Tab takes the first.
- The model gets the expanded text, and the chat keeps what you typed.

**Sending while a reply is being written**:

- **Enter** steers: the reply ends at the next safe point (once the tools running now have finished) and your message
  goes next.
- **Alt+Enter** waits until the whole reply is done.
- What waits is shown above the message box, each with a button to drop it.
- **Esc** stops the reply and puts what was waiting back into the box.
- Claude Code and pi cannot be steered this way, so their messages wait for the reply to finish.

```sh
avamux ai models avamux                            # profiles and servers it can use
avamux ai chat new "Hello" --provider avamux --model profile:my-model
avamux ai provider set avamux --endpoints http://my-box:8080
```

### Other command lines

Any other agent with a one-shot command line, from a template: `{prompt}` is the message, and `[--model {model}]` is
dropped when no model is set. Each message runs the template once, with the conversation so far in the prompt, and
reads the reply from standard output, as plain text or JSON lines. Presets:

| Preset | Template | Output |
|---|---|---|
| Codex | `codex exec --json --skip-git-repo-check [--model {model}] {prompt}` | jsonl |
| Gemini CLI | `gemini -p {prompt} --output-format stream-json [--model {model}]` | jsonl |
| opencode | `opencode run [--model {model}] {prompt}` | text |
| aider | `aider --message {prompt} --no-stream --yes-always [--model {model}]` | text |

These are best effort and not tested by avamux.

## Media chats

On the **Media** side of the model picker (below), a new chat becomes a media chat: pictures, video, speech,
transcription, vision or receipts, on your own models, with the chat's own settings for its mode. See [Media](media.md).

## Help chats

A Help chat is a conversation about avamux itself, with a chat model of yours. Open one with **Ask about avamux…** in
the command palette, or on the **Help** side of the model picker. Ask it anything about avamux:
- what a page, button or setting does, and how to do something with it;
- which of your models, presets and settings suit a job, and why;
- a prompt for a picture, written the way that preset's model reads best;
- how to edit a picture, combine reference pictures, transcribe a recording or copy a voice;
- where logs, crash reports, chats and settings are kept;
- how to find out why something failed.

It answers. It has no tools, cannot see the screen and changes nothing, so paste what it needs to see: an error, a
log, a picture.

**What it knows.** The model is given:
- avamux's own documentation: these pages, built into avamux;
- every command of the CLI with its arguments;
- every setting with its default and what it does;
- the help files of installed plugins (`help.md`, and `docs/*.md`, in a plugin's folder);
- how to write prompts for each model family your presets run on;
- your setup, read when the chat starts:
  - the folders avamux uses;
  - the plugins, on or off;
  - the AI Chat providers;
  - the chat models, with their tags, context and card use;
  - the AI Workloads profiles, and which run now;
  - other machines and what they offer;
  - the media presets with their settings;
  - the settings you changed. Secrets are left out.

When the model runs somewhere other than your own machines (a hosted API), what private presets add to prompts is
left out too.

**Room.** All of that comes to about 100k tokens. A model whose context has room for it gets it whole, once. Others
get your setup and a list of contents up front. With each question they also get the parts of the documentation that
best answer it, found by its words. What was given earlier stays in the conversation, so the server's prompt cache
keeps it. With a 32k context, the first question gets about 8k tokens of documentation, and later ones a little less each. Larger contexts and
bigger models answer better.

**Its model.** Help chats run on the chat models the avamux harness reaches: AI Workloads profiles, servers that run
now, other machines' models. Choose one on the Help side of the model picker. The one chosen last is where the next
Help chat starts (`ai.helpModel`); with none chosen, a running one. A small model on the CPU answers simple questions
well. For "which model and settings should I use" and for prompts, a larger one does better.

```sh
avamux ai ask "Where are crash reports kept?"            # a Help chat; the answer is printed
avamux ai ask "Which preset should I use to remove something from a photo?" --model profile:qwen
avamux ai chat send <chat> "And from the command line?"  # carry on in the same chat
avamux ai knowledge --question "how do I make a picture larger"   # what a question finds, and how big it all is
avamux ai knowledge --setup                              # your setup, as Help chats see it
```

## The model picker

The button at the top of a chat says what it runs on ("pi · Qwen3.6 35B · high", "Image · Chroma Fine"). It, or
**Ctrl+M**, opens the model picker:

- **Left**: **Agents** (each provider: Claude Code, pi, avamux …), **Media** (each mode) or **Help** ([questions about
  avamux](#help-chats)). A chat keeps its kind once it has begun; within it the agent can change.
- **Middle**: the agent's models or the mode's presets, grouped (running ones first, then this PC, other machines,
  APIs). Search by name or tag, or switch on a tag ("Running", "Vision", "Workstation") to see only those. A name that is not
  listed can be typed and used as it is.
- **Right**: the one selected, described:
  - **tags**: running or not, what it can do (thinking, tools, vision, audio), what it is (size, quantization, mixture
    of experts, experts in RAM, a draft model), where it runs;
  - its **context** (and what the model itself can take);
  - how much of the **card** it takes: measured while it runs, else what it used the last time it ran, else reckoned
    from its files and arguments (the weights it puts on the card, its projector, the context's KV cache at its cache
    type, `--n-cpu-moe`, `--max-vram`), with how that was reckoned beneath;
  - where it runs and whether it runs now, with **Start it now** or **Stop**;
  - hints: what it is good to know, and for media presets how to write prompts for its model family;
  - details: its file, format, layers, experts, projector, the preset's settings.
- **Bottom**: the effort or thinking level (for providers that have one), and **Use** (or double-click a row).

`avamux ai models <provider> --details` and `avamux media preset info <preset>` print the same descriptions.

## Chats

- **Per chat**: provider, model (from the model picker, or type any name there), effort or thinking level, and the folder the agent
  works in: the wiki by default, or `ai.chatFolder`. New chats start with `ai.chatProvider` (empty: the first one).
- **Context**: the ring in the header shows how full the context is.
- **Usage limits**: beside it, how much of the account's limits is used, as Claude Code last said (`5 h 50% · week
  42%`; the tooltip says when each resets). Plugins read the same readings from `ChatService.RateLimits`.
- **Thinking** is shown while it happens, with the time so far, and folded away after ("Thought for 12 s");
  `ai.expandThinking` leaves it open.
- **Progress**: work that says how far it is shows it with a bar instead: a media job's stage and steps, a server
  starting, and a long prompt a llama.cpp server is reading ("Reading the conversation: 4,096 of 12,000 new tokens").
- **Tool calls** are one line each, which opens to show the input and output.
- **Replies** are markdown with selectable text, code blocks with a copy button, tables, and pictures (from markdown,
  or files the reply names by path) that open full size and can be saved, copied or shown in their folder.
- **Attachments**: paste or drop pictures and files, or use the paperclip. Pictures go to models that take them as
  pictures; other files are saved with the chat and named by path for the agent to read.
- **Keeping**: chats are kept in `ai/chats/` in the data folder and carry on after a restart.

Each message can be copied, inserted into the wiki, or [spoken](#speaking-replies-kokoro).

## Private chats

A chat's menu (right-click it in the list) has **Make Private**; a chat on a private media preset
(`avamux media preset set <preset> --private yes`) is private from the start. A private chat:

- has a lock in the list, and is not titled from what is written in it ("Private chat", unless you rename it);
- is left out of `avamux ai chat list`, and `ai chat show`, `send` and the rest refuse it, unless given `--private`:
  an agent working through avamux's command line does not come across it by chance;
- has its pictures blurred until you show them (**Pictures hidden** in the header, or click one), each time it is opened;
- runs a media preset's prompt helper only when that runs on your own machines (avamux's harness on a workload here, on
  another machine a plugin adds, or at a local or private address); otherwise the prompt is used as written.

It is a guard against things being seen or sent by accident, not encryption: its files are in `ai/chats/` and its
pictures in its folder as any chat's are, and an agent that is told to may still read them.

## Editing and branching

- **Edit one of your messages** to send it again. The old exchange stays, and ‹ 1/2 › switches between the versions.
  Claude Code and pi branch their own conversation at that point, so each version continues from what the agent
  really saw.
- **Retry** writes a reply again, the same way.
- **Edit a reply** to change its saved text (nothing is sent; it is marked "edited"). This is only offered where the
  model will see the change: for avamux and command-line providers, which are given the whole conversation every turn. Claude
  Code and pi keep their own copy of the conversation, so an edited reply would only change avamux's copy; their
  replies cannot be edited.

## Keys

| Keys | What they do |
|---|---|
| Enter | Send; while a reply is being written, steer it (avamux chats; others wait for the reply) |
| Alt+Enter | While a reply is being written: send after it |
| Shift+Enter | New line |
| Ctrl+V, Shift+Insert | Paste; copied pictures and files become attachments |
| Esc | Stop the reply (and put messages waiting to be sent back into the box) |
| Ctrl+N | New chat |
| Ctrl+Enter / Esc | While editing a message or reply: send or save it / cancel |

## Speaking replies (Kokoro)

The speaker button on a reply reads it aloud with [Kokoro](https://github.com/thewh1teagle/kokoro-onnx), sentence by
sentence. Code blocks are skipped, and so is anything after a line that is only `---`.

It is **off by default**. The first time something is to be spoken, avamux asks whether to switch it on, or says what
is missing if it is not set up. To set it up, point avamux at a Python with `kokoro_onnx` installed and at the model
and voices files, for example in `~/avamux.local.json`:

```json
{ "ai": { "tts": {
  "python": "/path/to/venv/bin/python",
  "model": "/path/to/kokoro-v1.0.onnx",
  "voices": "/path/to/voices-v1.0.bin"
} } }
```

A small helper keeps the model loaded and unloads it after `ai.tts.idleMinutes` without speaking. Switching
`ai.tts.enabled` off, or quitting, ends it and anything playing.

| Setting | Default | What it does |
|---|---|---|
| `ai.tts.enabled` | false | Speech at all. Nothing starts until it is on. |
| `ai.tts.python` | empty | The Python that has `kokoro_onnx` (and onnxruntime). |
| `ai.tts.model` | empty | `kokoro-v1.0.int8.onnx` or `kokoro-v1.0.onnx`. |
| `ai.tts.voices` | empty | `voices-v1.0.bin`. |
| `ai.tts.voice` | `af_nova` | The voice. |
| `ai.tts.speed` | 1.05 | |
| `ai.tts.volume` | 0.85 | 0 to 1. |
| `ai.tts.autoSpeak` | false | Read every reply as it is written. |
| `ai.tts.idleMinutes` | 10 | Unload the model after this long without speaking; 0 keeps it loaded. |

```sh
avamux ai tts status                   # on or off, set up or not, and the voices
avamux ai tts on && avamux ai tts say "Build finished"
avamux ai tts stop && avamux ai tts off
```

Speech is also open to plugins (`context.SpeakAsync`), and AI Actions' Summarize window has a Speak button.

## From the command line

```sh
avamux ai providers                         # and: ai kinds, ai models <provider>
avamux ai provider add Codex --kind command --command codex \
  --template "exec --json --skip-git-repo-check [--model {model}] {prompt}" --output jsonl
avamux ai provider set claude-code --allowed-tools "Read,Grep,Glob"   # limits are off unless set
avamux ai provider set claude-code --permission-mode acceptEdits --folders ~/code/shared
avamux ai run "Summarise the README in one line" --provider claude-code --model haiku   # no tools unless --tools
avamux ai chat new "When did we decide on pre-navigation injection?"   # opens it in AI Chat (--no-open not to)
avamux ai chat list && avamux ai chat send <chat> "And why?"
avamux ai chat show <chat> && avamux ai chat stop <chat>
avamux ai chat requests <chat>                # what it waits for: permission requests, questions
avamux ai chat answer <chat> <request> allow  # or allow-chat, or deny --reason "…"
avamux ai chat answer <chat> <request> "the dog"   # a question: its answer (several: --answer … for each)
avamux ai chat private <chat> [on|off]        # private chats are left out unless --private is given
avamux ai ask "How do I split a terminal?"     # a Help chat (see Help chats)
```

`ai run` and `ai chat new` take `--provider`, `--model`, `--effort` and `--folder`.

## Settings

| Setting | Default | What it does |
|---|---|---|
| `ai.chat` | true | Show the AI Chat page. |
| `ai.chatProvider` | empty | The provider new chats start with. Empty: the first one. |
| `ai.chatFolder` | empty | The agent's working folder for chats and actions. Empty: the wiki. |
| `ai.expandThinking` | false | Show thinking open rather than folded. |
| `ai.helpModel` | empty | The chat model Help chats start with. Empty: a running one. |

Chats in progress also show on the [AI Workloads](ai-workloads.md) page's Tasks tab, where they can be stopped.
