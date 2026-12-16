using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avamux.Core.Keys;

namespace Avamux.Views;

/// <summary>One of the choices a command that needs one offers (a terminal profile, a repository, a wiki page).</summary>
public sealed record PickItem(string Title, object? Value, string? Detail = null, Geometry? Icon = null);

/// <summary>
/// Where a command is run from: the window the palette or which-key panel was opened over (the main window, a wiki or
/// terminal window, a Repositories window), what had the keyboard there, and the choice made when it asked for one.
/// Commands act on that window: "split right" in a detached wiki window splits that window's wiki.
/// </summary>
public sealed class CommandContext(Window window, IInputElement? focused = null, NativeWebView? web = null)
{
    public Window Window { get; } = window;
    public IInputElement? Focused { get; } = focused;
    public NativeWebView? WebView { get; } = web;
    public PickItem? Picked { get; set; }

    public static MainWindow? Main => Ui.Main;

    /// <summary>The page in front of the window: the main window's page, or what a page window holds.</summary>
    public string? PageKey => Window switch
    {
        MainWindow m => m.CurrentPage,
        WikiWindow => "wiki",
        TerminalWindow => "terminals",
        RepositoriesWindow => "repositories",
        _ => null,
    };

    /// <summary>The wiki the command is for, brought to the front (in the main window, the Wiki page is shown).</summary>
    public WikiPage? Wiki()
    {
        if (Window is WikiWindow w) return w.Page;
        if (Main is not { } main) return null;
        if (main.CurrentPage != "wiki") main.Navigate("wiki");
        return main.Page<WikiPage>("wiki");
    }

    /// <summary>The terminals the command is for, brought to the front.</summary>
    public TerminalsPage? Terminals()
    {
        if (Window is TerminalWindow w) return w.Page;
        if (Main is not { } main) return null;
        if (main.CurrentPage != "terminals") main.Navigate("terminals");
        return main.Terminals;
    }

    /// <summary>The Repositories page the command is for (a Repositories window's own, else the main window's), not brought to the front.</summary>
    public RepositoriesPage? Repositories() =>
        Window is RepositoriesWindow w ? w.Page : Main?.Page<RepositoriesPage>("repositories");

    /// <summary>Shows a page of the main window, bringing it to the front.</summary>
    public static void Go(string page)
    {
        if (Main is not { } main) return;
        main.Activate();
        main.Navigate(page);
        main.FocusPage();
    }
}

/// <summary>
/// Something avamux can do, for the command palette and the which-key panel (and, later, shortcuts): one list for all
/// of them, so they always offer the same things. <see cref="Keys"/> is its built-in which-key path.
/// </summary>
public sealed class AppCommand
{
    /// <summary>Stable: "wiki.split.right", "page.data". The key file names commands by it.</summary>
    public required string Id { get; init; }
    public required string Title { get; init; }
    /// <summary>What it belongs to, shown beside it in the palette ("Wiki", "Go to").</summary>
    public required string Topic { get; init; }
    public Geometry? Icon { get; init; }
    public required Func<CommandContext, Task> Run { get; init; }
    /// <summary>The built-in which-key path ("w v").</summary>
    public string? Keys { get; init; }
    /// <summary>A plugin's wish for a path, used when nothing else has it.</summary>
    public string? Suggested { get; init; }
    /// <summary>Without a path of its own, it gets a free letter under this group (custom pages under "g").</summary>
    public string? AutoUnder { get; init; }
    /// <summary>The page this is an action of ("wiki"), for the "." group.</summary>
    public string? Page { get; init; }
    /// <summary>More words the palette finds it by.</summary>
    public string[] Words { get; init; } = [];
    /// <summary>Keeps the which-key panel on its group afterwards, to press again (next, previous).</summary>
    public bool Repeat { get; init; }
    /// <summary>Why it can't run now (shown dimmed, with this as the reason), or null when it can.</summary>
    public Func<CommandContext, string?>? Disabled { get; init; }
    /// <summary>The choices it needs, or null when it needs none right now. The one picked is in <see cref="CommandContext.Picked"/>.</summary>
    public Func<CommandContext, IReadOnlyList<PickItem>?>? Pick { get; init; }
    /// <summary>What the list of choices asks ("Which profile?").</summary>
    public string? PickTitle { get; init; }
    /// <summary>Not in the palette at all (a which-key step that means nothing on its own).</summary>
    public bool HiddenInPalette { get; init; }
    /// <summary>Opens a window of its own that takes the keyboard (the palette): the window it was asked from isn't brought forward first.</summary>
    public bool OpensWindow { get; init; }
    /// <summary>Works in the which-key panel but isn't listed there (a second key for the same thing).</summary>
    public bool HiddenInPanel { get; init; }

