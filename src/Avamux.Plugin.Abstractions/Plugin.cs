using System.Text.Json.Nodes;

namespace Avamux.Plugins;

/// <summary>
/// A plugin: a .NET class library that adds things to avamux without (necessarily) a page of its own. What it adds,
/// it registers in <see cref="Activate"/>: right-click menu items, watch kinds, AI chat providers, a settings panel.
/// avamux takes every registration back itself when the plugin is switched off, and ends the programs it started
/// with <see cref="IPluginContext.Processes"/>, so <see cref="Deactivate"/> only has to stop what the plugin started on
/// its own (timers, other processes).
///
/// Put the built DLL (with anything it needs that avamux does not have) in a folder of its own under avamux's plugins
/// folder (<c>avamux app paths</c>), or install it from Settings → Plugins or <c>avamux plugin install</c>. Every
/// plugin is listed under Settings → Plugins, where it can be switched off, reloaded or uninstalled. The class needs a
/// public parameterless constructor. Plugins are fully trusted: only load DLLs you trust.
/// </summary>
public interface IAvamuxPlugin
{
    /// <summary>A stable id, lower case with dashes ("ai-actions"). Settings and the on/off state are kept under it.</summary>
    string Id { get; }
    string Name { get; }
    /// <summary>One or two sentences for Settings → Plugins.</summary>
    string Description { get; }

    /// <summary>Called when avamux starts (or the plugin is switched on): register what the plugin adds here.</summary>
    void Activate(IPluginContext context);

    /// <summary>Called when the plugin is switched off, reloaded or avamux quits. Registrations are removed by avamux.</summary>
    void Deactivate();
}

/// <summary>What avamux gives a plugin. Every member may be called from any thread unless it says otherwise.</summary>
public interface IPluginContext
{
    /// <summary>The plugin's id.</summary>
    string PluginId { get; }
    /// <summary>avamux's version, e.g. "0.1.0".</summary>
    string Version { get; }
    /// <summary>A folder for the plugin's own files (settings, caches), created for it: &lt;data&gt;/plugin-data/&lt;id&gt;.</summary>
    string DataDirectory { get; }
    /// <summary>avamux's wiki folder.</summary>
    string WikiDirectory { get; }

    // ---- registrations (all taken back when the plugin is switched off) ----

