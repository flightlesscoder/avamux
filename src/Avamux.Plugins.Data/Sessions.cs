using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using StackExchange.Redis;

namespace Avamux.Plugins.Data;

/// <summary>A table of results, and whether rows were left out because there were more than asked for.</summary>
internal sealed record ResultSet(DataTable Table, bool Truncated);

/// <summary>What running something gave: tables, and lines about it (rows changed, notices).</summary>
internal sealed record QueryOutcome(List<ResultSet> Results, List<string> Messages, TimeSpan Elapsed);

/// <summary>A table, view, collection, column or key in the schema tree.</summary>
internal sealed record SchemaNode(string Name, string Kind, string Detail = "", string? Schema = null, List<SchemaNode>? Children = null)
{
    public string Qualified => Schema is { Length: > 0 } s ? $"{s}.{Name}" : Name;
}

/// <summary>One open connection: what the page and the snippets run queries through (one at a time).</summary>
internal abstract class DataSession : IAsyncDisposable
{
    protected readonly SemaphoreSlim Gate = new(1, 1);

    public required DataConnection Connection { get; init; }
    public string Kind => Connection.Kind;

    public static async Task<DataSession> OpenAsync(DataConnection c, CancellationToken cancel = default)
    {
        var cs = await Keyring.ConnectionStringAsync(c);
        DataSession session = c.Kind switch
        {
            Kinds.Mongo => new MongoSession { Connection = c },
            Kinds.Redis => new RedisSession { Connection = c },
            _ => new SqlSession { Connection = c },
        };
        await session.ConnectAsync(cs, cancel);
        return session;
    }

    protected abstract Task ConnectAsync(string connectionString, CancellationToken cancel);

    /// <summary>Runs text (a SQL batch, a MongoDB command, Redis commands one per line), with at most <paramref name="maxRows"/> rows a table.</summary>
    public async Task<QueryOutcome> RunAsync(string text, int maxRows, object? parameters = null, CancellationToken cancel = default)
    {
        await Gate.WaitAsync(cancel);
        var watch = Stopwatch.StartNew();
        try
        {
            var (results, messages) = await RunCoreAsync(text, Math.Max(1, maxRows), parameters, cancel);
            return new QueryOutcome(results, messages, watch.Elapsed);
        }
        finally { Gate.Release(); }
    }

    protected abstract Task<(List<ResultSet>, List<string>)> RunCoreAsync(string text, int maxRows, object? parameters, CancellationToken cancel);

    public abstract Task<List<SchemaNode>> SchemaAsync(CancellationToken cancel = default);

    /// <summary>What to run to see a table's (collection's, key's) first rows.</summary>
    public abstract string Peek(SchemaNode node);

    /// <summary>The ADO.NET connection, for snippets; null for MongoDB and Redis.</summary>
    public virtual DbConnection? Ado => null;
    /// <summary>The driver's own object, for snippets.</summary>
    public virtual object? Native => null;

    public abstract ValueTask DisposeAsync();

    // ---- shared ----

    /// <summary>A new table with unique column names (a second "id" becomes "id_2").</summary>
    protected static DataTable NewTable(IEnumerable<string> names)
    {
        var t = new DataTable();
        foreach (var n in names)
        {
            var name = n.Length == 0 ? "column" : n;
            var unique = name;
            for (var i = 2; t.Columns.Contains(unique); i++) unique = $"{name}_{i}";
            t.Columns.Add(unique, typeof(object));
        }
        return t;
    }

    /// <summary>A parameter object as name → value: a dictionary as it is, else its public properties.</summary>
    public static IEnumerable<KeyValuePair<string, object?>> Parameters(object? parameters)
    {
        switch (parameters)
        {
            case null: yield break;
            case IDictionary<string, object?> d: foreach (var kv in d) yield return kv; break;
            case IDictionary d: foreach (DictionaryEntry e in d) yield return new(e.Key.ToString()!, e.Value); break;
            default:
                foreach (var p in parameters.GetType().GetProperties().Where(p => p.CanRead && p.GetIndexParameters().Length == 0))
                    yield return new(p.Name, p.GetValue(parameters));
                break;
        }
    }
}

