using System.Text;

namespace Avamux.Plugins.Shared;

/// <summary>
/// A freedesktop .desktop file (an app launcher, an autostart entry), kept line by line so that writing it back
/// changes only the keys that were set: comments, other groups and translations stay as they were.
/// </summary>
internal sealed class DesktopEntry
{
    public const string MainGroup = "Desktop Entry";
    private readonly List<string> _lines;

    public DesktopEntry(string text = "")
    {
        _lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        if (_lines.Count > 0 && _lines[^1].Length == 0) _lines.RemoveAt(_lines.Count - 1);
    }

    public static DesktopEntry Load(string path) => new(File.ReadAllText(path));

    /// <summary>A new launcher: [Desktop Entry] with Type=Application and the name.</summary>
    public static DesktopEntry NewApplication(string name)
    {
        var e = new DesktopEntry($"[{MainGroup}]");
        e.Set("Type", "Application");
        e.Set("Name", name);
        return e;
    }

    public string Text => string.Join('\n', _lines) + "\n";

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, Text);
        File.Move(tmp, path, true);
    }

    /// <summary>The line range of a group's keys: from after its header up to the next header.</summary>
    private (int Start, int End)? Group(string group)
    {
        for (var i = 0; i < _lines.Count; i++)
        {
            if (_lines[i].Trim() != $"[{group}]") continue;
            var end = i + 1;
            while (end < _lines.Count && !_lines[end].TrimStart().StartsWith('[')) end++;
            return (i + 1, end);
        }
        return null;
    }

    private static bool IsKey(string line, string key, out string value)
    {
        value = "";
        var t = line.TrimStart();
        if (t.StartsWith('#')) return false;
        var eq = t.IndexOf('=');
        if (eq <= 0 || t[..eq].TrimEnd() != key) return false;
        value = t[(eq + 1)..].TrimStart();
        return true;
    }

    /// <summary>A key's value, unescaped (\s \n \t \r \\), or null when it is not there.</summary>
    public string? Get(string key, string group = MainGroup)
    {
        if (Group(group) is not { } g) return null;
        for (var i = g.Start; i < g.End; i++)
            if (IsKey(_lines[i], key, out var v)) return Unescape(v);
        return null;
    }

    /// <summary>A key read as true or false; <paramref name="otherwise"/> when it is missing or not a boolean.</summary>
    public bool GetBool(string key, bool otherwise, string group = MainGroup) =>
        Get(key, group)?.Trim().ToLowerInvariant() switch { "true" => true, "false" => false, _ => otherwise };

    /// <summary>A list value (Categories=A;B;), without empty parts.</summary>
    public List<string> GetList(string key, string group = MainGroup) =>
        (Get(key, group) ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// <summary>Sets a key (escaping the value), replacing it where it is, else adding it at the end of the group (made if missing). Null removes it.</summary>
    public void Set(string key, string? value, string group = MainGroup)
    {
        var g = Group(group);
        if (g is null)
        {
            if (value is null) return;
            if (_lines.Count > 0 && _lines[^1].Trim().Length > 0) _lines.Add("");
            _lines.Add($"[{group}]");
            g = (_lines.Count, _lines.Count);
        }
        var (start, end) = g.Value;
        for (var i = start; i < end; i++)
        {
            if (!IsKey(_lines[i], key, out _)) continue;
            if (value is null) _lines.RemoveAt(i);
            else _lines[i] = $"{key}={Escape(value)}";
            return;
        }
        if (value is null) return;
        // After the group's last key, before the blank lines that part it from the next group.
        var at = end;
        while (at > start && _lines[at - 1].Trim().Length == 0) at--;
        _lines.Insert(at, $"{key}={Escape(value)}");
    }

    /// <summary>Sets a key and removes its translations (Name[de]=…), so the new value shows in every language.</summary>
    public void SetUntranslated(string key, string? value, string group = MainGroup)
    {
        if (Group(group) is { } g)
            for (var i = g.End - 1; i >= g.Start; i--)
                if (_lines[i].TrimStart().StartsWith(key + "[", StringComparison.Ordinal)) _lines.RemoveAt(i);
        Set(key, value, group);
    }

    public void SetBool(string key, bool value, string group = MainGroup) => Set(key, value ? "true" : "false", group);

    /// <summary>The group names in the file ([Desktop Action new-window] …).</summary>
    public List<string> Groups() => _lines.Select(l => l.Trim()).Where(l => l.StartsWith('[') && l.EndsWith(']')).Select(l => l[1..^1]).ToList();

    public static string Escape(string value)
    {
        var b = new StringBuilder();
        foreach (var c in value)
            b.Append(c switch { '\\' => "\\\\", '\n' => "\\n", '\t' => "\\t", '\r' => "\\r", _ => c.ToString() });
        if (b.Length > 0 && b[0] == ' ') { b.Remove(0, 1); b.Insert(0, "\\s"); }
        return b.ToString();
    }

    public static string Unescape(string value)
    {
        var b = new StringBuilder();
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '\\' || i + 1 >= value.Length) { b.Append(value[i]); continue; }
            var n = value[++i];
            b.Append(n switch { 's' => " ", 'n' => "\n", 't' => "\t", 'r' => "\r", '\\' => "\\", ';' => "\\;", _ => "\\" + n });
        }
        return b.ToString();
    }

    // ---- Exec= ----

    private static readonly char[] Reserved = [' ', '\t', '\n', '"', '\'', '\\', '>', '<', '~', '|', '&', ';', '$', '*', '?', '#', '(', ')', '`'];

    /// <summary>
    /// An Exec= value (already unescaped by <see cref="Get"/>) running these arguments: each quoted when it needs to be,
    /// with %% for a literal percent sign. Set it with <see cref="Set"/>, which escapes the backslashes again.
    /// </summary>
    public static string ExecOf(IEnumerable<string> argv) => string.Join(' ', argv.Select(a =>
    {
        var arg = a.Replace("%", "%%");
        if (arg.Length > 0 && arg.IndexOfAny(Reserved) < 0) return arg;
        var b = new StringBuilder("\"");
        foreach (var c in arg) { if (c is '"' or '`' or '$' or '\\') b.Append('\\'); b.Append(c); }
        return b.Append('"').ToString();
    }));

    /// <summary>An Exec= value that runs a shell command line: <c>sh -c "…"</c>, so it may use pipes, variables and ~.</summary>
    public static string ExecOfShell(string commandLine) => ExecOf(["sh", "-c", commandLine]);

    /// <summary>
    /// The arguments of an Exec= value (unescaped by <see cref="Get"/>): quoted parts joined, %% as %, and the field codes
    /// (%f %F %u %U %i %c %k) left out.
    /// </summary>
    public static List<string> ArgsOf(string exec)
    {
        var args = new List<string>();
        var cur = new StringBuilder();
        var any = false;
        for (var i = 0; i < exec.Length; i++)
        {
            var c = exec[i];
            if (c == '"')
            {
                any = true;
                for (i++; i < exec.Length && exec[i] != '"'; i++)
                {
                    if (exec[i] == '\\' && i + 1 < exec.Length) i++;
                    else if (exec[i] == '%' && i + 1 < exec.Length) { if (exec[++i] == '%') cur.Append('%'); continue; }
                    cur.Append(exec[i]);
                }
                continue;
            }
            if (c is ' ' or '\t')
            {
                if (cur.Length > 0 || any) args.Add(cur.ToString());
                cur.Clear(); any = false;
                continue;
            }
            if (c == '%' && i + 1 < exec.Length)
            {
                var code = exec[++i];
                if (code == '%') cur.Append('%');
                continue; // a field code: the launcher fills it in, nothing to show
            }
            cur.Append(c);
        }
        if (cur.Length > 0 || any) args.Add(cur.ToString());
        return args;
    }

    /// <summary>How an Exec= value reads to a person: the command line it runs (sh -c "x" shows as x).</summary>
    public static string Display(string exec)
    {
        // Flatpak fences the field codes with @@u … @@ (or @@ … @@): with the codes gone, the fences say nothing.
        var args = ArgsOf(exec).Where(a => a is not ("@@" or "@@u")).ToList();
        if (args.Count == 3 && args[0] is "sh" or "/bin/sh" or "bash" or "/bin/bash" && args[1] == "-c") return args[2];
        return string.Join(' ', args.Select(a => a.Length == 0 || a.IndexOfAny([' ', '"', '\'']) >= 0 ? $"\"{a.Replace("\"", "\\\"")}\"" : a));
    }

    /// <summary>Whether an entry is meant for the desktop that is running (OnlyShowIn / NotShowIn against $XDG_CURRENT_DESKTOP).</summary>
    public bool ShownOn(IReadOnlyCollection<string> desktops)
    {
        var only = GetList("OnlyShowIn");
        var not = GetList("NotShowIn");
        if (desktops.Count == 0) return true;
        if (only.Count > 0 && !only.Any(o => desktops.Contains(o, StringComparer.OrdinalIgnoreCase))) return false;
        return !not.Any(n => desktops.Contains(n, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The running desktop's names, from $XDG_CURRENT_DESKTOP (KDE, GNOME, ubuntu:GNOME …).</summary>
    public static List<string> CurrentDesktops() =>
        (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
