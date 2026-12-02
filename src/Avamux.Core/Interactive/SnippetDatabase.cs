using System.Data;
using System.Data.Common;

namespace Avamux.Core.Interactive;

/// <summary>
/// A database for C# snippets, as a plugin (the Data plugin) provides it: <c>db</c> in the snippet. Results are
/// <see cref="DataTable"/>s, which any page can show as a grid. The interface lives here, with the scripting engine,
/// because snippets compile against it: types of a plugin, loaded from memory, cannot be referenced by a script.
/// </summary>
public interface ISnippetDatabase
{
    /// <summary>The connection's name, as the Data page lists it.</summary>
    string Name { get; }
    /// <summary>sqlite, postgres, sqlserver, mysql, mongodb, redis.</summary>
    string Kind { get; }
    /// <summary>The open ADO.NET connection, for anything the helpers below do not do. Null for MongoDB and Redis.</summary>
    DbConnection? Connection { get; }
    /// <summary>The driver's own object: MongoDB's database, Redis's database. Null for SQL databases.</summary>
    object? Native { get; }
    /// <summary>Rows of a query (or a MongoDB command document, or a Redis command), as a table. Parameters: an object or a dictionary (<c>new { id = 3 }</c> for <c>@id</c>).</summary>
    Task<DataTable> QueryAsync(string text, object? parameters = null, CancellationToken cancel = default);
    DataTable Query(string text, object? parameters = null);
    /// <summary>Rows as objects: columns go to the properties (or fields) of the same name, case ignored.</summary>
    List<T> Query<T>(string sql, object? parameters = null) where T : new();
    /// <summary>Runs a statement; the number of rows it changed.</summary>
    int Execute(string sql, object? parameters = null);
    /// <summary>The first column of the first row.</summary>
    object? Scalar(string sql, object? parameters = null);
}

/// <summary>What a database snippet can use: <c>db</c> and everything C# Interactive has.</summary>
public class DatabaseGlobals(ISnippetDatabase database, AvamuxApi? api = null) : ReplGlobals(api)
{
#pragma warning disable IDE1006 // lower case on purpose: db.Query(…) reads like the query it runs
    /// <summary>The connection this snippet runs against.</summary>
    public ISnippetDatabase db => database;
#pragma warning restore IDE1006

    protected override string HelpText => $$"""
        C# against {{database.Name}} ({{database.Kind}}). An expression without a semicolon shows its value;
        a table (or a list of objects) shows as a grid.

          db.Query("select * from users where id = @id", new { id = 3 })   rows as a table
          await db.QueryAsync("…", cancel: Cancel)                         the same, cancelled by Stop
          db.Query<User>("select * from users")                            rows as your own class
          db.Execute("update …")                                           rows changed
          db.Scalar("select count(*) from users")                          one value
          db.Connection                                                    the ADO.NET connection
          db.Native                                                        MongoDB's or Redis's own database

        Print(value), Vars(), Clear() and avamux work as in C# Interactive.
        """;
}
