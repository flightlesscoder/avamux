using System.Text;
using System.Text.Json.Nodes;
using Avamux.Plugins;
using static Avamux.Plugins.Mcp.Packs.ToolKit;

namespace Avamux.Plugins.Mcp.Packs;

/// <summary>Talking to the user outside the reply: asking a question and waiting for the answer, or a notification.</summary>
internal static class ConversationPack
{
    public static AiToolPack Create(IPluginContext context) => new()
    {
        Id = "conversation", Name = "Conversation", Category = AiToolCategories.Conversation,
        Description = "Ask the user a question and wait for the answer; send a notification.",
        Tools = [AskUser(), Notify(context)],
    };

    private static JsonObject OptionsSchema() => new()
    {
        ["type"] = "array",
        ["description"] = "Answers to choose from (optional: the user can always write their own). Each a short label, or {label, description}.",
        ["items"] = new JsonObject
        {
            ["anyOf"] = new JsonArray(
                new JsonObject { ["type"] = "string" },
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject { ["label"] = new JsonObject { ["type"] = "string" }, ["description"] = new JsonObject { ["type"] = "string" } },
                    ["required"] = new JsonArray("label"),
                }),
        },
    };

    private static AiTool AskUser()
    {
        var question = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["question"] = new JsonObject { ["type"] = "string", ["description"] = "The question." },
                ["header"] = new JsonObject { ["type"] = "string", ["description"] = "A word or two above it (optional)." },
                ["options"] = OptionsSchema(),
                ["multi_select"] = new JsonObject { ["type"] = "boolean", ["description"] = "Whether several options may be chosen." },
            },
            ["required"] = new JsonArray("question"),
        };
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["question"] = new JsonObject { ["type"] = "string", ["description"] = "The question to ask." },
                ["options"] = OptionsSchema(),
                ["multi_select"] = new JsonObject { ["type"] = "boolean", ["description"] = "Whether several options may be chosen (default false)." },
                ["questions"] = new JsonObject { ["type"] = "array", ["description"] = "Several questions at once, instead of question.", ["items"] = question },
            },
        };
        return new AiTool
        {
            Name = "ask_user",
            Description = "Ask the user a question and wait for the answer. Use it when you need a decision or a fact only the user has, before going on; offer likely answers as options when there are some.",
            Snippet = "Ask the user a question and wait for the answer",
            Guidelines = ["When you need a choice or information only the user has, use ask_user rather than guessing; do not use it for things you can find out with your other tools"],
            InputSchema = schema,
            Risk = AiToolRisk.Read,
            Run = call => Guard(() => AskAsync(call)),
        };
    }

    internal static List<AiQuestion> Questions(JsonObject input)
    {
        var list = new List<AiQuestion>();
        if (input["questions"] is JsonArray many)
            foreach (var q in many.OfType<JsonObject>())
                if (Str(q, "question") is { Length: > 0 } text) list.Add(new AiQuestion(text, Str(q, "header"), Options(q["options"]), Bool(q, "multi_select") || Bool(q, "multiSelect")));
        if (Str(input, "question") is { Length: > 0 } one)
            list.Insert(0, new AiQuestion(one, Str(input, "header"), Options(input["options"]), Bool(input, "multi_select") || Bool(input, "multiSelect")));
        return list;
    }

    private static List<AiOption> Options(JsonNode? node)
    {
        var options = new List<AiOption>();
        if (node is JsonValue v && v.TryGetValue<string>(out var csv)) // some models send "a, b, c"
            return csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => new AiOption(x, null)).ToList();
        if (node is not JsonArray array) return options;
        foreach (var item in array)
        {
            if (item is JsonValue s && s.TryGetValue<string>(out var label) && label.Length > 0) options.Add(new AiOption(label, null));
            else if (item is JsonObject o && Str(o, "label") is { Length: > 0 } l) options.Add(new AiOption(l, Str(o, "description")));
        }
        return options;
    }

    private static async Task<AiToolResult> AskAsync(AiToolCall call)
    {
        var questions = Questions(call.Input);
        if (questions.Count == 0) throw new ToolInputException("'question' is required.");
        if (call.AskUser is null) return AiToolResult.Error("Nobody can be asked here: this is not a chat. Go on as best you can, and say what you assumed.");
        var answers = await call.AskUser(questions, call.Cancel);
        var sb = new StringBuilder();
        foreach (var q in questions)
        {
            var a = answers.TryGetValue(q.Question, out var given) && given.Trim().Length > 0 ? given.Trim() : "(no answer)";
            if (questions.Count == 1) return AiToolResult.Ok($"The user answered: {a}");
            sb.Append(q.Question).Append("\n→ ").Append(a).Append("\n\n");
        }
        return AiToolResult.Ok("The user answered:\n\n" + sb.ToString().TrimEnd());
    }

    private static AiTool Notify(IPluginContext context) => new()
    {
        Name = "notify",
        Description = "Show the user a notification in avamux (a title and a line or two). Use it to say that something long has finished or needs them, not for your reply itself.",
        Snippet = "Show the user a notification",
        InputSchema = Schema(("title", "string", "The title.", true), ("message", "string", "A line or two (optional).", false)),
        Risk = AiToolRisk.Read,
        Run = call => Guard(() =>
        {
            context.Notify(Require(call.Input, "title"), Str(call.Input, "message") ?? "");
            return Task.FromResult(AiToolResult.Ok("Shown."));
        }),
    };
}
