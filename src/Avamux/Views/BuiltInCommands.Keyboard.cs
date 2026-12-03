using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Media;
using Avamux.Core.Text;
using Avamux.Plugins;

namespace Avamux.Views;

/// <summary>
/// Actions that make the mouse unnecessary: moving the keyboard between regions (f), notifications (n), the merge
/// tool (m), and what tabs, the wiki's formatting bar, dividers, chats and the rest did only by clicking.
/// </summary>
internal static partial class BuiltInCommands
{
    private static IEnumerable<AppCommand> KeyboardActions() =>
    [
        .. FocusActions(), .. Notifications(), .. Merge(), .. WikiMore(), .. TerminalsMore(), .. ChatMore(), .. BrowserMore(), .. Misc(),
    ];

    // ---- f: where the keyboard is ----

    private static IEnumerable<AppCommand> FocusActions() =>
    [
        new()
        {
            Id = "focus.next", Title = "Next Region (F6)", Topic = "Focus", Icon = Icons.ChevronRight, Keys = "f ]", Repeat = true, Words = ["f6", "region", "pane"],
            Run = c => { Regions.Step(c.Window, 1); return Task.CompletedTask; },
        },
        new()
        {
            Id = "focus.previous", Title = "Previous Region (Shift+F6)", Topic = "Focus", Icon = Icons.ChevronLeft, Keys = "f [", Repeat = true, Words = ["f6", "region", "pane"],
            Run = c => { Regions.Step(c.Window, -1); return Task.CompletedTask; },
        },
        new()
        {
            Id = "focus.region", Title = "Go to a Region…", Topic = "Focus", Icon = Icons.Apps, Keys = "f f", PickTitle = "Which region?",
            Pick = c => Regions.In(c.Window).Select(r => new PickItem(Regions.NameOf(r) ?? "?", r)).ToList(),
            Run = c => { if (c.Picked?.Value is Control r) Regions.Enter(r); return Task.CompletedTask; },
        },
        new()
        {
            Id = "focus.nav", Title = "The Navigation Bar", Topic = "Focus", Icon = Icons.Sidebar, Keys = "f n", Words = ["pages", "sidebar"],
            Disabled = c => c.Window is MainWindow ? null : "The navigation bar is in the main window.",
            Run = c => { if (c.Window is MainWindow m) m.EnterNav(); return Task.CompletedTask; },
        },
        new()
        {
            Id = "focus.page", Title = "The Page", Topic = "Focus", Icon = Icons.ViewDashboard, Keys = "f p",
            Disabled = c => c.Window is MainWindow ? null : "This is for the main window.",
            Run = c => { (c.Window as MainWindow)?.FocusPage(); return Task.CompletedTask; },
        },
        new()
        {
            Id = "focus.menu", Title = "The Menu of What Has the Keyboard (Shift+F10)", Topic = "Focus", Icon = Icons.DotsVertical, Keys = "f m", Words = ["right-click", "context"],
            Run = c =>
            {
                if (!AppKeys.OpenMenu(c.Focused)) Ui.Toast(c.Window, "No menu here", "What has the keyboard has no right-click menu.");
                return Task.CompletedTask;
            },
        },
    ];

    // ---- n: notifications ----

    private static IEnumerable<AppCommand> Notifications() =>
    [
        new()
        {
            Id = "notifications.act", Title = "Do What the Notification Offers", Topic = "Notifications", Icon = Icons.Bell, Keys = "n a",
            Disabled = _ => LatestOffer() is null ? "No notification is offering anything right now." : null,
            Run = _ => { LatestOffer()?.Action!.Value.Run(); return Task.CompletedTask; },
        },
        AppCommand.Of("notifications.dismiss", "Dismiss the Notifications", "Notifications", Icons.Close, "n x", _ => Ui.Main?.DismissNotices()),
        new()
        {
            Id = "notifications.list", Title = "Recent Notifications…", Topic = "Notifications", Icon = Icons.Bell, Keys = "n l", PickTitle = "Which one?",
            Pick = _ => Ui.Main?.Notices.Select(n => new PickItem(n.Title + (n.Message.Length > 0 ? " — " + n.Message : ""), n,
                $"{n.At:HH:mm}" + (n.Action is { } a && !n.Done ? " · Enter: " + a.Label : ""), Icons.Bell)).ToList() ?? [],
            Run = c =>
            {
                if (c.Picked?.Value is not MainWindow.Notice n) return Task.CompletedTask;
                if (n.Action is { } a && !n.Done) a.Run();
                else Ui.Toast(c.Window, n.Title, n.Message);
                return Task.CompletedTask;
            },
        },
    ];