/// <summary>SQLite, PostgreSQL, SQL Server, MySQL and MariaDB, through ADO.NET.</summary>
internal sealed class SqlSession : DataSession
{
    private DbConnection? _db;

    public override DbConnection? Ado => _db;

    public static DbProviderFactory Factory(string kind) => kind switch
    {
        Kinds.Sqlite => Microsoft.Data.Sqlite.SqliteFactory.Instance,
        Kinds.Postgres => Npgsql.NpgsqlFactory.Instance,
        Kinds.SqlServer => Microsoft.Data.SqlClient.SqlClientFactory.Instance,
        Kinds.MySql => MySqlConnector.MySqlConnectorFactory.Instance,
        _ => throw new ArgumentException($"{kind} is not a SQL database."),
    };

    protected override async Task ConnectAsync(string connectionString, CancellationToken cancel)
    {
        var db = Factory(Kind).CreateConnection() ?? throw new InvalidOperationException("The driver made no connection.");
        db.ConnectionString = connectionString;
        await db.OpenAsync(cancel);
        _db = db;
    }

    private DbCommand Command(string sql, object? parameters)
    {
        var cmd = _db!.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in Parameters(parameters))
        {
            var p = cmd.CreateParameter();
            p.ParameterName = (name.StartsWith('@') || name.StartsWith(':') || name.StartsWith('$') ? "" : "@") + name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
        return cmd;
    }

    protected override async Task<(List<ResultSet>, List<string>)> RunCoreAsync(string text, int maxRows, object? parameters, CancellationToken cancel)
    {
        var results = new List<ResultSet>();
        var messages = new List<string>();
        await using var cmd = Command(text, parameters);
        await using (cancel.Register(() => { try { cmd.Cancel(); } catch { } }))
        await using (var reader = await cmd.ExecuteReaderAsync(cancel))
        {
            do
            {
                if (reader.FieldCount == 0) continue;
                var table = NewTable(Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
                var truncated = false;
                var values = new object[reader.FieldCount];
                while (await reader.ReadAsync(cancel))
                {
                    if (table.Rows.Count >= maxRows) { truncated = true; break; }
                    for (var i = 0; i < values.Length; i++)
                    {
                        try { values[i] = reader.GetValue(i); }
                        catch (Exception ex) { values[i] = $"<{ex.GetType().Name}: {ex.Message}>"; }
                    }
                    table.Rows.Add(values);
                }
                results.Add(new ResultSet(table, truncated));
                messages.Add(truncated ? $"{table.Rows.Count:N0} rows (more left out)" : table.Rows.Count == 1 ? "1 row" : $"{table.Rows.Count:N0} rows");
            }
            while (await reader.NextResultAsync(cancel));
            if (reader.RecordsAffected >= 0) messages.Add(reader.RecordsAffected == 1 ? "1 row changed" : $"{reader.RecordsAffected:N0} rows changed");
        }
        return (results, messages);
    }

    private async Task<DataTable> Table(string sql, CancellationToken cancel) => (await RunCoreAsync(sql, 100_000, null, cancel)).Item1.FirstOrDefault()?.Table ?? new DataTable();

    public override async Task<List<SchemaNode>> SchemaAsync(CancellationToken cancel = default)
    {
        await Gate.WaitAsync(cancel);
        try
        {
            var columns = new Dictionary<string, List<SchemaNode>>();
            List<(string Schema, string Name, string Kind)> tables;
            if (Kind == Kinds.Sqlite)
            {
                var t = await Table("SELECT name, type FROM sqlite_master WHERE type IN ('table','view') AND name NOT LIKE 'sqlite_%' ORDER BY name", cancel);
                tables = t.Rows.Cast<DataRow>().Select(r => ("", r[0].ToString()!, r[1].ToString()!)).ToList();
                foreach (var (_, name, _) in tables)
                {
                    var c = await Table($"PRAGMA table_info({Quote(name)})", cancel);
                    columns[name] = c.Rows.Cast<DataRow>().Select(r => new SchemaNode(r["name"].ToString()!, "column", r["type"].ToString()! + (Convert.ToInt64(r["pk"]) > 0 ? " · key" : ""))).ToList();
                }
            }
            else
            {
                var where = Kind switch
                {
                    Kinds.MySql => "table_schema = DATABASE()",
                    Kinds.Postgres => "table_schema NOT IN ('pg_catalog', 'information_schema')",
                    _ => "table_schema NOT IN ('sys', 'INFORMATION_SCHEMA')",
                };
                var t = await Table($"SELECT table_schema, table_name, table_type FROM information_schema.tables WHERE {where} ORDER BY table_schema, table_name", cancel);
                tables = t.Rows.Cast<DataRow>().Select(r => (r[0].ToString()!, r[1].ToString()!, r[2].ToString()!.Contains("VIEW", StringComparison.OrdinalIgnoreCase) ? "view" : "table")).ToList();
                var c = await Table($"SELECT table_schema, table_name, column_name, data_type FROM information_schema.columns WHERE {where} ORDER BY table_schema, table_name, ordinal_position", cancel);
                foreach (DataRow r in c.Rows)
                {
                    var key = $"{r[0]}.{r[1]}";
                    if (!columns.TryGetValue(key, out var list)) columns[key] = list = [];
                    list.Add(new SchemaNode(r[2].ToString()!, "column", r[3].ToString()!));
                }
            }
            return tables.Select(t => new SchemaNode(t.Name, t.Kind is "table" or "view" ? t.Kind : "table", "", t.Schema.Length > 0 ? t.Schema : null,
                columns.GetValueOrDefault(t.Schema.Length > 0 ? $"{t.Schema}.{t.Name}" : t.Name) ?? [])).ToList();
        }
        finally { Gate.Release(); }
    }

    public string Quote(string name) => Kind switch
    {
        Kinds.SqlServer => "[" + name.Replace("]", "]]") + "]",
        Kinds.MySql => "`" + name.Replace("`", "``") + "`",
        _ => "\"" + name.Replace("\"", "\"\"") + "\"",
    };

    public override string Peek(SchemaNode node)
    {
        var name = node.Schema is { Length: > 0 } s && !(Kind == Kinds.Postgres && s == "public") && Kind != Kinds.MySql ? $"{Quote(s)}.{Quote(node.Name)}" : Quote(node.Name);
        return Kind == Kinds.SqlServer ? $"SELECT TOP 100 * FROM {name};" : $"SELECT * FROM {name} LIMIT 100;";
    }

    public override async ValueTask DisposeAsync()
    {
        if (_db is not null) await _db.DisposeAsync();
        _db = null;
    }
}

/// <summary>
/// MongoDB: a command document ({"find": "users", "filter": {…}}), or the shell's db.users.find({…}),
/// db.users.aggregate([…]), db.users.countDocuments({…}).
/// </summary>
internal sealed partial class MongoSession : DataSession
{
    private IMongoDatabase? _db;
    private MongoClient? _client;

