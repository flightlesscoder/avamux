using System.Collections;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avamux.Core.Interactive;

namespace Avamux.Plugins.Data;

/// <summary><c>db</c> in a C# snippet: the page's open connection, through the same queue as its queries.</summary>
internal sealed class SnippetDb(DataSession session, int maxRows) : ISnippetDatabase
{
    public string Name => session.Connection.Name;
    public string Kind => session.Connection.Kind;
    public DbConnection? Connection => session.Ado;
    public object? Native => session.Native;

    public async Task<DataTable> QueryAsync(string text, object? parameters = null, CancellationToken cancel = default) =>
        (await session.RunAsync(text, maxRows, parameters, cancel)).Results.LastOrDefault()?.Table ?? new DataTable();

    public DataTable Query(string text, object? parameters = null) => QueryAsync(text, parameters).GetAwaiter().GetResult();

    public List<T> Query<T>(string sql, object? parameters = null) where T : new() => Tables.ToObjects<T>(Query(sql, parameters));

    public int Execute(string sql, object? parameters = null)
    {
        var outcome = session.RunAsync(sql, 1, parameters).GetAwaiter().GetResult();
        var changed = outcome.Messages.LastOrDefault(m => m.EndsWith("changed", StringComparison.Ordinal));
        return changed is null ? 0 : int.Parse(changed.Split(' ')[0], NumberStyles.AllowThousands, CultureInfo.CurrentCulture);
    }

    public object? Scalar(string sql, object? parameters = null)
    {
        var t = Query(sql, parameters);
        return t.Rows.Count > 0 && t.Columns.Count > 0 && t.Rows[0][0] is not DBNull ? t.Rows[0][0] : null;
    }
}

/// <summary>Tables to and from objects, CSV and JSON.</summary>
internal static class Tables
{
    /// <summary>Rows as objects of <typeparamref name="T"/>: columns to properties or fields of the same name, case and underscores ignored.</summary>
    public static List<T> ToObjects<T>(DataTable table) where T : new()
    {
        static string Key(string s) => s.Replace("_", "").ToLowerInvariant();
        var members = typeof(T).GetMembers(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m is PropertyInfo { CanWrite: true } or FieldInfo { IsInitOnly: false })
            .GroupBy(m => Key(m.Name)).ToDictionary(g => g.Key, g => g.First());
        var map = table.Columns.Cast<DataColumn>().Select(c => (c.Ordinal, Member: members.GetValueOrDefault(Key(c.ColumnName)))).Where(x => x.Member is not null).ToList();
        var list = new List<T>(table.Rows.Count);
        foreach (DataRow row in table.Rows)
        {
            var item = new T();
            object boxed = item!; // structs are set through the box
            foreach (var (ordinal, member) in map)
            {
                var value = row[ordinal] is DBNull ? null : row[ordinal];
                var type = member is PropertyInfo p ? p.PropertyType : ((FieldInfo)member!).FieldType;
                var converted = Convert(value, type);
                if (member is PropertyInfo prop) prop.SetValue(boxed, converted); else ((FieldInfo)member!).SetValue(boxed, converted);
            }
            list.Add((T)boxed);
        }
        return list;
    }

    private static object? Convert(object? value, Type type)
    {
        if (value is null) return type.IsValueType && Nullable.GetUnderlyingType(type) is null ? Activator.CreateInstance(type) : null;
        var target = Nullable.GetUnderlyingType(type) ?? type;
        if (target.IsInstanceOfType(value)) return value;
        if (target.IsEnum) return value is string s ? Enum.Parse(target, s, true) : Enum.ToObject(target, value);
        if (target == typeof(Guid)) return Guid.Parse(value.ToString()!);
        if (target == typeof(DateTimeOffset) && value is DateTime dt) return new DateTimeOffset(dt);
        return System.Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
    }

