namespace Avamux.Core.OpenWith;

/// <summary>
/// A freedesktop mimeapps.list (or a .desktop file: the same key=value groups), edited line by line so everything
/// avamux does not touch (comments, order, other groups) stays as it was.
/// </summary>
public sealed class IniLines
{
    private readonly List<string> _lines;

    public IniLines(string text) => _lines = text.Length == 0 ? [] : text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').ToList();

    public static IniLines Load(string file) => new(File.Exists(file) ? File.ReadAllText(file) : "");

    public override string ToString() => _lines.Count == 0 ? "" : string.Join("\n", _lines) + "\n";

    /// <summary>The lines of a group, as (index, key, value): from after its [header] to the next header.</summary>
    private IEnumerable<(int Index, string Key, string Value)> Entries(string group)
    {
        var inGroup = false;
        for (var i = 0; i < _lines.Count; i++)
        {
            var t = _lines[i].Trim();
            if (t.StartsWith('[') && t.EndsWith(']')) { inGroup = t[1..^1] == group; continue; }
            if (!inGroup || t.Length == 0 || t.StartsWith('#')) continue;
            var eq = t.IndexOf('=');
            if (eq > 0) yield return (i, t[..eq].Trim(), t[(eq + 1)..].Trim());
        }
    }

    public string? Get(string group, string key) => Entries(group).Where(e => e.Key == key).Select(e => e.Value).FirstOrDefault();

    public IEnumerable<(string Key, string Value)> All(string group) => Entries(group).Select(e => (e.Key, e.Value));

    /// <summary>Nothing but group headers and blank lines.</summary>
    public bool IsEmpty => _lines.All(l => l.Trim().Length == 0 || l.Trim().StartsWith('[') && l.Trim().EndsWith(']'));

    public bool HasGroup(string group) => _lines.Any(l => l.Trim() == "[" + group + "]");

    /// <summary>Sets a key (replacing its line where it is, else adding it at the end of the group, which is made if missing).</summary>
    public void Set(string group, string key, string value)
    {
        var found = Entries(group).Where(e => e.Key == key).Select(e => (int?)e.Index).FirstOrDefault();
        if (found is { } at) { _lines[at] = key + "=" + value; return; }
        var header = _lines.FindIndex(l => l.Trim() == "[" + group + "]");
        if (header < 0)
        {
            if (_lines.Count > 0 && _lines[^1].Trim().Length > 0) _lines.Add("");
            _lines.Add("[" + group + "]");
            _lines.Add(key + "=" + value);
            return;
        }
        // After the group's last entry, before blank lines that separate it from the next group.
        var end = header + 1;
        while (end < _lines.Count && !(_lines[end].Trim().StartsWith('[') && _lines[end].Trim().EndsWith(']'))) end++;
        var insert = end;
        while (insert > header + 1 && _lines[insert - 1].Trim().Length == 0) insert--;
        _lines.Insert(insert, key + "=" + value);
    }

    /// <summary>Removes a key's line; true when there was one.</summary>
    public bool Remove(string group, string key)
    {
        var found = Entries(group).Where(e => e.Key == key).Select(e => (int?)e.Index).FirstOrDefault();
        if (found is not { } at) return false;
        _lines.RemoveAt(at);
        return true;
    }

    /// <summary>A list value (a;b;c;) as its items.</summary>
    public static List<string> Items(string? value) => (value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    public static string Join(IEnumerable<string> items) => string.Concat(items.Select(i => i + ";"));
}