    public static AppCommand Of(string id, string title, string topic, Geometry? icon, string? keys, Action<CommandContext> run, string? page = null) =>
        new() { Id = id, Title = title, Topic = topic, Icon = icon, Keys = keys, Page = page, Run = c => { run(c); return Task.CompletedTask; } };

    public static AppCommand Async(string id, string title, string topic, Geometry? icon, string? keys, Func<CommandContext, Task> run, string? page = null) =>
        new() { Id = id, Title = title, Topic = topic, Icon = icon, Keys = keys, Page = page, Run = run };
}

/// <summary>Every command avamux has right now (built in, pages, plugins), and the which-key map over them.</summary>
public static class CommandCatalog
{
    /// <summary>Names of the built-in groups of keys.</summary>
    public static readonly IReadOnlyDictionary<string, string> GroupNames = new Dictionary<string, string>
    {
        ["g"] = "Go to page", ["t"] = "Terminals", ["w"] = "Wiki", ["w g"] = "Wiki git", ["r"] = "Repositories",
        ["a"] = "AI", ["s"] = "Search", ["o"] = "Open, options and windows", ["r v"] = "Show",
        ["e"] = "Events", ["W"] = "Watching", ["b"] = "Dashboard", ["l"] = "Logs", ["S"] = "Settings", ["c"] = "Caffeine",
        ["y"] = "System", ["i"] = "C# Interactive", ["G"] = "Git Activity", ["A"] = "AI Workloads", ["B"] = "Browser panes",
        ["d"] = "Data", ["k"] = "Dock", ["p"] = "Ports", ["u"] = "Startup",
        ["f"] = "Focus", ["n"] = "Notifications", ["m"] = "Merge", ["w m"] = "Format", ["w M"] = "Move the tab", ["w c"] = "Close tabs",
    };

    /// <summary>The group of keys the "." key opens for a page: its actions.</summary>
    public static readonly IReadOnlyDictionary<string, string> PageGroups = new Dictionary<string, string>
    {
        ["terminals"] = "t", ["wiki"] = "w", ["repositories"] = "r", ["chat"] = "a", ["search"] = "s",
        ["events"] = "e", ["watching"] = "W", ["dashboard"] = "b", ["logs"] = "l", ["settings"] = "S", ["caffeine"] = "c",
        ["system"] = "y", ["interactive"] = "i", ["activity"] = "G", ["workloads"] = "A",
    };

    public static List<AppCommand> All()
    {
        var list = new List<AppCommand>();
        list.AddRange(BuiltInCommands.Pages());
        list.AddRange(BuiltInCommands.Actions());
        // Plugins' actions: a path they ask for when it is free, else a free letter beside it.
        foreach (var (plugin, action) in App.Services.Plugins.Actions())
        {
            var keys = Avamux.Core.Keys.KeyPath.Normalize(action.Keys);
            list.Add(new AppCommand
            {
                Id = $"plugin.{plugin.Id}.{action.Id}", Title = action.Title, Topic = action.Topic.Length > 0 ? action.Topic : plugin.Name,
                Icon = Icons.Resolve(action.Icon) ?? Icons.Puzzle, Suggested = keys, AutoUnder = keys is not null && keys.Contains(' ') ? keys[..keys.LastIndexOf(' ')] : null,
                Page = action.Page is { Length: > 0 } page ? Avamux.Core.Plugins.PluginService.PageKeyPrefix + page : null, Words = [.. action.Words],
                Run = _ => action.Run(),
            });
        }
        // One of each id: the first wins.
        var seen = new HashSet<string>();
        return list.Where(c => seen.Add(c.Id)).ToList();
    }