    /// <summary>A snippet's value as a table when it is one or a list of things; null when it is better shown as text.</summary>
    public static DataTable? FromValue(object? value, int maxRows)
    {
        switch (value)
        {
            case DataTable t: return t;
            case DataView v: return v.ToTable();
            case DataSet { Tables.Count: > 0 } s: return s.Tables[0];
            case null or string: return null;
            case IDictionary d when d.Count > 0:
                var dt = new DataTable();
                dt.Columns.Add("key", typeof(object)); dt.Columns.Add("value", typeof(object));
                foreach (DictionaryEntry e in d) { if (dt.Rows.Count >= maxRows) break; dt.Rows.Add(e.Key, e.Value ?? DBNull.Value); }
                return dt;
            case IEnumerable list:
                var items = list.Cast<object?>().Take(maxRows).ToList();
                if (items.Count == 0) return null;
                var sample = items.FirstOrDefault(i => i is not null);
                if (sample is null || Simple(sample.GetType()))
                {
                    var one = new DataTable();
                    one.Columns.Add("value", typeof(object));
                    foreach (var i in items) one.Rows.Add(i ?? DBNull.Value);
                    return one;
                }
                var props = sample.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0).ToList();
                var table = new DataTable();
                foreach (var p in props) table.Columns.Add(p.Name, typeof(object));
                foreach (var i in items)
                    table.Rows.Add(props.Select(p => { try { return i is null ? DBNull.Value : p.GetValue(i) ?? DBNull.Value; } catch { return DBNull.Value; } }).ToArray());
                return table;
            default: return null;
        }
    }

    private static bool Simple(Type t) => t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal) || t == typeof(DateTime) || t == typeof(DateTimeOffset) || t == typeof(Guid) || t == typeof(TimeSpan);

    /// <summary>A value as the grid and the exports show it.</summary>
    public static string Text(object? value) => value switch
    {
        null or DBNull => "",
        byte[] b => b.Length <= 64 ? "0x" + System.Convert.ToHexString(b) : $"0x{System.Convert.ToHexString(b, 0, 32)}… ({b.Length:N0} bytes)",
        DateTime d => d.TimeOfDay == TimeSpan.Zero && d.Kind != DateTimeKind.Utc ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : d.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        DateTimeOffset d => d.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    public static string Csv(DataTable table, IEnumerable<DataRow>? rows = null, char separator = ',')
    {
        static string Cell(string s, char sep) => s.IndexOfAny([sep, '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        var b = new StringBuilder();
        b.AppendJoin(separator, table.Columns.Cast<DataColumn>().Select(c => Cell(c.ColumnName, separator))).Append('\n');
        foreach (var row in rows ?? table.Rows.Cast<DataRow>())
            b.AppendJoin(separator, row.ItemArray.Select(v => Cell(Text(v), separator))).Append('\n');
        return b.ToString();
    }

    public static JsonArray Json(DataTable table, IEnumerable<DataRow>? rows = null) =>
        new((rows ?? table.Rows.Cast<DataRow>()).Select(r =>
        {
            var o = new JsonObject();
            foreach (DataColumn c in table.Columns) o[c.ColumnName] = JsonValueOf(r[c]);
            return (JsonNode)o;
        }).ToArray());

    private static JsonNode? JsonValueOf(object? v) => v switch
    {
        null or DBNull => null,
        bool b => JsonValue.Create(b),
        long or int or short or byte or sbyte or ushort or uint => JsonValue.Create(System.Convert.ToInt64(v, CultureInfo.InvariantCulture)),
        ulong u => JsonValue.Create(u),
        double d when double.IsFinite(d) => JsonValue.Create(d),
        float f when float.IsFinite(f) => JsonValue.Create(f),
        decimal m => JsonValue.Create(m),
        _ => JsonValue.Create(Text(v)),
    };

    public static string JsonText(DataTable table, IEnumerable<DataRow>? rows = null) =>
        Json(table, rows).ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    /// <summary>Two values for sorting: nulls first, numbers as numbers, text ignoring case.</summary>
    public static int Compare(object? a, object? b)
    {
        var na = a is null or DBNull;
        var nb = b is null or DBNull;
        if (na || nb) return na == nb ? 0 : na ? -1 : 1;
        if (IsNumber(a!) && IsNumber(b!)) return System.Convert.ToDouble(a, CultureInfo.InvariantCulture).CompareTo(System.Convert.ToDouble(b, CultureInfo.InvariantCulture));
        if (a is string sa && b is string sb) return string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
        if (a!.GetType() == b!.GetType() && a is IComparable c) return c.CompareTo(b);
        return string.Compare(Text(a), Text(b), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNumber(object v) => v is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;
}
