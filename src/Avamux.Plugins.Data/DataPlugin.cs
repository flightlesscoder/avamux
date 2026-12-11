using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Layout;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Data;

/// <summary>The plugin's own choices, kept in its data folder.</summary>
internal sealed class DataState
{
    /// <summary>Whether `avamux data …` commands may use the connections. Null until the user has been asked.</summary>
    public bool? CommandsAllowed { get; set; }
    /// <summary>The most rows a result shows.</summary>
    public int MaxRows { get; set; } = 1000;
}

/// <summary>
/// The Data page and <c>avamux data …</c>: database connections, a query editor beside the schema, C# snippets
/// against a connection, and results to sort, copy and export. Not installed with avamux: it comes ready to install.
/// </summary>
public sealed class DataPlugin : IAvamuxPlugin
{
    private IPluginContext? _context;
    private bool _asking;
    internal ConnectionStore Store { get; private set; } = null!;
    internal DataState State { get; private set; } = new();
    internal string DataDirectory { get; private set; } = "";
    private string StateFile => Path.Combine(DataDirectory, "state.json");

    public string Id => "data";
    public string Name => "Data";
    public string Description => "Database connections (SQLite, PostgreSQL, SQL Server, MySQL and MariaDB, MongoDB, Redis), a query editor beside the schema, C# snippets against a connection, and results to sort, copy and export.";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public void Activate(IPluginContext context)
    {
        _context = context;
        DataDirectory = context.DataDirectory;
        // Beside avamux's other state files (nav.json, ui-state.json): the data folder.
        var avamuxData = context.Services is Avamux.Core.AppServices s ? s.Paths.DataDir : Path.GetDirectoryName(Path.GetDirectoryName(context.DataDirectory))!;
        Store = new ConnectionStore(Path.Combine(avamuxData, "data-connections.json"));
        try { State = File.Exists(StateFile) ? JsonSerializer.Deserialize<DataState>(File.ReadAllText(StateFile), Json) ?? new() : new(); }
        catch { State = new(); }
        var look = new Look(context);
        context.AddPage(new PluginPage
        {
            Id = "data", Name = "Data", Icon = PathIcons.Database, Tip = "Databases: connections, queries, C# snippets",
            CreateView = () => new DataPage(look, this),
        });
        context.AddSettingsView(() => SettingsView(look));
        foreach (var c in Commands()) context.AddCommand(c);
        context.AddFileHandler(new PluginFileHandler
        {
            Id = "data", Kind = "sql", Title = "Data page",
            Help = "The Data page, in the editor of the connection open there (it does not run until you press Run).",
            Open = file => On(context, p => p.OpenFile(file)),
        });
        context.AddAction(new PluginAction { Id = "new-connection", Title = "Add a Connection…", Keys = "d n", Icon = "plus", Page = "data", Run = () => On(context, p => p.AddConnection()) });
        context.AddAction(new PluginAction { Id = "run", Title = "Run the Query", Keys = "d r", Icon = "play", Page = "data", Run = () => On(context, p => p.RunQuery()) });
        context.AddAction(new PluginAction { Id = "stop", Title = "Stop the Query", Keys = "d x", Icon = "stop", Page = "data", Run = () => On(context, p => { p.StopQuery(); return Task.CompletedTask; }) });
        context.AddAction(new PluginAction { Id = "save", Title = "Save the Query to the Wiki", Keys = "d s", Icon = "content-save", Page = "data", Run = () => On(context, p => p.SaveToWiki()) });
        context.AddAction(new PluginAction { Id = "schema", Title = "Read the Schema Again", Keys = "d R", Icon = "refresh", Page = "data", Run = () => On(context, p => p.ReloadSchema()) });
        // The first time: ask whether commands may use the databases (soon, once the window is there).
        if (State.CommandsAllowed is null) _ = Task.Delay(1500).ContinueWith(_ => context.Post(() => _ = AskAboutCommandsAsync()));
    }

    /// <summary>Shows the page, then does something on it (an action of the palette or which-key).</summary>
    private static Task On(IPluginContext context, Func<DataPage, Task> act)
    {
        context.Navigate("data");
        return DataPage.Last is { } page ? act(page) : Task.CompletedTask;
    }

    public void Deactivate() => _context = null;

