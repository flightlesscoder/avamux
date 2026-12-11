using System.Text.Json.Nodes;

namespace Avamux.Plugins;

/// <summary>
/// A page a plugin adds to the navigation with <see cref="IPluginContext.AddPage"/>. It is listed after avamux's own
/// pages for as long as the plugin is switched on.
/// </summary>
public sealed class PluginPage
{
    /// <summary>Stable and unique, lower case with dashes ("dock"). The page's key is <c>plugin:</c> + this; <c>avamux app nav</c> takes either, or the name.</summary>
    public required string Id { get; init; }
    /// <summary>Shown under the icon.</summary>
    public required string Name { get; init; }
    /// <summary>An icon name (as in Settings → Custom pages: <c>database</c>, <c>apps</c>…) or SVG path data drawn in a 24x24 box.</summary>
    public string Icon { get; init; } = "";
    /// <summary>The navigation entry's tooltip, under the name.</summary>
    public string Tip { get; init; } = "";
    /// <summary>
    /// Builds the page: an Avalonia <c>Control</c>, on the UI thread, the first time the page is shown. When the control
    /// implements <see cref="IDisposable"/> it is disposed once the plugin is switched off; when it implements
    /// <see cref="IPageVisibility"/> it hears when it comes into view and leaves it.
    /// </summary>
    public required Func<object> CreateView { get; init; }
}

/// <summary>
/// An action a plugin adds with <see cref="IPluginContext.AddAction"/>: offered by the command palette and the which-key
/// panel (the palette key), as avamux's own are. It can ask for a which-key path; it gets it when nothing else has it,
/// and the user's ~/avamux.keys.json can give it any other.
/// </summary>
public sealed class PluginAction
{
    /// <summary>Unique within the plugin: lower case letters, digits, dashes and dots ("new-connection"). Its full id is plugin.&lt;plugin id&gt;.&lt;this&gt;.</summary>
    public required string Id { get; init; }
    /// <summary>What it is called in the palette and the panel ("New Connection…": end with … when it asks for more).</summary>
    public required string Title { get; init; }
    /// <summary>What it belongs to, shown beside it in the palette. Empty: the plugin's name.</summary>
    public string Topic { get; init; } = "";
    /// <summary>An icon name (as for pages) or SVG path data drawn in a 24x24 box.</summary>
    public string Icon { get; init; } = "";
    /// <summary>The which-key path it would like ("d n"): keys with spaces between them, used when free.</summary>
    public string? Keys { get; init; }
    /// <summary>The id of the plugin's page it is an action of: the "." key on that page offers it.</summary>
    public string? Page { get; init; }
    /// <summary>More words the palette finds it by.</summary>
    public IReadOnlyList<string> Words { get; init; } = [];
    /// <summary>Does it, on the UI thread.</summary>
    public required Func<Task> Run { get; init; }
}

/// <summary>One parameter of a <see cref="PluginCommand"/>, as <c>avamux &lt;command&gt; /?</c> shows it.</summary>
/// <param name="Positional">Filled from bare arguments, in order.</param>
/// <param name="Rest">A positional that takes all the remaining arguments.</param>
/// <param name="Flag">A switch without a value (--force).</param>
/// <param name="Multi">May be given more than once; collected into a list.</param>
public sealed record PluginCommandParam(string Name, string Help, bool Required = false, bool Positional = false, bool Rest = false, bool Flag = false, bool Multi = false)
{
    /// <summary>A bare argument.</summary>
    public static PluginCommandParam Arg(string name, string help, bool required = false) => new(name, help, required, Positional: true);
    /// <summary>A bare argument that takes everything after it.</summary>
    public static PluginCommandParam RestOf(string name, string help, bool required = false) => new(name, help, required, Positional: true, Rest: true);
    /// <summary>An option with a value: --name value.</summary>
    public static PluginCommandParam Option(string name, string help, bool required = false) => new(name, help, required);
    /// <summary>A switch: --name.</summary>
    public static PluginCommandParam Switch(string name, string help) => new(name, help, Flag: true);
}

/// <summary>
/// A command a plugin adds with <see cref="IPluginContext.AddCommand"/>: run from the command line
/// (<c>avamux dock list</c>), the dashboard and other plugins, as avamux's own are. Its first word is its group; a
/// plugin cannot take a group avamux has.
/// </summary>
public sealed class PluginCommand
{
    /// <summary>The words that name it: "dock list", "data query".</summary>
    public required string Name { get; init; }
    public required string Help { get; init; }
    public IReadOnlyList<PluginCommandParam> Params { get; init; } = [];
    /// <summary>
    /// Runs it, on a thread pool thread. Return what it prints (an object, a list, a string; null prints nothing). Throw
    /// <see cref="ArgumentException"/>, <see cref="InvalidOperationException"/> or <see cref="KeyNotFoundException"/>
    /// with a message for the user when it cannot do what was asked.
    /// </summary>
    public required Func<PluginArgs, Task<JsonNode?>> Run { get; init; }
}

/// <summary>A command's arguments, by parameter name.</summary>
public sealed class PluginArgs(JsonObject raw)
{
    public JsonObject Raw => raw;

    private JsonNode? Node(string name) =>
        raw.FirstOrDefault(p => string.Equals(Normal(p.Key), Normal(name), StringComparison.OrdinalIgnoreCase)).Value;

    private static string Normal(string s) => s.Replace("-", "").Replace("_", "");

    public bool Has(string name) => Node(name) is not null;

    public string? Str(string name) => Node(name) switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray a => string.Join(' ', a.Select(x => x?.ToString())),
        var n => n.ToString(),
    };

    public string Require(string name) => Str(name) is { Length: > 0 } s ? s : throw new ArgumentException($"Missing required argument '{name}'.");

    public bool Flag(string name) => Node(name) switch
    {
        null => false,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        var n => n.ToString().ToLowerInvariant() is "true" or "1" or "yes" or "on",
    };

    public int? Int(string name) => Str(name) is { } s ? int.TryParse(s, out var i) ? i : throw new ArgumentException($"'{name}' must be a whole number.") : null;

    public List<string> List(string name) => Node(name) switch
    {
        null => [],
        JsonArray a => a.Select(x => x?.ToString() ?? "").ToList(),
        var n => [n.ToString()],
    };
}

/// <summary>
/// A way a plugin opens files of one kind that are handed to avamux, offered beside avamux's own (Settings → Open with
/// avamux; `avamux open --as &lt;id&gt;`).
/// </summary>
public sealed class PluginFileHandler
{
    /// <summary>What settings and `avamux open --as` call it: lower case letters, digits and dashes ("data").</summary>
    public required string Id { get; init; }
    /// <summary>
    /// The kind of file it opens, as `avamux openwith kinds` lists them: folders, markdown, text, csharp, sql, html,
    /// styles, pictures, pdf, calendar or patches.
    /// </summary>
    public required string Kind { get; init; }
    /// <summary>What the dropdown shows ("Data page").</summary>
    public required string Title { get; init; }
    /// <summary>A sentence on what it does, shown as its tooltip.</summary>
    public string Help { get; init; } = "";
    /// <summary>Opens a file (its full path); called on the UI thread.</summary>
    public required Func<string, Task> Open { get; init; }
}
