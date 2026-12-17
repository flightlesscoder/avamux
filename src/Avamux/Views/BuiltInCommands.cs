using System.Text.Json.Nodes;
using Avamux.Core.Repos;
using Avamux.Core.Terminal;

namespace Avamux.Views;

/// <summary>
/// avamux's own commands, with their which-key paths. Topics first: g goes to a page, t is terminals, w the wiki, r
/// repositories, a AI, s search, o options; every page lives under g.
/// </summary>
internal static partial class BuiltInCommands
{
    /// <summary>The letter under g for each page that has one of its own; other pages get a free one.</summary>
    private static readonly Dictionary<string, string> PageKeys = new()
    {
        ["terminals"] = "t", ["search"] = "s", ["settings"] = "S", ["wiki"] = "w", ["watching"] = "W", ["events"] = "e",
        ["dashboard"] = "b", ["logs"] = "l", ["repositories"] = "r", ["activity"] = "g", ["interactive"] = "i", ["caffeine"] = "c",
        ["system"] = "y", ["chat"] = "a", ["workloads"] = "A",
        ["plugin:data"] = "d", ["plugin:dock"] = "k", ["plugin:ports"] = "p", ["plugin:startup"] = "u", ["plugin:avim"] = "v",
    };

    /// <summary>The command id of going to a page: page.terminals, page.plugin.data, page.custom.&lt;id&gt;.</summary>
    public static string PageId(string key) => "page." + key.Replace(':', '.');

    public static IEnumerable<AppCommand> Pages()
    {
        if (Ui.Main is not { } main) yield break;
        foreach (var (key, label, icon) in main.Destinations())
        {
            var own = PageKeys.TryGetValue(key, out var letter);
            yield return new AppCommand
            {
                Id = PageId(key), Title = label, Topic = "Go to", Icon = icon, Words = ["page", "go"],
                Keys = own ? "g " + letter : null, AutoUnder = own ? null : "g",
                Run = _ => { CommandContext.Go(key); return Task.CompletedTask; },
            };
        }
        yield return AppCommand.Of("page.today", "Today's Note", "Go to", Icons.CalendarToday, "g n", _ =>
        {
            // In a wiki window when that is the wiki used last (it comes to the front); otherwise the main window's.
            if (WikiPage.LastUsed is { } last && Avalonia.Controls.TopLevel.GetTopLevel(last) is WikiWindow) { main.OpenToday(); return; }
            main.Activate(); main.OpenToday(); main.FocusPage();
        });
        yield return new AppCommand
        {
            Id = "page.previous", Title = "Previous Page", Topic = "Go to", Icon = Icons.ArrowLeft, Keys = "g -", Words = ["back", "last"],
            Disabled = _ => main.PreviousPage is null ? "No page was shown before this one." : null,
            Run = _ => { if (main.PreviousPage is { } p) CommandContext.Go(p); return Task.CompletedTask; },
        };
    }

    public static IEnumerable<AppCommand> Actions() =>
        [.. Top(), .. Terminals(), .. Wiki(), .. Repositories(), .. Ai(), .. Search(), .. Options(), .. PageActions(), .. Browser(), .. Windows(), .. KeyboardActions()];

    // ---- the top level ----

    private static IEnumerable<AppCommand> Top() =>
    [
        new()
        {
            Id = "palette.search", OpensWindow = true, Title = "Search All Commands", Topic = "Palette", Icon = Icons.Magnify, Keys = "space", HiddenInPalette = true,
            Run = c => { CommandPalette.OpenPalette(c); return Task.CompletedTask; },
        },
        new()
        {
            Id = "keys.all", OpensWindow = true, Title = "All Keys", Topic = "Help", Icon = Icons.Key, Keys = "?", Words = ["which-key", "shortcuts", "help"],
            Run = c => { CommandPalette.OpenKeys(c); return Task.CompletedTask; },
        },
    ];

    // ---- terminals ----

    private const string Term = "Terminals";

