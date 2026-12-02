using System.Text;
using System.Text.RegularExpressions;

namespace Avamux.Core.Ai;

/// <summary>
/// Prompt templates for the avamux harness, as pi has them: a Markdown file whose name is the command
/// (<c>review.md</c> → <c>/review</c>), with optional front matter (<c>description</c>, <c>argument-hint</c>), expanded
/// with pi's argument rules ($1, $@, $ARGUMENTS, ${1:-default}, ${@:N:L}). They come from avamux's <c>ai/prompts</c>,
/// pi's <c>~/.pi/agent/prompts</c>, Claude Code's <c>~/.claude/commands</c>, and <c>.pi/prompts</c> and
/// <c>.claude/commands</c> in the chat's folder and the folders above it (nearer ones win).
/// </summary>
public static partial class HarnessTemplates
{
    public sealed record Template(string Name, string Description, string? Hint, string Content, string Path);

    public static IEnumerable<string> Folders(string cwd, string aiDir)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return System.IO.Path.Combine(home, ".claude", "commands");
        yield return System.IO.Path.Combine(home, ".pi", "agent", "prompts");
        yield return System.IO.Path.Combine(aiDir, "prompts");
        var dirs = new List<string>();
        for (var d = new DirectoryInfo(cwd); d is not null; d = d.Parent) dirs.Insert(0, d.FullName);
        foreach (var dir in dirs)
        {
            yield return System.IO.Path.Combine(dir, ".claude", "commands");
            yield return System.IO.Path.Combine(dir, ".pi", "prompts");
        }
    }

    /// <summary>The templates, by name; a later folder (nearer the chat's) replaces an earlier one's of the same name.</summary>
    public static List<Template> Load(string cwd, string aiDir)
    {
        var byName = new Dictionary<string, Template>(StringComparer.Ordinal);
        foreach (var folder in Folders(cwd, aiDir).Distinct())
        {
            if (!Directory.Exists(folder)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(folder, "*.md"); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in files.Order(StringComparer.Ordinal))
                if (Read(file) is { } t) byName[t.Name] = t;
        }
        return byName.Values.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
    }

    internal static Template? Read(string file)
    {
        string text;
        try { text = File.ReadAllText(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        var name = System.IO.Path.GetFileNameWithoutExtension(file);
        if (name.Length == 0 || name.Any(char.IsWhiteSpace)) return null;
        string? description = null, hint = null;
        var body = text;
        if (text.StartsWith("---", StringComparison.Ordinal) && text.IndexOf("\n---", 3, StringComparison.Ordinal) is var end and > 0)
        {
            foreach (var raw in text[3..end].Split('\n'))
            {
                var colon = raw.IndexOf(':');
                if (colon <= 0) continue;
                var key = raw[..colon].Trim();
                var value = raw[(colon + 1)..].Trim().Trim('"', '\'');
                if (key == "description") description = value;
                else if (key == "argument-hint") hint = value;
            }
            var after = text.IndexOf('\n', end + 4);
            body = after < 0 ? "" : text[(after + 1)..];
        }
        description ??= body.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        if (description.Length > 120) description = description[..120] + "…";
        return new Template(name, description, hint, body.Trim(), file);
    }

    /// <summary>Arguments as pi splits them: on spaces, with single or double quotes keeping spaces.</summary>
    public static List<string> ParseArgs(string text)
    {
        var args = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        foreach (var c in text)
        {
            if (quote is { } q) { if (c == q) quote = null; else current.Append(c); }
            else if (c is '"' or '\'') quote = c;
            else if (char.IsWhiteSpace(c)) { if (current.Length > 0) { args.Add(current.ToString()); current.Clear(); } }
            else current.Append(c);
        }
        if (current.Length > 0) args.Add(current.ToString());
        return args;
    }

    [GeneratedRegex(@"\$\{(\d+|ARGUMENTS|@):-([^}]*)\}|\$\{@:(\d+)(?::(\d+))?\}|\$(ARGUMENTS|@|\d+)")]
    private static partial Regex Placeholder();

    /// <summary>Puts the arguments in a template, by pi's rules.</summary>
    public static string Substitute(string content, IReadOnlyList<string> args)
    {
        var all = string.Join(' ', args);
        return Placeholder().Replace(content, m =>
        {
            if (m.Groups[1].Success)
            {
                var target = m.Groups[1].Value;
                var value = target is "@" or "ARGUMENTS" ? all : int.Parse(target) - 1 is var i && i >= 0 && i < args.Count ? args[i] : "";
                return value.Length > 0 ? value : m.Groups[2].Value;
            }
            if (m.Groups[3].Success)
            {
                var start = Math.Max(0, int.Parse(m.Groups[3].Value) - 1);
                var slice = args.Skip(start);
                if (m.Groups[4].Success) slice = slice.Take(int.Parse(m.Groups[4].Value));
                return string.Join(' ', slice);
            }
            var simple = m.Groups[5].Value;
            if (simple is "ARGUMENTS" or "@") return all;
            var index = int.Parse(simple) - 1;
            return index >= 0 && index < args.Count ? args[index] : "";
        });
    }

    /// <summary>"/name args…" becomes the template with its arguments; anything else stays as it is.</summary>
    public static string Expand(string text, IReadOnlyList<Template> templates)
    {
        if (!text.StartsWith('/')) return text;
        var space = text.IndexOfAny([' ', '\t', '\n']);
        var name = space < 0 ? text[1..] : text[1..space];
        if (templates.FirstOrDefault(t => t.Name == name) is not { } template) return text;
        return Substitute(template.Content, ParseArgs(space < 0 ? "" : text[(space + 1)..]));
    }
}
