using Avamux.Neovim.Images;
using Avamux.Neovim.Redraw;

namespace Avamux.Neovim.Grid;

/// <summary>What changed in a batch of redraw events, so the view only redoes what it must.</summary>
[Flags]
public enum ModelChanges
{
    None = 0,
    Cells = 1,
    Cursor = 2,
    Mode = 4,
    Colors = 8,
    Font = 16,
    Title = 32,
    Busy = 64,
    Mouse = 128,
    Size = 256,
    Bell = 512,
    Folder = 1024,
    /// <summary>Images or their placements changed (applied at a flush), or an image finished decoding.</summary>
    Images = 2048,
}

/// <summary>
/// nvim's UI state as its redraw events leave it (FVim's model.fs, per session instead of module globals): the grid,
/// the highlights, the modes and cursor, the title, busy and mouse state, and the UI options nvim set.
/// </summary>
public sealed class NeovimModel
{
    private HlAttr[] _hl = [HlAttr.Default];
    private readonly Dictionary<string, int> _groups = new();

    public GridModel Grid { get; } = new();
    /// <summary>The images nvim placed (ext_images events; the kitty route feeds the same scene).</summary>
    public ImageScene Images { get; } = new();
    /// <summary>Bytes nvim wrote for "the terminal" (ui_send), handed on as they arrive; set by the session.</summary>
    public Action<byte[]>? TerminalOutput { get; set; }
    public int CursorRow { get; private set; }
    public int CursorCol { get; private set; }
    public int DefaultFg { get; private set; } = 0xFFFFFF;
    public int DefaultBg { get; private set; } = 0x000000;
    public int DefaultSp { get; private set; } = 0xFF0000;
    public ModeInfo[] Modes { get; private set; } = [];
    public bool CursorStyleEnabled { get; private set; } = true;
    public string Mode { get; private set; } = "normal";
    public int ModeIndex { get; private set; }
    public string Title { get; private set; } = "";
    public string Folder { get; private set; } = "";
    public bool Busy { get; private set; }
    public bool MouseEnabled { get; private set; }
    public string GuiFont { get; private set; } = "";
    /// <summary>nvim's default 'guifont' (0.11+ has one): a 'guifont' equal to it was not set by the config, and is not used.</summary>
    public string GuiFontDefault { get; set; } = "";
    /// <summary>The 'guifont' the config set, or empty.</summary>
    public string GuiFontSet => GuiFont == GuiFontDefault ? "" : GuiFont;
    public int LineSpace { get; private set; }
    public string AmbiWidth { get; private set; } = "single";
    public bool Emoji { get; private set; } = true;
    /// <summary>Flushes applied so far, for tests and stats.</summary>
    public long Flushes { get; private set; }

    public HlAttr Highlight(int id) => id >= 0 && id < _hl.Length ? _hl[id] : HlAttr.Default;
    public int HighlightGroup(string name) => _groups.TryGetValue(name, out var id) ? id : -1;
    public ModeInfo? CurrentMode => ModeIndex >= 0 && ModeIndex < Modes.Length ? Modes[ModeIndex] : null;

    /// <summary>The colours a highlight is drawn with, with defaults and reverse resolved.</summary>
    public (int Fg, int Bg, int Sp) Colors(int id)
    {
        var a = Highlight(id);
        var fg = a.Fg >= 0 ? a.Fg : DefaultFg;
        var bg = a.Bg >= 0 ? a.Bg : DefaultBg;
        var sp = a.Sp >= 0 ? a.Sp : DefaultSp;
        return a.Has(HlFlags.Reverse) ? (bg, fg, sp) : (fg, bg, sp);
    }

    public ModelChanges Apply(IReadOnlyList<RedrawEvent> events)
    {
        var changes = ModelChanges.None;
        foreach (var e in events) changes |= Apply(e);
        return changes;
    }