    /// <summary>The newest notification whose button hasn't been used yet, shown in the last few minutes.</summary>
    private static MainWindow.Notice? LatestOffer() =>
        Ui.Main?.Notices.FirstOrDefault(n => n.Action is not null && !n.Done && DateTime.Now - n.At < TimeSpan.FromMinutes(10));

    // ---- m: the merge tool ----

    private static MergeView? MergeOf(CommandContext c) => c.Repositories()?.Merge is { Active: true } m ? m : null;

    private static AppCommand M(string id, string title, string keys, Action<MergeView> run, Geometry? icon = null, bool repeat = false) => new()
    {
        Id = "merge." + id, Title = title, Topic = "Merge", Icon = icon ?? Icons.SourcePull, Keys = "m " + keys, Repeat = repeat, Page = "repositories",
        Disabled = c => MergeOf(c) is null ? "No file is being merged (pick a conflict on the Repositories page)." : null,
        Run = c => { if (MergeOf(c) is { } m) run(m); return Task.CompletedTask; },
    };

    private static IEnumerable<AppCommand> Merge() =>
    [
        M("next", "Next Conflict", "]", m => m.Next(), Icons.ChevronRight, repeat: true),
        M("previous", "Previous Conflict", "[", m => m.Previous(), Icons.ChevronLeft, repeat: true),
        M("yours", "Take Yours", "y", m => m.Take("yours"), Icons.Check),
        M("theirs", "Take Theirs", "t", m => m.Take("theirs"), Icons.Check),
        M("bothYours", "Take Both, Yours First", "b", m => m.Take("both-yours")),
        M("bothTheirs", "Take Both, Theirs First", "B", m => m.Take("both-theirs")),
        M("neither", "Take Neither", "n", m => m.Take("neither")),
        M("edit", "Edit the Result Here…", "e", m => m.Take("edit"), Icons.Pencil),
        M("reset", "Reset This Change", "r", m => m.Take("reset"), Icons.Undo),
        M("menu", "This Change's Menu", "m", m => m.Take("menu"), Icons.DotsVertical),
    ];

    // ---- wiki: formatting, tabs, dividers, links ----

    private static AppCommand F(string id, string title, string key, MarkdownStyle style, string[]? words = null) => new()
    {
        Id = "wiki.format." + id, Title = title, Topic = "Wiki formatting", Icon = Icons.Pencil, Keys = "w m " + key, Page = "wiki", Words = words ?? ["format"],
        Run = c => { c.Wiki()?.ActiveView?.Format(style); return Task.CompletedTask; },
    };