    private static AppCommand T(string id, string title, string keys, Action<TerminalsPage> run, Avalonia.Media.Geometry? icon = null, bool repeat = false, string[]? words = null) => new()
    {
        Id = "terminal." + id, Title = title, Topic = Term, Icon = icon ?? Icons.Console, Keys = "t " + keys, Page = "terminals", Repeat = repeat, Words = words ?? [],
        Run = c => { if (c.Terminals() is { } page) run(page); return Task.CompletedTask; },
    };

    private static IEnumerable<AppCommand> Terminals() =>
    [
        T("new", "New Terminal", "n", p => p.NewTerminal(), Icons.Plus, words: ["tab"]),
        new()
        {
            Id = "terminal.newFromProfile", Title = "New Terminal from Profile…", Topic = Term, Icon = Icons.Plus, Keys = "t p", Page = "terminals", PickTitle = "Which profile?",
            Pick = _ => App.Services.Terminals.Profiles().Where(p => p != TerminalProfiles.Fallback).Select(p => new PickItem(p.Name, p, p.Summary)).ToList(),
            Run = c => { if (c.Picked?.Value is TerminalProfile p) c.Terminals()?.NewTerminal(p); return Task.CompletedTask; },
        },
        T("close", "Close the Pane or Tab", "x", p => p.CloseFocused(), Icons.Close),
        T("next", "Next Tab", "]", p => p.StepTab(1), Icons.ChevronRight, repeat: true),
        T("previous", "Previous Tab", "[", p => p.StepTab(-1), Icons.ChevronLeft, repeat: true),
        T("rename", "Rename the Tab…", "r", p => p.RenameSelected(), Icons.Pencil),
        new()
        {
            Id = "terminal.find", Title = "Find a Terminal…", Topic = Term, Icon = Icons.Magnify, Keys = "t f", Page = "terminals", PickTitle = "Which terminal?",
            Pick = _ => App.Services.Terminals.Sessions.Select(s => new PickItem(s.Title, s.Id, s.Cwd)).ToList(),
            Run = c =>
            {
                if (c.Picked?.Value is not string id) return Task.CompletedTask;
                if (TerminalLayout.WindowOf(id) is null) CommandContext.Go("terminals");
                App.Services.Host.SelectTerminal(id);
                return Task.CompletedTask;
            },
        },
        T("split.right", "Split Right", "v", p => p.SplitFocused(down: false), Icons.SplitRight, words: ["vertical", "side"]),
        T("split.down", "Split Down", "s", p => p.SplitFocused(down: true), Icons.SplitDown, words: ["horizontal", "below"]),
        T("focus.left", "Pane to the Left", "h", p => p.FocusNeighbour(-1, 0), Icons.ArrowLeft, repeat: true),
        T("focus.down", "Pane Below", "j", p => p.FocusNeighbour(0, 1), Icons.ArrowDown, repeat: true),
        T("focus.up", "Pane Above", "k", p => p.FocusNeighbour(0, -1), Icons.ArrowUp, repeat: true),
        T("focus.right", "Pane to the Right", "l", p => p.FocusNeighbour(1, 0), Icons.ArrowRight, repeat: true),
        T("evenOut", "Even Out the Panes", "=", p => p.EvenOutPanes()),
        T("unsplit", "Move the Pane to Its Own Tab", "m", p => p.UnsplitFocused()),
        T("browser", "Browser Beside the Tab", "b", p => p.ToggleBrowserPane(), Icons.Web, words: ["show", "hide"]),
    ];

    // ---- wiki ----

    private const string WikiTopic = "Wiki";

    private static AppCommand W(string id, string title, string keys, Action<WikiPage> run, Avalonia.Media.Geometry? icon = null, bool repeat = false, string[]? words = null) => new()
    {
        Id = "wiki." + id, Title = title, Topic = WikiTopic, Icon = icon ?? Icons.BookOpenVariant, Keys = "w " + keys, Page = "wiki", Repeat = repeat, Words = words ?? [],
        Run = c => { if (c.Wiki() is { } page) run(page); return Task.CompletedTask; },
    };

