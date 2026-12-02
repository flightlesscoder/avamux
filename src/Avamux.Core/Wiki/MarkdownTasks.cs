using System.Text.RegularExpressions;

namespace Avamux.Core.Wiki;

/// <summary>Task list items ("- [ ] buy milk"): finding the box on a line and ticking or unticking it.</summary>
public static partial class MarkdownTasks
{
    // A list marker (inside quotes too), then the box.
    [GeneratedRegex(@"^(\s*(?:>\s*)*(?:[-+*]|\d{1,9}[.)])\s+)\[([ xX])\]")]
    private static partial Regex Box();

    /// <summary>
    /// Where the box's mark is on <paramref name="line"/> (the space or x between the brackets), and whether it is
    /// ticked. Null when the line is not a task list item.
    /// </summary>
    public static (int Column, bool Checked)? Find(string line)
    {
        var m = Box().Match(line);
        return m.Success ? (m.Groups[2].Index, m.Groups[2].Value != " ") : null;
    }

    /// <summary>The line with its box set to <paramref name="check"/> (toggled when null); null when it has no box.</summary>
    public static string? Set(string line, bool? check = null)
    {
        if (Find(line) is not { } box) return null;
        var on = check ?? !box.Checked;
        return line[..box.Column] + (on ? "x" : " ") + line[(box.Column + 1)..];
    }
}