    private static IEnumerable<AppCommand> WikiMore() =>
    [
        F("bold", "Bold", "b", MarkdownStyle.Bold), F("italic", "Italic", "i", MarkdownStyle.Italic), F("underline", "Underline", "u", MarkdownStyle.Underline),
        F("strike", "Strikethrough", "s", MarkdownStyle.Strikethrough), F("highlight", "Highlight", "h", MarkdownStyle.Highlight),
        F("code", "Inline Code", "c", MarkdownStyle.Code), F("link", "Link", "k", MarkdownStyle.Link),
        F("h1", "Heading 1", "1", MarkdownStyle.Heading1), F("h2", "Heading 2", "2", MarkdownStyle.Heading2), F("h3", "Heading 3", "3", MarkdownStyle.Heading3),
        F("bullets", "Bulleted List", "-", MarkdownStyle.Bullet), F("numbers", "Numbered List", "n", MarkdownStyle.Numbered),
        F("task", "Task", "t", MarkdownStyle.Task, ["checkbox", "todo"]), F("quote", "Quote", "q", MarkdownStyle.Quote), F("codeBlock", "Code Block", "C", MarkdownStyle.CodeBlock),
        W("tab.left", "Move the Tab Left", "M h", p => p.ShiftTab(-1), Icons.ChevronLeft, repeat: true),
        W("tab.right", "Move the Tab Right", "M l", p => p.ShiftTab(1), Icons.ChevronRight, repeat: true),
        new()
        {
            Id = "wiki.tab.toGroup", Title = "Move the Tab to Another Group…", Topic = WikiTopic, Icon = Icons.SplitRight, Keys = "w M g", Page = "wiki", PickTitle = "Which group?",
            Disabled = c => (c.Window is WikiWindow ww ? ww.Page : CommandContext.Main?.Page<WikiPage>("wiki"))?.GroupCount > 1 ? null : "There is only one group of tabs (split first: w v).",
            Pick = c => (c.Window is WikiWindow ww ? ww.Page : CommandContext.Main?.Page<WikiPage>("wiki"))?.OtherGroups().Select(g => new PickItem(g.Name, g.Group)).ToList(),
            Run = c => { if (c.Picked?.Value is { } g) c.Wiki()?.MoveTabTo(g); return Task.CompletedTask; },
        },
        W("tab.toWindow", "Move the Tab to a New Window", "M w", p => p.MoveTabToWindow(), Icons.OpenInNew),
        W("tab.closeOthers", "Close the Other Tabs", "c o", p => p.CloseOthers(onlyRight: false), Icons.Close),
        W("tab.closeRight", "Close the Tabs to the Right", "c r", p => p.CloseOthers(onlyRight: true), Icons.Close),
        W("split.grow", "Make This Split Bigger", "+", p => p.ResizeActive(0.05), Icons.Plus, repeat: true, words: ["resize", "wider", "taller"]),
        W("split.shrink", "Make This Split Smaller", "-", p => p.ResizeActive(-0.05), Icons.MinusCircle, repeat: true, words: ["resize", "narrower"]),
        W("sidebar.wider", "Wider Sidebar", ")", p => p.ResizeSidebar(30), Icons.Sidebar, repeat: true, words: ["resize", "explorer"]),
        W("sidebar.narrower", "Narrower Sidebar", "(", p => p.ResizeSidebar(-30), Icons.Sidebar, repeat: true, words: ["resize", "explorer"]),
        WAsync("insert", "Insert a Picture or File…", "i", p => p.ActiveView?.InsertFile() ?? Task.CompletedTask, Icons.Image),
        W("followLink", "Follow the Link at the Caret", "o", p =>
        {
            if (p.ActiveView?.FollowLinkAtCaret(newTab: false) != true) Ui.Toast(p, "No link at the caret");
        }, Icons.OpenInNew, words: ["open"]),
        W("followLinkTab", "Follow the Link at the Caret, in a New Tab", "O", p =>
        {
            if (p.ActiveView?.FollowLinkAtCaret(newTab: true) != true) Ui.Toast(p, "No link at the caret");
        }, Icons.OpenInNew, words: ["open"]),
        new()
        {
            Id = "wiki.showInFolder", Title = "Show the Page in Its Folder", Topic = WikiTopic, Icon = Icons.FolderOpen, Keys = "w Y", Page = "wiki",
            Run = c =>
            {
                if (c.Wiki()?.CurrentPath is { } path) Avamux.Core.Shell.ShowInFolder(App.Services.Wiki.Resolve(path));
                return Task.CompletedTask;
            },
        },
    ];

    // ---- terminals: tab menu, dividers ----

    private static IEnumerable<AppCommand> TerminalsMore() =>
    [
        T("clearName", "Show What Is Running (Clear the Name)", "c", p => p.ClearName(), Icons.Close),
        T("closeTab", "Close the Whole Tab (Every Pane)", "X", p => p.CloseSelectedTab(), Icons.Close),
        new()
        {
            Id = "terminal.newWindow", Title = "New Terminal in a New Window", Topic = "Terminals", Icon = Icons.OpenInNew, Keys = "t N", Page = "terminals",
            Run = c => { TerminalLayout.OpenWindow(null, c.Window); return Task.CompletedTask; },
        },
        T("pane.grow", "Make This Pane Bigger", "+", p => p.ResizeFocused(0.05), Icons.Plus, repeat: true, words: ["resize"]),
        T("pane.shrink", "Make This Pane Smaller", "-", p => p.ResizeFocused(-0.05), Icons.MinusCircle, repeat: true, words: ["resize"]),
        T("dock.wider", "Wider Browser Beside the Tab", ")", p => p.ResizeDock(40), Icons.Web, repeat: true, words: ["resize"]),
        T("dock.narrower", "Narrower Browser Beside the Tab", "(", p => p.ResizeDock(-40), Icons.Web, repeat: true, words: ["resize"]),
    ];

    // ---- AI Chat: permission requests, the last reply ----

    private static (string Chat, AiPermissionRequest Request)? Asking()
    {
        if (CommandContext.Main?.Page<ChatPage>("chat")?.CurrentChat is not { } chat) return null;
        return App.Services.Ai.Chats.Requests(chat).Select(r => r.Request).OfType<AiPermissionRequest>().FirstOrDefault() is { } p ? (chat, p) : null;
    }

    private static AppCommand Decide(string id, string title, string keys, AiDecision decision) => new()
    {
        Id = "ai.chat." + id, Title = title, Topic = "AI", Icon = Icons.Check, Keys = keys, Page = "chat",
        Disabled = _ => Asking() is null ? "The chat shown isn't asking for permission." : null,
        Run = async c =>
        {
            if (Asking() is not { } ask) return;
            await App.Services.Ai.Chats.AnswerAsync(ask.Chat, ask.Request.Id, new AiAnswer { Decision = decision });
            Ui.Toast(c.Window, title, ask.Request.Tool);
        },
    };