    public override object? Native => _db;

    protected override async Task ConnectAsync(string connectionString, CancellationToken cancel)
    {
        var url = new MongoUrl(connectionString);
        _client = new MongoClient(url);
        _db = _client.GetDatabase(url.DatabaseName ?? "test");
        await _db.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1), cancellationToken: cancel);
    }

    [GeneratedRegex(@"^\s*db\.(?:getCollection\(\s*[""']([^""']+)[""']\s*\)|([\w.$-]+))\.(find|findOne|aggregate|countDocuments)\(([\s\S]*)\)\s*;?\s*$")]
    private static partial Regex Shell();

    protected override async Task<(List<ResultSet>, List<string>)> RunCoreAsync(string text, int maxRows, object? parameters, CancellationToken cancel)
    {
        var db = _db!;
        List<BsonDocument> docs;
        var messages = new List<string>();
        if (Shell().Match(text) is { Success: true } m)
        {
            var collection = db.GetCollection<BsonDocument>(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
            var arg = m.Groups[4].Value.Trim();
            switch (m.Groups[3].Value)
            {
                case "aggregate":
                    var stages = arg.Length == 0 ? [] : MongoDB.Bson.Serialization.BsonSerializer.Deserialize<BsonArray>(arg).Select(s => s.AsBsonDocument).ToList();
                    docs = await (await collection.AggregateAsync<BsonDocument>(stages, cancellationToken: cancel)).ToListAsync(cancel);
                    break;
                case "countDocuments":
                    var n = await collection.CountDocumentsAsync(arg.Length == 0 ? new BsonDocument() : BsonDocument.Parse(arg), cancellationToken: cancel);
                    docs = [new BsonDocument("count", n)];
                    break;
                default:
                    var filter = arg.Length == 0 ? new BsonDocument() : BsonDocument.Parse(arg);
                    var limit = m.Groups[3].Value == "findOne" ? 1 : maxRows + 1;
                    docs = await collection.Find(filter).Limit(limit).ToListAsync(cancel);
                    break;
            }
        }
        else
        {
            var command = BsonDocument.Parse(text);
            var reply = await db.RunCommandAsync<BsonDocument>(command, cancellationToken: cancel);
            docs = reply.TryGetValue("cursor", out var cursor) && cursor.AsBsonDocument.TryGetValue("firstBatch", out var batch)
                ? batch.AsBsonArray.Select(d => d.AsBsonDocument).ToList()
                : [reply];
        }
        var truncated = docs.Count > maxRows;
        var table = Table(docs.Take(maxRows).ToList());
        messages.Add(truncated ? $"{table.Rows.Count:N0} documents (more left out)" : $"{table.Rows.Count:N0} documents");
        return ([new ResultSet(table, truncated)], messages);
    }

    /// <summary>Documents as a table: a column for each top-level field (in order of first appearance); nested values as JSON.</summary>
    public static DataTable Table(List<BsonDocument> docs)
    {
        var names = new List<string>();
        foreach (var d in docs) foreach (var e in d) if (!names.Contains(e.Name)) names.Add(e.Name);
        var table = NewTable(names);
        foreach (var d in docs) table.Rows.Add(names.Select(n => d.TryGetValue(n, out var v) ? Value(v) : DBNull.Value).ToArray());
        return table;
    }

    public static object Value(BsonValue v) => v.BsonType switch
    {
        BsonType.Null or BsonType.Undefined => DBNull.Value,
        BsonType.String => v.AsString,
        BsonType.Int32 => v.AsInt32,
        BsonType.Int64 => v.AsInt64,
        BsonType.Double => v.AsDouble,
        BsonType.Decimal128 => (decimal)v.AsDecimal128,
        BsonType.Boolean => v.AsBoolean,
        BsonType.DateTime => v.ToUniversalTime(),
        BsonType.ObjectId => v.AsObjectId.ToString(),
        _ => v.ToJson(new MongoDB.Bson.IO.JsonWriterSettings { OutputMode = MongoDB.Bson.IO.JsonOutputMode.RelaxedExtendedJson }),
    };

    public override async Task<List<SchemaNode>> SchemaAsync(CancellationToken cancel = default)
    {
        var db = _db!;
        var names = await (await db.ListCollectionNamesAsync(cancellationToken: cancel)).ToListAsync(cancel);
        var nodes = new List<SchemaNode>();
        foreach (var name in names.Order(StringComparer.Ordinal))
        {
            // The fields of one document stand in for columns: collections have no fixed ones.
            var sample = await db.GetCollection<BsonDocument>(name).Find(new BsonDocument()).Limit(1).FirstOrDefaultAsync(cancel);
            nodes.Add(new SchemaNode(name, "collection", "", null, sample?.Select(e => new SchemaNode(e.Name, "column", e.Value.BsonType.ToString())).ToList() ?? []));
        }
        return nodes;
    }

    public override string Peek(SchemaNode node) =>
        Regex.IsMatch(node.Name, @"^[A-Za-z_][\w$]*$") ? $"db.{node.Name}.find({{}})" : $"db.getCollection(\"{node.Name}\").find({{}})";

    public override ValueTask DisposeAsync()
    {
        _client?.Dispose();
        _client = null;
        return ValueTask.CompletedTask;
    }
}