    private static AppCommand WAsync(string id, string title, string keys, Func<WikiPage, Task> run, Avalonia.Media.Geometry? icon = null, string[]? words = null) => new()
    {
        Id = "wiki." + id, Title = title, Topic = WikiTopic, Icon = icon ?? Icons.BookOpenVariant, Keys = "w " + keys, Page = "wiki", Words = words ?? [],
        Run = c => c.Wiki() is { } page ? run(page) : Task.CompletedTask,
    };

    /// <summary>A wiki git command: it acts through the active tab's Git button.</summary>
    private static AppCommand WGit(string id, string title, string key, Func<WikiGitMenu, Task> run, Avalonia.Media.Geometry? icon = null) => new()
    {
        Id = "wiki.git." + id, Title = title, Topic = "Wiki git", Icon = icon ?? Icons.SourceBranch, Keys = "w g " + key, Page = "wiki", Words = ["git"],
        Run = c => c.Wiki()?.ActiveView?.Git is { } git ? run(git) : NoTab(c),
    };

    private static Task NoTab(CommandContext c)
    {
        Ui.Toast(c.Window, "No page is open", "Open a wiki page first (w f).");
        return Task.CompletedTask;
    }

    private static List<PickItem> WikiPages() =>
        App.Services.Wiki.Pages().Order(StringComparer.OrdinalIgnoreCase).Select(p => new PickItem(p, p, null, Icons.File)).ToList();

