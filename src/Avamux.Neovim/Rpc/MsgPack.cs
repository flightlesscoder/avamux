using System.Buffers;
using System.Text;
using MessagePack;

namespace Avamux.Neovim.Rpc;

/// <summary>A Buffer, Window or Tabpage handle as nvim sends it (a msgpack extension: type 0, 1 or 2 around an integer).</summary>
public readonly record struct NvimHandle(sbyte Type, long Id)
{
    public override string ToString() => (Type switch { 0 => "Buffer", 1 => "Window", 2 => "Tabpage", _ => "Ext" + Type }) + "(" + Id + ")";
}

/// <summary>
/// Plain values read from and written as msgpack, for everything but the redraw hot path: integers as long, strings,
/// bools, doubles, null, byte[] for binary, object?[] for arrays, Dictionary&lt;string, object?&gt; for maps (nvim's
/// map keys are strings) and <see cref="NvimHandle"/> for nvim's handles.
/// </summary>
public static class MsgPack
{
    public static object? Read(ref MessagePackReader r)
    {
        switch (r.NextMessagePackType)
        {
            case MessagePackType.Nil: r.ReadNil(); return null;
            case MessagePackType.Boolean: return r.ReadBoolean();
            case MessagePackType.Integer:
                return r.NextCode == MessagePackCode.UInt64 ? (object)unchecked((long)r.ReadUInt64()) : r.ReadInt64();
            case MessagePackType.Float: return r.ReadDouble();
            case MessagePackType.String: return r.ReadString();
            case MessagePackType.Binary:
            {
                var seq = r.ReadBytes();
                return seq is { } s ? s.ToArray() : null;
            }
            case MessagePackType.Array:
            {
                var n = r.ReadArrayHeader();
                var a = new object?[n];
                for (var i = 0; i < n; i++) a[i] = Read(ref r);
                return a;
            }
            case MessagePackType.Map:
            {
                var n = r.ReadMapHeader();
                var m = new Dictionary<string, object?>(n);
                for (var i = 0; i < n; i++)
                {
                    var k = Read(ref r);
                    m[k?.ToString() ?? ""] = Read(ref r);
                }
                return m;
            }
            case MessagePackType.Extension:
            {
                var h = r.ReadExtensionFormatHeader();
                var data = r.ReadRaw(h.Length);
                var inner = new MessagePackReader(data);
                long id = 0;
                if (inner.NextMessagePackType == MessagePackType.Integer) id = inner.ReadInt64();
                return new NvimHandle(h.TypeCode, id);
            }
            default:
                r.Skip();
                return null;
        }
    }

    public static void Write(ref MessagePackWriter w, object? v)
    {
        switch (v)
        {
            case null: w.WriteNil(); break;
            case bool b: w.Write(b); break;
            case int i: w.Write(i); break;
            case long l: w.Write(l); break;
            case uint u: w.Write(u); break;
            case short s: w.Write(s); break;
            case byte by: w.Write(by); break;
            case double d: w.Write(d); break;
            case float f: w.Write(f); break;
            case string s: w.Write(s); break;
            case byte[] bytes: w.Write(bytes); break;
            case NvimHandle h:
            {
                var buf = new ArrayBufferWriter<byte>(10);
                var inner = new MessagePackWriter(buf);
                inner.Write(h.Id);
                inner.Flush();
                w.WriteExtensionFormat(new ExtensionResult(h.Type, new ReadOnlySequence<byte>(buf.WrittenMemory)));
                break;
            }
            case IDictionary<string, object?> m:
                w.WriteMapHeader(m.Count);
                foreach (var (k, x) in m) { w.Write(k); Write(ref w, x); }
                break;
            case System.Collections.IDictionary m:
                w.WriteMapHeader(m.Count);
                foreach (System.Collections.DictionaryEntry e in m) { w.Write(e.Key.ToString()); Write(ref w, e.Value); }
                break;
            case string[] sa:
                w.WriteArrayHeader(sa.Length);
                foreach (var x in sa) w.Write(x);
                break;
            case System.Collections.IList list:
                w.WriteArrayHeader(list.Count);
                foreach (var x in list) Write(ref w, x);
                break;
            default:
                throw new ArgumentException($"Cannot write a {v.GetType().Name} as msgpack.");
        }
    }

    /// <summary>A value as readable text, for logs and errors (nvim's errors are [type, "message"]).</summary>
    public static string Describe(object? v) => v switch
    {
        null => "nil",
        string s => s,
        object?[] a when a.Length == 2 && a[1] is string msg => msg,
        object?[] a => "[" + string.Join(", ", a.Select(Describe)) + "]",
        Dictionary<string, object?> m => "{" + string.Join(", ", m.Select(p => p.Key + "=" + Describe(p.Value))) + "}",
        byte[] b => Encoding.UTF8.GetString(b),
        _ => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "",
    };

    public static long ToLong(object? v, long fallback = 0) => v switch
    {
        long l => l,
        int i => i,
        double d => (long)d,
        bool b => b ? 1 : 0,
        NvimHandle h => h.Id,
        string s when long.TryParse(s, out var p) => p,
        _ => fallback,
    };
}
