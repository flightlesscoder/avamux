extern alias data;
using System.Data;
using System.Text.Json.Nodes;
using Avamux.Core.Interactive;
using data::Avamux.Plugins.Data;
using data::Avamux.Plugins.Shared;
using MongoDB.Bson;

namespace Avamux.Tests;

/// <summary>The Data plugin: connections, SQLite end to end, results as text, C# snippets.</summary>
[Collection("fake processes")]
public sealed class DataPluginTests : IDisposable
{
    private readonly Sandbox _box = new();

    public void Dispose() { Proc.Fake = null; _box.Dispose(); }

    private DataConnection Sqlite() => new() { Id = "local", Name = "Local", Kind = Kinds.Sqlite, ConnectionString = Path.Combine(_box.Root, "app.db") };

    [Fact]
    public void Connections_are_kept_in_a_private_file_with_unique_names_and_ids()
    {
        var store = new ConnectionStore(Path.Combine(_box.Root, "data-connections.json"));
        var a = store.Put(new DataConnection { Name = "Prod replica", Kind = Kinds.Postgres, ConnectionString = "Host=db;Username=me;Password=secret" });
        Assert.Equal("prod-replica", a.Id);
        var b = store.Put(new DataConnection { Name = "Prod Replica 2", Kind = Kinds.Mongo, ConnectionString = "mongodb://me:secret@db/app" });
        Assert.Equal("prod-replica-2", b.Id);
        Assert.Throws<ArgumentException>(() => store.Put(new DataConnection { Name = "prod replica", Kind = Kinds.Redis, ConnectionString = "x" }));
        Assert.Equal(2, store.List().Count);
        Assert.Equal("Host=db;Username=me;Password=••••", store.Get("Prod replica").Redacted);
        Assert.Equal("mongodb://me:••••@db/app", store.Get("prod-replica-2").Redacted);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(store.File));
        store.Remove(a.Id);
        Assert.Throws<KeyNotFoundException>(() => store.Get("prod-replica"));
    }

    [Fact]
    public async Task Passwords_from_the_keyring_go_into_the_connection_string()
    {
        Assert.Equal("host=db;username=me;password=p;w", Keyring.WithPassword(Kinds.Postgres, "Host=db;Username=me", "p;w").Replace("\"", ""), ignoreCase: true);
        var mongo = Keyring.WithPassword(Kinds.Mongo, "mongodb://me@db/app", "s@cret");
        Assert.True(mongo.StartsWith("mongodb://me:s%40cret@db", StringComparison.OrdinalIgnoreCase), mongo);
        Assert.Equal("localhost:6379,password=x", Keyring.WithPassword(Kinds.Redis, "localhost:6379", "x"));
        var asked = new List<string>();
        Proc.Fake = (program, args) => { asked.Add(program + " " + string.Join(' ', args)); return new ProcResult(0, "hunter2\n", "", false); };
        var cs = await Keyring.ConnectionStringAsync(new DataConnection { Id = "w", Name = "W", Kind = Kinds.MySql, ConnectionString = "Server=db;User ID=me", Secret = "keyring" });
        Assert.Contains("password=hunter2", cs, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(OperatingSystem.IsMacOS() ? "security find-generic-password -a w -s avamux-data -w" : "secret-tool lookup service avamux-data account w", asked);
        Assert.Equal("Data Source=/x/app.db", await Keyring.ConnectionStringAsync(new DataConnection { Kind = Kinds.Sqlite, ConnectionString = "/x/app.db" }));
    }

    [Fact]
    public async Task Sqlite_runs_batches_with_parameters_limits_and_a_schema()
    {
        await using var s = await DataSession.OpenAsync(Sqlite());
        var setup = await s.RunAsync("create table users (id integer primary key, name text, joined text, score real); " +
                                     "insert into users (name, joined, score) values ('ada', '2026-01-02', 9.5), ('bob', null, 3), ('cy', '2026-03-04', 12);", 100);
        Assert.Empty(setup.Results);
        Assert.Contains("3 rows changed", setup.Messages);
        var two = await s.RunAsync("select name from users where score > @min order by name; select count(*) as n from users;", 100, new { min = 5 });
        Assert.Equal(2, two.Results.Count);
        Assert.Equal(["ada", "cy"], two.Results[0].Table.Rows.Cast<DataRow>().Select(r => (string)r[0]));
        Assert.Equal(3L, two.Results[1].Table.Rows[0]["n"]);
        var limited = await s.RunAsync("select * from users", 2);
        Assert.True(limited.Results[0].Truncated);
        Assert.Equal(2, limited.Results[0].Table.Rows.Count);
        Assert.Contains("(more left out)", limited.Messages[0]);
        var schema = await s.SchemaAsync();
        var users = Assert.Single(schema);
        Assert.Equal(["id", "name", "joined", "score"], users.Children!.Select(c => c.Name));
        Assert.Contains("key", users.Children![0].Detail);
        Assert.Equal("SELECT * FROM \"users\" LIMIT 100;", s.Peek(users));
        await Assert.ThrowsAnyAsync<Exception>(() => s.RunAsync("select * from nowhere", 10));
    }

    private sealed class User { public long Id { get; set; } public string? Name { get; set; } public double? Score; }

    [Fact]
    public async Task Snippets_query_through_the_open_connection_and_compile_against_db()
    {
        await using var s = await DataSession.OpenAsync(Sqlite());
        await s.RunAsync("create table users (id integer primary key, name text, score real); insert into users (name, score) values ('ada', 9.5), ('bob', null);", 10);
        var db = new SnippetDb(s, 100);
        Assert.Equal(2, db.Query("select * from users").Rows.Count);
        var users = db.Query<User>("select id, name, score from users order by id");
        Assert.Equal("ada", users[0].Name);
        Assert.Equal(9.5, users[0].Score);
        Assert.Null(users[1].Score);
        Assert.Equal(1, db.Execute("update users set score = 1 where name = @n", new Dictionary<string, object?> { ["n"] = "bob" }));
        Assert.Equal(2L, db.Scalar("select count(*) from users"));

        var output = new List<string>();
        var repl = new ReplSession(new DatabaseGlobals(db), imports: ["System.Data"]);
        repl.Output += (_, text) => output.Add(text);
        var result = await repl.RunAsync("db.Query(\"select name from users order by name\")");
        Assert.True(result.Ok, string.Join("\n", output));
        var table = Tables.FromValue(result.Value, 100)!;
        Assert.Equal("bob", table.Rows[1][0]);
        var listed = await repl.RunAsync("new[] { new { A = 1, B = \"x\" }, new { A = 2, B = \"y\" } }");
        Assert.Equal(["A", "B"], Tables.FromValue(listed.Value, 100)!.Columns.Cast<DataColumn>().Select(c => c.ColumnName));
        Assert.Null(Tables.FromValue("just text", 100));
    }

    [Fact]
    public void Results_become_csv_json_and_sort_as_people_expect()
    {
        var t = new DataTable();
        t.Columns.Add("name", typeof(object)); t.Columns.Add("n", typeof(object)); t.Columns.Add("note", typeof(object));
        t.Rows.Add("a, b", 10L, DBNull.Value);
        t.Rows.Add("say \"hi\"", 9.5, "two\nlines");
        Assert.Equal("name,n,note\n\"a, b\",10,\n\"say \"\"hi\"\"\",9.5,\"two\nlines\"\n", Tables.Csv(t));
        var json = Tables.Json(t);
        Assert.Equal(10, json[0]!["n"]!.GetValue<long>());
        Assert.Null(json[0]!["note"]);
        Assert.True(Tables.Compare(9.5, 10L) < 0);                        // numbers as numbers, whatever their type
        Assert.True(Tables.Compare(DBNull.Value, "a") < 0);               // nulls first
        Assert.Equal(0, Tables.Compare("ABC", "abc"));
        Assert.Equal("0x0102", Tables.Text(new byte[] { 1, 2 }));
        Assert.Equal("2026-01-02", Tables.Text(new DateTime(2026, 1, 2)));
    }

    [Fact]
    public void Mongo_documents_and_redis_replies_become_tables()
    {
        var docs = new List<BsonDocument>
        {
            BsonDocument.Parse("""{ "_id": { "$oid": "650000000000000000000001" }, "name": "ada", "tags": ["x"] }"""),
            BsonDocument.Parse("""{ "_id": { "$oid": "650000000000000000000002" }, "age": 3 }"""),
        };
        var t = MongoSession.Table(docs);
        Assert.Equal(["_id", "name", "tags", "age"], t.Columns.Cast<DataColumn>().Select(c => c.ColumnName));
        Assert.Equal("650000000000000000000001", t.Rows[0]["_id"]);
        Assert.Equal("[\"x\"]", t.Rows[0]["tags"]);
        Assert.Equal(DBNull.Value, t.Rows[1]["name"]);
        Assert.Equal(["SET", "greeting", "hello world", "", "x"], RedisSession.Words("SET greeting \"hello world\" '' x"));
        var list = RedisSession.Table(StackExchange.Redis.RedisResult.Create([StackExchange.Redis.RedisResult.Create((StackExchange.Redis.RedisValue)"a"), StackExchange.Redis.RedisResult.Create((StackExchange.Redis.RedisValue)"b")]), 1, out var truncated);
        Assert.True(truncated);
        Assert.Equal("a", Assert.Single(list.Rows.Cast<DataRow>())["value"]);
    }

    [Theory]
    [InlineData("select 1;\nselect 2;", 3, "select 1")]
    [InlineData("select 1;\nselect 2;", 12, "select 2")]
    [InlineData("select 1;\nselect 2;\n\n", 20, "select 2")]             // in the blank after the last: that one
    [InlineData("select 'a;b' as x;\nselect 2", 5, "select 'a;b' as x")]  // a ';' in quotes does not split
    [InlineData("select 1 -- one; two\n;select 2", 2, "select 1 -- one; two")]
    [InlineData("/* ; */ select 1; select 2", 22, "select 2")]
    [InlineData("select \"a;\"\"b\" from t", 3, "select \"a;\"\"b\" from t")]
    [InlineData("select 1", 0, "select 1")]
    public void The_statement_under_the_cursor_is_found_between_the_semicolons_that_end_statements(string text, int offset, string expected)
    {
        var (start, length) = SqlStatements.At(text, offset);
        Assert.Equal(expected, text.Substring(start, length));
    }
}