    private static IEnumerable<AppCommand> Wiki() =>
    [
        new()
        {
            Id = "wiki.find", Title = "Find a Page…", Topic = WikiTopic, Icon = Icons.Magnify, Keys = "w f", Page = "wiki", PickTitle = "Which page?", Words = ["open"],
            Pick = _ => WikiPages(),
            Run = c => { if (c.Picked?.Value is string p) c.Wiki()?.Open(p); return Task.CompletedTask; },
        },
        new()
        {
            Id = "wiki.findInNewTab", Title = "Find a Page, in a New Tab…", Topic = WikiTopic, Icon = Icons.Magnify, Keys = "w F", Page = "wiki", PickTitle = "Which page?", Words = ["open"],
            Pick = _ => WikiPages(),
            Run = c => { if (c.Picked?.Value is string p) c.Wiki()?.OpenIn(p, WikiPlace.NewTab); return Task.CompletedTask; },
        },
        WAsync("newPage", "New Page…", "n", p => p.NewPage(), Icons.Plus),
        new()
        {
            Id = "wiki.today", Title = "Today's Note", Topic = WikiTopic, Icon = Icons.CalendarToday, Keys = "w t", Page = "wiki", Words = ["daily"],
            Run = c =>
            {
                if (c.Window is WikiWindow ww)
                    Ui.Try(ww, () => ww.Page.Open(App.Services.Wiki.EnsureDailyNote(DateTime.Now, App.Services.Config.Settings.Wiki)), "Could not open today's note");
                else if (CommandContext.Main is { } main) { main.Activate(); main.OpenToday(); }
                return Task.CompletedTask;
            },
        },
        W("save", "Save", "w", p => p.ActiveView?.SaveNow(), Icons.ContentSave),
        WAsync("rename", "Rename or Move the Page…", "r", p => p.RenameCurrent(), Icons.Pencil),
        W("tab.new", "New Tab", "T", p => p.NewTab(), Icons.Plus),
        W("tab.close", "Close the Tab", "x", p => p.CloseTab(), Icons.Close),
        W("tab.next", "Next Tab", "]", p => p.StepTab(1), Icons.ChevronRight, repeat: true),
        W("tab.previous", "Previous Tab", "[", p => p.StepTab(-1), Icons.ChevronLeft, repeat: true),
        W("back", "Back", "h", p => p.ActiveView?.GoBack(), Icons.ArrowLeft, repeat: true, words: ["history"]),
        W("forward", "Forward", "l", p => p.ActiveView?.GoForward(), Icons.ArrowRight, repeat: true, words: ["history"]),
        W("split.right", "Split Right", "v", p => p.SplitActive(down: false), Icons.SplitRight, words: ["vertical", "side"]),
        W("split.down", "Split Down", "s", p => p.SplitActive(down: true), Icons.SplitDown, words: ["horizontal", "below"]),
        W("evenOut", "Even Out Splits", "=", p => p.EvenOutSplits()),
        W("split.next", "Next Split", "j", p => { if (!p.CycleSplit(1)) Ui.Toast(p, "Only one split", "Split first (w v), or move a tab to a window (w W)."); }, Icons.ChevronRight, words: ["pane", "focus", "cycle", "window"]),
        W("split.previous", "Previous Split", "k", p => { if (!p.CycleSplit(-1)) Ui.Toast(p, "Only one split", "Split first (w v), or move a tab to a window (w W)."); }, Icons.ChevronLeft, words: ["pane", "focus", "cycle", "window"]),
        W("tab.window", "Move the Tab to a New Window", "W", p => p.MoveTabToWindow(), Icons.OpenInNew, words: ["detach"]),
        W("mode.edit", "Edit Mode", "e", p => p.SetMode(0), Icons.Pencil, words: ["editor"]),
        W("mode.both", "Edit and Preview Side by Side", "b", p => p.SetMode(1), Icons.SplitRight, words: ["split", "mode"]),
        W("mode.preview", "Preview Mode", "p", p => p.SetMode(2), Icons.Eye),
        W("editor.switch", "Switch the Tab's Editor (avim, Built-in)", "V", p =>
        {
            if (p.ActiveView is not { IsReadOnlyFile: false } view) { Ui.Toast(p, "Open a page to edit first"); return; }
            var others = App.Services.Editors.Providers().Where(e => e.Id != Core.Editing.EditorService.BuiltInId).ToList();
            if (others.Count == 0) { Ui.Toast(p, "Only the built-in editor is here", "Install and switch on avim (Settings → Plugins) for Neovim."); return; }
            view.EditorChoice = view.EditorShown == Core.Editing.EditorService.BuiltInId ? others[0].Id : Core.Editing.EditorService.BuiltInId;
            view.FocusEditor();
        }, Icons.Pencil, words: ["avim", "neovim", "nvim", "vim", "editor"]),
        W("explorer", "Show or Hide the Explorer", "E", p =>
        {
            if (p.SidebarShown && !p.IsShowingExplorer) { p.ShowPane("explorer"); return; }
            p.ToggleSidebar(null);
            if (p.SidebarShown) p.ShowPane("explorer");
        }, Icons.FileTree, words: ["sidebar", "tree", "folders"]),
        W("recent", "Recent in the Sidebar", "R", p =>
        {
            if (!App.Services.Config.Settings.Recent.WikiSidebar)
            {
                Ui.Toast(p, "The wiki's Recent view is off", "Settings → Open and Recent → Recent view in the wiki's sidebar switches it on. Open Recent… (o r) lists the same.");
                return;
            }
            if (!p.SidebarShown) p.ToggleSidebar(true);
            p.ShowPane("recent");
            p.FocusRecent();
        }, Icons.History, words: ["sidebar", "recent", "history"]),
        new()
        {
            Id = "wiki.tags", Title = "Pages with a Tag…", Topic = WikiTopic, Icon = Icons.Tag, Keys = "w #", Page = "wiki", PickTitle = "Which tag?", Words = ["sidebar", "tags"],
            Pick = _ => App.Services.Tags.Tags().Select(t => new PickItem("#" + t.Name, t.Key, $"{t.Pages} page{(t.Pages == 1 ? "" : "s")}", Icons.Tag)).ToList(),
            Run = c => { if (c.Picked?.Value is string tag) c.Wiki()?.ShowTag(tag); return Task.CompletedTask; },
        },
        new()
        {
            Id = "wiki.copyPath", Title = "Copy the Page's Path", Topic = WikiTopic, Icon = Icons.ContentCopy, Keys = "w y", Page = "wiki",
            Run = async c =>
            {
                if (c.Wiki()?.CurrentPath is not { } path) { await NoTab(c); return; }
                await App.Services.Host.SetClipboardAsync(path);
                Ui.Toast(c.Window, "Copied", path);
            },
        },
        WGit("commit", "Commit All Changes…", "c", g => g.CommitAllAsync(), Icons.Check),
        WGit("review", "Review Changes…", "r", g => g.ShowAsync("changes"), Icons.PencilCircle),
        WGit("history", "History…", "h", g => g.ShowAsync("history"), Icons.TextBoxOutline),
        WGit("branches", "Branches…", "b", g => g.ShowAsync("branches")),
        WGit("newBranch", "New Branch…", "n", g => g.NewBranchCommandAsync(), Icons.Plus),
        WGit("start", "Start Keeping History with Git", "s", g => g.StartAsync()),
    ];

