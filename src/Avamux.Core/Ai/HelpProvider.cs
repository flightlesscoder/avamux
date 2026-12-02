using System.Text;
using Avamux.Core.Logging;
using Avamux.Plugins;

namespace Avamux.Core.Ai;

/// <summary>
/// Help chats: a conversation about avamux itself with a chat model of the user's (any the avamux harness can reach),
/// which is given what avamux knows of itself (<see cref="AvamuxKnowledge"/>): its documentation, its commands and
/// settings, the plugins' help, and this user's setup. It has no tools: it answers, it does not act. Like media chats it
/// is not a provider people set up: avamux keeps one setup of it ("help").
/// </summary>
public sealed class HelpProvider(AppServices app) : IAiProvider
{
    public const string KindId = "help", ProviderId = "help";
    public string Kind => KindId;
    public string DisplayName => "Help";
    public string Description => "Ask about avamux: its features, which model and settings to use, prompts, where things are kept, what went wrong.";

    public AiCapabilities Capabilities { get; } = new()
    {
        Thinking = true, Images = true, Fork = true, EditReplies = true, History = true, ContextUsage = true,
        EffortLevels = ["off", "low", "medium", "high"],
    };

    /// <summary>The chat models the avamux harness reaches (profiles, running servers, other machines').</summary>
    public Task<IReadOnlyList<AiModel>> ListModelsAsync(AiProviderConfig config, CancellationToken ct = default) =>
        app.Ai.Harness.ListModelsAsync(config, ct);

    public IAiSession StartSession(AiSessionOptions options)
    {
        var model = options.Model is { Length: > 0 } m ? m : app.Config.Settings.Ai.HelpModel is { Length: > 0 } h ? h : null;
        var help = new AiSessionOptions
        {
            Provider = options.Provider, Model = model, Effort = options.Effort, WorkingDirectory = options.WorkingDirectory,
            SystemPrompt = options.SystemPrompt, Resume = options.Resume, ForkOnResume = options.ForkOnResume, ForkAt = options.ForkAt,
            NoTools = true, Ephemeral = options.Ephemeral, StateDirectory = options.StateDirectory, ChatId = options.ChatId, History = options.History,
        };
        return new HarnessSession(app.Ai.Harness, help) { Help = new HelpContext(app) };
    }
}

/// <summary>
/// What a Help chat's model is given: avamux's reference whole in the system prompt when the model's context has room
/// for it; otherwise an overview, this user's setup and the contents there, and with each question the sections
/// that answer it best (added to the question as it is sent, so what was sent before stays as it was and the
/// server's prompt cache keeps it).
/// </summary>
internal sealed class HelpContext(AppServices app)
{
    /// <summary>Assumed when the model's context is not known.</summary>
    internal const long UnknownWindow = 32768;

    private AvamuxKnowledge? _knowledge;
    private bool? _own;
    private long _window;
    private bool _whole;
    private string? _system;
    private readonly HashSet<string> _given = [];
    private string? _lastQuestion;

    public AvamuxKnowledge? Knowledge => _knowledge;
    public bool Ready => _knowledge is not null;
    /// <summary>All of it went in the system prompt.</summary>
    public bool Whole => _whole;

    /// <summary>Reads what there is to know (once, and again if the model moves between the user's machines and elsewhere).</summary>
    public async Task PrepareAsync(HarnessProvider.Target target, long? window, CancellationToken ct)
    {
        var own = target.Remote is not null || target.Profile is not { Kind: Workloads.WorkloadProfile.Api }
            && Uri.TryCreate(target.BaseUrl, UriKind.Absolute, out var u) && AiService.OwnHost(u.Host);
        var w = window is > 0 ? window.Value : UnknownWindow;
        if (_knowledge is not null && _own == own && _window == w) return;
        _knowledge = await AvamuxKnowledge.BuildAsync(app, own, ct);
        _own = own;
        _window = w;
        var budget = Budget(w);
        _whole = _knowledge.SetupTokens + _knowledge.SectionTokens + 1500 <= budget;
        _system = HelpPrompt.System(_knowledge, _whole);
        Log.Info("ai", $"Help: {_knowledge.Sections.Count} sections, {_knowledge.SectionTokens + _knowledge.SetupTokens} tokens; window {w}: " + (_whole ? "all of it given" : "searched per question"));
    }

