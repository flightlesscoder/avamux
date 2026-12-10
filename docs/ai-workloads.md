# AI Workloads

AI Workloads is where everything that runs models or AI work shows up, whoever started it, and where avamux acts as
the admin: it can stop anything it can see (asking first when it did not start it), start and swap model servers,
and say why one failed. The page has four tabs: **Running**, **Profiles**, **Tasks** and **Models**.

## Running

Everything AI on this computer, and on other machines plugins reach:

- **Model servers**: llama.cpp servers and RPC servers, whisper.cpp, Ollama and its loaded models, LM Studio, vLLM,
  Kokoro…
- **Coding agents**: Claude Code and pi, wherever they run: in avamux terminals, in AI Chat, anywhere else.
- **AI containers**, running or stopped (Open WebUI, ComfyUI, SillyTavern, vLLM, CUDA build boxes…), which can be
  started and stopped from here.

Each row has its port, context, GPU and RAM use, how long it has run and who started it. Open a row for its details
and its log (a server's log, a start script's output, an AI run's thinking and reply), followed live. The details
include the **Command** a program runs with, whoever started it (one option a line, ready to paste into a shell;
for a stopped profile, what it **Starts with**), and an AI Chat reply's or AI run's **Options** (provider, model,
effort, tools, folder, system prompt) and **Prompt**. Each has a button to copy it.

## Profiles

A profile is a way to start a server.

| Kind | What it is |
|---|---|
| `llama.cpp` | A llama.cpp server avamux launches itself: the program, model, alias, host, port, context and any other arguments. |
| `script` | A start/stop script pair, found in the folders named by `ai.workloadScripts` (`start-*.sh` with its `stop-*.sh`). The script is the config: its `BIN`, `MODEL`, `PORT`, `CTX`, `ALIAS`, pid and log files are read from it and from the files it sources. |
| `command` | Any command that stays in the foreground, with a stop command and the address it answers on. |
| `rpc` | A remote llama.cpp RPC server: status, start, stop, restart and version commands (over ssh, for example). |
| `api` | A hosted API (openai, anthropic or ollama style). Best effort; the key stays in an environment variable. |

Every profile can also have a group (below), RPC servers it needs, leases it must get first, an idle time after which
avamux stops it (when avamux started it), how long to wait for it to be ready, and notes.

```sh
avamux ai workloads profile add my-model --kind llama.cpp --binary ~/llama.cpp/build/bin/llama-server \
  --model ~/models/my-model-Q4_K_M.gguf --alias my-model --port 8080 --ctx 32768 --arg --flash-attn --arg on
avamux ai workloads profile add whisper --kind command --command "whisper-server --port 8090" \
  --url http://127.0.0.1:8090 --group ""
avamux ai workloads folders --scripts ~/ai/scripts   # where start/stop scripts are found (--models for model files)
avamux ai workloads profiles                  # every profile; profile show|set|remove to manage one
```

A found script cannot be removed, only hidden (`profile set <profile> --hidden true`); `profile set` also changes its
name, start arguments, group, idle time, RPC servers, leases, notes and what it serves.

### What a profile serves

Each profile says what it serves: `chat`, `vision`, `audio`, `embedding`, `image`, `video`, `speech`,
`transcription` or `music`, and which API it speaks: `openai`, `sd-server`, `whisper`, `openai-speech` or `kokoro`.
Unless you set them (`--capabilities`, `--api`), they are worked out from what it runs:

| It runs | It serves |
|---|---|
| llama-server | chat; with `--mmproj`, vision too; with `--embedding`, embeddings only; Voxtral and other audio models, audio and transcription |
| sd-server | image; video when it makes frames (`--video-frames`) or the model is a video one |
| whisper-server | transcription |
| a speech server (Kokoro, Chatterbox, XTTS, Piper) | speech |

AI Chat's avamux harness offers only chat profiles; media modes use the rest. Speech servers are also engines
under [Settings → Speech](speech.md#speech-servers), which reads replies aloud.

```sh
avamux ai workloads profiles --capability image
avamux ai workloads profile set my-server --capabilities chat,vision --api openai
```

### Profiles other programs keep

Profiles can come from another program's settings, read where they are every time, so nothing is set up twice.
Like found scripts, they can be hidden or renamed, and what they serve corrected, but what they run comes from their
source.

Plugins add these through `Workloads.Importers` (below): an importer reads another launcher's store or a stack's
models file and offers each of its servers as a profile.

## Swapping

Profiles in one group never run together. Servers on this computer are in `gpu` to begin with, so starting one first
stops whatever holds the GPU or its port, and says so first.

- It refuses while the server in the way is answering a request, unless you insist (`--force`). In the window the refusal comes with **Force the swap** (on the toast, or **Force the swap and try again** on a chat's error), which cuts that request off and starts this one. `--no-swap` refuses
  instead of stopping anything.
- It also names other programs holding GPU memory (a game, say), and warns when a server would be left with less than
  800 MiB of the card.
- `avamux ai workloads check <profile>` says what starting a profile would stop, and what else holds the GPU, without
  changing anything. `avamux ai workloads gpu` shows GPU memory and how much each process holds.

Servers avamux starts keep running when it quits. Closing the window asks whether to stop them (`ai workloads
quit-check` lists them; `ai workloads stop-started` stops them all).

## Stopping

Every workload is stopped its own way: a script profile by its stop script, a container (or distrobox) through
podman or docker, a process by signal.

A script profile's stop is checked. After the stop script, avamux makes sure the server really is gone: its process,
and nothing answering on its address. If the script reports success but the server is still there, avamux says so,
with the pid, and the row offers **End process** (SIGTERM, then SIGKILL). A process avamux may not signal, or one that
survives SIGKILL, is reported as not stopped, with the reason.

The row says "Stopping…" from the click on (a stop script can wait half a minute for the server to let go of the
GPU), and every action and its outcome is written to the app log.

## Why it failed

When a server does not come up, avamux reads the end of its log for the usual reasons and says them in plain words:

- out of GPU memory;
- the port is in use;
- an RPC server built from another llama.cpp commit;
- a missing library or model file;
- a model architecture the program does not know.

## Tasks

AI Chat replies and [AI Actions](ai-actions.md) in progress (stop them, or open the chat), recent runs and how they
ended, and jobs from queue plugins.

## Models

Model files on disk, each with what it is, read from the file itself first and its name second:

| Kind | How it is known |
|---|---|
| chat | A GGUF with a model architecture (with its size, quantisation, context, layers and experts) |
| projector | A GGUF `mmproj` file, for vision, audio or both; shown with the model beside it that it goes with |
| embedding | A GGUF of an embedding architecture (BERT, nomic-bert …) |
| image, video | Diffusion models: GGUF (city96's and sd.cpp's), single-file safetensors, and diffusers pipelines (`model_index.json`), by their blocks. Families: SDXL (and its Pony, Illustrious and NoobAI fine-tunes), SD 1.5, SD3, Flux, Chroma, AuraFlow, Wan, LTX … |
| vae, text-encoder, lora, upscaler | The parts of image and video pipelines |
| transcription | whisper.cpp files |
| speech | Kokoro, Piper (an `.onnx` with its `.onnx.json`), Chatterbox, XTTS |

Split files (GGUF and safetensors) are counted once. Files in Hugging Face's cache are named by the name they have
in their snapshot, not by their hash.

**The same file in more than one place** is found by size, then by a fingerprint of three pieces of it (start,
middle, end), so a library of hundreds of gigabytes is checked in seconds. The Models tab says how much space copies
take, and filtering for `duplicates` lists them.

Each shows which profiles use it, and a GGUF chat model has a button that makes a llama.cpp profile from it (with its
projector, when it has one). Files are searched for in `~/models`, `~/.ollama/models`, `~/.lmstudio/models`,
`~/.cache/huggingface/hub`, `~/.cache/lm-studio/models` and `~/.cache/llama.cpp` (those that exist), and in
`ai.workloadModels`. `avamux ai workloads folders` shows the list, and `--models` replaces it.

```sh
avamux ai workloads models --kind image      # or video, projector, lora …
avamux ai workloads models --duplicates      # the same file in more than one place
```

## For plugins

Plugins extend AI Workloads in two ways.

**Sources and leases**, through [`IPluginContext`](plugins.md):

- `AddWorkloadSource(IWorkloadSource)`: another machine's queue, its models and jobs, shown beside the local ones.
- `AddLeaseProvider(IWorkloadLeaseProvider)`: a profile, or an RPC server it uses, can need a lease from another
  machine's queue before it starts. The lease is released when the server stops, and losing it stops the server.
  `avamux ai workloads leases` lists the ones held.
- A source that describes a container (`WorkloadInfo.Container`, its podman or docker name) has it shown once, as the
  source has it: the list of containers leaves it out.
- What a source starts that outlives avamux (a front-end, a helper server) can be noted with
  `Workloads.NoteStarted(sourceId, workloadId)`: avamux then asks about it with its own servers when it quits
  ("Close AI servers?") and stops it with the source's Stop action. `NoteStopped` forgets it.
- Profiles that share a pid file and an alias (one server, several models it can be started with) are told apart by
  the model the running server loaded: only the profile of that model shows as running.

**Your own setup**, through hooks on avamux's services (`AppServices`), so machine-specific conventions live in a
plugin and not in avamux:

| Hook | What it teaches avamux |
|---|---|
| `Workloads.ScriptConventions` | How your start scripts keep their settings, when they are not plain `BIN=` / `PORT=` lines. |
| `ProcessScanner.Recognisers` | Programs to recognise as AI workloads. |
| `Workloads.ContainerPatterns` | Container names that are AI workloads. |
| `Workloads.StartHooks` | Something to do after a server starts. |
| `Workloads.EndpointResolvers` | Which local server an AI Chat provider talks to. A chat whose server is not answering then shows a bar that starts a profile for that port. |
| `Workloads.CardHolds` | Another queue that uses this PC's card and should hold off while avamux uses it (asked before media jobs and before a server on the card loads; given back after). |
| `Workloads.Importers` | Profiles another program keeps (a `ProfileImporter`: its id, name, and a function that reads them; ids start with `import:`). |
| `Ai.SessionEnvironment` | Variables AI sessions need. |

`avamux ai workloads problems` lists sources that could not answer (another machine switched off, a gateway not set
up).

## From the command line

```sh
avamux ai workloads list                 # what runs now (--all: stopped profiles, finished tasks too; --source)
avamux ai workloads show <workload>      # everything about one, with the actions it offers
avamux ai workloads act <workload> <action>
avamux ai workloads start my-model       # stops what is in the way, waits until it answers
avamux ai workloads swap my-model --ctx 65536
avamux ai workloads cancel my-model      # while it is still loading
avamux ai workloads logs local:profile:script:my-model --lines 500
avamux ai workloads stop local:pid:12345 # anything listed, stopped its own way
avamux ai workloads models               # model files, with which profiles use them
avamux app nav workloads:models          # open a tab: running, profiles, tasks, models
```

## Settings

| Setting | Default | What it does |
|---|---|---|
| `ai.workloads` | true | Show the AI Workloads page. |
| `ai.workloadScripts` | empty | Folders of `start-*.sh` / `stop-*.sh` pairs offered as profiles (comma separated). |
| `ai.workloadModels` | empty | Folders searched for model files besides the usual places (comma separated). |

Profiles are kept in `ai-workloads.json` in the data folder.
