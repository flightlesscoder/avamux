using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using Avamux.Neovim.Rpc;
using MessagePack;

namespace Avamux.Neovim.Redraw;

/// <summary>
/// Reads the parameters of a "redraw" notification straight from msgpack into <see cref="RedrawEvent"/>s (FVim's
/// def.fs, without the boxed object tree in between). A notification holds a list of [name, args, args…] items.
/// </summary>
public static class Parser
{
    private static readonly string[] Ascii = Enumerable.Range(0, 128).Select(i => ((char)i).ToString()).ToArray();
    private static readonly ConcurrentDictionary<string, bool> Unknown = new();

    /// <summary>Names of events met that avim does not handle, each logged once.</summary>
    public static event Action<string>? UnknownEvent;

    /// <summary>Parses the params array of a redraw notification into <paramref name="into"/>.</summary>
    public static void ParseRedraw(ref MessagePackReader r, List<RedrawEvent> into)
    {
        var batches = r.ReadArrayHeader();
        for (var b = 0; b < batches; b++)
        {
            var n = r.ReadArrayHeader();
            if (n == 0) continue;
            var name = r.ReadString() ?? "";
            for (var i = 1; i < n; i++)
            {
                if (!ParseOne(ref r, name, into)) { r.Skip(); }
            }
        }
    }

