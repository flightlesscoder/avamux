using Avalonia.Controls;
using Avalonia.Media;
using Avamux.Browser;
using Avamux.Core;

namespace Avamux.Views;

/// <summary>
/// The actions of the other pages, each under the same letter that goes to the page after g (g e shows Events; e n
/// adds an event), plus the browser panes (B) and the windows (o).
/// </summary>
internal static partial class BuiltInCommands
{
    /// <summary>An action of a page of the main window: the page is shown first, then <paramref name="run"/> acts on it.</summary>
    private static AppCommand P<T>(string page, string topic, string id, string title, string keys, Func<T, Task> run, Geometry? icon = null, bool repeat = false, string[]? words = null,
        Func<CommandContext, string?>? disabled = null) where T : Control => new()
    {
        Id = id, Title = title, Topic = topic, Icon = icon, Keys = keys, Page = page, Repeat = repeat, Words = words ?? [], Disabled = disabled,
        Run = _ =>
        {
            CommandContext.Go(page);
            return CommandContext.Main?.Page<T>(page) is { } p ? run(p) : Task.CompletedTask;
        },
    };

    private static AppCommand P<T>(string page, string topic, string id, string title, string keys, Action<T> run, Geometry? icon = null, bool repeat = false, string[]? words = null) where T : Control =>
        P<T>(page, topic, id, title, keys, p => { run(p); return Task.CompletedTask; }, icon, repeat, words, null);

    private static IEnumerable<AppCommand> PageActions() =>
    [
        .. Events(), .. Watching(), .. Dashboard(), .. Logs(), .. SettingsPage(), .. Caffeine(), .. SystemPage(), .. Interactive(),
        .. Activity(), .. Chat(), .. Workloads(), .. RepositoryViews(), .. MoreTerminals(), .. MoreWiki(),
    ];

    // ---- events (e) ----

    private static IEnumerable<AppCommand> Events() =>
    [
        P<EventsPage>("events", "Events", "events.new", "New Event…", "e n", p => p.NewEvent(), Icons.Plus, words: ["calendar"]),
        P<EventsPage>("events", "Events", "events.task", "Schedule a Script…", "e s", p => p.NewTask(), Icons.Plus, words: ["task"]),
        P<EventsPage>("events", "Events", "events.timer", "Start a Timer…", "e t", p => p.StartTimer(), Icons.Play, words: ["countdown"]),
        P<EventsPage>("events", "Events", "events.next", "Next Month, Week or Day", "e ]", p => p.StepView(1), Icons.ChevronRight, repeat: true),
        P<EventsPage>("events", "Events", "events.previous", "Previous Month, Week or Day", "e [", p => p.StepView(-1), Icons.ChevronLeft, repeat: true),
        P<EventsPage>("events", "Events", "events.today", "Today", "e T", p => p.GoToday(), Icons.CalendarToday),
        P<EventsPage>("events", "Events", "events.month", "Month View", "e m", p => p.ShowView("month"), Icons.CalendarClock),
        P<EventsPage>("events", "Events", "events.week", "Week View", "e w", p => p.ShowView("week"), Icons.CalendarClock),
        P<EventsPage>("events", "Events", "events.day", "Day View", "e d", p => p.ShowView("day"), Icons.CalendarClock),
        new()
        {
            Id = "events.find", Title = "Find an Event…", Topic = "Events", Icon = Icons.Magnify, Keys = "e f", Page = "events", PickTitle = "Which event?",
            Pick = _ => App.Services.Events.Items.OrderBy(e => e.Title, StringComparer.OrdinalIgnoreCase).Select(e => new PickItem(e.Title, e.Id, e.Kind.ToString())).ToList(),
            Run = c =>
            {
                if (c.Picked?.Value is not string id) return Task.CompletedTask;
                CommandContext.Go("events");
                CommandContext.Main?.Page<EventsPage>("events")?.Reveal(id);
                return Task.CompletedTask;
            },
        },
    ];

    // ---- watching (W) ----

