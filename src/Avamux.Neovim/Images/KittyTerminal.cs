using System.IO.Compression;
using System.Text;
using SkiaSharp;

namespace Avamux.Neovim.Images;

/// <summary>What avim tells programs that ask "the terminal" (XTVERSION, sizes, colours).</summary>
public interface ITerminalFacts
{
    /// <summary>The name XTVERSION answers with (setting; "avim" by default).</summary>
    string Name { get; }
    string Version { get; }
    /// <summary>One cell in device pixels.</summary>
    (int W, int H) CellPixels { get; }
    (int Cols, int Rows) GridCells { get; }
    /// <summary>Default colours as 0xRRGGBB.</summary>
    int Foreground { get; }
    int Background { get; }
}

/// <summary>
/// The terminal avim pretends to be for nvim's <c>ui_send</c> output (it attaches with <c>stdout_tty</c>): a small
/// VT parser that follows the cursor position, answers the queries nvim and plugins send (DSR, DA1, XTVERSION, cell
/// and window size, OSC 10/11 colours, XTGETTCAP, DECRQSS), and runs kitty graphics protocol commands (APC G) on the
/// image scene. Everything else is ignored and counted. Bytes may arrive split anywhere; the state carries over.
/// Used on the UI thread (where the model applies redraw events).
/// </summary>
public sealed class KittyTerminal
{
    private enum State { Ground, Esc, Csi, Osc, Dcs, Apc, StringEsc }

    private readonly ImageScene _scene;
    private readonly ITerminalFacts _facts;
    private readonly Action<string> _reply;
    private State _state;
    private State _stringKind;
    private readonly StringBuilder _seq = new();
    private int _row, _col, _savedRow, _savedCol;

    // A kitty command sent in chunks (m=1): its first control data and the payload so far.
    private Dictionary<char, string>? _chunkControl;
    private readonly StringBuilder _chunkPayload = new();

    // kitty image numbers (I=) to the ids given to them, and the next id avim hands out.
    private readonly Dictionary<long, long> _numbers = new();
    private long _nextId = 1L << 31;
    private int _nextPlacement = -1;
    private readonly HashSet<long> _known = [];

    /// <summary>The largest file a file transmission (t=f, t=t) may read.</summary>
    public const long MaxFileBytes = 256L * 1024 * 1024;

    public KittyTerminal(ImageScene scene, ITerminalFacts facts, Action<string> reply)
    {
        _scene = scene;
        _facts = facts;
        _reply = reply;
    }

    /// <summary>Sequences avim does not handle, by kind ("CSI ?25h" style keys), for stats.</summary>
    public Dictionary<string, int> Ignored { get; } = new();
    public long GraphicsCommands { get; private set; }
    public string? LastGraphicsError { get; private set; }

    /// <summary>The parser's cursor (0-based): where a kitty placement without U=1 goes.</summary>
    public (int Row, int Col) Cursor => (_row, _col);

    public void Feed(ReadOnlySpan<byte> data)
    {
        foreach (var b in data) Step(b);
    }

    private void Step(byte b)
    {
        var c = (char)b;
        switch (_state)
        {
            case State.Ground:
                if (b == 0x1B) _state = State.Esc;
                else if (b == '\r') _col = 0;
                else if (b == '\n') _row++;
                else if (b == '\b') _col = Math.Max(0, _col - 1);
                else if (b >= 0x20 && b != 0x7F) _col++; // text: not expected, but keep the cursor honest
                break;
            case State.Esc:
                _seq.Clear();
                _state = State.Ground;
                switch (c)
                {
                    case '[': _state = State.Csi; break;
                    case ']': _state = _stringKind = State.Osc; break;
                    case 'P': _state = _stringKind = State.Dcs; break;
                    case '_': _state = _stringKind = State.Apc; break;
                    case '7': (_savedRow, _savedCol) = (_row, _col); break;
                    case '8': (_row, _col) = (_savedRow, _savedCol); break;
                    case '\\': break; // a stray string terminator
                    default: Count("ESC " + c); break;
                }
                break;
            case State.Csi:
                if (b >= 0x40 && b <= 0x7E) { _state = State.Ground; Csi(_seq.ToString(), c); }
                else if (b == 0x1B) { _state = State.Esc; }
                else _seq.Append(c);
                break;
            case State.Osc or State.Dcs or State.Apc:
                if (b == 0x1B) _state = State.StringEsc;
                else if (b == 0x07 && _state == State.Osc) { _state = State.Ground; EndString(); }
                else _seq.Append(c);
                break;
            case State.StringEsc:
                if (c == '\\') { _state = State.Ground; EndString(); }
                else { _seq.Append('\x1b').Append(c); _state = _stringKind; }
                break;
        }
    }