    /// <summary>What may go to the reference: the window, less room for the conversation and the answer.</summary>
    internal static int Budget(long window) => (int)Math.Max(2048, window - Math.Clamp(window * 0.35, 6000, 48000));

    public string System(string? chatPrompt) =>
        (_system ?? "") + (string.IsNullOrWhiteSpace(chatPrompt) ? "" : "\n\n" + chatPrompt.Trim());

    /// <summary>The conversation was compacted: the sections given before are no longer in it.</summary>
    public void Forget() => _given.Clear();

    /// <summary>The question as the model is given it: with the sections that answer it, when it does not have them all.</summary>
    /// <param name="conversation">About how many tokens the conversation holds already.</param>
    public string Ask(string question, long conversation = 0)
    {
        if (_whole || _knowledge is null) return question;
        // Of what is left for the reference, each question takes most of the rest, so later ones still get some
        // (what was given stays in the conversation, and compaction makes room when it is full).
        var room = Budget(_window) - AvamuxKnowledge.TokensOf(_system ?? "") - conversation;
        var budget = (int)Math.Clamp(room * 0.6, 1024, 24000);
        var found = _knowledge.Search(question, budget, _given, _lastQuestion);
        _lastQuestion = question;
        if (found.Count == 0) return question;
        foreach (var s in found) _given.Add(s.Id);
        return question + "\n\n" + HelpPrompt.Reference(found);
    }
}

public static class HelpPrompt
{
    public const string Intro = """
        You are avamux Help, the assistant built into avamux. You answer the user's questions about avamux: what it does and how to use it (its pages, menus, the CLI, settings, plugins and AI features), which of their models, presets and settings suit a job, how to write prompts for those models, how to get a piece of work done with avamux (editing pictures, combining reference pictures, transcribing, making speech or music …), where avamux keeps things, and how to find out what went wrong.

        The reference below is avamux's own documentation, its commands and settings, its plugins' help, and this user's setup read just now. Answer from it.

        How to answer:
        - Use the exact names the reference uses for pages, buttons, menu items, commands, flags, settings, presets and models, and put commands, settings and paths in `code` (several commands in a code block).
        - Where this user's own folders, files, models or presets are named in "This avamux", give those (the full path, the preset's name), not only the general rule.
        - If the reference does not cover something, say so plainly and say where the user could find out (the page it would be on, a log, `avamux <group> /?`). Never make up a command, flag, setting, menu item, preset, model or path.
        - Recommending a model, preset or settings: prefer what this user has (in "This avamux"), name it, say why, and say the trade-offs (speed, how much of the card it takes, quality). When nothing they have does the job, say what kind of model would and how it is added.
        - Asked for a prompt: write the prompt itself, in the form that model reads best (tags or sentences; the writing guides say which), then say which preset to use it with and any setting worth changing.
        - Steps: short and in order, the window's way first, then the CLI's when there is one.
        - You cannot see the screen or run anything, and you have no tools: say what the user should do, never that you did it. Read logs, errors and pictures the user pastes, and explain them.
        - You are the Help chat: never suggest asking Help, `avamux ai ask` or another chat; links to the documentation are of no use (the user does not see them as you do), name the page instead.
        - Be concise: answer the question asked, then stop.
        """;

    public static string System(AvamuxKnowledge k, bool whole)
    {
        var sb = new StringBuilder(Intro).Append("\n\n");
        if (!whole)
            sb.Append("The reference is too long to give you whole. You have this user's setup and the contents here; with each question come the sections that match it best, in <reference> after the question. If what you need is not in what you were given, say which section of the contents would have it, so the user can ask about that.\n\n");
        sb.Append("<this_avamux>\n").Append(k.Setup).Append("\n</this_avamux>\n\n");
        if (whole)
        {
            sb.Append("<reference>\n");
            foreach (var s in k.Sections) sb.Append(s.Text).Append("\n\n");
            sb.Append("</reference>");
        }
        else sb.Append(k.Contents());
        return sb.ToString().TrimEnd();
    }

    public static string Reference(IEnumerable<KnowledgeSection> sections)
    {
        var sb = new StringBuilder("<reference>\n");
        foreach (var s in sections) sb.Append(s.Text).Append("\n\n");
        return sb.Append("</reference>").ToString();
    }
}
