using System.Security;
using System.Text;
using Avamux.Plugins;

namespace Avamux.Core.Ai;

/// <summary>
/// The avamux harness's system prompt, built the way pi builds its own (so models and prompts tuned for pi do well
/// here): the tools offered with a line each, guidelines, project instructions (AGENTS.md or CLAUDE.md, from global files
/// and every folder from the root down to the working folder), the skills that can be read when a task needs them, and
/// the working folder. A chat without tools gets only its own system prompt.
/// </summary>
public static class HarnessPrompt
{
    public sealed record ContextFile(string Path, string Content);
    public sealed record Skill(string Name, string Description, string Path);

    /// <summary>Global instruction files: avamux's own (in its AI folder), then pi's.</summary>
    public static IEnumerable<string> GlobalContextFiles(string aiDir)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(aiDir, "AGENTS.md");
        yield return Path.Combine(home, ".pi", "agent", "AGENTS.md");
    }

    /// <summary>AGENTS.md (or CLAUDE.md where there is none) from the global files, then each folder from the root down to <paramref name="cwd"/>.</summary>
    public static List<ContextFile> ContextFiles(string cwd, IEnumerable<string> globals)
    {
        var files = new List<ContextFile>();
        var seen = new HashSet<string>();
        void Add(string path)
        {
            try
            {
                var full = Path.GetFullPath(path);
                if (!File.Exists(full) || !seen.Add(full)) return;
                var info = new FileInfo(full);
                if (info.Length > 256 * 1024) return; // not instructions
                files.Add(new ContextFile(full, File.ReadAllText(full).Trim()));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        foreach (var g in globals) Add(g);
        var dirs = new List<string>();
        for (var d = new DirectoryInfo(cwd); d is not null; d = d.Parent) dirs.Insert(0, d.FullName);
        foreach (var dir in dirs)
        {
            var agents = Path.Combine(dir, "AGENTS.md");
            Add(File.Exists(agents) ? agents : Path.Combine(dir, "CLAUDE.md"));
        }
        return files;
    }

    /// <summary>
    /// Skills (a folder with a SKILL.md whose front matter has a name and description), from the folders pi and Claude
    /// Code use: global ones, and .pi/.agents/.claude skills folders from <paramref name="cwd"/> up.
    /// </summary>
    public static List<Skill> Skills(string cwd)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<string> { Path.Combine(home, ".pi", "agent", "skills"), Path.Combine(home, ".agents", "skills"), Path.Combine(home, ".claude", "skills") };
        for (var d = new DirectoryInfo(cwd); d is not null; d = d.Parent)
            foreach (var sub in new[] { ".pi", ".agents", ".claude" })
                roots.Add(Path.Combine(d.FullName, sub, "skills"));
        var skills = new List<Skill>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Distinct())
        {
            if (!Directory.Exists(root)) continue;
            IEnumerable<string> found;
            try { found = Directory.EnumerateFiles(root, "SKILL.md", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in found.Order(StringComparer.Ordinal))
                if (ReadSkill(file) is { } s && names.Add(s.Name)) skills.Add(s);
        }
        return skills;
    }

    internal static Skill? ReadSkill(string file)
    {
        string text;
        try { text = File.ReadAllText(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        if (!text.StartsWith("---", StringComparison.Ordinal)) return null;
        var end = text.IndexOf("\n---", 3, StringComparison.Ordinal);
        if (end < 0) return null;
        string? name = null, description = null;
        var hidden = false;
        foreach (var raw in text[3..end].Split('\n'))
        {
            var line = raw.Trim();
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim().Trim('"', '\'');
            if (key == "name") name = value;
            else if (key == "description") description = value;
            else if (key == "disable-model-invocation" && value == "true") hidden = true;
        }
        name ??= Path.GetFileName(Path.GetDirectoryName(file));
        return hidden || string.IsNullOrWhiteSpace(description) || string.IsNullOrWhiteSpace(name) ? null : new Skill(name!, description!, file);
    }

    public static string Build(IReadOnlyList<AiOfferedTool> tools, string cwd, string? chatPrompt, IReadOnlyList<ContextFile> context, IReadOnlyList<Skill> skills)
    {
        if (tools.Count == 0) return chatPrompt ?? "";
        var names = tools.Select(t => t.Tool.Name).ToHashSet();
        var sb = new StringBuilder();
        sb.Append("You are an expert assistant operating inside avamux, an agent harness. You help users by reading files, executing commands, editing code, and writing new files, with the tools below.\n\nAvailable tools:\n");
        var listed = tools.Where(t => t.Tool.Snippet is not null).ToList();
        if (listed.Count == 0) sb.Append("(none)\n");
        foreach (var t in listed) sb.Append("- ").Append(t.Tool.Name).Append(": ").Append(t.Tool.Snippet).Append('\n');
        sb.Append("\nIn addition to the tools above, you may have access to other tools; their descriptions say what they do.\n\nGuidelines:\n");
        var guidelines = new List<string>();
        if (names.Contains("bash") && !names.Contains("grep") && !names.Contains("find") && !names.Contains("ls")) guidelines.Add("Use bash for file operations like ls, rg, find");
        foreach (var t in tools) foreach (var g in t.Tool.Guidelines) if (!guidelines.Contains(g.Trim()) && g.Trim().Length > 0) guidelines.Add(g.Trim());
        guidelines.Add("Be concise in your responses");
        guidelines.Add("Show file paths clearly when working with files");
        foreach (var g in guidelines) sb.Append("- ").Append(g).Append('\n');
        if (!string.IsNullOrWhiteSpace(chatPrompt)) sb.Append('\n').Append(chatPrompt.Trim()).Append('\n');
        if (context.Count > 0)
        {
            sb.Append("\n<project_context>\n\nProject-specific instructions and guidelines:\n\n");
            foreach (var f in context) sb.Append($"<project_instructions path=\"{f.Path}\">\n{f.Content}\n</project_instructions>\n\n");
            sb.Append("</project_context>\n");
        }
        if (names.Contains("read") && skills.Count > 0)
        {
            sb.Append("\nThe following skills provide specialized instructions for specific tasks.\n");
            sb.Append("Use the read tool to load a skill's file when the task matches its description.\n");
            sb.Append("When a skill file references a relative path, resolve it against the skill directory (parent of SKILL.md / dirname of the path) and use that absolute path in tool commands.\n\n<available_skills>\n");
            foreach (var s in skills)
                sb.Append($"  <skill>\n    <name>{SecurityElement.Escape(s.Name)}</name>\n    <description>{SecurityElement.Escape(s.Description)}</description>\n    <location>{SecurityElement.Escape(s.Path)}</location>\n  </skill>\n");
            sb.Append("</available_skills>\n");
        }
        sb.Append("\nCurrent working directory: ").Append(cwd.Replace('\\', '/'));
        return sb.ToString();
    }
}