    private void EndString()
    {
        var s = _seq.ToString();
        _seq.Clear();
        switch (_stringKind)
        {
            case State.Osc: Osc(s); break;
            case State.Dcs: Dcs(s); break;
            case State.Apc:
                if (s.StartsWith('G')) Graphics(s[1..]);
                else Count("APC");
                break;
        }
    }

    private void Count(string kind) => Ignored[kind] = Ignored.GetValueOrDefault(kind) + 1;

    // ---- CSI ----

    private void Csi(string body, char final)
    {
        var prefix = body.Length > 0 && body[0] is '?' or '>' or '<' or '=' ? body[0] : '\0';
        var rest = prefix == '\0' ? body : body[1..];
        var intermediate = rest.Length > 0 && rest[^1] is >= ' ' and <= '/' ? rest[^1] : '\0';
        if (intermediate != '\0') rest = rest[..^1];
        var p = rest.Split(';', ':').Select(x => int.TryParse(x, out var v) ? v : -1).ToArray();
        int P(int i, int def) => i < p.Length && p[i] > 0 ? p[i] : def;

        switch (final, prefix, intermediate)
        {
            case ('H' or 'f', '\0', '\0'):
                // hologram writes CSI row:col H, with a colon.
                _row = P(0, 1) - 1;
                _col = P(1, 1) - 1;
                return;
            case ('A', '\0', '\0'): _row = Math.Max(0, _row - P(0, 1)); return;
            case ('B', '\0', '\0'): _row += P(0, 1); return;
            case ('C', '\0', '\0'): _col += P(0, 1); return;
            case ('D', '\0', '\0'): _col = Math.Max(0, _col - P(0, 1)); return;
            case ('G', '\0', '\0'): _col = P(0, 1) - 1; return;
            case ('d', '\0', '\0'): _row = P(0, 1) - 1; return;
            case ('s', '\0', '\0') when rest.Length == 0: (_savedRow, _savedCol) = (_row, _col); return;
            case ('u', '\0', '\0') when rest.Length == 0: (_row, _col) = (_savedRow, _savedCol); return;
            case ('n', '\0', '\0') when P(0, 0) == 5:
                _reply("\x1b[0n");
                return;
            case ('n', '\0', '\0') when P(0, 0) == 6:
                _reply($"\x1b[{_row + 1};{_col + 1}R");
                return;
            case ('c', '\0', '\0') when P(0, 0) == 0:
                // VT220-ish with ANSI colour; no sixel (4) and no OSC 52 (52).
                _reply("\x1b[?62;22c");
                return;
            case ('q', '>', '\0') when P(0, 0) == 0:
                _reply($"\x1bP>|{_facts.Name}({_facts.Version})\x1b\\");
                return;
            case ('t', '\0', '\0'):
                switch (P(0, 0))
                {
                    case 14:
                        var (gc, gr) = _facts.GridCells;
                        var (cw, ch) = _facts.CellPixels;
                        _reply($"\x1b[4;{gr * ch};{gc * cw}t");
                        return;
                    case 16:
                        var (w, h) = _facts.CellPixels;
                        _reply($"\x1b[6;{h};{w}t");
                        return;
                    case 18:
                        var (cols, rows) = _facts.GridCells;
                        _reply($"\x1b[8;{rows};{cols}t");
                        return;
                }
                break;
            case ('m', '\0', '\0'): return; // colours: nothing to draw
        }
        Count($"CSI {(prefix == '\0' ? "" : prefix.ToString())}{(intermediate == '\0' ? "" : intermediate.ToString())}{final}");
    }

    // ---- OSC, DCS ----

    private void Osc(string s)
    {
        if (s is "11;?" or "10;?")
        {
            var rgb = s[1] == '1' ? _facts.Background : _facts.Foreground;
            static string X(int v) => (v & 0xFF).ToString("x2") + (v & 0xFF).ToString("x2");
            _reply($"\x1b]{s[..2]};rgb:{X(rgb >> 16)}/{X(rgb >> 8)}/{X(rgb)}\x1b\\");
            return;
        }
        var semi = s.IndexOf(';');
        Count("OSC " + (semi < 0 ? s : s[..semi]));
    }

    private void Dcs(string s)
    {
        if (s.StartsWith("+q"))
        {
            // XTGETTCAP: avim has no terminfo to offer (truecolor is announced with COLORTERM instead).
            _reply("\x1bP0+r\x1b\\");
            return;
        }
        if (s == "$qm")
        {
            _reply("\x1bP1$r0m\x1b\\");
            return;
        }
        Count("DCS " + (s.Length > 2 ? s[..2] : s));
    }

