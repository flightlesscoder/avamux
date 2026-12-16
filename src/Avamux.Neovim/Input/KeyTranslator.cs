using Avalonia.Input;

namespace Avamux.Neovim.Input;

/// <summary>
/// Turns key presses into nvim's key notation (FVim's input.fs). Plain text — letters, digits, punctuation, with or
/// without Shift, dead keys and compose — comes through TextInput instead, so <see cref="Translate"/> returns null
/// for it and the key is left alone. Everything with Ctrl, Alt or Meta (Cmd), and the special keys, become
/// &lt;C-x&gt;, &lt;M-x&gt;, &lt;D-x&gt;, &lt;S-Tab&gt;, &lt;C-CR&gt;, &lt;F5&gt;….
/// </summary>
public static class KeyTranslator
{
    /// <summary>The result for one key press.</summary>
    /// <param name="Keys">What to send to nvim, or null to leave the key (text comes by TextInput; modifiers alone are dropped).</param>
    /// <param name="SwallowText">Whether a TextInput for the same press may follow and must be dropped (Alt+key on Linux).</param>
    public readonly record struct Result(string? Keys, bool SwallowText);

    private static readonly HashSet<Key> Rejected =
    [
        Key.None, Key.Clear, Key.Cancel, Key.Pause, Key.CapsLock, Key.NumLock, Key.Scroll, Key.HangulMode, Key.KanaMode,
        Key.JunjaMode, Key.FinalMode, Key.KanjiMode, Key.HanjaMode, Key.Select, Key.Execute, Key.Print, Key.PrintScreen,
        Key.Sleep, Key.BrowserBack, Key.BrowserForward, Key.BrowserRefresh, Key.BrowserStop, Key.BrowserSearch,
        Key.BrowserFavorites, Key.BrowserHome, Key.VolumeUp, Key.VolumeDown, Key.VolumeMute, Key.MediaNextTrack,
        Key.MediaPreviousTrack, Key.MediaStop, Key.MediaPlayPause, Key.LaunchMail, Key.SelectMedia,
        Key.LaunchApplication1, Key.LaunchApplication2, Key.ImeProcessed, Key.ImeAccept, Key.ImeConvert,
        Key.ImeNonConvert, Key.ImeModeChange, Key.DeadCharProcessed, Key.LeftCtrl, Key.RightCtrl, Key.LeftShift,
        Key.RightShift, Key.LeftAlt, Key.RightAlt, Key.LWin, Key.RWin, Key.Apps, Key.System,
        Key.FnLeftArrow, Key.FnRightArrow, Key.FnUpArrow, Key.FnDownArrow,
    ];

    private static readonly Dictionary<Key, string> Special = new()
    {
        [Key.Back] = "BS", [Key.Tab] = "Tab", [Key.LineFeed] = "NL", [Key.Return] = "CR", [Key.Escape] = "Esc",
        [Key.Delete] = "Del", [Key.Up] = "Up", [Key.Down] = "Down", [Key.Left] = "Left", [Key.Right] = "Right",
        [Key.Help] = "Help", [Key.Insert] = "Insert", [Key.Home] = "Home", [Key.End] = "End", [Key.PageUp] = "PageUp",
        [Key.PageDown] = "PageDown",
        [Key.Multiply] = "kMultiply", [Key.Add] = "kPlus", [Key.Subtract] = "kMinus", [Key.Divide] = "kDivide",
        [Key.Decimal] = "kPoint", [Key.Separator] = "kEnter",
    };

    /// <summary>What a punctuation or digit key gives on a US layout, unshifted and shifted, when the platform gives no symbol.</summary>
    private static readonly Dictionary<Key, (char Plain, char Shifted)> UsKeys = new()
    {
        [Key.D0] = ('0', ')'), [Key.D1] = ('1', '!'), [Key.D2] = ('2', '@'), [Key.D3] = ('3', '#'), [Key.D4] = ('4', '$'),
        [Key.D5] = ('5', '%'), [Key.D6] = ('6', '^'), [Key.D7] = ('7', '&'), [Key.D8] = ('8', '*'), [Key.D9] = ('9', '('),
        [Key.OemComma] = (',', '<'), [Key.OemPeriod] = ('.', '>'), [Key.OemQuestion] = ('/', '?'),
        [Key.OemSemicolon] = (';', ':'), [Key.OemQuotes] = ('\'', '"'), [Key.OemOpenBrackets] = ('[', '{'),
        [Key.OemCloseBrackets] = (']', '}'), [Key.OemMinus] = ('-', '_'), [Key.OemPlus] = ('=', '+'),
        [Key.OemTilde] = ('`', '~'), [Key.OemPipe] = ('\\', '|'), [Key.OemBackslash] = ('\\', '|'),
    };

