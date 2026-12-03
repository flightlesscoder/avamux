using System.Text.Json.Nodes;
using Avamux.Core.Ai;
using Avamux.Plugins;

namespace Avamux.Core.Commands;

public sealed partial class CommandRegistry
{
    private void AddAiCommands(AppServices s)
    {
        JsonObject Provider(AiProviderConfig c) => new()
        {
            ["id"] = c.Id, ["name"] = c.Name, ["kind"] = c.Kind, ["enabled"] = c.Enabled, ["command"] = c.Command, ["model"] = c.Model, ["effort"] = c.Effort,
            ["fullAccess"] = c.FullAccess, ["permissionMode"] = c.PermissionMode,
            ["allowedTools"] = new JsonArray(c.AllowedTools.Select(t => (JsonNode)t).ToArray()), ["disallowedTools"] = new JsonArray(c.DisallowedTools.Select(t => (JsonNode)t).ToArray()),
            ["extraFolders"] = new JsonArray(c.ExtraFolders.Select(t => (JsonNode)t).ToArray()),
            ["available"] = s.Ai.Kind(c.Kind) is not null,
        };
        JsonObject Message(AiChatMessage m) => new()
        {
            ["id"] = m.Id, ["role"] = m.Role, ["text"] = m.Text, ["thinking"] = m.Thinking, ["error"] = m.Error, ["edited"] = m.Edited, ["model"] = m.Model,
            ["tools"] = new JsonArray(m.Tools.Select(t => (JsonNode)new JsonObject { ["name"] = t.Name, ["summary"] = t.Summary, ["error"] = t.IsError }).ToArray()),
        };
        var privateFlag = F("private", "It is a private chat, and you mean to use it.");
        // A private chat is not shown or used by `ai chat` unless asked for by name with --private.
        AiChat OpenChat(Args a)
        {
            var c = s.Ai.Chats.Get(a.Require("chat"));
            if (c.Private && !a.Flag("private")) throw new InvalidOperationException("That chat is private: add --private if you mean to use it.");
            return c;
        }
        JsonObject Chat(AiChat c, bool full) => new()
        {
            ["id"] = c.Id, ["title"] = c.Title, ["provider"] = c.ProviderId, ["model"] = c.Model, ["effort"] = c.Effort, ["folder"] = c.Folder,
            ["updated"] = c.Updated, ["pinned"] = c.Pinned, ["private"] = c.Private ? true : null, ["busy"] = s.Ai.Chats.IsBusy(c.Id), ["contextTokens"] = c.ContextTokens, ["contextWindow"] = c.ContextWindow,
            ["messages"] = full ? new JsonArray(ChatService.Thread(c).Select(m => (JsonNode)Message(m)).ToArray()) : ChatService.Thread(c).Count,
        };
        var provider = O("provider", "A provider's id or name (see `ai providers`).");
        var model = O("model", "Model (Claude Code: haiku, sonnet, opus …; pi: provider/model from `ai models`).");
        var effort = O("effort", "Effort or thinking level (low, medium, high …).");

        Add("ai providers", "List the AI providers set up under Settings → AI Chat.", [], _ => new JsonArray(s.Ai.Configs.Select(c => (JsonNode)Provider(c)).ToArray()));
        Add("ai kinds", "List the kinds of provider avamux can drive (built in and from plugins).", [], _ =>
            new JsonArray(s.Ai.Kinds.Select(k => (JsonNode)new JsonObject { ["kind"] = k.Kind, ["name"] = k.DisplayName, ["description"] = k.Description }).ToArray()));
        Add("ai models", "List a provider's models (--details: what the model picker shows of each: tags, context, VRAM, where it runs, hints).",
            [P("provider", "Provider id or name.", true), F("details", "Describe each.")], async a =>
        {
            if (a.Flag("details"))
                return new JsonArray((await ModelCatalog.ForProviderAsync(s, s.Ai.GetConfig(a.Require("provider")).Id)).Select(m => (JsonNode)ModelJson(m)).ToArray());
            var c = s.Ai.GetConfig(a.Require("provider"));
            var kind = s.Ai.Kind(c.Kind) ?? throw new InvalidOperationException($"Nothing provides the kind '{c.Kind}'.");
            return new JsonArray((await kind.ListModelsAsync(c)).Select(m => (JsonNode)new JsonObject { ["id"] = m.Id, ["name"] = m.Name, ["context"] = m.ContextWindow, ["note"] = m.Note }).ToArray());
        });
        var harnessOptions = new[]
        {
            O("url", "avamux kind: a server of its own for bare model names (default: the first model in its list)."),
            O("endpoints", "avamux kind: more servers whose models it offers (comma separated base URLs); empty clears."),
            O("api-key-env", "avamux kind: the environment variable holding the API key for its own server."),
        };
        static void SetHarnessOptions(Args a, AiProviderConfig c)
        {
            foreach (var (flag, key) in new[] { ("url", "url"), ("endpoints", "endpoints"), ("api-key-env", "apiKeyEnv") })
                if (a.Str(flag) is { } v) { if (v.Length == 0) c.Options.Remove(key); else c.Options[key] = v; }
        }
        Add("ai provider add", "Add a provider.", [P("name", "Name to show.", true), O("kind", "claude-code, pi, avamux or command (see `ai kinds`).", true), O("command", "The program to run (default: the kind's usual one)."),
            model, effort, O("template", "command kind: the arguments, with {prompt} and [--model {model}] (see Settings → AI Chat for presets)."), O("output", "command kind: text or jsonl."),
            .. harnessOptions], a =>
        {
            var c = new AiProviderConfig { Name = a.Require("name"), Kind = a.Require("kind"), Command = a.Str("command") ?? "", Model = a.Str("model") ?? "", Effort = a.Str("effort") ?? "" };
            if (a.Str("template") is { } t) c.Options["template"] = t;
            if (a.Str("output") is { } o) c.Options["output"] = o;
            SetHarnessOptions(a, c);
            return Provider(s.Ai.Put(c));
        });
        Add("ai provider set", "Change a provider: its program, model, effort and permission settings (all off unless set).",
        [
            P("provider", "Provider id or name.", true), O("name", "New name."), O("command", "The program to run."), model, effort,
            O("enabled", "true or false."), O("full-access", "true: skip every permission prompt (Claude Code: --dangerously-skip-permissions)."),
            O("permission-mode", "Claude Code's permission mode (default, acceptEdits, plan …); empty for its own default."),
            O("allowed-tools", "Tools allowed without asking (comma separated); empty clears."), O("disallowed-tools", "Tools never allowed (comma separated); empty clears."),
            O("folders", "Extra folders the agent may use (comma separated); empty clears."), O("confirm-tools", "pi: tools to ask about before they run (comma separated, * for all)."),
            O("avamux-tools", "Claude Code: true gives its chats avamux's tools (terminals, wiki, browser, workloads …) through `avamux mcp serve`; needs the MCP tools plugin."),
            .. harnessOptions,
        ], a =>
        {
            var c = s.Ai.GetConfig(a.Require("provider"));
            static List<string> Split(string v) => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (a.Str("name") is { } n) c.Name = n;
            if (a.Str("command") is { } cmd) c.Command = cmd;
            if (a.Str("model") is { } m) c.Model = m;
            if (a.Str("effort") is { } e) c.Effort = e;
            if (a.Bool("enabled") is { } en) c.Enabled = en;
            if (a.Bool("full-access") is { } fa) c.FullAccess = fa;
            if (a.Str("permission-mode") is { } pm) c.PermissionMode = pm;
            if (a.Str("allowed-tools") is { } at) c.AllowedTools = Split(at);
            if (a.Str("disallowed-tools") is { } dt) c.DisallowedTools = Split(dt);
            if (a.Str("folders") is { } f) c.ExtraFolders = Split(f);
            if (a.Str("confirm-tools") is { } ct) c.Options["confirmTools"] = ct;
            if (a.Bool("avamux-tools") is { } avt) { if (avt) c.Options[AiService.AvamuxToolsOption] = "true"; else c.Options.Remove(AiService.AvamuxToolsOption); }
            SetHarnessOptions(a, c);
            return Provider(s.Ai.Put(c));
        });
        Add("ai provider remove", "Remove a provider.", [P("provider", "Provider id or name.", true)], a => { s.Ai.Remove(a.Require("provider")); return "removed"; });

        Add("ai run", "Send one prompt to a provider and print the reply (no tools unless --tools).",
            [Rest("prompt", "The prompt.", true), provider, model, effort, O("folder", "Working folder (default: the wiki)."), F("tools", "Let the agent use its tools.")], async a =>
        {
            var r = await s.Ai.RunAsync(new AiRunRequest
            {
                Prompt = a.Require("prompt"), ProviderId = a.Str("provider") is { } p ? s.Ai.GetConfig(p).Id : null, Model = a.Str("model"), Effort = a.Str("effort"),
                WorkingDirectory = a.Str("folder") is { } f ? AiService.ExpandHome(f) : null, AllowTools = a.Flag("tools"),
            });
            if (!r.Ok && r.Text.Length == 0) throw new InvalidOperationException(r.Error ?? "The provider gave no reply.");
            return r.Text;
        });

        AddSpeechCommands(s);
        Add("ai chat list", "List AI Chat's conversations (private ones only with --private).", [F("private", "Private chats too.")], a =>
            new JsonArray(s.Ai.Chats.List().Where(c => !c.Private || a.Flag("private")).Select(c => (JsonNode)Chat(c, false)).ToArray()));
        Add("ai chat private", "Makes a chat private, or not (on or off): not titled from what is in it, left out of `ai chat` unless asked for, pictures hidden until shown.",
            [P("chat", "Chat id or title.", true), P("state", "on (the default) or off.")], a =>
            {
                var c = s.Ai.Chats.Get(a.Require("chat"));
                var on = (a.Str("state") ?? "on").ToLowerInvariant() is not ("off" or "no" or "false");
                s.Ai.Chats.SetPrivate(c.Id, on);
                return on ? "private" : "not private";
            });
        Add("ai chat show", "Show a conversation (the branch shown).", [P("chat", "Chat id or title.", true), privateFlag], a => Chat(OpenChat(a), true));
        Add("ai chat new", "Start a conversation in AI Chat (and open it, unless --no-open).",
            [Rest("message", "A first message to send."), O("title", "Title."), provider, model, effort, O("folder", "Working folder (default: the wiki)."), F("no-open", "Do not open it in the window.")], async a =>
        {
            var request = new AiChatRequest
            {
                Title = a.Str("title"), ProviderId = a.Str("provider") is { } p ? s.Ai.GetConfig(p).Id : null, Model = a.Str("model"), Effort = a.Str("effort"),
                WorkingDirectory = a.Str("folder") is { } f ? AiService.ExpandHome(f) : null, Send = a.Str("message"),
            };
            string id;
            if (a.Flag("no-open") || s.Ai.ChatHost is null) id = s.Ai.Chats.Create(request).Id;
            else id = await s.Ai.ChatHost.OpenChatAsync(request);
            return id;
        });
        Add("ai ask", "Ask avamux Help about avamux (its features, which model or settings for a job, prompts, where things are kept) and print the answer. The conversation is a Help chat in AI Chat: carry on with `ai chat send`.",
            [Rest("question", "The question.", true), model, effort, O("title", "Title (default: from the question)."), F("open", "Open it in the window too.")], async a =>
        {
            var request = new AiChatRequest { ProviderId = HelpProvider.ProviderId, Model = a.Str("model"), Effort = a.Str("effort"), Title = a.Str("title") };
            var chat = a.Flag("open") && s.Ai.ChatHost is { } host ? s.Ai.Chats.Find(await host.OpenChatAsync(request))! : s.Ai.Chats.Create(request);
            await s.Ai.Chats.SendAsync(chat.Id, a.Require("question"));
            var reply = ChatService.Thread(chat).LastOrDefault();
            if (reply?.Error is { } err && reply.Text.Length == 0) throw new InvalidOperationException(err);
            return new JsonObject { ["chat"] = chat.Id, ["answer"] = reply?.Text.Trim() ?? "" };
        });
        Add("ai knowledge", "What a Help chat's model is given: how big avamux's reference is, the sections a question finds (--question), or all of it (--full).",
            [O("question", "A question: list the sections it finds."), O("window", "The model's context, in tokens (default 32768): how much a question may be given."), F("full", "Print the whole of it: the setup, then every section."), F("setup", "Print this user's setup as Help sees it.")], async a =>
        {
            var k = await AvamuxKnowledge.BuildAsync(s, ownMachines: true);
            if (a.Flag("full")) return k.Setup + "\n\n" + string.Join("\n\n", k.Sections.Select(x => x.Text));
            if (a.Flag("setup")) return k.Setup;
            var window = a.Int("window") ?? (int)HelpContext.UnknownWindow;
            var result = new JsonObject
            {
                ["sections"] = k.Sections.Count, ["tokens"] = k.SectionTokens + k.SetupTokens, ["setupTokens"] = k.SetupTokens,
                ["window"] = window, ["budget"] = HelpContext.Budget(window), ["whole"] = k.SetupTokens + k.SectionTokens + 1500 <= HelpContext.Budget(window),
                ["bySource"] = new JsonObject(k.Sections.GroupBy(x => x.Source).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)JsonValue.Create(g.Sum(x => x.Tokens))))),
            };
            if (a.Str("question") is { Length: > 0 } q)
            {
                var budget = (int)Math.Clamp((HelpContext.Budget(window) - AvamuxKnowledge.TokensOf(HelpPrompt.System(k, false))) * 0.6, 1024, 24000);
                result["found"] = new JsonArray(k.Search(q, budget).Select(x => (JsonNode)new JsonObject { ["section"] = x.Id, ["tokens"] = x.Tokens }).ToArray());
            }
            return result;
        });
        Add("ai chat send", "Send a message in a conversation and print the reply.", [P("chat", "Chat id or title.", true), privateFlag, Rest("message", "The message.", true)], async a =>
        {
            var chat = OpenChat(a);
            await s.Ai.Chats.SendAsync(chat.Id, a.Require("message"));
            var reply = ChatService.Thread(chat).LastOrDefault();
            if (reply?.Error is { } err && reply.Text.Length == 0) throw new InvalidOperationException(err);
            return reply?.Text.Trim() ?? "";
        });
        Add("ai chat requests", "What a conversation waits for: permission requests and questions.", [P("chat", "Chat id or title.", true), privateFlag], a =>
            new JsonArray(s.Ai.Chats.Requests(OpenChat(a).Id).Select(r => (JsonNode)(r.Request switch
            {
                AiPermissionRequest p => new JsonObject { ["id"] = p.Id, ["kind"] = "permission", ["tool"] = p.Tool, ["summary"] = p.Summary },
                AiQuestionRequest q => new JsonObject { ["id"] = q.Id, ["kind"] = "question", ["summary"] = string.Join(" / ", q.Questions.Select(x => x.Question)) },
                _ => new JsonObject { ["id"] = r.Id },
            })).ToArray()));
        Add("ai chat answer", "Answer what a conversation waits for: a permission request (allow, allow-chat for the rest of the chat, or deny) or a question (its answer).",
            [P("chat", "Chat id or title.", true), privateFlag, P("request", "The request's id (see `ai chat requests`).", true),
             Rest("decision", "A permission request: allow, allow-chat or deny. A question: the answer (for several questions, use --answer for each)."),
             O("reason", "Why it was denied (the model is told)."), new CommandParam("answer", "A question's answer, once for each question in order.", Multi: true)], async a =>
        {
            var chat = OpenChat(a);
            var id = a.Require("request");
            if (s.Ai.Chats.Requests(chat.Id).FirstOrDefault(r => r.Id == id)?.Request is AiQuestionRequest q)
            {
                var given = a.List("answer");
                if (given.Count == 0) given = [a.Require("decision")];
                if (given.Count != q.Questions.Count) throw new ArgumentException($"It asks {q.Questions.Count} questions; give an --answer for each.");
                var answers = q.Questions.Select((x, i) => (x.Question, given[i])).ToDictionary(x => x.Question, x => x.Item2);
                await s.Ai.Chats.AnswerAsync(chat.Id, id, new AiAnswer { Answers = answers });
                return "answered";
            }
            var decision = a.Require("decision").ToLowerInvariant() switch
            {
                "allow" or "yes" => AiDecision.Allow,
                "allow-chat" or "always" => AiDecision.AllowForSession,
                "deny" or "no" => AiDecision.Deny,
                var d => throw new ArgumentException($"'{d}' is not allow, allow-chat or deny."),
            };
            await s.Ai.Chats.AnswerAsync(chat.Id, id, new AiAnswer { Decision = decision, Reason = a.Str("reason") });
            return "answered";
        });
        Add("ai chat stop", "Stop the reply being written.", [P("chat", "Chat id or title.", true), privateFlag], async a => { await s.Ai.Chats.StopAsync(OpenChat(a).Id); return "stopped"; });
        Add("ai chat delete", "Delete a conversation.", [P("chat", "Chat id or title.", true), privateFlag], async a => { await s.Ai.Chats.DeleteAsync(OpenChat(a).Id); return "deleted"; });
    }

    /// <summary>A described model (or media preset) as the CLI prints it.</summary>
    internal static JsonObject ModelJson(ModelInfo m) => new()
    {
        ["id"] = m.Id, ["name"] = m.Name, ["group"] = m.Group.Length > 0 ? m.Group : null, ["subtitle"] = m.Subtitle,
        ["tags"] = string.Join(", ", m.Tags.Select(t => t.Text)), ["context"] = m.Context, ["contextMax"] = m.ContextMax,
        ["vram"] = m.Vram, ["vramDetail"] = m.VramDetail, ["where"] = m.Where, ["state"] = m.State == ModelRunState.None ? null : m.State.ToString().ToLowerInvariant(),
        ["stateText"] = m.StateText, ["startProfile"] = m.StartProfile, ["stopWorkload"] = m.StopWorkload, ["description"] = m.Description, ["hints"] = m.Hints,
        ["facts"] = m.Facts.Count == 0 ? null : new JsonObject(m.Facts.GroupBy(f => f.Key).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)string.Join("; ", g.Select(x => x.Value))))),
    };

    /// <summary>`avamux speech …`: speaking text aloud, and the engine and voice that do it (and the old `ai tts …` names).</summary>
    private void AddSpeechCommands(AppServices s)
    {
        JsonObject Status() => new()
        {
            ["enabled"] = s.Speech.Enabled, ["engine"] = s.Speech.Engine.Id, ["engineName"] = s.Speech.Engine.Name, ["voice"] = s.Config.Settings.Speech.Voice,
            ["state"] = s.Speech.State.ToString().ToLowerInvariant(), ["problems"] = new JsonArray(s.Speech.Problems().Select(p => (JsonNode)p).ToArray()),
            ["voices"] = new JsonArray(s.Speech.Voices.Select(v => (JsonNode)v).ToArray()), ["lastError"] = s.Speech.LastError,
        };
        JsonNode On() { s.Config.Set("speech.enabled", JsonValue.Create(true)); return "on"; }
        async Task<JsonNode?> Off() { s.Config.Set("speech.enabled", JsonValue.Create(false)); await s.Speech.ShutdownAsync(); return "off"; }
        JsonNode Stop() { s.Speech.Stop(); return "stopped"; }
        async Task<JsonNode?> Say(Args a)
        {
            var error = await s.Speech.SpeakAsync(a.Require("text"));
            if (error is not null) throw new InvalidOperationException(error);
            return "speaking";
        }
        var text = Rest("text", "What to say.", true);

        Add("speech status", "Whether speech is on, the engine and voice, what is missing, and the voices.", [], _ => Status());
        Add("speech on", "Switch speech on (the engine starts when something is spoken).", [], _ => On());
        Add("speech off", "Switch speech off, ending the engine and anything playing.", [], _ => Off());
        Add("speech stop", "Stop speaking.", [], _ => Stop());
        Add("speech say", "Speak text with the engine set (speech must be switched on).", [text], Say);
        Add("speech engines", "The speech engines: Kokoro, those found on this computer (say, SAPI, speech-dispatcher, eSpeak NG, Piper, Flite, Pico, Festival), and the speech servers under AI Workloads.", [], _ =>
            new JsonArray(s.Speech.Engines(s.Config.Settings.Speech.Engine, again: true).Select(e => (JsonNode)new JsonObject
            {
                ["id"] = e.Id, ["name"] = e.Name, ["chosen"] = e.Id == s.Speech.Engine.Id, ["program"] = e.IsKokoro ? s.Config.Settings.Speech.Kokoro.Python : e.Where ?? "",
                ["server"] = e.Server,
                ["problems"] = string.Join(" ", s.Speech.ProblemsOf(e.Id)), ["about"] = e.About,
            }).ToArray()));
        Add("speech engine", "The engine that speaks; giving one switches to it (and back to its own voice, when the voice set is not one of its).",
            [P("engine", "kokoro, or an id from speech engines (a speech server's is workload:<profile id>; leave out to see).")], async a =>
            {
                if (a.Str("engine") is { } id)
                {
                    var engine = s.Speech.EngineOf(id) is { Missing: false } e ? e : throw new ArgumentException($"There is no speech engine '{id}'. See `avamux speech engines`.");
                    s.Config.Set("speech.engine", JsonValue.Create(engine.Id));
                    var voice = s.Config.Settings.Speech.Voice;
                    if (voice.Length > 0 && !(await s.Speech.VoicesAsync(engine.Id)).Any(v => string.Equals(v.Id, voice, StringComparison.OrdinalIgnoreCase) || string.Equals(v.Name, voice, StringComparison.OrdinalIgnoreCase)))
                        s.Config.Set("speech.voice", JsonValue.Create(""));
                }
                return Status();
            });
        Add("speech voices", "The voices of an engine (the one set unless named).", [P("engine", "An engine id (default: the one set)."), F("again", "List them anew (after installing voices).")], async a =>
            new JsonArray((await s.Speech.VoicesAsync(a.Str("engine"), a.Flag("again"))).Select(v => (JsonNode)new JsonObject
            {
                ["id"] = v.Id, ["name"] = v.Name, ["language"] = v.Language, ["note"] = v.Note,
            }).ToArray()));

        // The old names, from when speech was Kokoro's alone under AI Chat.
        Add("ai tts status", "Old name of `speech status`.", [], _ => Status());
        Add("ai tts on", "Old name of `speech on`.", [], _ => On());
        Add("ai tts off", "Old name of `speech off`.", [], _ => Off());
        Add("ai tts stop", "Old name of `speech stop`.", [], _ => Stop());
        Add("ai tts say", "Old name of `speech say`.", [text], Say);
    }
}