    private static IEnumerable<AppCommand> ChatMore() =>
    [
        Decide("allow", "Allow What It Asks", "a y", AiDecision.Allow),
        Decide("allowAll", "Allow It for This Chat", "a Y", AiDecision.AllowForSession),
        Decide("deny", "Deny What It Asks", "a n", AiDecision.Deny),
        new()
        {
            Id = "ai.chat.copyReply", Title = "Copy the Last Reply", Topic = "AI", Icon = Icons.ContentCopy, Keys = "a C", Page = "chat", Disabled = ChatOff,
            Run = async c =>
            {
                var chat = CommandContext.Main?.Page<ChatPage>("chat")?.CurrentChat is { } id ? App.Services.Ai.Chats.Find(id) : null;
                if (chat?.Messages.LastOrDefault(m => m.Role == "assistant" && m.Text.Length > 0) is not { } reply) { Ui.Toast(c.Window, "No reply to copy"); return; }
                await App.Services.Host.SetClipboardAsync(reply.Text);
                Ui.Toast(c.Window, "Copied the last reply");
            },
        },
    ];

    // ---- browser panes: the next and previous ----

    private static void StepPane(CommandContext c, int by)
    {
        var tab = c.Window is TerminalWindow tw ? tw.Page.SelectedId : CommandContext.Main?.Terminals.SelectedId;
        var host = Avamux.Browser.BrowserHost.Instance;
        var panes = host.DockedFor(tab);
        if (panes.Count < 2) return;
        var at = panes.ToList().IndexOf(host.ActiveFor(tab)!);
        host.SetActive(panes[((at + by) % panes.Count + panes.Count) % panes.Count]);
    }

    private static IEnumerable<AppCommand> BrowserMore() =>
    [
        new() { Id = "browser.next", Title = "Next Browser Pane", Topic = "Browser panes", Icon = Icons.ChevronRight, Keys = "B ]", Repeat = true, Run = c => { StepPane(c, 1); return Task.CompletedTask; } },
        new() { Id = "browser.previous", Title = "Previous Browser Pane", Topic = "Browser panes", Icon = Icons.ChevronLeft, Keys = "B [", Repeat = true, Run = c => { StepPane(c, -1); return Task.CompletedTask; } },
    ];

    // ---- the rest ----

    private static IEnumerable<AppCommand> Misc() =>
    [
        new()
        {
            Id = "system.mapDisk", Title = "Map a Disk…", Topic = "System", Icon = Icons.Harddisk, Keys = "y d", Page = "system", PickTitle = "Which disk?", Words = ["space", "scan"],
            Pick = _ => CommandContext.Main?.Page<Views.SystemPage>("system")?.DiskChoices().Select(d => new PickItem(d.Name, d.Key, null, Icons.Harddisk)).ToList(),
            Run = c =>
            {
                if (c.Picked?.Value is not string key) return Task.CompletedTask;
                CommandContext.Go("system");
                CommandContext.Main?.Page<Views.SystemPage>("system")?.MapDisk(key);
                return Task.CompletedTask;
            },
        },
        new()
        {
            Id = "options.accent", Title = "Accent Colour…", Topic = "Look", Icon = Icons.Palette, Keys = "o a", PickTitle = "Which colour?", Words = ["color", "theme"],
            Pick = _ => [new PickItem("The theme's own", ""), .. Avamux.Core.Theming.Themes.AccentPresets.Select(hex => new PickItem(hex, hex))],
            Run = c => { if (c.Picked?.Value is string hex) SetSetting("theme.accent", JsonValue.Create(hex)); return Task.CompletedTask; },
        },
        new()
        {
            Id = "repo.fold", Title = "Fold or Unfold This Repository's List", Topic = "Repositories", Icon = Icons.ChevronDown, Keys = "r z", Page = "repositories",
            Run = c => { if (c.Window is not RepositoriesWindow) CommandContext.Go("repositories"); c.Repositories()?.ToggleFold(); return Task.CompletedTask; },
        },
        new()
        {
            Id = "repo.next", Title = "Next in the List", Topic = "Repositories", Icon = Icons.ChevronDown, Keys = "r ]", Page = "repositories", Repeat = true,
            Run = c => { c.Repositories()?.Step(1); return Task.CompletedTask; },
        },
        new()
        {
            Id = "repo.previous", Title = "Previous in the List", Topic = "Repositories", Icon = Icons.ArrowUp, Keys = "r [", Page = "repositories", Repeat = true,
            Run = c => { c.Repositories()?.Step(-1); return Task.CompletedTask; },
        },
    ];
}
