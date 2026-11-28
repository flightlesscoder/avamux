using System.Text;
using System.Text.Json.Nodes;
using Avamux.Plugins;

namespace Avamux.Plugins.Mcp.Packs;

/// <summary>What the built-in tools share: pi's output limits, paths relative to the chat's folder, and input reading.</summary>
internal static class ToolKit
{
    public const int MaxLines = 2000;
    public const int MaxBytes = 50 * 1024;
    public const int MaxLineChars = 500;

    public static string Resolve(AiToolCall call, string path)
    {
        path = path.Trim();
        if (path.StartsWith('@')) path = path[1..]; // some models write @file as they would in a chat
        if (path == "~") return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.StartsWith("~/", StringComparison.Ordinal)) path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(call.WorkingDirectory, path));
    }

    public static string? Str(JsonObject input, string key) =>
        input[key] is JsonValue v ? v.TryGetValue<string>(out var s) ? s : v.ToString() : null;

    public static string Require(JsonObject input, string key) =>
        Str(input, key) is { } s ? s : throw new ToolInputException($"'{key}' is required.");

    public static int? Int(JsonObject input, string key)
    {
        if (input[key] is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (int)d;
        return v.TryGetValue<string>(out var s) && int.TryParse(s, out var p) ? p : null;
    }

    public static bool Bool(JsonObject input, string key) =>
        input[key] is JsonValue v && (v.TryGetValue<bool>(out var b) ? b : v.TryGetValue<string>(out var s) && s.Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>A JSON Schema object with these properties ((name, type, description, required)).</summary>
    public static JsonObject Schema(params (string Name, string Type, string Description, bool Required)[] props)
    {
        var properties = new JsonObject();
        foreach (var p in props) properties[p.Name] = new JsonObject { ["type"] = p.Type, ["description"] = p.Description };
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        var required = props.Where(p => p.Required).Select(p => (JsonNode)p.Name).ToArray();
        if (required.Length > 0) schema["required"] = new JsonArray(required);
        return schema;
    }

    /// <summary>Runs a tool body, turning bad input into an error the model can act on.</summary>
    public static async Task<AiToolResult> Guard(Func<Task<AiToolResult>> body)
    {
        try { return await body(); }
        catch (ToolInputException ex) { return AiToolResult.Error(ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return AiToolResult.Error(ex.Message); }
    }

    /// <summary>The first lines, at most <see cref="MaxLines"/> and <see cref="MaxBytes"/>; how many lines were kept.</summary>
    public static (string Text, int Lines, bool Cut) Head(IReadOnlyList<string> lines, int maxLines = MaxLines, int maxBytes = MaxBytes)
    {
        var sb = new StringBuilder();
        var bytes = 0;
        var n = 0;
        foreach (var line in lines)
        {
            if (n >= maxLines) break;
            var size = Encoding.UTF8.GetByteCount(line) + 1;
            if (bytes + size > maxBytes && n > 0) break;
            if (n > 0) sb.Append('\n');
            sb.Append(line);
            bytes += size;
            n++;
        }
        return (sb.ToString(), n, n < lines.Count);
    }

    /// <summary>The last lines, at most <see cref="MaxLines"/> and <see cref="MaxBytes"/>.</summary>
    public static (string Text, int Lines, bool Cut) Tail(IReadOnlyList<string> lines, int maxLines = MaxLines, int maxBytes = MaxBytes)
    {
        var kept = new List<string>();
        var bytes = 0;
        for (var i = lines.Count - 1; i >= 0 && kept.Count < maxLines; i--)
        {
            var size = Encoding.UTF8.GetByteCount(lines[i]) + 1;
            if (bytes + size > maxBytes && kept.Count > 0) break;
            kept.Add(bytes + size > maxBytes ? lines[i][^Math.Min(lines[i].Length, maxBytes / 2)..] : lines[i]);
            bytes += size;
        }
        kept.Reverse();
        return (string.Join('\n', kept), kept.Count, kept.Count < lines.Count);
    }

    /// <summary>
    /// Runs an avamux command for a tool and gives back what it printed, as compact as the model can still read it
    /// (a list one item a line), cut to the usual limits; a failure becomes an error the model is told.
    /// </summary>
    public static async Task<AiToolResult> Command(IPluginContext context, AiToolCall call, string name, JsonObject args, bool keepEnd = false)
    {
        JsonNode? result;
        try { result = await context.CommandAsync(name, args).WaitAsync(call.Cancel); }
        catch (OperationCanceledException) when (call.Cancel.IsCancellationRequested) { throw; }
        catch (Exception ex) { return AiToolResult.Error(ex.Message); }
        return AiToolResult.Ok(Limit(Format(result), keepEnd));
    }

    private static readonly System.Text.Json.JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A command's result as text: a string as it is, a list one item a line, anything else as compact JSON.</summary>
    public static string Format(JsonNode? node) => node switch
    {
        null => "Done.",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray a when a.Count == 0 => "(none)",
        JsonArray a => string.Join('\n', a.Select(x => x is JsonValue xv && xv.TryGetValue<string>(out var xs) ? xs : x?.ToJsonString(Plain) ?? "null")),
        JsonObject o => string.Join('\n', o.Select(p => $"{p.Key}: {(p.Value is JsonValue pv && pv.TryGetValue<string>(out var ps) ? ps : p.Value?.ToJsonString(Plain) ?? "null")}")),
        _ => node.ToJsonString(Plain),
    };

    /// <summary>Text cut to <see cref="MaxLines"/> and <see cref="MaxBytes"/>, from the start (or the end), saying so when cut.</summary>
    public static string Limit(string text, bool keepEnd = false)
    {
        var lines = SplitLines(text);
        var (kept, n, cut) = keepEnd ? Tail(lines) : Head(lines);
        if (!cut) return kept;
        return keepEnd ? $"[Showing the last {n} of {lines.Count} lines.]\n{kept}" : $"{kept}\n\n[Showing the first {n} of {lines.Count} lines.]";
    }

    /// <summary>A copy of a tool's input with only the keys given, renamed where asked ("enter", "keys" …) for a command.</summary>
    public static JsonObject Args(JsonObject input, params string[] keys)
    {
        var args = new JsonObject();
        foreach (var key in keys)
        {
            var (from, to) = key.IndexOf('=') is var eq and > 0 ? (key[..eq], key[(eq + 1)..]) : (key, key);
            if (input[from] is { } v) args[to] = v.DeepClone();
        }
        return args;
    }

    public static string Clip(string line) => line.Length > MaxLineChars ? line[..MaxLineChars] + "… [line cut]" : line;

    public static List<string> SplitLines(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }
}

internal sealed class ToolInputException(string message) : Exception(message);
