using System.Text.Json.Nodes;

namespace Avamux.Plugins;

/// <summary>
/// How much a tool can change. It decides a tool's mode until someone chooses one (<see cref="AiToolMode"/>): reads
/// are on, everything else asks. The tool lists show it, and destructive ones (a reboot, deleting a rule) are marked.
/// </summary>
public enum AiToolRisk { Read, Write, Execute, Network, Admin, Destructive }

/// <summary>How a tool may be used: not at all, after asking the user each time, or freely.</summary>
public enum AiToolMode { Off, Ask, On }

/// <summary>Well-known tool categories, each switched on or off as a whole (a pack may name another).</summary>
public static class AiToolCategories
{
    public const string Files = "files", Shell = "shell", Web = "web", Media = "media", Workloads = "workloads",
        Avamux = "avamux", Conversation = "conversation", Network = "network", External = "external";
}

/// <summary>
/// A collection of tools from one place: the MCP plugin's own (files, shell …), another plugin's
/// (<see cref="IPluginContext.AddToolPack"/>), or an external MCP server. Tools are offered to models only while the MCP
/// plugin is installed and on; its switches decide which, by category, pack and tool.
/// </summary>
public sealed class AiToolPack
{
    /// <summary>Stable, lower case with dashes ("files", "router").</summary>
    public required string Id { get; init; }
    public required string Name { get; init; }
    /// <summary>One of <see cref="AiToolCategories"/> or a category of the pack's own.</summary>
    public required string Category { get; init; }
    public string Description { get; init; } = "";
    public required IReadOnlyList<AiTool> Tools { get; init; }
}

/// <summary>One tool: what the model is told about it, and what runs when it is called.</summary>
public sealed class AiTool
{
    /// <summary>The name the model calls it by: lower case letters, digits and underscores, unique among the tools offered.</summary>
    public required string Name { get; init; }
    public required string Description { get; init; }
    /// <summary>A line for the tool list in the system prompt; null leaves it out of that list (it is still offered).</summary>
    public string? Snippet { get; init; }
    /// <summary>Lines of advice added to the system prompt's guidelines while the tool is offered.</summary>
    public IReadOnlyList<string> Guidelines { get; init; } = [];
    /// <summary>The input as a JSON Schema object (<c>{"type":"object","properties":{…},"required":[…]}</c>).</summary>
    public required JsonObject InputSchema { get; init; }
    public AiToolRisk Risk { get; init; } = AiToolRisk.Read;
    public required Func<AiToolCall, Task<AiToolResult>> Run { get; init; }
}

/// <summary>A call of a tool, with what it may need to know about the chat that made it.</summary>
public sealed class AiToolCall
{
    public required JsonObject Input { get; init; }
    /// <summary>The chat's working folder: relative paths are relative to it.</summary>
    public required string WorkingDirectory { get; init; }
    public string? ChatId { get; init; }
    /// <summary>A folder avamux keeps for the chat (for files a tool produces).</summary>
    public string? StateDirectory { get; init; }
    public CancellationToken Cancel { get; init; }
    /// <summary>A line about how it is going ("step 3/20"), shown while it runs.</summary>
    public Action<string> Progress { get; init; } = _ => { };
    /// <summary>
    /// Asks the user questions in the chat and waits for the answers: each question's text, and what the user chose or
    /// wrote (several choices joined with ", "). Null where nobody can be asked (a run with no chat). Stopping the turn
    /// cancels it.
    /// </summary>
    public Func<IReadOnlyList<AiQuestion>, CancellationToken, Task<IReadOnlyDictionary<string, string>>>? AskUser { get; init; }
}

/// <summary>What a tool gave back: text for the model, and files (pictures are shown to the model as pictures).</summary>
public sealed class AiToolResult
{
    public string Text { get; init; } = "";
    public bool IsError { get; init; }
    public IReadOnlyList<AiAttachment> Files { get; init; } = [];

