namespace Avamux.Neovim.Redraw;

// The UI events avim handles (nvim's `:help ui-linegrid` and `ui-global`), translated from FVim's def.fs. Everything
// else nvim sends is skipped by the parser.

public abstract record RedrawEvent;

/// <summary>One cell run of a grid_line: the text of one cell, its highlight id (resolved: never "same as before") and how many cells repeat it.</summary>
public readonly record struct GridCell(string Text, int Hl, int Repeat);

public sealed record GridResize(int Grid, int Width, int Height) : RedrawEvent;
public sealed record GridClear(int Grid) : RedrawEvent;
public sealed record GridDestroy(int Grid) : RedrawEvent;
public sealed record GridCursorGoto(int Grid, int Row, int Col) : RedrawEvent;
/// <summary>Rows top..bot-1 and columns left..right-1 move up by <see cref="Rows"/> (down when negative).</summary>
public sealed record GridScroll(int Grid, int Top, int Bot, int Left, int Right, int Rows, int Cols) : RedrawEvent;
public sealed record GridLine(int Grid, int Row, int ColStart, GridCell[] Cells, int Count, bool Wrap) : RedrawEvent;

public sealed record HlAttrDefine(int Id, HlAttr Attr) : RedrawEvent;
public sealed record HlGroupSet(string Name, int Id) : RedrawEvent;
/// <summary>The default colours as 0xRRGGBB, or -1 when nvim has none.</summary>
public sealed record DefaultColorsSet(int Fg, int Bg, int Sp) : RedrawEvent;

public sealed record ModeInfoSet(bool CursorStyleEnabled, ModeInfo[] Modes) : RedrawEvent;
public sealed record ModeChange(string Mode, int Index) : RedrawEvent;
public sealed record OptionSet(string Name, object? Value) : RedrawEvent;

public sealed record SetTitle(string Title) : RedrawEvent;
public sealed record Chdir(string Path) : RedrawEvent;

public enum SignalKind { BusyStart, BusyStop, MouseOn, MouseOff, Bell, VisualBell, Flush }
public sealed record Signal(SignalKind Kind) : RedrawEvent
{
    public static readonly Signal BusyStart = new(SignalKind.BusyStart);
    public static readonly Signal BusyStop = new(SignalKind.BusyStop);
    public static readonly Signal MouseOn = new(SignalKind.MouseOn);
    public static readonly Signal MouseOff = new(SignalKind.MouseOff);
    public static readonly Signal Bell = new(SignalKind.Bell);
    public static readonly Signal VisualBell = new(SignalKind.VisualBell);
    public static readonly Signal Flush = new(SignalKind.Flush);
}

[Flags]
public enum HlFlags : ushort
{
    None = 0,
    Reverse = 1,
    Bold = 2,
    Italic = 4,
    Strikethrough = 8,
    Underline = 16,
    Undercurl = 32,
    Underdouble = 64,
    Underdotted = 128,
    Underdashed = 256,
    AnyUnderline = Underline | Undercurl | Underdouble | Underdotted | Underdashed,
}

/// <summary>A highlight's rgb attributes. Colours are 0xRRGGBB, or -1 for the default colour.</summary>
public sealed record HlAttr(int Fg, int Bg, int Sp, HlFlags Flags, int Blend)
{
    public static readonly HlAttr Default = new(-1, -1, -1, HlFlags.None, 0);
    public bool Has(HlFlags f) => (Flags & f) != 0;
}

/// <summary>One entry of mode_info_set: how the cursor looks in a mode.</summary>
public sealed record ModeInfo(string Name, string ShortName, CursorShape Shape, int CellPercentage, int AttrId, int BlinkWait, int BlinkOn, int BlinkOff);

public enum CursorShape { Block, Horizontal, Vertical }

// Images (nvim's proposed ext_images UI events, neovim PR #41287, and raw terminal data for the kitty graphics route).

/// <summary>img_data: the encoded bytes (PNG) of image <see cref="Id"/>, transmitted once; the same id again replaces them.</summary>
public sealed record ImgData(long Id, byte[] Data) : RedrawEvent;

/// <summary>
/// img_set: places image <see cref="Id"/>, replacing its placement. Virtual placements are drawn at U+10EEEE placeholder
/// cells of the grid; direct ones at <see cref="Row"/>, <see cref="Col"/> (0-based cells), over the grid.
/// </summary>
public sealed record ImgSet(long Id, bool Virtual, int Row, int Col, int? Width, int? Height, int ZIndex) : RedrawEvent;

/// <summary>img_del: removes image <see cref="Id"/>, its placement and data.</summary>
public sealed record ImgDel(long Id) : RedrawEvent;

/// <summary>ui_send: bytes nvim or a plugin wrote for "the terminal" (sent only to UIs that attached with stdout_tty).</summary>
public sealed record UiSend(byte[] Data) : RedrawEvent;