    // ---- kitty graphics ----

    private void Graphics(string body)
    {
        GraphicsCommands++;
        var semi = body.IndexOf(';');
        var control = Control(semi < 0 ? body : body[..semi]);
        var payload = semi < 0 ? "" : body[(semi + 1)..];

        if (_chunkControl is not null && control.Keys.Any(k => k is not ('m' or 'q')))
        {
            // A new command, not the next chunk: the upload in progress is dropped (kitty does the same on a delete).
            _chunkControl = null;
            _chunkPayload.Clear();
        }
        if (_chunkControl is not null)
        {
            // A continuation chunk: only m (and q) matter; the first chunk's keys stand.
            _chunkPayload.Append(payload);
            if (control.GetValueOrDefault('m') == "1") return;
            var first = _chunkControl;
            _chunkControl = null;
            if (control.TryGetValue('q', out var q)) first['q'] = q;
            payload = _chunkPayload.ToString();
            _chunkPayload.Clear();
            control = first;
        }
        else if (control.GetValueOrDefault('m') == "1")
        {
            _chunkControl = control;
            _chunkPayload.Clear().Append(payload);
            return;
        }

        var action = control.GetValueOrDefault('a', "t");
        try
        {
            switch (action)
            {
                case "t": Transmit(control, payload, place: false); break;
                case "T": Transmit(control, payload, place: true); break;
                case "q": Query(control, payload); break;
                case "p": Put(control, Id(control)); break;
                case "d": Delete(control); break;
                default: throw new KittyError("EINVAL", $"unsupported action a={action}");
            }
        }
        catch (KittyError e)
        {
            LastGraphicsError = $"{e.Code}: {e.Message}";
            Respond(control, e.Code + ":" + e.Message);
        }
    }