/// <summary>Redis: commands one per line (GET key, HGETALL h, KEYS user:*), each giving a table; SHOW key shows a key's value whatever its type.</summary>
internal sealed class RedisSession : DataSession
{
    private ConnectionMultiplexer? _redis;
    private IDatabase? _db;

    public override object? Native => _db;

    protected override async Task ConnectAsync(string connectionString, CancellationToken cancel)
    {
        _redis = await ConnectionMultiplexer.ConnectAsync(connectionString);
        _db = _redis.GetDatabase();
        await _db.PingAsync();
    }

    /// <summary>A command line as words, with "quoted" and 'quoted' parts kept whole.</summary>
    public static List<string> Words(string line)
    {
        var words = new List<string>();
        var b = new StringBuilder();
        char? quote = null;
        var any = false;
        foreach (var c in line)
        {
            if (quote is { } q) { if (c == q) quote = null; else b.Append(c); continue; }
            if (c is '"' or '\'') { quote = c; any = true; continue; }
            if (char.IsWhiteSpace(c)) { if (b.Length > 0 || any) words.Add(b.ToString()); b.Clear(); any = false; continue; }
            b.Append(c);
        }
        if (b.Length > 0 || any) words.Add(b.ToString());
        return words;
    }

    protected override async Task<(List<ResultSet>, List<string>)> RunCoreAsync(string text, int maxRows, object? parameters, CancellationToken cancel)
    {
        var results = new List<ResultSet>();
        var messages = new List<string>();
        foreach (var line in text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')))
        {
            cancel.ThrowIfCancellationRequested();
            var words = Words(line);
            // SHOW key: the value however it is kept (TYPE, then GET, HGETALL, LRANGE, SMEMBERS, ZRANGE or XRANGE).
            if (words.Count == 2 && words[0].Equals("SHOW", StringComparison.OrdinalIgnoreCase))
                words = (await _db!.ExecuteAsync("TYPE", words[1])).ToString() switch
                {
                    "string" => ["GET", words[1]], "hash" => ["HGETALL", words[1]], "list" => ["LRANGE", words[1], "0", "-1"],
                    "set" => ["SMEMBERS", words[1]], "zset" => ["ZRANGE", words[1], "0", "-1", "WITHSCORES"], "stream" => ["XRANGE", words[1], "-", "+"],
                    var other => ["TYPE", words[1]],
                };
            var reply = await _db!.ExecuteAsync(words[0], words.Skip(1).Cast<object>().ToArray());
            var table = Table(reply, maxRows, out var truncated);
            table.TableName = line.Length > 40 ? line[..40] + "…" : line;
            results.Add(new ResultSet(table, truncated));
            messages.Add($"{line}: {(reply.Resp2Type == ResultType.Array ? $"{table.Rows.Count} items" : "ok")}");
        }
        return (results, messages);
    }

    /// <summary>A reply as a table: a list as rows (field and value pairs for HGETALL-style replies), anything else as one row.</summary>
    public static DataTable Table(RedisResult reply, int maxRows, out bool truncated)
    {
        truncated = false;
        if (reply.Resp2Type != ResultType.Array)
        {
            var single = NewTable(["value"]);
            single.Rows.Add(reply.IsNull ? DBNull.Value : reply.ToString());
            return single;
        }
        var items = (RedisResult[])reply!;
        var table = NewTable(["#", "value"]);
        for (var i = 0; i < items.Length; i++)
        {
            if (table.Rows.Count >= maxRows) { truncated = true; break; }
            table.Rows.Add(i + 1, items[i].IsNull ? DBNull.Value : items[i].Resp2Type == ResultType.Array ? JsonSerializer.Serialize(((RedisResult[])items[i]!).Select(x => x.ToString())) : items[i].ToString());
        }
        return table;
    }

    public override async Task<List<SchemaNode>> SchemaAsync(CancellationToken cancel = default)
    {
        var server = _redis!.GetServers().FirstOrDefault() ?? throw new InvalidOperationException("No Redis server.");
        var keys = new List<SchemaNode>();
        await foreach (var key in server.KeysAsync(_db!.Database, pageSize: 250))
        {
            keys.Add(new SchemaNode(key.ToString(), "key"));
            if (keys.Count >= 1000 || cancel.IsCancellationRequested) break;
        }
        return keys.OrderBy(k => k.Name, StringComparer.Ordinal).ToList();
    }

    public override string Peek(SchemaNode node) => $"SHOW \"{node.Name}\"";

    public override async ValueTask DisposeAsync()
    {
        if (_redis is not null) await _redis.DisposeAsync();
        _redis = null;
    }
}