    private static List<PickItem> AllWatches() =>
        App.Services.Watches.Items.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase).Select(w => new PickItem(w.Name, w, w.Kind, Icons.Eye)).ToList();

    private static IEnumerable<AppCommand> Watching() =>
    [
        P<WatchingPage>("watching", "Watching", "watching.add", "Add a Watch…", "W n", p => p.AddWatch(), Icons.Plus),
        new()
        {
            Id = "watching.checkAll", Title = "Check Every Watch Now", Topic = "Watching", Icon = Icons.Refresh, Keys = "W c", Page = "watching",
            Run = async c => { Ui.Toast(c.Window, "Checking every watch…"); await App.Services.Watches.CheckAllAsync(); },
        },
        new()
        {
            Id = "watching.checkOne", Title = "Check a Watch Now…", Topic = "Watching", Icon = Icons.Refresh, Keys = "W C", Page = "watching", PickTitle = "Which watch?",
            Pick = _ => AllWatches(),
            Run = async c => { if (c.Picked?.Value is Avamux.Core.Watching.WatchItem w) await App.Services.Watches.CheckAsync(w); },
        },
        new()
        {
            Id = "watching.find", Title = "Find a Watch…", Topic = "Watching", Icon = Icons.Magnify, Keys = "W f", Page = "watching", PickTitle = "Which watch?",
            Pick = _ => AllWatches(),
            Run = c =>
            {
                if (c.Picked?.Value is not Avamux.Core.Watching.WatchItem w) return Task.CompletedTask;
                CommandContext.Go("watching");
                CommandContext.Main?.Page<WatchingPage>("watching")?.Select(w.Id);
                return Task.CompletedTask;
            },
        },
        new()
        {
            Id = "watching.open", Title = "Open a Watch's Link…", Topic = "Watching", Icon = Icons.OpenInNew, Keys = "W o", Page = "watching", PickTitle = "Which watch?",
            Pick = _ => App.Services.Watches.Items.Where(w => w.EffectiveLink is { Length: > 0 }).OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
                .Select(w => new PickItem(w.Name, w.EffectiveLink, w.EffectiveLink, Icons.OpenInNew)).ToList(),
            Run = c => { if (c.Picked?.Value is string link) Shell.Open(link); return Task.CompletedTask; },
        },
        P<WatchingPage>("watching", "Watching", "watching.edit", "Edit the Watch Shown…", "W e", p => p.EditSelected(), Icons.Pencil),
    ];

    // ---- dashboard (b) ----

    private static IEnumerable<AppCommand> Dashboard() =>
    [
        P<DashboardPage>("dashboard", "Dashboard", "dashboard.reload", "Reload the Dashboard", "b r", p => p.Reload(), Icons.Refresh),
        P<DashboardPage>("dashboard", "Dashboard", "dashboard.devtools", "Developer Tools", "b d", p => p.OpenDevTools(), Icons.Bug),
        P<DashboardPage>("dashboard", "Dashboard", "dashboard.sources", "Extra Sources", "b s", p => p.ToggleSources(), Icons.Cog, words: ["css", "javascript"]),
        AppCommand.Of("dashboard.browser", "Open the Dashboard in the Browser", "Dashboard", Icons.OpenInNew, "b o", _ => Shell.Open(App.Services.Web.DashboardUrl), "dashboard"),
        AppCommand.Of("dashboard.folder", "Open the Dashboard Folder", "Dashboard", Icons.FolderOpen, "b f", _ => Shell.Open(App.Services.Dashboard.Root), "dashboard"),
        AppCommand.Of("dashboard.edit", "Edit the Dashboard", "Dashboard", Icons.Pencil, "b e", c => Ui.Try(c.Window, () => Ui.OpenInEditor(App.Services.Dashboard.Root)), "dashboard"),
    ];

    // ---- logs (l) ----

    private static IEnumerable<AppCommand> Logs() =>
    [
        P<LogsPage>("logs", "Logs", "logs.reload", "Reload the Log", "l r", p => p.ReloadShown(), Icons.Refresh),
        AppCommand.Of("logs.folder", "Open the Logs Folder", "Logs", Icons.FolderOpen, "l f", _ => Shell.Open(App.Services.Paths.LogsDir), "logs"),
        AppCommand.Of("logs.retention", "Apply the Retention Limits Now", "Logs", Icons.Delete, "l a", c =>
        {
            var n = App.Services.Logs.ApplyRetention();
            Ui.Toast(c.Window, "Retention applied", $"Removed {n} file(s).");
        }, "logs"),
    ];

    // ---- settings (S) ----

    /// <summary>The key file, made with a short example first when there is none.</summary>
    private static string KeyFile()
    {
        var file = App.Services.Keys.MainFile;
        if (!File.Exists(file))
            File.WriteAllText(file, """
            {
              // Which-key: keys with spaces between them → the action (avamux action list). null takes a key away.
              "sequences": {
              },
              // Names for groups of keys.
              "groups": {
              }
            }

            """);
        return file;
    }

    private static IEnumerable<AppCommand> SettingsPage() =>
    [
        P<Views.SettingsPage>("settings", "Settings", "settings.find", "Find a Setting", "S f", p => p.Find(""), Icons.Magnify),
        P<Views.SettingsPage>("settings", "Settings", "settings.hotkeys", "Hotkeys", "S h", p => { p.Find(""); p.ShowSection("hotkeys"); }, Icons.Key, words: ["shortcuts", "keyboard"]),
        AppCommand.Of("settings.themeEditor", "Theme Editor", "Settings", Icons.Palette, "S t", c => ThemeEditorWindow.Open(c.Window), "settings"),
        AppCommand.Of("settings.keyFile", "Edit the Key File", "Settings", Icons.Key, "S k", c => Ui.Try(c.Window, () => Ui.OpenInEditor(KeyFile())), "settings"),
        AppCommand.Of("settings.files", "Open the Settings Folder", "Settings", Icons.FolderOpen, "S o", _ => Shell.Open(App.Services.Paths.HomeDir), "settings"),
    ];

    // ---- caffeine (c) ----

    private static IEnumerable<AppCommand> Caffeine() =>
    [
        AppCommand.Of("caffeine.on", "Keep Awake", "Caffeine", Icons.Coffee, "c a", c => { App.Services.Caffeine.Indefinite(); Ui.Toast(c.Window, "Caffeine is on", "Until you turn it off."); }, "caffeine"),
        AppCommand.Of("caffeine.off", "Let It Sleep (Caffeine Off)", "Caffeine", Icons.Coffee, "c x", c => { App.Services.Caffeine.Off(); Ui.Toast(c.Window, "Caffeine is off"); }, "caffeine"),
        AppCommand.Of("caffeine.terminals", "Keep Awake While Terminals Are Busy", "Caffeine", Icons.Console, "c t", c => { App.Services.Caffeine.WhileTerminalsBusy(); Ui.Toast(c.Window, "Caffeine watches the terminals"); }, "caffeine"),
        new()
        {
            Id = "caffeine.for", Title = "Keep Awake for a While…", Topic = "Caffeine", Icon = Icons.Coffee, Keys = "c f", Page = "caffeine", PickTitle = "For how long?",
            Pick = _ => new[] { ("15 minutes", 15), ("30 minutes", 30), ("1 hour", 60), ("2 hours", 120), ("4 hours", 240), ("8 hours", 480) }
                .Select(x => new PickItem(x.Item1, x.Item2)).ToList(),
            Run = c =>
            {
                if (c.Picked?.Value is not int minutes) return Task.CompletedTask;
                App.Services.Caffeine.For(TimeSpan.FromMinutes(minutes));
                Ui.Toast(c.Window, "Caffeine is on", "For " + c.Picked.Title + ".");
                return Task.CompletedTask;
            },
        },
    ];

    // ---- system (y) ----

    private static IEnumerable<AppCommand> SystemPage() =>
    [
        P<Views.SystemPage>("system", "System", "system.processes", "Processes by CPU", "y p", p => p.OpenPart("processes:cpu"), Icons.Chip),
        P<Views.SystemPage>("system", "System", "system.memory", "Processes by Memory", "y m", p => p.OpenPart("processes:memory"), Icons.Chip),
        P<Views.SystemPage>("system", "System", "system.overview", "Overview", "y o", p => p.ShowCards(), Icons.Monitor),
        P<Views.SystemPage>("system", "System", "system.scan", "Map a Folder's Space…", "y s", p => p.ScanFolder(), Icons.Treemap, words: ["disk", "scan"]),
    ];

    // ---- C# Interactive (i) ----

    private static IEnumerable<AppCommand> Interactive() =>
    [
        P<Avamux.Scripting.InteractivePage>("interactive", "C# Interactive", "interactive.clear", "Empty the Screen", "i l", p => p.ClearScreen(), Icons.Close),
        P<Avamux.Scripting.InteractivePage>("interactive", "C# Interactive", "interactive.reset", "Reset (Forget Every Variable)", "i r", p => p.ResetSession(), Icons.Refresh),
        P<Avamux.Scripting.InteractivePage>("interactive", "C# Interactive", "interactive.stop", "Stop the Running Code", "i x", p => p.StopRunning(), Icons.Stop),
        P<Avamux.Scripting.InteractivePage>("interactive", "C# Interactive", "interactive.copy", "Copy Everything", "i y", p => p.CopyAll(), Icons.ContentCopy),
    ];

    // ---- Git Activity (G) ----

    private static IEnumerable<AppCommand> Activity() =>
    [
        AppCommand.Of("activity.read", "Read Every Repository Now", "Git Activity", Icons.Refresh, "G r", c => { _ = App.Services.Activity.ScanAsync(); Ui.Toast(c.Window, "Git Activity is reading"); }, "activity"),
        AppCommand.Of("activity.stop", "Stop Reading", "Git Activity", Icons.Stop, "G x", _ => App.Services.Activity.Cancel(), "activity"),
        P<GitActivityPage>("activity", "Git Activity", "activity.settings", "Git Activity Settings", "G s", p => p.ShowSettings(true), Icons.Cog),
        P<GitActivityPage>("activity", "Git Activity", "activity.figures", "The Figures", "G f", p => p.ShowSettings(false), Icons.ChartLine),
    ];

    // ---- AI Chat (more of a) ----

    private static IEnumerable<AppCommand> Chat()
    {
        AppCommand C(string id, string title, string keys, Func<ChatPage, Task> run, Geometry? icon) =>
            P<ChatPage>("chat", "AI", id, title, keys, run, icon, disabled: ChatOff);
        return
        [
            C("ai.chat.model", "Choose the Model…", "a m", p => p.ChooseModel(), Icons.Robot),
            C("ai.chat.stop", "Stop the Reply", "a x", p => p.StopReply(), Icons.Stop),
            C("ai.chat.rename", "Rename the Chat…", "a r", p => p.RenameCurrent(), Icons.Pencil),
            C("ai.chat.attach", "Attach Files…", "a A", p => p.AttachFiles(), Icons.Paperclip),
            new()
            {
                Id = "ai.chat.find", Title = "Find a Chat…", Topic = "AI", Icon = Icons.Forum, Keys = "a f", Page = "chat", PickTitle = "Which chat?", Disabled = ChatOff,
                Pick = _ => App.Services.Ai.Chats.List().Select(x => new PickItem(x.Title.Length > 0 ? x.Title : "(untitled)", x.Id)).ToList(),
                Run = c =>
                {
                    if (c.Picked?.Value is not string id) return Task.CompletedTask;
                    CommandContext.Go("chat");
                    CommandContext.Main?.Page<ChatPage>("chat")?.Open(id);
                    return Task.CompletedTask;
                },
            },
        ];
    }

    // ---- AI Workloads (A) ----

    private static string? WorkloadsOff(CommandContext _) => App.Services.Config.Settings.Ai.Workloads ? null : "AI Workloads is switched off (Settings → AI Workloads).";

    private static IEnumerable<AppCommand> Workloads() =>
        new[] { ("running", "Running", "r"), ("profiles", "Profiles", "p"), ("tasks", "Tasks", "t"), ("models", "Models", "m") }
            .Select(x => P<WorkloadsPage>("workloads", "AI Workloads", "workloads." + x.Item1, x.Item2, "A " + x.Item3,
                p => { p.OpenPart(x.Item1); return Task.CompletedTask; }, Icons.Server, disabled: WorkloadsOff));

    // ---- repositories: which list (r v) ----

    private static IEnumerable<AppCommand> RepositoryViews() =>
        new[] { ("changes", "Changes", "c"), ("history", "History", "h"), ("branches", "Branches", "b"), ("pullRequests", "Pull Requests", "p") }
            .Select(x => new AppCommand
            {
                Id = "repo.show." + x.Item1, Title = "Show " + x.Item2, Topic = "Repositories", Icon = Icons.SourceBranch, Keys = "r v " + x.Item3, Page = "repositories",
                Run = c =>
                {
                    if (c.Window is not RepositoriesWindow) CommandContext.Go("repositories");
                    c.Repositories()?.ShowTab(x.Item1);
                    return Task.CompletedTask;
                },
            });

    // ---- more for terminals and the wiki ----

    private static IEnumerable<AppCommand> MoreTerminals() =>
    [
        new()
        {
            Id = "terminal.window", Title = "Move the Tab to a New Window", Topic = "Terminals", Icon = Icons.OpenInNew, Keys = "t W", Page = "terminals", Words = ["detach"],
            Run = c =>
            {
                if (c.Terminals() is { SelectedId: { } id } page)
                {
                    if (c.Window is TerminalWindow) TerminalLayout.MoveToMain(id);
                    else TerminalLayout.OpenWindow(id, c.Window);
                }
                return Task.CompletedTask;
            },
        },
    ];

    private static IEnumerable<AppCommand> MoreWiki() =>
    [
        WAsync("delete", "Delete the Page…", "D", p => p.DeleteCurrent(), Icons.Delete),
    ];

    // ---- browser panes (B) ----

    /// <summary>The browser pane a command is for: the one with the keyboard, else the one beside the terminal tab in front.</summary>
    private static BrowserSurface? Surface(CommandContext c)
    {
        if ((c.WebView as Avalonia.Visual ?? c.Focused as Avalonia.Visual) is { } v && Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<BrowserSurface>(v, true) is { } own) return own;
        var tab = c.Window is TerminalWindow tw ? tw.Page.SelectedId : CommandContext.Main?.Terminals.SelectedId;
        return BrowserHost.Instance.ActiveFor(tab);
    }

    private static AppCommand Br(string id, string title, string keys, string action, Geometry? icon = null, bool repeat = false, string[]? words = null) => new()
    {
        Id = "browser." + id, Title = title, Topic = "Browser panes", Icon = icon ?? Icons.Web, Keys = "B " + keys, Repeat = repeat, Words = words ?? [],
        Disabled = c => Surface(c) is null ? "There is no browser pane here (B n opens one beside the terminal tab)." : null,
        Run = c => { Surface(c)?.Act(action); return Task.CompletedTask; },
    };

    private static IEnumerable<AppCommand> Browser() =>
    [
        new()
        {
            Id = "browser.new", Title = "New Browser Pane", Topic = "Browser panes", Icon = Icons.Plus, Keys = "B n",
            Run = c =>
            {
                if (c.Terminals() is { SelectedId: { } tab }) BrowserDock.NewTab(tab);
                return Task.CompletedTask;
            },
        },
        new()
        {
            Id = "browser.toggle", Title = "Show or Hide the Browser", Topic = "Browser panes", Icon = Icons.Web, Keys = "B b",
            Run = c => { c.Terminals()?.ToggleBrowserPane(); return Task.CompletedTask; },
        },
        Br("address", "Go to the Address Bar", "a", "address", Icons.Magnify, words: ["url"]),
        Br("reload", "Reload", "r", "reload", Icons.Refresh),
        Br("hardReload", "Reload, Ignoring the Cache", "R", "hardreload", Icons.Refresh),
        Br("back", "Back", "h", "back", Icons.ArrowLeft, repeat: true),
        Br("forward", "Forward", "l", "forward", Icons.ArrowRight, repeat: true),
        Br("zoomIn", "Zoom In", "+", "zoomin", Icons.Plus, repeat: true),
        Br("zoomOut", "Zoom Out", "-", "zoomout", Icons.MinusCircle, repeat: true),
        Br("zoomReset", "Actual Size", "0", "zoomreset"),
        Br("devtools", "Developer Tools", "d", "devtools", Icons.Bug, words: ["inspector"]),
        Br("pick", "Pick an Element (Design Mode)", "p", "pick", Icons.HandPointing),
        Br("copyAddress", "Copy the Address", "y", "copyaddress", Icons.ContentCopy),
        Br("external", "Open in the System Browser", "o", "external", Icons.OpenInNew),
        new()
        {
            Id = "browser.statusBar", Title = "Show or Hide the Link Status Bar", Topic = "Browser panes", Icon = Icons.Web, Keys = "B s", Words = ["hover", "link", "url", "status"],
            Run = _ =>
            {
                var on = App.Services.Config.Settings.Browser.StatusBar;
                App.Services.Config.Set("browser.statusBar", System.Text.Json.Nodes.JsonValue.Create(!on));
                return Task.CompletedTask;
            },
        },
        new()
        {
            Id = "browser.close", Title = "Close the Browser Pane", Topic = "Browser panes", Icon = Icons.Close, Keys = "B x",
            Disabled = c => Surface(c) is null ? "There is no browser pane here." : null,
            Run = c => { if (Surface(c) is { } s) BrowserHost.Instance.Close(s.Id); return Task.CompletedTask; },
        },
    ];

    // ---- windows (under o) ----

    /// <summary>avamux's own windows that can be stepped through (not the palette or the which-key panel).</summary>
    private static List<Window> StepWindows() =>
        ((Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Windows ?? [])
            .Where(w => w.IsVisible && w is not CommandPaletteWindow and not WhichKeyWindow && w.ShowInTaskbar).ToList();

    private static void StepWindow(CommandContext c, int by)
    {
        var list = StepWindows();
        if (list.Count < 2) return;
        var i = Math.Max(0, list.IndexOf(c.Window));
        var next = list[((i + by) % list.Count + list.Count) % list.Count];
        if (next.WindowState == WindowState.Minimized) next.WindowState = WindowState.Normal;
        next.Activate();
    }

    private static IEnumerable<AppCommand> Windows() =>
    [
        AppCommand.Of("window.minimize", "Minimize the Window", "Window", Icons.WindowMinimize, "o m", c => c.Window.WindowState = WindowState.Minimized),
        AppCommand.Of("window.maximize", "Maximize or Restore the Window", "Window", Icons.WindowMaximize, "o M", c =>
            c.Window.WindowState = c.Window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized),
        AppCommand.Of("window.fullScreen", "Full Screen On or Off", "Window", Icons.WindowMaximize, "o F", c =>
            c.Window.WindowState = c.Window.WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen),
        new()
        {
            Id = "window.close", Title = "Close This Window", Topic = "Window", Icon = Icons.Close, Keys = "o w",
            Disabled = c => c.Window is MainWindow ? "This is the main window." : null,
            Run = c => { c.Window.Close(); return Task.CompletedTask; },
        },
        new()
        {
            Id = "window.next", Title = "Next avamux Window", Topic = "Window", Icon = Icons.ChevronRight, Keys = "o ]",
            Run = c => { StepWindow(c, 1); return Task.CompletedTask; },
        },
        new()
        {
            Id = "window.previous", Title = "Previous avamux Window", Topic = "Window", Icon = Icons.ChevronLeft, Keys = "o [",
            Run = c => { StepWindow(c, -1); return Task.CompletedTask; },
        },
    ];
}
