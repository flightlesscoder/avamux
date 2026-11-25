using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Data;

/// <summary>The kinds of database the plugin talks to.</summary>
internal static class Kinds
{
    public const string Sqlite = "sqlite", Postgres = "postgres", SqlServer = "sqlserver", MySql = "mysql", Mongo = "mongodb", Redis = "redis";
    public static readonly string[] All = [Sqlite, Postgres, SqlServer, MySql, Mongo, Redis];

    public static string Title(string kind) => kind switch
    {
        Sqlite => "SQLite", Postgres => "PostgreSQL", SqlServer => "SQL Server", MySql => "MySQL / MariaDB", Mongo => "MongoDB", Redis => "Redis", _ => kind,
    };

    /// <summary>What a connection string looks like, for the form.</summary>
    public static string Example(string kind) => kind switch
    {
        Sqlite => "Data Source=/path/to/app.db     (or just the path; Mode=ReadOnly to open it read-only)",
        Postgres => "Host=localhost;Port=5432;Database=app;Username=me",
        SqlServer => "Server=localhost,1433;Database=app;User Id=sa;TrustServerCertificate=true",
        MySql => "Server=localhost;Port=3306;Database=app;User ID=me",
        Mongo => "mongodb://me@localhost:27017/app",
        Redis => "localhost:6379,defaultDatabase=0",
        _ => "",
    };

    public static bool IsSql(string kind) => kind is Sqlite or Postgres or SqlServer or MySql;
}

/// <summary>A database connection the user set up.</summary>
internal sealed class DataConnection
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = Kinds.Postgres;
    /// <summary>Without the password when it is kept in the keyring; with it when the user wrote it here.</summary>
    public string ConnectionString { get; set; } = "";
    /// <summary>"keyring": the password is in the system keyring (secret-tool, macOS Keychain). Empty: none, or in the connection string.</summary>
    public string Secret { get; set; } = "";
    public string Notes { get; set; } = "";

    public DataConnection Clone() => (DataConnection)MemberwiseClone();

    /// <summary>The connection string with any password in it hidden, for lists and logs.</summary>
    [JsonIgnore]
    public string Redacted => Redact(ConnectionString);

    public static string Redact(string connectionString)
    {
        var t = Regex.Replace(connectionString, @"(?i)((?:password|pwd)\s*=\s*)(""[^""]*""|'[^']*'|[^;,]*)", "$1••••");
        return Regex.Replace(t, @"(://[^:/@]+:)[^@]+@", "$1••••@");
    }
}

/// <summary>
/// The connections, kept in data-connections.json in avamux's data folder (beside its other state files), so they can
/// also be written by hand. Passwords are kept in the system keyring unless the user put them in the connection string.
/// </summary>
internal sealed class ConnectionStore(string file)
{
    private sealed class FileData { public List<DataConnection> Connections { get; set; } = []; }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    };

    public string File => file;

    public event Action? Changed;

    public List<DataConnection> List()
    {
        try
        {
            if (!System.IO.File.Exists(file)) return [];
            return (JsonSerializer.Deserialize<FileData>(System.IO.File.ReadAllText(file), Json)?.Connections ?? [])
                .Where(c => c.Id.Length > 0 && Kinds.All.Contains(c.Kind)).ToList();
        }
        catch (JsonException ex) { throw new InvalidOperationException($"{file} is not valid JSON: {ex.Message}"); }
    }

    public DataConnection Get(string idOrName) =>
        List().FirstOrDefault(c => c.Id == idOrName) ?? List().FirstOrDefault(c => string.Equals(c.Name, idOrName, StringComparison.OrdinalIgnoreCase))
        ?? throw new KeyNotFoundException($"No connection '{idOrName}'. `avamux data connections` lists them.");

    private void Save(List<DataConnection> list)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + ".tmp";
        System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(new FileData { Connections = list }, Json));
        if (!OperatingSystem.IsWindows()) System.IO.File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); // it may hold passwords
        System.IO.File.Move(tmp, file, true);
        Changed?.Invoke();
    }

    public DataConnection Put(DataConnection c)
    {
        var list = List();
        if (c.Name.Trim().Length == 0) throw new ArgumentException("Give the connection a name.");
        if (!Kinds.All.Contains(c.Kind)) throw new ArgumentException($"Kind is one of {string.Join(", ", Kinds.All)}.");
        if (list.Any(x => x.Id != c.Id && string.Equals(x.Name, c.Name.Trim(), StringComparison.OrdinalIgnoreCase))) throw new ArgumentException($"There is already a connection called {c.Name.Trim()}.");
        c.Name = c.Name.Trim();
        if (c.Id.Length == 0)
        {
            var slug = Regex.Replace(c.Name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
            if (slug.Length == 0) slug = "connection";
            c.Id = slug;
            for (var i = 2; list.Any(x => x.Id == c.Id); i++) c.Id = $"{slug}-{i}";
        }
        var at = list.FindIndex(x => x.Id == c.Id);
        if (at >= 0) list[at] = c; else list.Add(c);
        Save(list);
        return c;
    }

    public void Remove(string id)
    {
        var list = List();
        list.RemoveAll(c => c.Id == id);
        Save(list);
    }
}