    /// <summary>Adds items to right-click menus (see <see cref="Menus"/> for which ones).</summary>
    void AddMenuItems(IMenuContributor contributor);
    /// <summary>Adds a kind of watch, as a watch plugin would.</summary>
    void AddWatchProvider(IWatchProvider provider);
    /// <summary>Adds a kind of AI provider, which can then be configured under Settings → AI Chat.</summary>
    void AddAiProvider(IAiProvider provider);
    /// <summary>
    /// Sets up an AI provider for the plugin's own conversations (a kind avamux has, such as "claude-code", with the
    /// plugin's own command line, model, tools and environment). Chats can use it by its id; it is not saved or listed
    /// under Settings → AI Chat, and it goes when the plugin is switched off.
    /// </summary>
    void AddAiProviderSetup(AiProviderConfig config);
    /// <summary>Adds a source of AI workloads (servers, queue jobs) to the AI Workloads page.</summary>
    void AddWorkloadSource(IWorkloadSource source);
    /// <summary>Adds something workload profiles can take a lease from before they start (see <see cref="IWorkloadLeaseProvider"/>).</summary>
    void AddLeaseProvider(IWorkloadLeaseProvider provider);
    /// <summary>Adds a page to the navigation (see <see cref="PluginPage"/>).</summary>
    void AddPage(PluginPage page);
    /// <summary>Adds a command to the command line, the dashboard and other plugins (see <see cref="PluginCommand"/>).</summary>
    void AddCommand(PluginCommand command);
    /// <summary>Adds an action to the command palette and the which-key panel (see <see cref="PluginAction"/>).</summary>
    void AddAction(PluginAction action);
    /// <summary>
    /// Adds a way to open a kind of file that is handed to avamux (the system's Open with, `avamux open`): it is offered
    /// in Settings → Open with avamux beside avamux's own ways for that kind (see <see cref="PluginFileHandler"/>).
    /// </summary>
    void AddFileHandler(PluginFileHandler handler);
    /// <summary>Adds a panel of the plugin's own settings, shown under the plugin in Settings → Plugins. The factory runs on the UI thread and returns an Avalonia Control.</summary>
    void AddSettingsView(Func<object> createView);
    /// <summary>
    /// Adds a section of the plugin's settings at the top level of Settings, with its own entry in the list on the left
    /// (see <see cref="PluginSettingsSection"/>), for a plugin whose settings are a place of their own.
    /// </summary>
    void AddSettingsSection(PluginSettingsSection section);
    /// <summary>
    /// Adds a question for avamux to ask before it quits (the window closed by hand) and before the plugin is switched
    /// off in Settings: the check says what would be lost (unsaved work), or null when nothing would. It runs on the UI
    /// thread and should answer within a couple of seconds.
    /// </summary>
    void AddQuitCheck(Func<Task<PluginQuitCheck?>> check);
    /// <summary>
    /// Adds a kind of editor that places which edit text can use (Settings → Editors), as avim adds Neovim (see
    /// <see cref="IEditorProvider"/>).
    /// </summary>
    void AddEditorProvider(IEditorProvider provider);
    /// <summary>
    /// An editor for <paramref name="request"/>: the one Settings → Editors chooses for its place, avamux's own when
    /// that one is not there. Call from the UI thread; dispose it when done.
    /// </summary>
    IEmbeddedEditor CreateEditor(EditorRequest request);
    /// <summary>
    /// The id of the editor Settings → Editors chooses for <paramref name="place"/> (<c>built-in</c> for avamux's own),
    /// without making one: for a place that keeps its own editor unless another one is chosen.
    /// </summary>
    string ChosenEditor(string place) => "built-in";
    /// <summary>
    /// Adds tools for models (see <see cref="AiToolPack"/>). They are offered only while the MCP plugin is installed and
    /// on, as its switches allow; without it they are kept and cost nothing.
    /// </summary>
    void AddToolPack(AiToolPack pack);
    /// <summary>Becomes what hands tools to models (the MCP plugin does this). One plugin at a time.</summary>
    void SetToolHost(IAiToolHost host);
    /// <summary>Every tool pack switched-on plugins added, for a tool host.</summary>
    IReadOnlyList<AiToolPack> ToolPacks { get; }
    /// <summary>Raised when plugins add or take back tool packs.</summary>
    event Action? ToolPacksChanged;

    // ---- avamux ----

    /// <summary>Runs any avamux command, as <see cref="IAvamuxHost.CommandAsync"/> does.</summary>
    Task<JsonNode?> CommandAsync(string name, JsonObject? args = null);
    /// <summary>Runs a command written as on the command line: <c>RunAsync("wiki", "read", "Home")</c>.</summary>
    Task<JsonNode?> RunAsync(params string[] argv);
    /// <summary>A desktop-style notification inside avamux.</summary>
    void Notify(string title, string message = "");
    /// <summary>A short message in the corner of the window that goes away by itself.</summary>
    void Toast(string title, string message = "");
    /// <summary>Switches the main window to a page ("wiki", "chat" …).</summary>
    void Navigate(string page);
    string? GetSetting(string path);
    void SetSetting(string path, string value);
    /// <summary>Raised on the UI thread after settings changed.</summary>
    event Action? SettingsChanged;
    /// <summary>A colour of the active theme as #rrggbb, by token ("accent", "bg", "panel", "text", "dim" …).</summary>
    string ThemeColor(string token);
    /// <summary>Raised on the UI thread after the theme changed.</summary>
    event Action? ThemeChanged;
    void Log(string message);
    /// <summary>Runs an action on the UI thread.</summary>
    void Post(Action action);
    /// <summary>avamux's own services (an <c>Avamux.Core.AppServices</c>), for plugins that reference Avamux.Core.</summary>
    object Services { get; }

    // ---- windows and questions (call from the UI thread) ----

    /// <summary>Asks for a line of text; null when cancelled.</summary>
    Task<string?> PromptAsync(string title, string label, string initial = "");
    /// <summary>Asks a yes/no question; true when the action was chosen.</summary>
    Task<bool> ConfirmAsync(string title, string message, string action = "OK");
    /// <summary>Shows an Avalonia control in a window of avamux's (themed, owned by the main window).</summary>
    IPluginWindow ShowWindow(string title, object content, double width = 760, double height = 560);
    /// <summary>Shows an Avalonia control in a window of avamux's, placed and kept as <paramref name="options"/> say.</summary>
    IPluginWindow ShowWindow(string title, object content, PluginWindowOptions options);