    /// <param name="symbol">KeyEventArgs.KeySymbol: what the key types on the current layout, when the platform says.</param>
    /// <param name="linux">Alt+key also types a character on X11, which must not reach nvim as well.</param>
    /// <param name="macOption">
    /// On macOS, what Option does with a key that types something: <see cref="MacOption.Types"/> (the Mac's way:
    /// Option+a types å, Option+e starts é) or <see cref="MacOption.Meta"/> (Option+a is &lt;M-a&gt;, as Alt is elsewhere).
    /// </param>
    public static Result Translate(Key key, KeyModifiers mods, string? symbol, bool linux = false, MacOption? macOption = null)
    {
        if (Rejected.Contains(key)) return default;
        var ctrl = (mods & KeyModifiers.Control) != 0;
        var alt = (mods & KeyModifiers.Alt) != 0;
        var meta = (mods & KeyModifiers.Meta) != 0;
        var shift = (mods & KeyModifiers.Shift) != 0;
        var chord = ctrl || alt || meta;

        if (Special.TryGetValue(key, out var name) || FunctionKey(key) is { } fk && (name = fk) is not null)
        {
            // Alt+Esc is nvim's <xCSI>, as FVim sends.
            if (key == Key.Escape && alt && !ctrl && !meta && !shift) return new Result("<xCSI>", false);
            // The keypad's operators type text when nothing else is held.
            if (name.StartsWith('k') && key != Key.Separator && !chord && !string.IsNullOrEmpty(symbol)) return default;
            return new Result(Wrap(Prefix(ctrl, alt, meta, shift), name), false);
        }
        if (key is >= Key.NumPad0 and <= Key.NumPad9)
        {
            if (!chord) return default; // typed as text
            return new Result(Wrap(Prefix(ctrl, alt, meta, shift), "k" + (char)('0' + (key - Key.NumPad0))), false);
        }
        if (key == Key.Space)
        {
            if (!chord) return default; // " " (and Shift+Space) by text, as FVim does
            return new Result(Wrap(Prefix(ctrl, alt, meta, shift), "Space"), false);
        }

        var printable = symbol is { Length: > 0 } && !char.IsControl(symbol[0]);
        if (!chord) return default; // text, by TextInput (or nothing, for keys that type nothing)

        // macOS: Option (Alt) with a key that types is text, unless Option is set to be Meta. Option with the arrows,
        // Return or a function key was handled above, as <M-…>.
        var mac = macOption ?? (OperatingSystem.IsMacOS() ? MacOption.Types : (MacOption?)null);
        if (mac is not null && alt && !ctrl && !meta && mac == MacOption.Types) return default;

        // AltGr is reported as Ctrl+Alt on Windows: when that types a character other than the key's own, it is text.
        if (ctrl && alt && !meta && printable && OperatingSystem.IsWindows() && !SameLetter(symbol!, key)) return default;

        string? baseKey = null;
        var keepShift = shift;
        if (key is >= Key.A and <= Key.Z)
        {
            var letter = (char)('a' + (key - Key.A));
            baseKey = shift ? char.ToUpperInvariant(letter).ToString() : letter.ToString();
        }
        else if (printable && symbol!.Length <= 2 && !char.IsLetter(symbol[0]) || UsKeys.ContainsKey(key))
        {
            // Digits and punctuation: the shifted character itself, without S- (<C-!> rather than <C-S-1>).
            if (printable && !char.IsLetter(symbol![0]) && !(ctrl && symbol.Length == 1 && symbol[0] < ' ')) baseKey = symbol;
            else if (UsKeys.TryGetValue(key, out var us)) baseKey = (shift ? us.Shifted : us.Plain).ToString();
            keepShift = false;
        }
        else if (printable)
        {
            baseKey = symbol!;
        }
        if (baseKey is null) return default;
        // The character the platform types for Alt (Option) + key comes as TextInput after this: drop it.
        var swallow = (linux || mac == MacOption.Meta) && alt && !ctrl;
        return new Result(Wrap(Prefix(ctrl, alt, meta, keepShift), Escape(baseKey)), swallow);
    }

    /// <summary>What Option does on macOS.</summary>
    public enum MacOption { Types, Meta }

    private static bool SameLetter(string symbol, Key key) =>
        key is >= Key.A and <= Key.Z && symbol.Length == 1 && char.ToLowerInvariant(symbol[0]) == (char)('a' + (key - Key.A));

    private static string? FunctionKey(Key key) => key is >= Key.F1 and <= Key.F24 ? "F" + (key - Key.F1 + 1) : null;

    private static string Prefix(bool ctrl, bool alt, bool meta, bool shift) =>
        (ctrl ? "C-" : "") + (alt ? "M-" : "") + (meta ? "D-" : "") + (shift ? "S-" : "");

    private static string Wrap(string prefix, string name) => "<" + prefix + name + ">";

    /// <summary>Characters that cannot stand inside &lt;…&gt; as themselves.</summary>
    public static string Escape(string s) => s switch
    {
        "<" => "lt",
        "\\" => "Bslash",
        "|" => "Bar",
        _ => s,
    };

    /// <summary>Text typed as text: only "&lt;" needs escaping for nvim_input.</summary>
    public static string Text(string text) => text.Contains('<') ? text.Replace("<", "<lt>") : text;
}