    // ---- repositories ----

    private const string RepoTopic = "Repositories";

    /// <summary>The repository a command acts on: the one picked, else the one the Repositories page shows.</summary>
    private static RepoEntry? RepoOf(CommandContext c) => c.Picked?.Value as RepoEntry ?? c.Repositories()?.Current;

    private static List<PickItem> AllRepos() =>
        App.Services.Repos.Items.Select(r => new PickItem(r.Name, r, r.Path, Icons.SourceBranch)).ToList();

    private static AppCommand R(string action, string title, string keys, Avalonia.Media.Geometry? icon = null, string[]? words = null) => new()
    {
        Id = "repo." + action, Title = title, Topic = RepoTopic, Icon = icon ?? Icons.SourceBranch, Keys = "r " + keys, Page = "repositories", Words = words ?? ["git"],
        PickTitle = "Which repository?",
        // Asks which only when the Repositories page isn't showing one.
        Pick = c => c.Repositories()?.Current is null ? AllRepos() : null,
        Run = async c =>
        {
            if (RepoOf(c) is not { } repo || c.Repositories() is not { } page) return;
            await page.ActAsync(repo, action);
        },
    };

    private static IEnumerable<AppCommand> Repositories() =>
    [
        new()
        {
            Id = "repo.open", Title = "Open a Repository…", Topic = RepoTopic, Icon = Icons.SourceBranch, Keys = "r o", Page = "repositories", PickTitle = "Which repository?",
            Pick = _ => AllRepos(),
            Run = c =>
            {
                if (c.Picked?.Value is not RepoEntry repo) return Task.CompletedTask;
                if (c.Window is RepositoriesWindow rw) rw.Page.SelectRepo(repo.Id);
                else { CommandContext.Go("repositories"); CommandContext.Main?.Page<RepositoriesPage>("repositories")?.SelectRepo(repo.Id); }
                return Task.CompletedTask;
            },
        },
        R("commit", "Commit…", "c", Icons.Check),
        R("pull", "Pull", "p", Icons.ArrowDown),
        R("push", "Push", "P", Icons.ArrowUp),
        R("fetch", "Fetch", "f", Icons.Refresh),
        R("stage", "Stage All", "s", Icons.Plus),
        R("unstage", "Unstage All", "u", Icons.MinusCircle),
        R("branch", "Change Branch…", "b"),
        R("newBranch", "New Branch…", "B", Icons.Plus),
        R("terminal", "Open a Terminal Here", "t", Icons.Console),
        R("folder", "Open the Folder", "e", Icons.FolderOpen),
        R("remote", "Open the Remote in the Browser", "R", Icons.Web),
        new()
        {
            Id = "repo.window", Title = "Repositories in a New Window", Topic = RepoTopic, Icon = Icons.OpenInNew, Keys = "r W", Page = "repositories",
            Run = c => { RepositoriesWindow.Show(c.Window, c.Repositories()?.Current?.Id); return Task.CompletedTask; },
        },
    ];

    // ---- AI ----

    private static string? ChatOff(CommandContext _) => App.Services.Config.Settings.Ai.Chat ? null : "AI Chat is switched off (Settings → AI Workloads).";

