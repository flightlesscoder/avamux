using System.Globalization;

namespace Avamux.Neovim.Text;

/// <summary>Font families in order of preference and a size in device-independent pixels (CSS pixels, as the terminal's font size).</summary>
public sealed record FontSpec(IReadOnlyList<string> Families, double Size)
{
    public static readonly FontSpec Default = new(["monospace"], 13);

    /// <summary>"A, B, monospace" and a size.</summary>
    public static FontSpec FromList(string families, double size) =>
        new(Split(families) is { Count: > 0 } f ? f : ["monospace"], size > 0 ? size : 13);

    private static List<string> Split(string s) =>
        s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
         .Select(f => f.Trim('\'', '"')).Where(f => f.Length > 0).ToList();

    /// <summary>
    /// Reads nvim's 'guifont': "Name:h12", "A,B:h14", "Name\ With\ Spaces:h11:b". The size after h is taken as the
    /// font size, as FVim does. Options other than h are ignored. Null when it names no font.
    /// </summary>
    public static FontSpec? ParseGuiFont(string guifont, double fallbackSize)
    {
        if (string.IsNullOrWhiteSpace(guifont)) return null;
        var families = new List<string>();
        double? size = null;
        // Split on commas that are not escaped.
        foreach (var part in SplitUnescaped(guifont, ','))
        {
            var bits = SplitUnescaped(part, ':');
            var name = bits[0].Replace("\\ ", " ").Replace('_', ' ').Trim().Trim('\'', '"');
            if (name.Length > 0 && name != "*") families.Add(name);
            foreach (var opt in bits.Skip(1))
                if (opt.StartsWith('h') && double.TryParse(opt[1..], NumberStyles.Float, CultureInfo.InvariantCulture, out var h) && h > 0) size = h;
        }
        return families.Count == 0 ? null : new FontSpec(families, size ?? fallbackSize);
    }

    private static List<string> SplitUnescaped(string s, char sep)
    {
        var list = new List<string>();
        var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\') { i++; continue; }
            if (s[i] == sep) { list.Add(s[start..i]); start = i + 1; }
        }
        list.Add(s[start..]);
        return list;
    }

    public bool Equals(FontSpec? other) =>
        other is not null && Size.Equals(other.Size) && Families.SequenceEqual(other.Families, StringComparer.OrdinalIgnoreCase);

    public override int GetHashCode() => HashCode.Combine(Size, string.Join(",", Families).ToLowerInvariant());

    /// <summary>This spec with the families of <paramref name="tail"/> added after its own, for fallback.</summary>
    public FontSpec WithFallbacks(FontSpec tail) => this with { Families = Families.Concat(tail.Families.Where(f => !Families.Contains(f, StringComparer.OrdinalIgnoreCase))).ToList() };
}