    /// <summary>
    /// A web page as an Avalonia control, to put in a plugin's own page or window (call from the UI thread): the page
    /// with back, forward, reload, home and "open in the browser" above it, as Custom pages show one. Links that open a
    /// new window open in it too. Dispose the control (when it is <see cref="IDisposable"/>) once it is not shown again.
    /// </summary>
    object CreateWebView(string url, string? title = null);

    /// <summary>Reads text aloud with Kokoro, asking to switch it on first if it is off (call from the UI thread).</summary>
    Task SpeakAsync(string text);

    /// <summary>avamux's AI providers: run a prompt, or open a conversation in AI Chat.</summary>
    IAiService Ai { get; }

    /// <summary>Starts programs that end with the plugin (switched off, reloaded, avamux quitting): see <see cref="IPluginProcesses"/>.</summary>
    IPluginProcesses Processes { get; }
}

/// <summary>A window opened with <see cref="IPluginContext.ShowWindow"/>.</summary>
public interface IPluginWindow
{
    string Title { get; set; }
    /// <summary>Until it has closed.</summary>
    bool IsOpen { get; }
    /// <summary>Brings it back (shown, not minimized) and above other windows; with <paramref name="activate"/>, gives it the keyboard too.</summary>
    void Raise(bool activate = false);
    void Close();
    /// <summary>Raised once the window has closed.</summary>
    event Action? Closed;
}

/// <summary>
/// The programs a plugin runs (<see cref="IPluginContext.Processes"/>), kept together so that they end with it: when
/// it is switched off or reloaded, when avamux quits, and, where avamux can see to it (Linux with a systemd user
/// session), when avamux is gone without quitting. That includes whatever those programs start in turn.
/// </summary>
public interface IPluginProcesses
{
    /// <summary>Whether everything the programs start is kept with them (a systemd user slice), not only their children.</summary>
    bool Contained { get; }
    /// <summary>Starts a program among the plugin's. Give its arguments as <c>ArgumentList</c>; the shell is not used.</summary>
    System.Diagnostics.Process Start(System.Diagnostics.ProcessStartInfo start);
    /// <summary>
    /// A script that runs its arguments (<c>wrapper program args…</c>) among the plugin's programs, for a program
    /// avamux starts on the plugin's behalf: an AI provider's command, a terminal.
    /// </summary>
    string Wrapper { get; }
    /// <summary>What runs now, the programs started and whatever they started.</summary>
    IReadOnlyList<PluginProcessInfo> List();
    /// <summary>Asks them all to end (SIGTERM), waits up to <paramref name="grace"/> (1.5 s), then kills what is left. avamux does this itself when the plugin is switched off.</summary>
    void StopAll(TimeSpan? grace = null);
}

/// <summary>A program among a plugin's: its id, parent, name, command line, memory in use and CPU time so far.</summary>
public sealed record PluginProcessInfo(int Pid, int ParentPid, string Name, string CommandLine, long MemoryBytes, double CpuSeconds, DateTime Started);

/// <summary>How a plugin's window opens and is kept.</summary>
public sealed class PluginWindowOptions
{
    public double Width { get; init; } = 760;
    public double Height { get; init; } = 560;
    /// <summary>False: it opens without taking the keyboard from whatever has it (a game being played, say).</summary>
    public bool Activate { get; init; } = true;
    /// <summary>A window of its own, with its own taskbar entry, rather than one that stays over avamux's main window and minimizes with it.</summary>
    public bool Standalone { get; init; }
    /// <summary>Kept above other windows.</summary>
    public bool Topmost { get; init; }
    /// <summary>
    /// A part of the screens to keep away from, in pixels (where a full-screen game is): the window opens on a screen
    /// that does not overlap it, when there is one. A remembered place there is not used either.
    /// </summary>
    public PluginRect? AwayFrom { get; init; }
    /// <summary>Keeps its size and place under this name, between runs too.</summary>
    public string? RememberAs { get; init; }
}

/// <summary>A rectangle in screen pixels.</summary>
public readonly record struct PluginRect(int X, int Y, int Width, int Height)
{
    public bool Overlaps(PluginRect o) => X < o.X + o.Width && o.X < X + Width && Y < o.Y + o.Height && o.Y < Y + Height;
}
