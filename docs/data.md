# Data

Database connections, a query editor beside the schema, C# snippets against a connection, and results to sort,
copy and export: the ground of vim-dadbod, DataGrip and LINQPad, inside avamux. It is a plugin that comes with avamux
but is **not installed** until you want it, because it brings database drivers most people do not need: Settings →
Plugins → **Ready to install** → Data, or `avamux plugin install data`. It adds the **Data** page and the
`avamux data` commands.

## Databases

| Kind | What you write in the editor |
|---|---|
| SQLite, PostgreSQL, SQL Server, MySQL and MariaDB | SQL. Several statements run as one batch, and each result gets a tab of its own. |
| MongoDB | `db.users.find({ "age": { "$gt": 30 } })`, `db.users.aggregate([…])`, `db.users.countDocuments({…})`, `db.getCollection("x").findOne()`, or any command document: `{ "find": "users", "limit": 10 }`. |
| Redis | Commands, one per line: `GET greeting`, `HGETALL user:1`, `KEYS session:*`. `SHOW key` shows a key's value whatever its type. |

## Connections

**+** beside Connections adds one: a name, the kind, the connection string (each kind shows an example; for SQLite
just the file's path will do) and the password. **Test** tries it before you save.

- Connections are kept in `data-connections.json` in avamux's [data folder](configuration.md#the-data-folder), beside
  its other state files, readable only by you, so they can also be written by hand.
- A password goes to the system keyring when you choose (libsecret's `secret-tool` on Linux, which GNOME Keyring and
  KWallet answer; the Keychain on macOS) and only its connection's id is in the file. Otherwise it stays in the
  connection string.
- Right-click a connection to edit, test, disconnect or remove it.

## Running

The editor runs the selection, or everything when nothing is selected: **Run**, Ctrl+Enter or F5. **Stop** cancels
it. **Rows** is the most rows a result shows (1000 to begin with); a result with more says so.

The **Schema** under the connections lists the tables and views with their columns (collections and the fields of one
of their documents for MongoDB; keys for Redis). Double-click one to see its first rows; right-click for its name.

What you write is kept for each connection between runs of avamux. **Save** (under Saved) puts it in the wiki, in
`Data/<connection>/<name>.sql` (`.csx` for C#, `.mongo`, `.redis`), so saved queries have the wiki's history, search and
tags; the list opens them again.

### Writing queries in avim

With avim chosen for **Data queries** (Settings → Editors, `editor.data`), the editor is Neovim, with your config: SQL
as `sql`, MongoDB commands as `javascript`, C# snippets as `cs`. In it, Ctrl+Enter (or `:AvamuxRun`, which also takes a
range: `:'<,'>AvamuxRun`) runs the selection, else, for SQL, the statement the cursor is in (between the semicolons that
end statements, quotes and comments left alone), else everything; **Run** does the same. The schema's table and column
names are its omni completion (Ctrl+X Ctrl+O in insert mode, or a completion plugin's omni source). What you write is
kept as you go, so `:q` needs no `:w` first; it gives the page's own editor back, with the text, and **Start It Again**
returns to avim. Drafts, saved queries, First Rows and the schema's **Insert Name** work as before.

## Results

Each result is a table: click a column's name to sort by it (again to reverse), select rows with Shift and Ctrl, and
Ctrl+C copies them as tab-separated text with the names, ready to paste into a spreadsheet. Right-click for the value
under the pointer, or the rows as CSV or JSON. **Copy**, **CSV…** and **JSON…** above the table take every row.
Messages (rows changed, errors, what a snippet printed) are on the last tab.

## C# snippets

Switch the editor from SQL to **C# snippet** to write C# against the connection, on [C# Interactive](csharp-interactive.md)'s
engine: variables and classes carry over from one run to the next, `await` works, and Stop cancels `Cancel`.

```csharp
db.Query("select * from orders where total > @min", new { min = 100 })      // a table
class Order { public long Id { get; set; } public decimal Total { get; set; } }
db.Query<Order>("select id, total from orders").Where(o => o.Total > 100).Select(o => new { o.Id, Tax = o.Total * 0.2m })
db.Execute("update orders set seen = 1 where id = @id", new { id = 7 })     // rows changed
db.Scalar("select count(*) from orders")
db.Connection    // the ADO.NET connection; db.Native is MongoDB's database or Redis's
```

A value that is a table, or a list of things, shows as a grid; anything else as text. `Help()` lists the rest.

LINQ over typed tables, and switching between the code and the SQL it makes, are planned.

## From the command line

So that scripts, the dashboard and AI agents in your terminals can use your databases, the commands need your yes:
the Data plugin asks the first time it is installed, and **Settings → Plugins → Data** changes the answer. Only the
window can change it, not a command.

```sh
avamux data connections                            # names and kinds, passwords left out
avamux data tables shop                            # tables and views with their columns
avamux data query shop "select name, price from items order by price desc"
avamux data query cache "GET greeting" --json
avamux data query app 'db.users.find({"active": true})' --max-rows 50
```