    public static AppCommand? Find(string id) => All().FirstOrDefault(c => c.Id == id);

    /// <summary>The which-key map over <paramref name="all"/> (every command when null), with the user's key file.</summary>
    public static KeyMap Map(IReadOnlyList<AppCommand>? all = null)
    {
        all ??= All();
        var services = App.Services;
        var auto = new Dictionary<string, string>(services.Ui.Data.WhichKeyAuto);
        var requests = all.Select(c => new KeyRequest(c.Id, c.Title, c.Keys, c.Suggested, c.AutoUnder)).ToList();
        var map = KeyMap.Build(requests, services.Keys.Current, GroupNames, auto);
        // Letters given to new pages are kept, so they stay put when more come.
        if (auto.Count != services.Ui.Data.WhichKeyAuto.Count || auto.Any(p => services.Ui.Data.WhichKeyAuto.GetValueOrDefault(p.Key) != p.Value))
        {
            foreach (var (k, v) in auto) services.Ui.Data.WhichKeyAuto[k] = v;
            services.Ui.SaveSoon();
        }
        return map;
    }

    /// <summary>The group of keys "." opens for the page in front, or null when it has none.</summary>
    public static KeyNode? PageGroup(CommandContext ctx, KeyMap map, IReadOnlyList<AppCommand> all)
    {
        if (ctx.PageKey is not { } page) return null;
        if (PageGroups.TryGetValue(page, out var path) && map.Root.Walk(path.Split(' ')) is { IsGroup: true } g) return g;
        // A plugin's page: the group its first command with a key is in.
        foreach (var c in all.Where(c => c.Page == page))
            if (map.PathOf(c.Id) is { } p && p.Contains(' ') && map.Root.Walk(p[..p.LastIndexOf(' ')].Split(' ')) is { IsGroup: true } pg) return pg;
        return null;
    }

    /// <summary>
    /// Closes the palette or panel (<paramref name="close"/>) and runs <paramref name="run"/> once the window it was
    /// opened over has the keyboard again. Run straight away, a window or dialog the command opens (the palette, "New
    /// page…") would not get the keys: X11 hands the focus back to the owner of the window that closed after the new
    /// one asked for it.
    /// </summary>
    public static void WhenActive(Window owner, Action close, Action run)
    {
        var started = false;
        void Start()
        {
            if (started) return;
            started = true;
            owner.Activated -= OnActivated;
            run();
        }
        void OnActivated(object? s, EventArgs e) => Dispatcher.UIThread.Post(Start);
        owner.Activated += OnActivated;
        close();
        if (owner.IsActive || !owner.IsVisible) Dispatcher.UIThread.Post(Start);
        else
        {
            owner.Activate();
            DispatcherTimer.RunOnce(Start, TimeSpan.FromMilliseconds(400));
        }
    }

    /// <summary>Runs a command (with its choice already in <paramref name="ctx"/> when it needed one); failures become a toast.</summary>
    /// <param name="activate">Bring the window it was asked from back to the front first (not while the which-key panel stays open to repeat it).</param>
    public static async Task RunAsync(AppCommand command, CommandContext ctx, bool activate = true)
    {
        if (command.Disabled?.Invoke(ctx) is { } why) { Ui.Toast(ctx.Window, command.Title, why); return; }
        // The window it was asked from comes back to the front (the palette or panel had the keyboard).
        if (activate && !command.OpensWindow && ctx.Window.IsVisible && !ctx.Window.IsActive) ctx.Window.Activate();
        try { await command.Run(ctx); }
        catch (Exception ex)
        {
            Avamux.Core.Logging.Log.Warn("commands", $"{command.Id} failed: {ex.Message}");
            Ui.Toast(ctx.Window, command.Title, ex.Message);
        }
    }
}