/// <summary>
/// Passwords in the system keyring: libsecret's secret-tool on Linux (GNOME Keyring, KWallet), the Keychain on macOS.
/// </summary>
internal static class Keyring
{
    private const string Service = "avamux-data";

    public static bool Available => OperatingSystem.IsMacOS() ? Proc.Exists("security") : Proc.Exists("secret-tool");

    public static async Task StoreAsync(string id, string password)
    {
        ProcResult r = OperatingSystem.IsMacOS()
            ? await Proc.RunAsync("security", ["add-generic-password", "-U", "-a", id, "-s", Service, "-w", password])
            : await Proc.RunAsync("secret-tool", ["store", "--label", $"avamux Data: {id}", "service", Service, "account", id], stdin: password);
        if (!r.Ok) throw new InvalidOperationException("The keyring did not take the password: " + r.Problem);
    }

    public static async Task<string?> LookupAsync(string id)
    {
        var r = OperatingSystem.IsMacOS()
            ? await Proc.RunAsync("security", ["find-generic-password", "-a", id, "-s", Service, "-w"])
            : await Proc.RunAsync("secret-tool", ["lookup", "service", Service, "account", id]);
        return r.Ok ? r.Stdout.TrimEnd('\n', '\r') : null;
    }

    public static async Task ForgetAsync(string id)
    {
        if (OperatingSystem.IsMacOS()) await Proc.RunAsync("security", ["delete-generic-password", "-a", id, "-s", Service]);
        else await Proc.RunAsync("secret-tool", ["clear", "service", Service, "account", id]);
    }

    /// <summary>The connection string to connect with: the stored one, with the keyring's password put in.</summary>
    public static async Task<string> ConnectionStringAsync(DataConnection c)
    {
        var cs = c.ConnectionString.Trim();
        if (c.Kind == Kinds.Sqlite && !cs.Contains('=')) cs = "Data Source=" + cs;
        if (c.Secret != "keyring") return cs;
        var password = await LookupAsync(c.Id) ?? throw new InvalidOperationException($"The keyring has no password for {c.Name}. Edit the connection to give it again.");
        return WithPassword(c.Kind, cs, password);
    }

    /// <summary>
    /// The password put into a mongodb:// (or mongodb+srv://) address, after the user name. (The driver's own URL
    /// builder hides credentials when it writes the address out.)
    /// </summary>
    public static string MongoWithPassword(string uri, string password)
    {
        var scheme = uri.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) throw new ArgumentException("A MongoDB address starts with mongodb:// or mongodb+srv://.");
        var start = scheme + 3;
        var end = uri.IndexOfAny(['/', '?'], start);
        if (end < 0) end = uri.Length;
        var at = uri.LastIndexOf('@', end - 1, end - start);
        if (at < 0) throw new ArgumentException("Put the user name in the address (mongodb://me@host/db) for the password to go with it.");
        var user = uri[start..at];
        var colon = user.IndexOf(':');
        if (colon >= 0) user = user[..colon];
        return uri[..start] + user + ":" + Uri.EscapeDataString(password) + uri[at..];
    }

    public static string WithPassword(string kind, string cs, string password)
    {
        switch (kind)
        {
            case Kinds.Mongo:
                return MongoWithPassword(cs, password);
            case Kinds.Redis:
                return cs + ",password=" + password;
            default:
                var b = new DbConnectionStringBuilder { ConnectionString = cs };
                b["Password"] = password;
                return b.ConnectionString;
        }
    }
}