    private sealed class KittyError(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    private static Dictionary<char, string> Control(string s)
    {
        var d = new Dictionary<char, string>();
        foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq == 1) d[part[0]] = part[2..];
        }
        return d;
    }

    private static long Num(Dictionary<char, string> c, char key, long def = 0) =>
        c.TryGetValue(key, out var v) && long.TryParse(v, out var n) ? n : def;

    private static int? Opt(Dictionary<char, string> c, char key) =>
        c.TryGetValue(key, out var v) && int.TryParse(v, out var n) && n > 0 ? n : null;

    /// <summary>The image id a command refers to: i, or the id given to image number I.</summary>
    private long Id(Dictionary<char, string> c)
    {
        if (Num(c, 'i') is var i and > 0) return i;
        if (Num(c, 'I') is var n and > 0 && _numbers.TryGetValue(n, out var id)) return id;
        throw new KittyError("ENOENT", "no such image");
    }

    /// <summary>Answers a command unless quieted (q=1: no OK, q=2: nothing) or it named no image (kitty's rule).</summary>
    private void Respond(Dictionary<char, string> c, string status, long? assignedId = null)
    {
        var q = Num(c, 'q');
        if (q >= 2 || (q == 1 && status == "OK")) return;
        var i = assignedId ?? Num(c, 'i');
        var n = Num(c, 'I');
        if (i <= 0 && n <= 0) return;
        var keys = new List<string>();
        if (i > 0) keys.Add($"i={i}");
        if (n > 0) keys.Add($"I={n}");
        if (Num(c, 'p') is var p and > 0) keys.Add($"p={p}");
        _reply($"\x1b_G{string.Join(',', keys)};{status}\x1b\\");
    }

    private void Transmit(Dictionary<char, string> c, string payload, bool place)
    {
        var image = Load(c, payload);
        var id = Num(c, 'i');
        var number = Num(c, 'I');
        if (id <= 0)
        {
            id = _nextId++;
            if (number > 0) _numbers[number] = id;
        }
        var key = new ImageKey(ImageRoute.Kitty, id);
        _known.Add(id);
        _scene.PutImage(key, image);
        if (place) Put(c, id);
        else Respond(c, "OK", id);
    }

    private void Query(Dictionary<char, string> c, string payload)
    {
        // Checks the data would load, without keeping it.
        if (payload.Length > 0 || c.GetValueOrDefault('t', "d") != "d") Load(c, payload);
        Respond(c, "OK");
    }

    private StoredImage Load(Dictionary<char, string> c, string payload)
    {
        var medium = c.GetValueOrDefault('t', "d");
        byte[] data;
        switch (medium)
        {
            case "d":
                if (payload.Length == 0) throw new KittyError("ENODATA", "missing image data");
                data = Base64(payload);
                break;
            case "f" or "t":
                data = ReadFile(Encoding.UTF8.GetString(Base64(payload)), Num(c, 'O'), Num(c, 'S'), temp: medium == "t");
                break;
            default:
                throw new KittyError("EINVAL", $"transmission medium t={medium} is not supported");
        }
        if (c.GetValueOrDefault('o') == "z")
        {
            try
            {
                using var z = new ZLibStream(new MemoryStream(data), CompressionMode.Decompress);
                using var o = new MemoryStream();
                z.CopyTo(o);
                data = o.ToArray();
            }
            catch (InvalidDataException) { throw new KittyError("EINVAL", "bad zlib data"); }
        }
        var format = Num(c, 'f', 32);
        switch (format)
        {
            case 100:
                return new StoredImage(data);
            case 24 or 32:
            {
                var w = (int)Num(c, 's');
                var h = (int)Num(c, 'v');
                var bpp = (int)format / 8;
                if (w <= 0 || h <= 0) throw new KittyError("EINVAL", "raw pixel data needs s and v");
                if (data.Length < (long)w * h * bpp) throw new KittyError("ENODATA", "too little pixel data for s×v");
                var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul));
                var pixels = new byte[w * h * 4];
                for (int src = 0, dst = 0; dst < pixels.Length; src += bpp, dst += 4)
                {
                    pixels[dst] = data[src];
                    pixels[dst + 1] = data[src + 1];
                    pixels[dst + 2] = data[src + 2];
                    pixels[dst + 3] = bpp == 4 ? data[src + 3] : (byte)255;
                }
                System.Runtime.InteropServices.Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
                bitmap.SetImmutable();
                var stored = new StoredImage([]);
                stored.SetDecoded(SKImage.FromBitmap(bitmap));
                bitmap.Dispose();
                return stored;
            }
            default:
                throw new KittyError("EINVAL", $"format f={format} is not supported");
        }
    }

    private static byte[] Base64(string s)
    {
        try { return Convert.FromBase64String(s.Trim()); }
        catch (FormatException) { throw new KittyError("EINVAL", "bad base64 data"); }
    }

    /// <summary>
    /// Reads a file named by a t=f or t=t transmission: regular files only (no devices, pipes or /proc), at most
    /// <see cref="MaxFileBytes"/>. A t=t file is deleted afterwards only when kitty would: it is in a temp folder and
    /// its name contains "tty-graphics-protocol".
    /// </summary>
    private static byte[] ReadFile(string path, long offset, long size, bool temp)
    {
        try
        {
            var info = new FileInfo(path);
            if (!Path.IsPathFullyQualified(path) || !info.Exists) throw new KittyError("ENOENT", "no such file");
            if (path.StartsWith("/proc/") || path.StartsWith("/sys/") || path.StartsWith("/dev/") || (info.Attributes & FileAttributes.Device) != 0)
                throw new KittyError("EPERM", "not a regular file");
            if (info.LinkTarget is not null && info.ResolveLinkTarget(true) is { } target && (target.FullName.StartsWith("/proc/") || target.FullName.StartsWith("/dev/")))
                throw new KittyError("EPERM", "not a regular file");
            var length = size > 0 ? size : info.Length - offset;
            if (length < 0 || offset < 0 || length > MaxFileBytes) throw new KittyError("EFBIG", "file too large");
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            f.Seek(offset, SeekOrigin.Begin);
            var data = new byte[length];
            f.ReadExactly(data);
            if (temp && path.Contains("tty-graphics-protocol") && IsInTempFolder(path))
                try { File.Delete(path); } catch (IOException) { }
            return data;
        }
        catch (KittyError) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            throw new KittyError("EBADF", e.Message);
        }
    }

    private static bool IsInTempFolder(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? "";
        string[] temps = [Path.GetTempPath().TrimEnd('/'), "/tmp", "/dev/shm", Environment.GetEnvironmentVariable("TMPDIR")?.TrimEnd('/') ?? "/tmp"];
        return temps.Any(t => dir == t || dir.StartsWith(t + "/"));
    }

    private void Put(Dictionary<char, string> c, long id)
    {
        var key = new ImageKey(ImageRoute.Kitty, id);
        if (!_known.Contains(id) && _scene.Get(key) is null) throw new KittyError("ENOENT", "no such image");
        var placement = (int)Num(c, 'p');
        if (placement <= 0) placement = _nextPlacement--; // each placement without p is a new one
        var cols = Opt(c, 'c');
        var rows = Opt(c, 'r');
        if (c.GetValueOrDefault('U') == "1")
        {
            _scene.PlaceVirtual(new VirtualPlacement(key, Math.Max(0, placement), cols ?? 1, rows ?? 1));
        }
        else
        {
            SKRectI? source = null;
            if (c.ContainsKey('w') || c.ContainsKey('h') || c.ContainsKey('x') || c.ContainsKey('y'))
            {
                var x = (int)Num(c, 'x');
                var y = (int)Num(c, 'y');
                source = new SKRectI(x, y, x + (Opt(c, 'w') ?? 100_000), y + (Opt(c, 'h') ?? 100_000));
            }
            _scene.PlaceDirect(new DirectPlacement(key, placement, _row, _col, cols, rows, (int)Num(c, 'z'), source, (int)Num(c, 'X'), (int)Num(c, 'Y')));
            if (c.GetValueOrDefault('C') != "1")
            {
                // The cursor goes to the cell after the image's last column, on its last row.
                _col += cols ?? 1;
                _row += Math.Max(0, (rows ?? 1) - 1);
            }
        }
        Respond(c, "OK", id);
    }

    private void Delete(Dictionary<char, string> c)
    {
        // Any delete aborts an upload in progress.
        _chunkControl = null;
        _chunkPayload.Clear();
        var d = c.GetValueOrDefault('d', "a");
        var free = d.Length == 1 && char.IsUpper(d[0]);
        var x = (int)Num(c, 'x');
        var y = (int)Num(c, 'y');
        var z = (int)Num(c, 'z');
        switch (d.ToLowerInvariant())
        {
            case "a":
                _scene.Clear(ImageRoute.Kitty, free);
                break;
            case "i":
            {
                var id = Num(c, 'i');
                var p = Opt(c, 'p');
                _scene.RemovePlacements(new ImageKey(ImageRoute.Kitty, id), p, free);
                break;
            }
            case "n":
                if (_numbers.TryGetValue(Num(c, 'I'), out var nid))
                    _scene.RemovePlacements(new ImageKey(ImageRoute.Kitty, nid), Opt(c, 'p'), free);
                break;
            case "r":
                for (var id = Math.Max(1, x); id <= y && id - x < 100_000; id++)
                    _scene.RemovePlacements(new ImageKey(ImageRoute.Kitty, id), null, free);
                break;
            case "c": RemoveCovering(_row, _col, null, free); break;
            case "p": RemoveCovering(y - 1, x - 1, null, free); break;
            case "q": RemoveCovering(y - 1, x - 1, z, free); break;
            case "x": _scene.RemoveDirectWhere(p => p.Image.Route == ImageRoute.Kitty && Covers(p).Cols.Contains(x - 1), free); break;
            case "y": _scene.RemoveDirectWhere(p => p.Image.Route == ImageRoute.Kitty && Covers(p).Rows.Contains(y - 1), free); break;
            case "z": _scene.RemoveDirectWhere(p => p.Image.Route == ImageRoute.Kitty && p.Z == z, free); break;
            case "f": break; // animation frames: avim keeps none
            default: throw new KittyError("EINVAL", $"unknown delete d={d}");
        }
    }

    private void RemoveCovering(int row, int col, int? z, bool free) =>
        _scene.RemoveDirectWhere(p => p.Image.Route == ImageRoute.Kitty && (z is null || p.Z == z) && Covers(p).Rows.Contains(row) && Covers(p).Cols.Contains(col), free);

    /// <summary>The cells a direct placement covers (its size in cells, or from the image's pixels).</summary>
    private (Range1 Rows, Range1 Cols) Covers(DirectPlacement p)
    {
        var (cw, ch) = _facts.CellPixels;
        var img = _scene.Get(p.Image);
        var (w, h) = Grid.RowPainter.ExtentPixels(p.Cols, p.Rows, Math.Max(1, img?.Width ?? cw), Math.Max(1, img?.Height ?? ch), Math.Max(1, cw), Math.Max(1, ch));
        var cols = Math.Max(1, (int)Math.Ceiling((w + p.OffsetX) / Math.Max(1, cw)));
        var rows = Math.Max(1, (int)Math.Ceiling((h + p.OffsetY) / Math.Max(1, ch)));
        return (new Range1(p.Row, p.Row + rows), new Range1(p.Col, p.Col + cols));
    }

    private readonly record struct Range1(int Start, int End)
    {
        public bool Contains(int v) => v >= Start && v < End;
    }
}
