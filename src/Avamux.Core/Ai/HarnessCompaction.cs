using System.Text;
using System.Text.Json.Nodes;

namespace Avamux.Core.Ai;

/// <summary>
/// Compaction for the avamux harness, as pi does it: when a conversation nears the model's context window, the older
/// part is summarized by the same model into a structured checkpoint, and the conversation goes on from that summary
/// and the most recent messages. The prompts and defaults are pi's.
/// </summary>
public static class HarnessCompaction
{
    /// <summary>Room kept free for the reply (pi's reserveTokens).</summary>
    public const int ReserveTokens = 16384;
    /// <summary>How much of the end of the conversation is kept as it is (pi's keepRecentTokens).</summary>
    public const int KeepRecentTokens = 20000;
    private const int ToolResultMaxChars = 2000;

    public const string SummaryPrefix = "The conversation history before this point was compacted into the following summary:\n\n<summary>\n";
    public const string SummarySuffix = "\n</summary>";

    public const string SystemPrompt = "You are a context summarization assistant. Your task is to read a conversation between a user and an AI assistant, then produce a structured summary following the exact format specified.\n\nDo NOT continue the conversation. Do NOT respond to any questions in the conversation. ONLY output the structured summary.";

    private const string Format = """
        ## Goal
        [What is the user trying to accomplish? Can be multiple items if the session covers different tasks.]

        ## Constraints & Preferences
        - [Any constraints, preferences, or requirements mentioned by user]
        - [Or "(none)" if none were mentioned]

        ## Progress
        ### Done
        - [x] [Completed tasks/changes]

        ### In Progress
        - [ ] [Current work]

        ### Blocked
        - [Issues preventing progress, if any]

        ## Key Decisions
        - **[Decision]**: [Brief rationale]

        ## Next Steps
        1. [Ordered list of what should happen next]

        ## Critical Context
        - [Any data, examples, or references needed to continue]
        - [Or "(none)" if not applicable]

        Keep each section concise. Preserve exact file paths, function names, and error messages.
        """;

    public const string Prompt = "The messages above are a conversation to summarize. Create a structured context checkpoint summary that another LLM will use to continue the work.\n\nUse this EXACT format:\n\n" + Format;

    public const string UpdatePrompt = """
        The messages above are NEW conversation messages to incorporate into the existing summary provided in <previous-summary> tags.

        Update the existing structured summary with new information. RULES:
        - PRESERVE all existing information from the previous summary
        - ADD new progress, decisions, and context from the new messages
        - UPDATE the Progress section: move items from "In Progress" to "Done" when completed
        - UPDATE "Next Steps" based on what was accomplished
        - PRESERVE exact file paths, function names, and error messages
        - If something is no longer relevant, you may remove it

        Use this EXACT format:

        """ + Format;

    /// <summary>The conversation as text for the summarizer ([User]: …, [Assistant tool calls]: read(path="a") …), as pi writes it.</summary>
    public static string Serialize(IEnumerable<JsonObject> messages)
    {
        var parts = new List<string>();
        foreach (var m in messages)
        {
            var role = m["role"]?.ToString();
            var text = Text(m["content"]);
            switch (role)
            {
                case "user" when text.Length > 0: parts.Add("[User]: " + text); break;
                case "assistant":
                    if (text.Length > 0) parts.Add("[Assistant]: " + text);
                    if (m["tool_calls"] is JsonArray calls && calls.Count > 0)
                        parts.Add("[Assistant tool calls]: " + string.Join("; ", calls.OfType<JsonObject>().Select(Call)));
                    break;
                case "tool" when text.Length > 0:
                    parts.Add("[Tool result]: " + (text.Length > ToolResultMaxChars ? text[..ToolResultMaxChars] + $"\n[... {text.Length - ToolResultMaxChars} more characters]" : text));
                    break;
            }
        }
        return string.Join("\n\n", parts);
    }

    private static string Call(JsonObject call)
    {
        var name = call["function"]?["name"]?.ToString() ?? "tool";
        string args;
        try
        {
            args = JsonNode.Parse(call["function"]?["arguments"]?.ToString() ?? "{}") is JsonObject o
                ? string.Join(", ", o.Select(p => $"{p.Key}={p.Value?.ToJsonString() ?? "null"}"))
                : "";
        }
        catch (System.Text.Json.JsonException) { args = call["function"]?["arguments"]?.ToString() ?? ""; }
        return $"{name}({args})";
    }

    /// <summary>A message's text: its content, or the text parts of it.</summary>
    public static string Text(JsonNode? content) => content switch
    {
        JsonValue v => v.ToString(),
        JsonArray parts => string.Join("\n", parts.OfType<JsonObject>().Where(p => p["type"]?.ToString() == "text").Select(p => p["text"]?.ToString())),
        _ => "",
    };

    /// <summary>What the summarizer is asked, with the summary so far when there is one, and what the user asked it to focus on.</summary>
    public static string Request(string conversation, string? previousSummary, string? focus)
    {
        var sb = new StringBuilder("<conversation>\n").Append(conversation).Append("\n</conversation>\n\n");
        if (!string.IsNullOrWhiteSpace(previousSummary)) sb.Append("<previous-summary>\n").Append(previousSummary).Append("\n</previous-summary>\n\n");
        sb.Append(previousSummary is { Length: > 0 } ? UpdatePrompt : Prompt);
        if (!string.IsNullOrWhiteSpace(focus)) sb.Append("\n\nAdditional focus: ").Append(focus.Trim());
        return sb.ToString();
    }

    /// <summary>The summary message that stands for what was compacted.</summary>
    public static JsonObject SummaryMessage(string summary) => new() { ["role"] = "user", ["content"] = SummaryPrefix + summary + SummarySuffix };

    /// <summary>Strips thinking a model wrote into its text (&lt;think&gt;…&lt;/think&gt;).</summary>
    public static string Clean(string text)
    {
        var end = text.LastIndexOf("</think>", StringComparison.Ordinal);
        return (end >= 0 ? text[(end + 8)..] : text).Trim();
    }

    /// <summary>Whether a server's error says the request did not fit the context window.</summary>
    public static bool IsOverflow(string message) =>
        message.Contains("context", StringComparison.OrdinalIgnoreCase)
        && (message.Contains("exceed", StringComparison.OrdinalIgnoreCase) || message.Contains("too long", StringComparison.OrdinalIgnoreCase)
            || message.Contains("maximum", StringComparison.OrdinalIgnoreCase) || message.Contains("size", StringComparison.OrdinalIgnoreCase));
}