    /// <summary>Reads one argument tuple of event <paramref name="name"/>; false (nothing read) when the event is not handled.</summary>
    private static bool ParseOne(ref MessagePackReader r, string name, List<RedrawEvent> into)
    {
        switch (name)
        {
            case "grid_line": into.Add(ReadGridLine(ref r)); return true;
            case "grid_resize":
            {
                var n = r.ReadArrayHeader();
                var e = new GridResize(r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
                SkipRest(ref r, n, 3);
                into.Add(e);
                return true;
            }
            case "grid_clear": into.Add(new GridClear(ReadSingleInt(ref r))); return true;
            case "grid_destroy": into.Add(new GridDestroy(ReadSingleInt(ref r))); return true;
            case "grid_cursor_goto":
            {
                var n = r.ReadArrayHeader();
                var e = new GridCursorGoto(r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
                SkipRest(ref r, n, 3);
                into.Add(e);
                return true;
            }
            case "grid_scroll":
            {
                var n = r.ReadArrayHeader();
                var e = new GridScroll(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
                SkipRest(ref r, n, 7);
                into.Add(e);
                return true;
            }
            case "hl_attr_define":
            {
                var n = r.ReadArrayHeader();
                var id = r.ReadInt32();
                var attr = ReadHlAttr(ref r);
                SkipRest(ref r, n, 2);
                into.Add(new HlAttrDefine(id, attr));
                return true;
            }
            case "hl_group_set":
            {
                var n = r.ReadArrayHeader();
                var e = new HlGroupSet(r.ReadString() ?? "", r.ReadInt32());
                SkipRest(ref r, n, 2);
                into.Add(e);
                return true;
            }
            case "default_colors_set":
            {
                var n = r.ReadArrayHeader();
                var e = new DefaultColorsSet(r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
                SkipRest(ref r, n, 3);
                into.Add(e);
                return true;
            }
            case "mode_info_set":
            {
                var n = r.ReadArrayHeader();
                var enabled = r.ReadBoolean();
                var count = r.ReadArrayHeader();
                var modes = new ModeInfo[count];
                for (var i = 0; i < count; i++) modes[i] = ReadModeInfo(ref r);
                SkipRest(ref r, n, 2);
                into.Add(new ModeInfoSet(enabled, modes));
                return true;
            }
            case "mode_change":
            {
                var n = r.ReadArrayHeader();
                var e = new ModeChange(r.ReadString() ?? "", r.ReadInt32());
                SkipRest(ref r, n, 2);
                into.Add(e);
                return true;
            }
            case "option_set":
            {
                var n = r.ReadArrayHeader();
                var e = new OptionSet(r.ReadString() ?? "", MsgPack.Read(ref r));
                SkipRest(ref r, n, 2);
                into.Add(e);
                return true;
            }
            case "set_title": into.Add(new SetTitle(ReadSingleString(ref r))); return true;
            case "chdir": into.Add(new Chdir(ReadSingleString(ref r))); return true;
            case "busy_start": r.Skip(); into.Add(Signal.BusyStart); return true;
            case "busy_stop": r.Skip(); into.Add(Signal.BusyStop); return true;
            case "mouse_on": r.Skip(); into.Add(Signal.MouseOn); return true;
            case "mouse_off": r.Skip(); into.Add(Signal.MouseOff); return true;
            case "bell": r.Skip(); into.Add(Signal.Bell); return true;
            case "visual_bell": r.Skip(); into.Add(Signal.VisualBell); return true;
            case "flush": r.Skip(); into.Add(Signal.Flush); return true;
            case "img_data":
            {
                var n = r.ReadArrayHeader();
                var id = r.ReadInt64();
                var data = n > 1 ? ReadBytes(ref r) : [];
                SkipRest(ref r, n, 2);
                into.Add(new ImgData(id, data));
                return true;
            }
            case "img_set":
            {
                var n = r.ReadArrayHeader();
                var id = r.ReadInt64();
                var o = n > 1 ? MsgPack.Read(ref r) as Dictionary<string, object?> : null;
                SkipRest(ref r, n, 2);
                into.Add(ReadImgSet(id, o ?? []));
                return true;
            }
            case "img_del": into.Add(new ImgDel(ReadSingleLong(ref r))); return true;
            case "ui_send":
            {
                var n = r.ReadArrayHeader();
                var data = n > 0 ? ReadBytes(ref r) : [];
                SkipRest(ref r, n, 1);
                into.Add(new UiSend(data));
                return true;
            }
            // Sent by nvim but with nothing to do for a single-grid GUI.
            case "set_icon" or "update_menu" or "suspend" or "win_viewport" or "win_viewport_margins" or "msg_set_pos" or "screenshot" or "chdir_" or "restart":
                return false;
            default:
                if (Unknown.TryAdd(name, true)) UnknownEvent?.Invoke(name);
                return false;
        }
    }

    private static GridLine ReadGridLine(ref MessagePackReader r)
    {
        var n = r.ReadArrayHeader();
        var grid = r.ReadInt32();
        var row = r.ReadInt32();
        var col = r.ReadInt32();
        var count = r.ReadArrayHeader();
        var cells = new GridCell[count];
        var hl = 0;
        for (var i = 0; i < count; i++)
        {
            var m = r.ReadArrayHeader();
            var text = ReadCellText(ref r);
            var repeat = 1;
            if (m > 1) hl = r.ReadInt32();
            if (m > 2) repeat = r.ReadInt32();
            for (var k = 3; k < m; k++) r.Skip();
            cells[i] = new GridCell(text, hl, repeat);
        }
        // nvim 0.9.2 and later send the wrap flag (FVim's last fix); older ones do not.
        var wrap = false;
        if (n > 4) wrap = r.ReadBoolean();
        SkipRest(ref r, n, 5);
        return new GridLine(grid, row, col, cells, count, wrap);
    }

    private static string ReadCellText(ref MessagePackReader r)
    {
        if (r.TryReadStringSpan(out var span))
        {
            if (span.Length == 0) return "";
            if (span.Length == 1 && span[0] < 128) return Ascii[span[0]];
            return Encoding.UTF8.GetString(span);
        }
        return r.ReadString() ?? "";
    }

    private static HlAttr ReadHlAttr(ref MessagePackReader r)
    {
        int fg = -1, bg = -1, sp = -1, blend = 0;
        var flags = HlFlags.None;
        var n = r.ReadMapHeader();
        for (var i = 0; i < n; i++)
        {
            var key = r.ReadString();
            switch (key)
            {
                case "foreground": fg = r.ReadInt32(); break;
                case "background": bg = r.ReadInt32(); break;
                case "special": sp = r.ReadInt32(); break;
                case "blend": blend = r.ReadInt32(); break;
                case "reverse": if (ReadFlag(ref r)) flags |= HlFlags.Reverse; break;
                case "bold": if (ReadFlag(ref r)) flags |= HlFlags.Bold; break;
                case "italic": if (ReadFlag(ref r)) flags |= HlFlags.Italic; break;
                case "strikethrough": if (ReadFlag(ref r)) flags |= HlFlags.Strikethrough; break;
                case "underline": if (ReadFlag(ref r)) flags |= HlFlags.Underline; break;
                case "undercurl": if (ReadFlag(ref r)) flags |= HlFlags.Undercurl; break;
                case "underdouble": if (ReadFlag(ref r)) flags |= HlFlags.Underdouble; break;
                case "underdotted": if (ReadFlag(ref r)) flags |= HlFlags.Underdotted; break;
                case "underdashed": if (ReadFlag(ref r)) flags |= HlFlags.Underdashed; break;
                default: r.Skip(); break;
            }
        }
        return flags == HlFlags.None && fg == -1 && bg == -1 && sp == -1 && blend == 0 ? HlAttr.Default : new HlAttr(fg, bg, sp, flags, blend);
    }

    private static bool ReadFlag(ref MessagePackReader r) =>
        r.NextMessagePackType == MessagePackType.Boolean ? r.ReadBoolean() : MsgPack.ToLong(MsgPack.Read(ref r)) != 0;

    private static ModeInfo ReadModeInfo(ref MessagePackReader r)
    {
        string name = "", shortName = "";
        var shape = CursorShape.Block;
        int pct = 100, attr = 0, wait = 0, on = 0, off = 0;
        var n = r.ReadMapHeader();
        for (var i = 0; i < n; i++)
        {
            switch (r.ReadString())
            {
                case "name": name = r.ReadString() ?? ""; break;
                case "short_name": shortName = r.ReadString() ?? ""; break;
                case "cursor_shape":
                    shape = r.ReadString() switch { "horizontal" => CursorShape.Horizontal, "vertical" => CursorShape.Vertical, _ => CursorShape.Block };
                    break;
                case "cell_percentage": pct = r.ReadInt32(); break;
                case "attr_id": attr = r.ReadInt32(); break;
                case "blinkwait": wait = r.ReadInt32(); break;
                case "blinkon": on = r.ReadInt32(); break;
                case "blinkoff": off = r.ReadInt32(); break;
                default: r.Skip(); break;
            }
        }
        return new ModeInfo(name, shortName, shape, pct == 0 ? 100 : pct, attr, wait, on, off);
    }

    /// <summary>
    /// A string or binary value as its raw bytes. nvim sends image data and terminal output as msgpack strings that
    /// need not be UTF-8, so they must not go through a .NET string.
    /// </summary>
    internal static byte[] ReadBytes(ref MessagePackReader r)
    {
        switch (r.NextMessagePackType)
        {
            case MessagePackType.String:
                return r.ReadStringSequence() is { } s ? s.ToArray() : [];
            case MessagePackType.Binary:
                return r.ReadBytes() is { } b ? b.ToArray() : [];
            default:
                r.Skip();
                return [];
        }
    }

    private static ImgSet ReadImgSet(long id, Dictionary<string, object?> o)
    {
        int? Int(string k) => o.TryGetValue(k, out var v) && v is long or int or double ? (int)MsgPack.ToLong(v) : null;
        var isVirtual = o.TryGetValue("virtual", out var virt) && virt is true;
        return new ImgSet(id, isVirtual, Int("row") ?? 0, Int("col") ?? 0, Int("width"), Int("height"), Int("zindex") ?? 0);
    }

    private static long ReadSingleLong(ref MessagePackReader r)
    {
        var n = r.ReadArrayHeader();
        var v = r.ReadInt64();
        SkipRest(ref r, n, 1);
        return v;
    }

    private static int ReadSingleInt(ref MessagePackReader r)
    {
        var n = r.ReadArrayHeader();
        var v = r.ReadInt32();
        SkipRest(ref r, n, 1);
        return v;
    }

    private static string ReadSingleString(ref MessagePackReader r)
    {
        var n = r.ReadArrayHeader();
        var v = n > 0 ? r.ReadString() ?? "" : "";
        SkipRest(ref r, n, 1);
        return v;
    }

    private static void SkipRest(ref MessagePackReader r, int have, int used)
    {
        for (var i = used; i < have; i++) r.Skip();
    }
}