    internal void SaveState()
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            File.WriteAllText(StateFile, JsonSerializer.Serialize(State, Json));
        }
        catch (Exception ex) { _context?.Log("Could not save the Data plugin's state: " + ex.Message); }
    }

    /// <summary>Asks once whether `avamux data …` may use the connections, and keeps the answer.</summary>
    internal async Task AskAboutCommandsAsync()
    {
        if (_context is not { } context || State.CommandsAllowed is not null || _asking) return;
        _asking = true;
        try
        {
            var allow = await context.ConfirmAsync("Data: let commands use your databases?",
                "`avamux data query` and `avamux data tables` let scripts, the dashboard and AI agents in your terminals query the connections you set up here, " +
                "with the same access you have.\n\nYou can change this later under Settings → Plugins → Data.", "Allow Commands");
            SetCommandsAllowed(allow);
        }
        finally { _asking = false; }
    }

    /// <summary>Raised (on the UI thread) when whether commands may use the connections changes.</summary>
    internal event Action? CommandsAllowedChanged;

    /// <summary>Keeps whether `avamux data …` may use the connections, and tells the settings panel if it is open.</summary>
    internal void SetCommandsAllowed(bool allow)
    {
        if (State.CommandsAllowed == allow) return;
        State.CommandsAllowed = allow;
        SaveState();
        CommandsAllowedChanged?.Invoke();
    }

    private Control SettingsView(Look look)
    {
        var toggle = look.Toggle(State.CommandsAllowed == true, "Let `avamux data …` commands use the connections", SetCommandsAllowed);
        // Follows the answer to the first-use question (or a change elsewhere) while Settings is open.
        void Changed() => toggle.IsChecked = State.CommandsAllowed == true;
        toggle.AttachedToVisualTree += (_, _) => { CommandsAllowedChanged += Changed; Changed(); };
        toggle.DetachedFromVisualTree += (_, _) => CommandsAllowedChanged -= Changed;
        return look.Column(6,
            look.Row(10, toggle, look.Text("Let commands (`avamux data query`, `data tables`) use the connections: scripts, the dashboard and AI agents in terminals", 12.5).With(t => t.VerticalAlignment = VerticalAlignment.Center)),
            look.Text($"Connections are kept in {Store.File}; passwords in the system keyring when you choose so. Saved queries go to the wiki's Data folder.", 11.5, "dim"));
    }

    private void RequireCommands()
    {
        if (State.CommandsAllowed == true) return;
        throw new InvalidOperationException(State.CommandsAllowed is null
            ? "The Data plugin has not been told yet whether commands may use your databases: open the Data page (or Settings → Plugins → Data) and choose."
            : "Commands may not use your databases: switch them on under Settings → Plugins → Data.");
    }

    private static JsonNode? Json1(DataTable t) => Tables.Json(t);

    private IEnumerable<PluginCommand> Commands()
    {
        yield return new PluginCommand
        {
            Name = "data connections", Help = "The database connections (passwords left out).",
            Run = _ =>
            {
                RequireCommands();
                return Task.FromResult<JsonNode?>(new JsonArray(Store.List().Select(c => (JsonNode)new JsonObject
                {
                    ["id"] = c.Id, ["name"] = c.Name, ["kind"] = c.Kind, ["connection"] = c.Redacted, ["passwordInKeyring"] = c.Secret == "keyring",
                }).ToArray()));
            },
        };
        yield return new PluginCommand
        {
            Name = "data tables", Help = "The tables and views (collections, keys) of a connection, with their columns.",
            Params = [PluginCommandParam.Arg("connection", "Its id or name (see data connections).", true)],
            Run = async a =>
            {
                RequireCommands();
                await using var session = await DataSession.OpenAsync(Store.Get(a.Require("connection")));
                var nodes = await session.SchemaAsync();
                return new JsonArray(nodes.Select(n => (JsonNode)new JsonObject
                {
                    ["name"] = n.Qualified, ["kind"] = n.Kind,
                    ["columns"] = new JsonArray((n.Children ?? []).Select(c => (JsonNode)new JsonObject { ["name"] = c.Name, ["type"] = c.Detail }).ToArray()),
                }).ToArray());
            },
        };
        yield return new PluginCommand
        {
            Name = "data query", Help = "Run a query (SQL, a MongoDB command or db.x.find(…), Redis commands) and print the rows.",
            Params =
            [
                PluginCommandParam.Arg("connection", "Its id or name.", true), PluginCommandParam.RestOf("query", "What to run.", true),
                PluginCommandParam.Option("max-rows", "The most rows of each result (default 1000)."),
            ],
            Run = async a =>
            {
                RequireCommands();
                await using var session = await DataSession.OpenAsync(Store.Get(a.Require("connection")));
                var outcome = await session.RunAsync(a.Require("query"), a.Int("max-rows") ?? 1000);
                if (outcome.Results.Count == 1 && !outcome.Results[0].Truncated) return Json1(outcome.Results[0].Table);
                return new JsonObject
                {
                    ["results"] = new JsonArray(outcome.Results.Select(r => (JsonNode)new JsonObject { ["rows"] = Json1(r.Table), ["truncated"] = r.Truncated }).ToArray()),
                    ["messages"] = new JsonArray(outcome.Messages.Select(m => (JsonNode)m).ToArray()),
                };
            },
        };
    }
}