    public ModelChanges Apply(RedrawEvent e)
    {
        switch (e)
        {
            case GridLine l when l.Grid == 1:
                Grid.SetLine(l);
                return ModelChanges.Cells;
            case GridScroll s when s.Grid == 1:
                Grid.Scroll(s.Top, s.Bot, s.Left, s.Right, s.Rows);
                return ModelChanges.Cells;
            case GridCursorGoto g when g.Grid == 1:
                if (g.Row == CursorRow && g.Col == CursorCol) return ModelChanges.None;
                Grid.MarkDirty(CursorRow);
                CursorRow = g.Row;
                CursorCol = g.Col;
                return ModelChanges.Cursor;
            case GridResize r when r.Grid == 1:
                Grid.Resize(r.Width, r.Height);
                CursorRow = Math.Min(CursorRow, Grid.Height - 1);
                CursorCol = Math.Min(CursorCol, Grid.Width - 1);
                return ModelChanges.Size | ModelChanges.Cells;
            case GridClear c when c.Grid == 1:
                Grid.Clear();
                return ModelChanges.Cells;
            case HlAttrDefine h:
                if (h.Id >= _hl.Length)
                {
                    var old = _hl.Length;
                    Array.Resize(ref _hl, Math.Max(h.Id + 1, old * 2));
                    Array.Fill(_hl, HlAttr.Default, old, _hl.Length - old);
                }
                _hl[h.Id] = h.Attr;
                return ModelChanges.None; // cells using it get a grid_line
            case HlGroupSet g:
                _groups[g.Name] = g.Id;
                return ModelChanges.None;
            case DefaultColorsSet d:
                if (d.Fg >= 0) DefaultFg = d.Fg;
                if (d.Bg >= 0) DefaultBg = d.Bg;
                if (d.Sp >= 0) DefaultSp = d.Sp;
                Grid.MarkAllDirty();
                return ModelChanges.Colors | ModelChanges.Cells;
            case ModeInfoSet m:
                Modes = m.Modes;
                CursorStyleEnabled = m.CursorStyleEnabled;
                return ModelChanges.Mode;
            case ModeChange m:
                Mode = m.Mode;
                ModeIndex = m.Index;
                return ModelChanges.Mode;
            case OptionSet o:
                return ApplyOption(o.Name, o.Value);
            case SetTitle t:
                Title = t.Title;
                return ModelChanges.Title;
            case Chdir c:
                Folder = c.Path;
                return ModelChanges.Folder;
            case Signal s:
                switch (s.Kind)
                {
                    case SignalKind.BusyStart: Busy = true; return ModelChanges.Busy;
                    case SignalKind.BusyStop: Busy = false; return ModelChanges.Busy;
                    case SignalKind.MouseOn: MouseEnabled = true; return ModelChanges.Mouse;
                    case SignalKind.MouseOff: MouseEnabled = false; return ModelChanges.Mouse;
                    case SignalKind.Bell or SignalKind.VisualBell: return ModelChanges.Bell;
                    case SignalKind.Flush:
                        Flushes++;
                        if (!Images.Commit()) return ModelChanges.None;
                        MarkPlaceholderRows();
                        return ModelChanges.Images;
                }
                return ModelChanges.None;
            case ImgData d:
                Images.PutImage(new ImageKey(ImageRoute.Ext, d.Id), new StoredImage(d.Data));
                return ModelChanges.None;
            case ImgSet p:
            {
                var key = new ImageKey(ImageRoute.Ext, p.Id);
                if (p.Virtual) Images.PlaceVirtual(new VirtualPlacement(key, 0, Math.Max(1, p.Width ?? 1), Math.Max(1, p.Height ?? 1)));
                else Images.PlaceDirect(new DirectPlacement(key, 0, p.Row, p.Col, p.Width, p.Height, p.ZIndex));
                return ModelChanges.None;
            }
            case ImgDel d:
                Images.RemoveImage(new ImageKey(ImageRoute.Ext, d.Id));
                return ModelChanges.None;
            case UiSend u:
                TerminalOutput?.Invoke(u.Data);
                return ModelChanges.None;
            default:
                return ModelChanges.None;
        }
    }

    /// <summary>Marks the rows holding placeholder cells for repainting (their images changed).</summary>
    public void MarkPlaceholderRows()
    {
        for (var r = 0; r < Grid.Height; r++)
        {
            for (var c = 0; c < Grid.Width; c++)
            {
                if (!Placeholders.Is(Grid.Text(r, c))) continue;
                Grid.MarkDirty(r);
                break;
            }
        }
    }

    private ModelChanges ApplyOption(string name, object? value)
    {
        switch (name)
        {
            case "guifont":
                GuiFont = value as string ?? "";
                return ModelChanges.Font;
            case "linespace":
                LineSpace = (int)Rpc.MsgPack.ToLong(value);
                return ModelChanges.Font;
            case "ambiwidth":
                AmbiWidth = value as string ?? "single";
                return ModelChanges.Cells;
            case "emoji":
                Emoji = value is true;
                return ModelChanges.Cells;
            default:
                return ModelChanges.None;
        }
    }

    /// <summary>The screen as text with the cursor and mode, for `avim screen` and tests.</summary>
    public string Dump() => $"{Grid.ToText()}\n-- cursor {CursorRow},{CursorCol} mode {Mode} size {Grid.Width}x{Grid.Height}";
}