    private static IEnumerable<AppCommand> Ai() =>
    [
        new()
        {
            Id = "ai.chat.new", Title = "New AI Chat", Topic = "AI", Icon = Icons.Forum, Keys = "a c", Page = "chat", Disabled = ChatOff,
            Run = _ => { CommandContext.Go("chat"); CommandContext.Main?.Page<ChatPage>("chat")?.NewChat(); return Task.CompletedTask; },
        },
        new()
        {
            Id = "ai.help", Title = "Ask about avamux…", Topic = "AI", Icon = Icons.HelpCircle, Keys = "a h", Page = "chat", Disabled = ChatOff, Words = ["help"],
            Run = async _ =>
            {
                CommandContext.Go("chat");
                if (CommandContext.Main?.Page<ChatPage>("chat") is { } page) await page.NewHelpChatAsync();
            },
        },
        new()
        {
            Id = "ai.picture", Title = "Edit a Picture…", Topic = "AI", Icon = Icons.Image, Keys = "a p", Words = ["image", "media"],
            Run = async c =>
            {
                var files = await c.Window.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions { Title = "Edit a picture", FileTypeFilter = [Avalonia.Platform.Storage.FilePickerFileTypes.ImageAll] });
                if (files.Count > 0 && Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(files[0]) is { } p) ImageEditor.Open(p, owner: CommandContext.Main);
            },
        },
    ];

    // ---- search ----

    private static IEnumerable<AppCommand> Search() =>
    [
        AppCommand.Of("search.everything", "Search Everything", "Search", Icons.Magnify, "s s", _ => CommandContext.Go("search")),
        new()
        {
            Id = "search.wiki", Title = "Search Wiki Pages…", Topic = "Search", Icon = Icons.BookOpenVariant, Keys = "s w", PickTitle = "Which page?",
            Pick = _ => WikiPages(),
            Run = c => { if (c.Picked?.Value is string p) c.Wiki()?.Open(p); return Task.CompletedTask; },
        },
        new()
        {
            Id = "search.terminals", Title = "Search Open Terminals…", Topic = "Search", Icon = Icons.Console, Keys = "s t", PickTitle = "Which terminal?",
            Pick = _ => App.Services.Terminals.Sessions.Select(s => new PickItem(s.Title, s.Id, s.Cwd)).ToList(),
            Run = c =>
            {
                if (c.Picked?.Value is not string id) return Task.CompletedTask;
                if (TerminalLayout.WindowOf(id) is null) CommandContext.Go("terminals");
                App.Services.Host.SelectTerminal(id);
                return Task.CompletedTask;
            },
        },
        new()
        {
            Id = "search.repositories", Title = "Search Repositories…", Topic = "Search", Icon = Icons.SourceBranch, Keys = "s r", PickTitle = "Which repository?",
            Pick = _ => AllRepos(),
            Run = c =>
            {
                if (c.Picked?.Value is not RepoEntry repo) return Task.CompletedTask;
                CommandContext.Go("repositories");
                CommandContext.Main?.Page<RepositoriesPage>("repositories")?.SelectRepo(repo.Id);
                return Task.CompletedTask;
            },
        },
        new()
        {
            Id = "search.commands", OpensWindow = true, Title = "Search Commands", Topic = "Search", Icon = Icons.Magnify, Keys = "s c", HiddenInPalette = true,
            Run = c => { CommandPalette.OpenPalette(c); return Task.CompletedTask; },
        },
        new()
        {
            Id = "search.keys", OpensWindow = true, Title = "Search Keys", Topic = "Search", Icon = Icons.Key, Keys = "s k", Words = ["which-key", "shortcuts"],
            Run = c => { CommandPalette.OpenKeys(c); return Task.CompletedTask; },
        },
    ];

    // ---- options and toggles ----

    private static void SetSetting(string path, JsonNode? value) =>
        Ui.Try(Ui.Main, () => App.Services.Config.Set(path, value), "Could not save the setting");

    private static IEnumerable<AppCommand> Options() =>
    [
        new()
        {
            Id = "open.file", OpensWindow = true, Title = "Open File…", Topic = "Open", Icon = Icons.File, Keys = "o o", Words = ["open", "document", "browse"],
            Run = c => OpenFiles.PickFilesAsync(c.Window),
        },
        new()
        {
            Id = "open.folder", OpensWindow = true, Title = "Open Folder…", Topic = "Open", Icon = Icons.FolderOpen, Keys = "o d", Words = ["open", "directory", "project"],
            Run = c => OpenFiles.PickFolderAsync(c.Window),
        },
        new()
        {
            Id = "open.recent", Title = "Open Recent…", Topic = "Open", Icon = Icons.History, Keys = "o r", PickTitle = "Open which?", Words = ["open", "recent", "history", "files"],
            Pick = _ =>
            {
                var (outside, wiki) = App.Services.Recent.Shown();
                var items = outside.Concat(wiki).Select(i => new PickItem(i.Name, i,
                    i.Group == Avamux.Core.OpenWith.RecentFiles.Wiki ? "Wiki · " + i.Path : i.Path,
                    i.Group switch { Avamux.Core.OpenWith.RecentFiles.Folders => Icons.Folder, Avamux.Core.OpenWith.RecentFiles.Wiki => Icons.BookOpenVariant, _ => Icons.File })).ToList();
                if (items.Count == 0) Ui.Toast(null, "Nothing opened recently", App.Services.Config.Settings.Recent.Enabled ? "What you open in avamux shows here." : "The recent list is off (Settings → Open and Recent).");
                return items;
            },
            Run = c => c.Picked?.Value is Avamux.Core.OpenWith.RecentItem item ? OpenFiles.OpenRecentAsync(item) : Task.CompletedTask,
        },
        AppCommand.Of("options.boss", "Boss Screen", "Window", Icons.Monitor, "o b", _ => Ui.Main?.ToggleBoss(null)),
        AppCommand.Of("options.caffeine", "Caffeine On or Off", "Caffeine", Icons.Coffee, "o c", c =>
        {
            var caffeine = App.Services.Caffeine;
            if (caffeine.Mode == Avamux.Core.Awake.CaffeineMode.Off) { caffeine.Indefinite(); Ui.Toast(c.Window, "Caffeine is on", "The computer stays awake until you turn it off."); }
            else { caffeine.Off(); Ui.Toast(c.Window, "Caffeine is off", "The computer can sleep as usual."); }
        }),
        new()
        {
            Id = "options.theme", Title = "Theme…", Topic = "Look", Icon = Icons.Palette, Keys = "o t", PickTitle = "Which theme?", Words = ["colours", "colors"],
            Pick = _ => Avamux.Core.Theming.Themes.All.Select(t => new PickItem(t.Name, t.Id, t.Description)).ToList(),
            Run = c => { if (c.Picked?.Value is string id) SetSetting("theme.name", JsonValue.Create(id)); return Task.CompletedTask; },
        },
        AppCommand.Of("options.compactNav", "Compact Navigation On or Off", "Look", Icons.Sidebar, "o n", _ =>
            SetSetting("ui.navStyle", JsonValue.Create(App.Services.Config.Settings.Ui.NavStyle.Trim().Equals("mini", StringComparison.OrdinalIgnoreCase) ? "standard" : "mini"))),
        AppCommand.Of("options.formattingBar", "Wiki Formatting Bar On or Off", "Wiki", Icons.Pencil, "o f", _ =>
            SetSetting("wiki.formattingBar", JsonValue.Create(!App.Services.Config.Settings.Wiki.FormattingBar))),
        AppCommand.Of("options.tableStyling", "Wiki Table Styling On or Off", "Wiki", Icons.Table, "o g", _ =>
            SetSetting("wiki.tableStyling", JsonValue.Create(!App.Services.Config.Settings.Wiki.TableStyling))),
        AppCommand.Of("options.paletteKey", "Palette Key and Mode…", "Settings", Icons.Cog, "o k", _ =>
        {
            CommandContext.Go("settings");
            CommandContext.Main?.Page<SettingsPage>("settings")?.Find("command palette");
        }),
    ];
}