    public static AiToolResult Ok(string text) => new() { Text = text };
    public static AiToolResult Error(string text) => new() { Text = text, IsError = true };
}

/// <summary>Which chat tools are asked for: the provider, the chat (null for one-off runs) and its folder.</summary>
public sealed record AiToolScope(string ProviderId, string? ChatId, string WorkingDirectory);

/// <summary>A tool as offered in a scope, with where it came from, and whether the user is asked before each use.</summary>
public sealed record AiOfferedTool(AiTool Tool, AiToolPack Pack, bool Ask = false);

/// <summary>
/// What hands tools to models: the MCP plugin, while it is installed and on (<see cref="IPluginContext.SetToolHost"/>).
/// Without one, models get no tools from avamux.
/// </summary>
public interface IAiToolHost
{
    /// <summary>The tools switched on for a chat, after its switches (category, pack, tool; avamux-wide, provider, chat).</summary>
    IReadOnlyList<AiOfferedTool> ToolsFor(AiToolScope scope);
    /// <summary>Every pack, with whether each is on for the scope, for the chat's Tools list.</summary>
    IReadOnlyList<AiToolSwitch> Switches(AiToolScope scope);
    /// <summary>Sets a category, pack or tool (its <see cref="AiToolSwitch.Key"/>) to on, ask or off for one chat; null follows the provider and avamux again.</summary>
    void SetForChat(string chatId, string key, AiToolMode? mode);
    /// <summary>Raised when switches, profiles or packs changed.</summary>
    event Action? Changed;

    /// <summary>The tool profiles: named sets of tools ("Read only", "Networking") a chat, a provider or avamux can use.</summary>
    IReadOnlyList<AiToolProfile> Profiles { get; }
    /// <summary>The profile in force for a scope (the chat's, else its provider's, else avamux's default); null when none.</summary>
    AiToolProfile? ProfileFor(AiToolScope scope);
    /// <summary>Gives one chat a profile; null goes back to its provider's or avamux's.</summary>
    void SetChatProfile(string chatId, string? profileId);
    /// <summary>Adds a profile, or replaces the one with its id (an empty id is made from the name). Returns it as saved.</summary>
    AiToolProfile SaveProfile(AiToolProfile profile);
    /// <summary>A chat's own choice of profile: an id, "" for none, or null when it follows its provider and avamux.</summary>
    string? ChatProfile(string chatId);
    /// <summary>Forgets a chat's tool choices (it was deleted).</summary>
    void ForgetChat(string chatId);
    /// <summary>Moves a chat's tool choices to another id (a chat chosen for before its first message, then created).</summary>
    void MoveChat(string fromChatId, string toChatId);
}

/// <summary>
/// A named set of tools. While a profile is in force for a chat it says exactly which tools the chat gets and how (its
/// own settings still change single tools on top). <paramref name="Tools"/> maps "category:…", "pack:…" or "tool:…"
/// keys to on, ask or off, or to null for the tool's own default (on for reads, ask for the rest); anything it does not
/// name is off. A profile naming a category also gets tools added to it later.
/// </summary>
public sealed record AiToolProfile(string Id, string Name, string Description, IReadOnlyDictionary<string, AiToolMode?> Tools);

/// <param name="Key">"category:files", "pack:files" or "tool:read".</param>
/// <param name="Level">0 for a category, 1 for a pack, 2 for a tool.</param>
/// <param name="Mode">What it is: for a category or pack, what all its tools are (see <paramref name="Mixed"/>).</param>
/// <param name="ChatOverride">Set for this chat (otherwise it follows avamux's and the provider's settings).</param>
/// <param name="Mixed">A category or pack whose tools are not all the same.</param>
public sealed record AiToolSwitch(string Key, string Name, string Description, int Level, AiToolMode Mode, bool ChatOverride, AiToolRisk? Risk = null, bool Mixed = false)
{
    public bool On => Mode != AiToolMode.Off;
}
