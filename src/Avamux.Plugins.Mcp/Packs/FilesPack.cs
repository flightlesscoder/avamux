using System.Text;
using System.Text.Json.Nodes;
using Avamux.Plugins;
using Avamux.Plugins.Shared;
using static Avamux.Plugins.Mcp.Packs.ToolKit;

namespace Avamux.Plugins.Mcp.Packs;

/// <summary>
/// Files, as pi has them: read, write, edit, ls, find and grep, with the same inputs, limits and descriptions, so
/// models and prompts that do well with pi do well here.
/// </summary>
internal static class FilesPack
{
    public static AiToolPack Create() => new()
    {
        Id = "files", Name = "Files", Category = AiToolCategories.Files,
        Description = "Read, write and edit files; list folders; find files by name; search their contents.",
        Tools = [Read(), Write(), Edit(), Ls(), Find(), Grep()],
    };

    private static readonly Dictionary<string, string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp", [".bmp"] = "image/bmp",
    };

    // ---- read ----

    private static AiTool Read() => new()
    {
        Name = "read",
        Description = $"Read the contents of a file. Supports text files and images (jpg, png, gif, webp, bmp). Images are sent as attachments. For text files, output is truncated to {MaxLines} lines or {MaxBytes / 1024}KB (whichever is hit first). Use offset/limit for large files. When you need the full file, continue with offset until complete.",
        Snippet = "Read file contents",
        Guidelines = ["Use read to examine files instead of cat or sed."],
        InputSchema = Schema(("path", "string", "Path to the file to read (relative or absolute)", true),
            ("offset", "number", "Line number to start reading from (1-indexed)", false), ("limit", "number", "Maximum number of lines to read", false)),
        Risk = AiToolRisk.Read,
        Run = call => Guard(async () =>
        {
            var path = Resolve(call, Require(call.Input, "path"));
            if (Directory.Exists(path)) return AiToolResult.Error($"{path} is a directory. Use ls to list it.");
            if (!File.Exists(path)) return AiToolResult.Error($"File not found: {path}");
            if (ImageTypes.TryGetValue(Path.GetExtension(path), out var mime))
                return new AiToolResult { Text = $"Read image file [{mime}]", Files = [new AiAttachment(path, mime, Path.GetFileName(path))] };
            var bytes = await File.ReadAllBytesAsync(path, call.Cancel);
            if (bytes.AsSpan(0, Math.Min(bytes.Length, 8192)).IndexOf((byte)0) >= 0)
                return AiToolResult.Error($"{path} looks like a binary file; read does not show those. Use bash (file, xxd, strings) to look at it.");
            var lines = SplitLines(Encoding.UTF8.GetString(bytes));
            var offset = Math.Max(1, Int(call.Input, "offset") ?? 1);
            if (lines.Count == 0) return AiToolResult.Ok("(empty file)");
            if (offset > lines.Count) return AiToolResult.Error($"Offset {offset} is beyond end of file ({lines.Count} lines total)");
            var wanted = lines.Skip(offset - 1).Take(Int(call.Input, "limit") is > 0 and var l ? l : int.MaxValue).ToList();
            var (text, shown, cut) = Head(wanted);
            if (shown == 0) return AiToolResult.Error($"Line {offset} alone is over {MaxBytes / 1024}KB. Use bash (head -c, cut) to read part of it.");
            var last = offset + shown - 1;
            if (cut || last < lines.Count && Int(call.Input, "limit") is null)
                text += $"\n\n[Showing lines {offset}-{last} of {lines.Count}. Use offset={last + 1} to continue.]";
            else if (last < lines.Count)
                text += $"\n\n[{lines.Count - last} more lines in file. Use offset={last + 1} to continue.]";
            return AiToolResult.Ok(text);
        }),
    };

    // ---- write ----

    private static AiTool Write() => new()
    {
        Name = "write",
        Description = "Write content to a file. Creates the file if it doesn't exist, overwrites if it does. Automatically creates parent directories.",
        Snippet = "Create or overwrite files",
        Guidelines = ["Use write only for new files or complete rewrites."],
        InputSchema = Schema(("path", "string", "Path to the file to write (relative or absolute)", true), ("content", "string", "Content to write to the file", true)),
        Risk = AiToolRisk.Write,
        Run = call => Guard(async () =>
        {
            var path = Resolve(call, Require(call.Input, "path"));
            var content = Require(call.Input, "content");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content, call.Cancel);
            return AiToolResult.Ok($"Successfully wrote {Encoding.UTF8.GetByteCount(content)} bytes to {path}");
        }),
    };

    // ---- edit ----

    private static AiTool Edit()
    {
        var edit = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["oldText"] = new JsonObject { ["type"] = "string", ["description"] = "Exact text for one targeted replacement. It must be unique in the original file and must not overlap with any other edits[].oldText in the same call." },
                ["newText"] = new JsonObject { ["type"] = "string", ["description"] = "Replacement text for this targeted edit." },
            },
            ["required"] = new JsonArray("oldText", "newText"),
        };
        return new AiTool
        {
            Name = "edit",
            Description = "Edit a single file using exact text replacement. Every edits[].oldText must match a unique, non-overlapping region of the original file. If two changes affect the same block or nearby lines, merge them into one edit instead of emitting overlapping edits. Do not include large unchanged regions just to connect distant changes.",
            Snippet = "Make precise file edits with exact text replacement, including multiple disjoint edits in one call",
            Guidelines =
            [
                "Use edit for precise changes (edits[].oldText must match exactly)",
                "When changing multiple separate locations in one file, use one edit call with multiple entries in edits[] instead of multiple edit calls",
                "Each edits[].oldText is matched against the original file, not after earlier edits are applied. Do not emit overlapping or nested edits. Merge nearby changes into one edit.",
                "Keep edits[].oldText as small as possible while still being unique in the file. Do not pad with large unchanged regions.",
            ],
            InputSchema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Path to the file to edit (relative or absolute)" },
                    ["edits"] = new JsonObject
                    {
                        ["type"] = "array", ["items"] = edit,
                        ["description"] = "One or more targeted replacements. Each edit is matched against the original file, not incrementally. Do not include overlapping or nested edits. If two changes touch the same block or nearby lines, merge them into one edit instead.",
                    },
                },
                ["required"] = new JsonArray("path", "edits"),
            },
            Risk = AiToolRisk.Write,
            Run = call => Guard(() => Task.FromResult(ApplyEdits(call))),
        };
    }

    internal static AiToolResult ApplyEdits(AiToolCall call)
    {
        var path = Resolve(call, Require(call.Input, "path"));
        if (!File.Exists(path)) return AiToolResult.Error($"File not found: {path}");
        var edits = new List<(string Old, string New)>();
        if (call.Input["edits"] is JsonArray list)
            foreach (var e in list.OfType<JsonObject>()) edits.Add((Str(e, "oldText") ?? "", Str(e, "newText") ?? ""));
        else if (Str(call.Input, "oldText") is { } o) edits.Add((o, Str(call.Input, "newText") ?? "")); // the older single-edit form
        if (edits.Count == 0) return AiToolResult.Error("Give edits: one or more { oldText, newText }.");

        var raw = File.ReadAllText(path);
        var bom = raw.StartsWith('﻿');
        if (bom) raw = raw[1..];
        var crlf = raw.Contains("\r\n");
        var text = raw.Replace("\r\n", "\n");
        var spans = new List<(int Start, int Length, string New)>();
        for (var i = 0; i < edits.Count; i++)
        {
            var old = edits[i].Old.Replace("\r\n", "\n");
            if (old.Length == 0) return AiToolResult.Error($"edits[{i}].oldText is empty.");
            var at = text.IndexOf(old, StringComparison.Ordinal);
            if (at < 0) return AiToolResult.Error($"Could not find edits[{i}].oldText in {path}. The old text must match exactly, including all whitespace and newlines.");
            var again = text.IndexOf(old, at + 1, StringComparison.Ordinal);
            if (again >= 0)
            {
                var count = 1;
                for (var k = again; k >= 0; k = text.IndexOf(old, k + 1, StringComparison.Ordinal)) count++;
                return AiToolResult.Error($"Found {count} occurrences of edits[{i}].oldText in {path}. The text must be unique: add more surrounding context.");
            }
            spans.Add((at, old.Length, edits[i].New.Replace("\r\n", "\n")));
        }
        spans.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (var i = 1; i < spans.Count; i++)
            if (spans[i].Start < spans[i - 1].Start + spans[i - 1].Length)
                return AiToolResult.Error("Two edits overlap. Merge nearby changes into one edit.");
        var sb = new StringBuilder(text);
        foreach (var s in Enumerable.Reverse(spans)) sb.Remove(s.Start, s.Length).Insert(s.Start, s.New);
        var result = sb.ToString();
        if (result == text) return AiToolResult.Error("The edits change nothing: newText is the same as oldText.");
        if (crlf) result = result.Replace("\n", "\r\n");
        File.WriteAllText(path, (bom ? "﻿" : "") + result);
        return AiToolResult.Ok(spans.Count == 1 ? $"Successfully replaced text in {path}." : $"Successfully replaced {spans.Count} blocks of text in {path}.");
    }

    // ---- ls ----

    private static AiTool Ls() => new()
    {
        Name = "ls",
        Description = $"List directory contents. Returns entries sorted alphabetically, with '/' suffix for directories. Includes dotfiles. Output is truncated to 500 entries or {MaxBytes / 1024}KB (whichever is hit first).",
        Snippet = "List directory contents",
        InputSchema = Schema(("path", "string", "Directory to list (default: current directory)", false), ("limit", "number", "Maximum number of entries to return (default: 500)", false)),
        Risk = AiToolRisk.Read,
        Run = call => Guard(() =>
        {
            var path = Resolve(call, Str(call.Input, "path") is { Length: > 0 } p ? p : ".");
            if (!Directory.Exists(path)) return Task.FromResult(AiToolResult.Error(File.Exists(path) ? $"{path} is a file, not a directory." : $"Directory not found: {path}"));
            var entries = new DirectoryInfo(path).EnumerateFileSystemInfos()
                .Select(e => e is DirectoryInfo ? e.Name + "/" : e.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            if (entries.Count == 0) return Task.FromResult(AiToolResult.Ok("(empty directory)"));
            var limit = Int(call.Input, "limit") is > 0 and var l ? l : 500;
            var (text, shown, cut) = Head(entries, Math.Min(limit, MaxLines));
            if (cut) text += $"\n\n[Showing {shown} of {entries.Count} entries.]";
            return Task.FromResult(AiToolResult.Ok(text));
        }),
    };

    // ---- find ----

    private static AiTool Find() => new()
    {
        Name = "find",
        Description = $"Search for files by glob pattern. Returns matching file paths relative to the search directory. Respects .gitignore. Output is truncated to 1000 results or {MaxBytes / 1024}KB (whichever is hit first).",
        Snippet = "Find files by glob pattern (respects .gitignore)",
        InputSchema = Schema(("pattern", "string", "Glob pattern to match files, e.g. '*.ts', '**/*.json', or 'src/**/*.spec.ts'", true),
            ("path", "string", "Directory to search in (default: current directory)", false), ("limit", "number", "Maximum number of results (default: 1000)", false)),
        Risk = AiToolRisk.Read,
        Run = call => Guard(async () =>
        {
            var pattern = Require(call.Input, "pattern");
            var dir = Resolve(call, Str(call.Input, "path") is { Length: > 0 } p ? p : ".");
            if (!Directory.Exists(dir)) return AiToolResult.Error($"Directory not found: {dir}");
            var limit = Int(call.Input, "limit") is > 0 and var l ? l : 1000;
            // rg lists files the way fd would (ignore files respected, hidden ones included, .git left out).
            var glob = pattern.Contains('/') || pattern.StartsWith("**", StringComparison.Ordinal) ? pattern : "**/" + pattern;
            var r = await Proc.RunAsync("rg", ["--files", "--hidden", "--color=never", "-g", "!.git", "-g", glob], TimeSpan.FromSeconds(60), cwd: dir, ct: call.Cancel);
            if (r.ExitCode == 127) return AiToolResult.Error("find needs ripgrep (rg), which is not installed.");
            if (r.ExitCode > 1) return AiToolResult.Error("rg failed: " + r.Stderr.Trim());
            var files = SplitLines(r.Stdout).Select(f => f.StartsWith("./", StringComparison.Ordinal) ? f[2..] : f).Order(StringComparer.Ordinal).ToList();
            if (files.Count == 0) return AiToolResult.Ok("No files found matching pattern");
            var (text, shown, cut) = Head(files, Math.Min(limit, MaxLines));
            if (cut) text += $"\n\n[Showing {shown} of {files.Count} results. Narrow the pattern to see the rest.]";
            return AiToolResult.Ok(text);
        }),
    };

    // ---- grep ----

    private static AiTool Grep() => new()
    {
        Name = "grep",
        Description = $"Search file contents for a pattern. Returns matching lines with file paths and line numbers. Respects .gitignore. Output is truncated to 100 matches or {MaxBytes / 1024}KB (whichever is hit first). Long lines are truncated to {MaxLineChars} chars.",
        Snippet = "Search file contents for patterns (respects .gitignore)",
        InputSchema = Schema(("pattern", "string", "Search pattern (regex or literal string)", true),
            ("path", "string", "Directory or file to search (default: current directory)", false),
            ("glob", "string", "Filter files by glob pattern, e.g. '*.ts' or '**/*.spec.ts'", false),
            ("ignoreCase", "boolean", "Case-insensitive search (default: false)", false),
            ("literal", "boolean", "Treat pattern as literal string instead of regex (default: false)", false),
            ("context", "number", "Number of lines to show before and after each match (default: 0)", false),
            ("limit", "number", "Maximum number of matches to return (default: 100)", false)),
        Risk = AiToolRisk.Read,
        Run = call => Guard(async () =>
        {
            var pattern = Require(call.Input, "pattern");
            var target = Resolve(call, Str(call.Input, "path") is { Length: > 0 } p ? p : ".");
            if (!Directory.Exists(target) && !File.Exists(target)) return AiToolResult.Error($"Path not found: {target}");
            var isDir = Directory.Exists(target);
            var args = new List<string> { "--line-number", "--no-heading", "--with-filename", "--color=never", "--hidden", "-g", "!.git" };
            if (Bool(call.Input, "ignoreCase")) args.Add("-i");
            if (Bool(call.Input, "literal")) args.Add("-F");
            if (Int(call.Input, "context") is > 0 and var ctx) args.AddRange(["-C", ctx.ToString()]);
            if (Str(call.Input, "glob") is { Length: > 0 } g) args.AddRange(["-g", g]);
            args.AddRange(["-e", pattern, "--", isDir ? "." : Path.GetFileName(target)]);
            var r = await Proc.RunAsync("rg", args, TimeSpan.FromSeconds(60), cwd: isDir ? target : Path.GetDirectoryName(target), ct: call.Cancel);
            if (r.ExitCode == 1) return AiToolResult.Ok("No matches found");
            if (r.ExitCode == 127) return AiToolResult.Error("grep needs ripgrep (rg), which is not installed.");
            if (r.ExitCode > 1) return AiToolResult.Error("rg failed: " + r.Stderr.Trim());
            var limit = Int(call.Input, "limit") is > 0 and var l ? l : 100;
            var lines = new List<string>();
            var matches = 0;
            var more = false;
            foreach (var raw in SplitLines(r.Stdout))
            {
                var line = raw.StartsWith("./", StringComparison.Ordinal) ? raw[2..] : raw;
                // rg marks matches file:line:text and context lines file-line-text.
                var isMatch = System.Text.RegularExpressions.Regex.IsMatch(line, @"^.+?:\d+:");
                if (isMatch && matches >= limit) { more = true; break; }
                if (isMatch) matches++;
                lines.Add(Clip(line));
            }
            var (text, _, cut) = Head(lines);
            if (more || cut) text += $"\n\n[Showing the first {matches} matches. Narrow the search (path, glob) or raise limit to see more.]";
            return AiToolResult.Ok(text);
        }),
    };
}
