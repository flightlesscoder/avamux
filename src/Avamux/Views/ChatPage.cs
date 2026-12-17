using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avamux.Core.Ai;
using Avamux.Plugins;

namespace Avamux.Views;

/// <summary>
/// AI Chat: conversations with the providers set up under Settings → AI Chat (Claude Code, pi, …). On the left the
/// conversations; on the right the one open, with its provider, model, effort, working folder and how full its context
/// is; its messages; the questions and permission requests it waits on; and the message box (Enter sends, Shift+Enter
/// is a new line; pictures and files can be pasted or dropped in).
/// </summary>
public sealed partial class ChatPage : UserControl, IPage
{
    private readonly ListBox _chats = new() { Background = Brushes.Transparent };
    private readonly TextBox _search = new() { PlaceholderText = "Search chats…", Margin = new Thickness(8, 4, 8, 6) };
    private readonly TextBlock _title = new() { FontWeight = FontWeight.SemiBold, FontSize = 15, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    /// <summary>What the chat runs on (agent, model, effort; or media mode and preset): opens the picker.</summary>
    private readonly Button _choice = new() { Padding = new Thickness(10, 4), MaxWidth = 420 };
    private readonly Button _privacy = new() { Padding = new Thickness(8, 4), IsVisible = false };
    private readonly HashSet<string> _picturesShown = [];

    /// <summary>The pictures of the chat shown are hidden (blurred) until shown: a private chat's are, at first.</summary>
    internal bool PicturesHidden => Current is { Private: true } c && !_picturesShown.Contains(c.Id);
    /// <summary>Told when pictures are hidden or shown.</summary>
    internal event Action? PicturesHiddenChanged;

    internal void ShowPictures(bool show)
    {
        if (Current is not { Private: true } c) return;
        if (show) _picturesShown.Add(c.Id); else _picturesShown.Remove(c.Id);
        RefreshPrivacy();
        PicturesHiddenChanged?.Invoke();
    }

    private void RefreshPrivacy()
    {
        var c = Current;
        _privacy.IsVisible = c is { Private: true };
        var hidden = PicturesHidden;
        _privacy.Content = Ui.Row(5, new PathIcon { Data = hidden ? Icons.EyeOff : Icons.Eye, Width = 13, Height = 13 },
            new TextBlock { Text = hidden ? "Pictures hidden" : "Pictures shown", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        ToolTip.SetTip(_privacy, "A private chat: not titled from what is in it, left out of `avamux ai chat` unless asked for, its prompt helper only on your own machines.\n" +
            (hidden ? "Its pictures are hidden: show them." : "Its pictures are shown: hide them."));
    }
    private readonly PathIcon _choiceIcon = new() { Width = 14, Height = 14, Margin = new Thickness(0, 0, 7, 0) };
    private readonly TextBlock _choiceText = new() { FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    /// <summary>The provider, model and effort the header shows: the chat's, or those the next message starts a chat with.</summary>
    private string? _shownProvider, _shownModel, _shownEffort;
    /// <summary>Model names as providers list them, for the header (pi's and Claude Code's ids are not their names).</summary>
    private readonly Dictionary<string, Dictionary<string, string>> _modelNames = [];
    // The model server a pi chat talks to, when it is not running: what to start (AI Workloads profiles on its port).
    private readonly Border _serverBar = new() { IsVisible = false, Padding = new Thickness(18, 8), BorderThickness = new Thickness(0, 1, 0, 0) };
    private readonly TextBlock _serverText = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _serverProfiles = new() { MinWidth = 220, FontSize = 12.5 };
    private readonly Button _serverStart = new() { Content = "Start", Padding = new Thickness(12, 4), FontSize = 12.5 };
    private readonly DispatcherTimer _serverTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private bool _serverChecking, _serverStarting, _serverAgain, _fillingServer;
    private Action? _serverSoon;
    private readonly Button _folder;
    private readonly ContextRing _ring = new();
    /// <summary>The chat's tools (shown while a tool host, the MCP plugin, is on and the provider runs tools avamux hands it).</summary>
    private readonly Button _tools;
    private readonly TextBlock _limits = new() { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Foreground = Ui.Dim, IsVisible = false };
    private readonly ScrollViewer _scroll = new() { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    private readonly ItemsControl _messages = new();
    private readonly ObservableCollection<ChatRow> _rows = [];
    /// <summary>Parts of messages opened or closed by hand (thinking, tool calls), by message: they stay so as replies are written.</summary>
    internal readonly Dictionary<string, bool> Expanded = [];
    /// <summary>Messages being edited, by id: the editor stays while the chat updates.</summary>
    internal readonly Dictionary<string, ChatMessageView.EditState> Editing = [];
    private readonly StackPanel _cards = new() { Spacing = 8, Margin = new Thickness(18, 0, 18, 8) };
    private readonly TextBox _input = new()
    {
        AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 54, MaxHeight = 240, FontSize = 13.5,
        PlaceholderText = "Message… (Enter sends, Shift+Enter for a new line; paste or drop pictures and files)",
    };
    private readonly WrapPanel _chips = new() { Margin = new Thickness(0, 0, 0, 6) };
    /// <summary>Prompt templates matching what is typed after "/" (avamux chats).</summary>
    private readonly StackPanel _slash = new() { Spacing = 0, Margin = new Thickness(0, 0, 0, 6), IsVisible = false };
    /// <summary>Messages sent while the reply is being written, waiting to go.</summary>
    private readonly StackPanel _queued = new() { Spacing = 2, Margin = new Thickness(0, 0, 0, 6), IsVisible = false };
    private readonly List<AiChatAttachment> _attachments = [];
    /// <summary>The chat shown (null before its first message).</summary>
    internal string? ChatId => _chatId;
    private readonly List<string> _pendingFiles = []; // attached before a chat exists
    private readonly Button _send, _stop;
    private readonly TextBlock _empty = new() { TextWrapping = TextWrapping.Wrap, Foreground = Ui.Dim, FontSize = 13.5, Margin = new Thickness(24), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center };
    private readonly Dictionary<string, Action> _refreshers = [];
    private string? _chatId;
    /// <summary>A chat's right-click menu, while open: the list is not refreshed under it (a busy chat refreshes it often), only once it closes.</summary>
    private ContextMenu? _chatMenu;
    private bool _listStale;
    private bool _stick = true, _loadingHeader;
    private SpeechService.Spoken? _autoSpoken;
    private string? _autoSpokenId;

    private static ChatService Chats => App.Services.Ai.Chats;
    private static AiService Ai => App.Services.Ai;

    /// <summary>The one chat shown, when the page is a chat's own window (no list of chats, no provider to change).</summary>
    private readonly string? _only;

    public ChatPage() : this(null) { }

    /// <param name="only">Shows only this chat, for a window of its own.</param>
    /// <param name="overlay">With <paramref name="only"/>: no header and no lines of its own, to lie over a plugin's picture.</param>
    public ChatPage(string? only, bool overlay = false)
    {
        _only = only;
        PageTitle.Follow(this, _title);
        _chats.ItemTemplate = new FuncDataTemplate<AiChat>((c, _) => c is null ? new Panel() : ChatItem(c));
        _chats.SelectionChanged += (_, _) => { if (_chats.SelectedItem is AiChat c && c.Id != _chatId) Open(c.Id); };
        // On the entry itself, not on what it shows: a right-click on its padding, or beside a short title, opens it too.
        _chats.ContextRequested += (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { DataContext: AiChat c } entry) return;
            e.Handled = true;
            var menu = ChatMenu(c);
            menu.Opened += (_, _) => _chatMenu = menu;
            menu.Closed += (_, _) =>
            {
                if (_chatMenu != menu) return;
                _chatMenu = null;
                if (_listStale) { _listStale = false; Dispatcher.UIThread.Post(RefreshList); }
            };
            menu.Open(entry);
        };
        ListKeys.Attach(_chats, new ListActions
        {
            Open = _ => _input.Focus(NavigationMethod.Tab), OpenLabel = "Write in it",
            Rename = o => { if (o is AiChat c) _ = RenameAsync(c.Id); },
            Delete = o => { if (o is AiChat c) _ = DeleteAsync(c.Id); },
            Name = o => (o as AiChat)?.Title,
        });
        Regions.Mark(_chats, "Chats");
        Regions.Mark(_scroll, "Messages", () => _scroll.Focus(NavigationMethod.Tab));
        Regions.Mark(_input, "Message box");
        _scroll.Focusable = true;
        _search.TextChanged += (_, _) => RefreshList();
        var left = new DockPanel
        {
            Children =
            {
                new Border
                {
                    Padding = new Thickness(8, 8, 8, 2),
                    Child = new DockPanel
                    {
                        Children =
                        {
                            Ui.IconButton(Icons.Plus, "New chat (Ctrl+N)", NewChat, "New").Dock(Dock.Right),
                            new TextBlock { Text = "AI Chat", FontWeight = FontWeight.SemiBold, FontSize = 15, VerticalAlignment = VerticalAlignment.Center },
                        },
                    },
                }.Dock(Dock.Top),
                _search.Dock(Dock.Top),
                _chats,
            },
        };

        _folder = Ui.IconButton(Icons.FolderOpen, "The folder the agent works in", () => _ = ChooseFolderAsync(), "");
        _tools = Ui.IconButton(Icons.Wrench, "Tools this chat may use", () => { }, "Tools");
        var toolsFlyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        toolsFlyout.Opening += (_, _) => toolsFlyout.Content = ToolsList();
        _tools.Flyout = toolsFlyout;
        _tools.IsVisible = false;
        BuildMediaControls();
        _choice.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { _choiceIcon, _choiceText, new PathIcon { Data = Icons.ChevronDown, Width = 10, Height = 10, Margin = new Thickness(7, 1, 0, 0), Foreground = Ui.Dim } },
        };
        _choice.Click += (_, _) => Later(ChooseAsync);
        _privacy.Click += (_, _) => ShowPictures(PicturesHidden);
        // Ctrl+M opens it from anywhere on the page (the message box too).
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.M && e.KeyModifiers == KeyModifiers.Control && _choice.IsEffectivelyVisible) { e.Handled = true; Later(ChooseAsync); }
        }, Avalonia.Interactivity.RoutingStrategies.Bubble);
        var rename = Ui.IconButton(Icons.Pencil, "Rename this chat", () => _ = RenameAsync(_chatId));
        var header = new Border
        {
            Padding = new Thickness(16, 8), BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new DockPanel
            {
                Children =
                {
                    Ui.Row(6, _privacy, _choice, _mediaButton, _tools, _folder, _ring, _limits).Dock(Dock.Right),
                    // A dock, not a row: the title gets the room the controls leave, and is cut short in it.
                    new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 8, 0), Children = { rename.Dock(Dock.Right), _title.Dock(Dock.Left) } },
                },
            },
        };

        _messages.ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel());
        _messages.ItemTemplate = new FuncDataTemplate<ChatRow>((row, _) => row is null ? new Panel() : new ChatMessageView(row, this));
        _messages.ItemsSource = _rows;
        _messages.Margin = new Thickness(18, 10, 18, 10);
        _scroll.Content = _messages;
        _scroll.ScrollChanged += (_, _) =>
        {
            var bottom = _scroll.Extent.Height - _scroll.Viewport.Height - _scroll.Offset.Y;
            _stick = bottom < 60;
        };

        _send = Ui.IconButton(Icons.Send, "Send (Enter)", () => _ = SendAsync(), "Send");
        _send.Classes.Add("accent");
        _stop = Ui.IconButton(Icons.Stop, "Stop the reply (Esc)", () => { if (_chatId is { } id) _ = StopAsync(id); }, "Stop");
        _stop.IsVisible = false;
        var attach = Ui.IconButton(Icons.Paperclip, "Attach pictures or files", () => _ = PickFilesAsync());
        _input.AddHandler(KeyDownEvent, OnInputKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _input.TextChanged += (_, _) => { if (_chatId is { } id && !_loadingHeader) Chats.SetDraft(id, _input.Text); ShowSlash(); PushToInputEditor(); };
        var composer = new Border
        {
            Padding = new Thickness(18, 8, 18, 12), BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 1, 0, 0),
            Child = new DockPanel
            {
                Children =
                {
                    _queued.Dock(Dock.Top),
                    _slash.Dock(Dock.Top),
                    _chips.Dock(Dock.Top),
                    Ui.Apply(Ui.Row(4, attach, _stop, _send), r => { r.VerticalAlignment = VerticalAlignment.Bottom; r.Margin = new Thickness(8, 0, 0, 0); }).Dock(Dock.Right),
                    _input,
                    _inputHost,
                },
            },
        };

        _serverBar.BorderBrush = Ui.Line;
        _serverBar.Background = Ui.Tk("panel");
        _serverStart.Classes.Add("accent");
        _serverStart.Click += (_, _) => _ = StartServerAsync();
        _serverBar.Child = new DockPanel
        {
            Children =
            {
                Ui.Row(6, _serverProfiles, _serverStart, Ui.Link("AI Workloads", () => App.Services.Host.Navigate("workloads:profiles"), "See and manage every model server")).Dock(Dock.Right),
                // A dock, not a row: the text gets the room left beside the buttons, and wraps in it.
                new DockPanel { Children = { new PathIcon { Data = Icons.AlertCircle, Width = 14, Height = 14, Foreground = Ui.Tk("warn"), Margin = new Thickness(0, 0, 8, 0) }.Dock(Dock.Left), _serverText } },
            },
        };
        _serverTimer.Tick += (_, _) => CheckServer();
        // In an avamux chat the model is a profile: picking another one to start makes it the chat's model, so the two agree.
        _serverProfiles.SelectionChanged += (_, _) =>
        {
            if (_fillingServer || _loadingHeader || _serverProfiles.SelectedItem is not ComboBoxItem { Tag: string id }) return;
            if (ServerChoice() is not ({ } config, var model) || !HarnessProvider.Runs(config.Kind) || model == "profile:" + id) return;
            Later(async () => { await ConfigureAsync(model: "profile:" + id); RefreshHeader(); });
        };
        AttachedToVisualTree += (_, _) => _serverTimer.Start();
        // A picture the editor sends back to this chat goes in the message box.
        Action<string, string> sent = (chat, path) => { if (chat == _chatId) AttachFile(path); };
        AttachedToVisualTree += (_, _) => ImageEditor.SentToChat += sent;
        DetachedFromVisualTree += (_, _) => ImageEditor.SentToChat -= sent;
        DetachedFromVisualTree += (_, _) => _serverTimer.Stop();

        var right = new DockPanel
        {
            Children =
            {
                header.Dock(Dock.Top),
                composer.Dock(Dock.Bottom),
                _serverBar.Dock(Dock.Bottom),
                _cards.Dock(Dock.Bottom),
                new Panel { Children = { _scroll, _empty } },
            },
        };
        if (only is not null)
        {
            Content = right;
            _choice.IsVisible = _folder.IsVisible = false;
            if (overlay)
            {
                header.IsVisible = false;
                composer.BorderThickness = new Thickness(0);
                composer.Padding = new Thickness(14, 6, 14, 12);
                _messages.Margin = new Thickness(12, 10, 12, 10);
            }
        }
        else Content = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("260,*"),
            Children =
            {
                new Border { Background = Ui.Tk("bgSide"), BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 0, 1, 0), Child = left },
                right.At(0, 1),
            },
        };

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) => { if (Dropped(e).Count > 0) { e.DragEffects = DragDropEffects.Copy; e.Handled = true; } }, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DropEvent, (_, e) => { var files = Dropped(e); if (files.Count == 0) return; e.Handled = true; foreach (var f in files) AttachFile(f); }, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.N && e.KeyModifiers == KeyModifiers.Control && _only is null) { e.Handled = true; NewChat(); }
            else if (e.Key == Key.Escape && _chatId is { } id && Chats.IsBusy(id)) { e.Handled = true; _ = StopAsync(id); }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        Chats.Changed += OnChatsChanged;
        Ai.Changed += () => Dispatcher.UIThread.Post(RefreshHeader);
        // The MCP tools plugin switched on or off: the Tools button comes or goes.
        App.Services.Plugins.ToolsChanged += () => Dispatcher.UIThread.Post(RefreshHeader);
        App.Services.Speech.Changed += () => Dispatcher.UIThread.Post(() => { foreach (var r in _rows) r.Notify(); });
        if (only is not null) { Open(only); DetachedFromVisualTree += (_, _) => Chats.Changed -= OnChatsChanged; return; }
        RefreshList();
        var first = Chats.List().FirstOrDefault();
        if (first is not null) Open(first.Id); else ShowEmpty();
    }

    public void OnShown() { RefreshList(); _inputPaused = false; UseInputEditor(); FocusInput(); }

    public bool FocusDefault() => FocusInput();


    // ---- the list ----

    private Control ChatItem(AiChat c)
    {
        var busy = Chats.IsBusy(c.Id);
        var waiting = Chats.Requests(c.Id).Count > 0;
        var title = Ui.Row(5);
        if (c.Pinned) title.Children.Add(new PathIcon { Data = Icons.Pin, Width = 11, Height = 11, Foreground = Ui.Dim });
        if (c.Private) title.Children.Add(new PathIcon { Data = Icons.Lock, Width = 11, Height = 11, Foreground = Ui.Dim });
        if (c.ProviderId == HelpProvider.ProviderId) title.Children.Add(new PathIcon { Data = Icons.HelpCircle, Width = 11, Height = 11, Foreground = Ui.Dim });
        title.Children.Add(new TextBlock { Text = c.Title, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 200 });
        if (waiting) title.Children.Add(Ui.Dot("warn", 8));
        else if (busy) title.Children.Add(Ui.Dot("info", 8));
        var provider = Ai.Config(c.ProviderId)?.Name ?? c.ProviderId;
        return new StackPanel
        {
            Spacing = 1, Background = Brushes.Transparent,
            Children = { title, new TextBlock { Text = $"{Ui.Ago(c.Updated)} · {provider}{(c.Model.Length > 0 ? " · " + Ai.ModelLabel(c.ProviderId, c.Model) : "")}", FontSize = 11, Foreground = Ui.Dim, TextTrimming = TextTrimming.CharacterEllipsis } },
        };
    }

    private ContextMenu ChatMenu(AiChat c)
    {
        var menu = new ContextMenu();
        menu.Items.Add(Ui.Item("Rename…", () => _ = RenameAsync(c.Id), icon: Icons.Pencil));
        menu.Items.Add(Ui.Item(c.Pinned ? "Unpin" : "Pin to the Top", () => Chats.Pin(c.Id, !c.Pinned), icon: Icons.Pin));
        menu.Items.Add(Ui.Item(c.Private ? "Not Private" : "Make Private", () => { Chats.SetPrivate(c.Id, !c.Private); if (c.Id == _chatId) RefreshHeader(); }, icon: Icons.Lock));
        menu.Items.Add(Ui.Item("Show Its Folder", () => Avamux.Core.Shell.Open(Chats.FolderOf(c.Id))));
        menu.Items.Add(new Separator());
        menu.Items.Add(Ui.Item("Delete…", () => _ = DeleteAsync(c.Id), icon: Icons.Delete));
        return menu;
    }

    /// <summary>The chat menu open, for tests.</summary>
    internal ContextMenu? ChatMenuShown => _chatMenu is { IsOpen: true } ? _chatMenu : null;

    private void RefreshList()
    {
        if (_chatMenu is not null) { _listStale = true; return; }
        var q = (_search.Text ?? "").Trim();
        var list = Chats.List().Where(c => q.Length == 0 || c.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                                                        || c.Messages.Any(m => m.Text.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();
        _chats.ItemsSource = list;
        _chats.SelectedItem = list.FirstOrDefault(c => c.Id == _chatId);
    }

    private void OnChatsChanged(string? id)
    {
        var key = id ?? "";
        Action? refresh;
        lock (_refreshers)
            if (!_refreshers.TryGetValue(key, out refresh))
                _refreshers[key] = refresh = Ui.Debounced(() =>
                {
                    if (id is null) { RefreshList(); return; }
                    if (id == _chatId) { RefreshMessages(); RefreshCards(); RefreshBusy(); RefreshRing(); AutoSpeak(); }
                    RefreshListItem();
                }, id is null ? 80 : 40);
        refresh();
    }

    private Action? _listItemSoon;
    private void RefreshListItem() => (_listItemSoon ??= Ui.Debounced(RefreshList, 600))();

    // ---- the chat open ----

    /// <summary>Shows a chat.</summary>
    public void Open(string chatId)
    {
        var chat = Chats.Find(chatId);
        if (chat is null) return;
        _chatId = chat.Id;
        _rows.Clear();
        _attachments.Clear();
        _chips.Children.Clear();
        _loadingHeader = true;
        try { _input.Text = chat.Draft ?? ""; } finally { _loadingHeader = false; }
        _empty.IsVisible = false;
        _scroll.IsVisible = true;
        RefreshHeader();
        RefreshMessages();
        RefreshCards();
        RefreshBusy();
        RefreshRing();
        if (!ReferenceEquals((_chats.SelectedItem as AiChat), chat)) _chats.SelectedItem = (_chats.ItemsSource as IEnumerable<AiChat>)?.FirstOrDefault(c => c.Id == chat.Id);
        _stick = true;
        Dispatcher.UIThread.Post(() => _scroll.ScrollToEnd(), DispatcherPriority.Background);
    }

    private void ShowEmpty()
    {
        _chatId = null;
        _rows.Clear();
        _scroll.IsVisible = false;
        _empty.IsVisible = true;
        _title.Text = "New chat";
        RefreshHeader(); // also writes the text above, from what the header shows
        RefreshCards();
        RefreshBusy();
        _ring.Set(null, null, null);
    }

    /// <summary>Whether the chat shown (or the one the next message starts) is a Help chat.</summary>
    private bool HelpChat => !MediaChat && (Current?.ProviderId ?? _shownProvider) == HelpProvider.ProviderId;

    /// <summary>A new Help chat (the command palette's "Ask about avamux…"), with a question already typed when given one.</summary>
    public async Task NewHelpChatAsync(string? question = null)
    {
        NewChat();
        await ConfigureAsync(provider: HelpProvider.ProviderId);
        if (question is { Length: > 0 }) { _input.Text = question; _input.CaretIndex = question.Length; }
        FocusInput();
    }

    public void NewChat()
    {
        // Tools chosen for a chat that was never sent are dropped.
        try { Ai.ToolHost?.ForgetChat(_draftTools); } catch { /* the plugin's problem */ }
        _draftTools = NewDraftTools();
        ShowEmpty();
        _chats.SelectedItem = null;
        _input.Text = "";
        FocusInput();
    }

    /// <summary>Opens a new chat as asked (AI Actions' "Open in AI Chat" and Do Research…).</summary>
    public string OpenNew(AiChatRequest request)
    {
        var chat = Chats.Create(request);
        RefreshList();
        Open(chat.Id);
        FocusInput();
        if (request.Draft is { } draft) { _input.Text = draft; _input.CaretIndex = draft.Length; }
        return chat.Id;
    }

    private AiChat? Current => _chatId is null ? null : Chats.Find(_chatId);

    private void RefreshMessages()
    {
        var chat = Current;
        if (chat is null) return;
        var thread = ChatService.Thread(chat);
        var same = thread.Count >= _rows.Count && _rows.Select((r, i) => r.Message.Id == thread[i].Id).All(x => x);
        if (!same)
        {
            _rows.Clear();
            foreach (var m in thread) _rows.Add(new ChatRow(chat.Id, m));
        }
        else
        {
            for (var i = _rows.Count; i < thread.Count; i++) _rows.Add(new ChatRow(chat.Id, thread[i]));
            foreach (var r in _rows) r.Notify();
        }
        _title.Text = chat.Title;
        if (_stick) Dispatcher.UIThread.Post(() => _scroll.ScrollToEnd(), DispatcherPriority.Background);
    }

    private void RefreshBusy()
    {
        var busy = _chatId is { } id && Chats.IsBusy(id);
        _stop.IsVisible = busy;
        // While a reply is being written, sending steers it (or waits for it): see SendAsync.
        _send.IsEnabled = true;
        _placeholder ??= _input.PlaceholderText;
        ToolTip.SetTip(_send, busy ? "Send now: steers the reply (Enter); Alt+Enter waits until it is done" : "Send (Enter)");
        _input.PlaceholderText = busy
            ? (MediaChat ? "The job is running; Enter sends the next one after it, Esc stops it"
                : "Enter steers the reply (it takes your message after the tools running now), Alt+Enter sends it after the reply, Esc stops")
            : MediaPlaceholder ?? (HelpChat ? "Ask about avamux…" : _placeholder);
        RefreshQueued();
    }

    private string? _placeholder;

    /// <summary>What waits to be sent in this chat, above the message box, each with a button to drop it.</summary>
    private void RefreshQueued()
    {
        _queued.Children.Clear();
        var list = _chatId is { } id ? Chats.Queued(id) : [];
        var steers = _chatId is { } cid && Chats.SteersNow(cid);
        for (var i = 0; i < list.Count; i++)
        {
            var q = list[i];
            var index = i;
            var what = q.Steer && steers ? "Next" : "After the reply";
            var text = q.Text.ReplaceLineEndings(" ");
            var line = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            line.Inlines!.Add(new Avalonia.Controls.Documents.Run(what + ": ") { FontWeight = FontWeight.SemiBold, Foreground = Ui.Tk("accent") });
            line.Inlines.Add(new Avalonia.Controls.Documents.Run(text + (q.Attachments.Count > 0 ? $"  (+{q.Attachments.Count} files)" : "")));
            var drop = Ui.IconButton(Icons.Close, "Do not send this", () => { if (_chatId is { } c) Chats.Unqueue(c, index); RefreshQueued(); });
            _queued.Children.Add(new DockPanel { Children = { drop.Dock(Dock.Right), line } });
        }
        _queued.IsVisible = list.Count > 0;
    }

    /// <summary>Stops the reply; what was waiting to be sent goes back into the message box.</summary>
    // ---- for commands (which-key, the palette) ----

    /// <summary>The chat shown, if any.</summary>
    public string? CurrentChat => _chatId;
    /// <summary>Chooses the model (agent, preset) of the chat shown, as Ctrl+M does.</summary>
    public Task ChooseModel() => _choice.IsEffectivelyVisible ? ChooseAsync() : Task.CompletedTask;
    public Task StopReply() => _chatId is { } id ? StopAsync(id) : Task.CompletedTask;
    public Task RenameCurrent() => RenameAsync(_chatId);
    public Task AttachFiles() => PickFilesAsync();

    private Task StopAsync(string id)
    {
        var waiting = Chats.TakeQueued(id);
        if (waiting.Count > 0)
        {
            var text = string.Join("\n\n", waiting.Select(q => q.Text));
            _input.Text = string.IsNullOrWhiteSpace(_input.Text) ? text : _input.Text + "\n\n" + text;
            _input.CaretIndex = _input.Text.Length;
            foreach (var a in waiting.SelectMany(q => q.Attachments)) { _attachments.Add(a); AddChip(a); }
        }
        RefreshQueued();
        return Chats.StopAsync(id);
    }

    private void RefreshRing()
    {
        var c = Current;
        _ring.Set(c?.ContextTokens, c?.ContextWindow, c?.CostUsd);
        _limits.Text = "";
        _limits.IsVisible = false;
        if (c is null || !Chats.RateLimits.TryGetValue(c.ProviderId, out var read)) return;
        _limits.Text = LimitsText(read.Limits);
        _limits.IsVisible = _limits.Text.Length > 0;
        ToolTip.SetTip(_limits, LimitsTip(read.Limits, read.At));
    }

    /// <summary>"5 h 50% · week 42%": the usage limits a provider last reported.</summary>
    public static string LimitsText(AiRateLimits limits) => string.Join(" · ", limits.Windows.Where(w => w.UsedPercent is not null)
        .Select(w => $"{WindowName(w.Window, short_: true)} {w.UsedPercent:0}%"));

    public static string LimitsTip(AiRateLimits limits, DateTime at) =>
        "Usage limits, as of " + at.ToString("HH:mm") + ":\n" + string.Join("\n", limits.Windows.Select(w =>
            $"{WindowName(w.Window, short_: false)}: {(w.UsedPercent is { } p ? $"{p:0}% used" : w.Status ?? "")}" + (w.ResetsAt is { } r ? $", resets {r.ToLocalTime():ddd HH:mm}" : "")));

    private static string WindowName(string window, bool short_) => window switch
    {
        "five_hour" => short_ ? "5 h" : "Five hours",
        "seven_day" => short_ ? "week" : "Seven days",
        "seven_day_opus" => short_ ? "week (Opus)" : "Seven days (Opus)",
        _ => window.Replace('_', ' '),
    };

    private void RefreshHeader()
    {
        var was = _loadingHeader;
        _loadingHeader = true;
        try
        {
            var chat = Current;
            var providerId = chat?.ProviderId ?? (App.Services.Config.Settings.Ai.ChatProvider is { Length: > 0 } p && Ai.Config(p) is not null ? p : Ai.Providers.FirstOrDefault()?.Id);
            var media = providerId == Avamux.Core.Media.MediaProvider.ProviderId;
            var config = providerId is null ? null : Ai.Config(providerId);
            var kind = config is null ? null : Ai.Kind(config.Kind);
            _shownProvider = providerId;
            // A media chat's effort is its preset's option (Fast, Balanced, High quality, Auto).
            _shownEffort = media ? chat?.Effort ?? _pendingEffort ?? "" : kind?.Capabilities.EffortLevels.Count > 0 ? chat?.Effort ?? _pendingEffort ?? config?.Effort ?? "" : null;
            _tools.IsVisible = _only is null && kind is HarnessProvider && Ai.ToolHost is not null;
            _shownModel = chat?.Model ?? _pendingModel ?? (providerId == HelpProvider.ProviderId ? App.Services.Config.Settings.Ai.HelpModel : config?.Model) ?? "";
            if (config is not null && kind is not null && !media && !_modelNames.ContainsKey(config.Id)) _ = LoadModelsAsync(config);
            var folder = chat?.Folder ?? _pendingFolder ?? Ai.DefaultFolder;
            ((TextBlock)((StackPanel)_folder.Content!).Children.OfType<TextBlock>().FirstOrDefault()!)?.SetValue(TextBlock.TextProperty, System.IO.Path.GetFileName(folder.TrimEnd('/')));
            ToolTip.SetTip(_folder, "Works in " + folder + " (click to change)");
            RefreshMediaControls(chat, media, _shownModel);
            // A Help chat answers about avamux: it works in no folder.
            if (HelpChat) _folder.IsVisible = false;
            RefreshChoice();
            RefreshPrivacy();
            PicturesHiddenChanged?.Invoke();
            if (chat is null) UpdateEmpty();
            ServerSoon();
        }
        finally { _loadingHeader = was; }
    }

    /// <summary>A model as the header shows it: its listed name, a preset's or a profile's name, else its id.</summary>
    private string ModelName(string? providerId, string? model)
    {
        if (string.IsNullOrEmpty(model)) return "";
        if (providerId is not null && _modelNames.TryGetValue(providerId, out var names) && names.TryGetValue(model, out var name)) return name;
        return Ai.ModelLabel(providerId, model);
    }

    /// <summary>The header's choice button: "pi · Qwen3.6 35B · high", or "Media · Chroma Fine".</summary>
    private void RefreshChoice()
    {
        string text, tip;
        if (MediaChat)
        {
            var preset = CurrentPreset;
            var mode = preset is null ? null : Avamux.Core.Media.MediaModes.Find(preset.Mode);
            _choiceIcon.Data = ModelPicker.ModeIcon(mode);
            text = preset is null ? "Media" : preset.Name == mode?.Name ? $"Media · {mode.Name}" : $"{mode?.Name} · {preset.Name}";
            if (preset is { Options.Count: > 0 })
            {
                var id = _shownEffort is { Length: > 0 } e ? e : preset.Options.FirstOrDefault(o => o.Id == Avamux.Core.Media.MediaOptionLevels.Default)?.Id ?? preset.Options[0].Id;
                text += " · " + (preset.Options.FirstOrDefault(o => o.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.Name ?? Avamux.Core.Media.MediaOptionLevels.Label(id));
            }
            tip = "A media chat: its mode, preset and option. Click to see them all, with what each runs on, the memory it needs and how to write for it (Ctrl+M).";
        }
        else if (HelpChat)
        {
            _choiceIcon.Data = Icons.HelpCircle;
            var model = ModelName(HelpProvider.ProviderId, _shownModel);
            text = model.Length > 0 ? "Help · " + model : "Help";
            if (_shownEffort is { Length: > 0 } e) text += " · " + e;
            tip = "A Help chat: ask about avamux. It answers from avamux's documentation and your setup, on a chat model of yours.\nClick to choose the model (Ctrl+M).";
        }
        else if (_shownProvider is { } id && Ai.Config(id) is { } config)
        {
            _choiceIcon.Data = config.Kind switch { HarnessProvider.KindId => Icons.Sparkles, "claude-code" => Icons.Robot, "pi" => Icons.Console, _ => Icons.Forum };
            var parts = new List<string> { config.Name };
            var model = ModelName(id, _shownModel);
            if (model.Length > 0) parts.Add(model);
            if (_shownEffort is { Length: > 0 } e) parts.Add(e);
            text = string.Join(" · ", parts);
            tip = $"{text}\nClick to choose the agent, its model and effort — with what each model can do, its context, how much of the card it takes and whether it runs (Ctrl+M).";
        }
        else
        {
            _choiceIcon.Data = Icons.Forum;
            text = "Choose an agent";
            tip = "No AI provider is set up yet: Settings → AI Chat.";
        }
        _choiceText.Text = text;
        ToolTip.SetTip(_choice, tip);
    }

    /// <summary>Opens the picker, and applies what was chosen in it.</summary>
    private async Task ChooseAsync()
    {
        var media = MediaChat;
        var preset = CurrentPreset;
        var current = media
            ? new ModelPicker.Choice(true, preset?.Mode ?? Avamux.Core.Media.MediaModes.Image, preset?.Id ?? Avamux.Core.Media.MediaModes.Image, _shownEffort)
            : new ModelPicker.Choice(false, _shownProvider ?? "", _shownModel ?? "", _shownEffort);
        var choice = await ModelPicker.ShowAsync(this, current, kindFixed: _chatId is not null);
        if (choice is null) return;
        // The model Help chats start with is the one last chosen for one.
        if (!choice.Media && choice.Source == HelpProvider.ProviderId && choice.Model.Length > 0 && choice.Model != App.Services.Config.Settings.Ai.HelpModel)
            App.Services.Config.Set("ai.helpModel", System.Text.Json.Nodes.JsonValue.Create(choice.Model));
        if (choice.Media)
        {
            // The preset's option rides in the chat's effort.
            var option = choice.Effort ?? "";
            if (!media) await ConfigureAsync(provider: Avamux.Core.Media.MediaProvider.ProviderId, model: choice.Model, effort: option);
            else if (choice.Model != preset?.Id || option != (_shownEffort ?? "")) await ConfigureAsync(model: choice.Model, effort: option);
        }
        else
        {
            var provider = media || choice.Source != _shownProvider ? choice.Source : null;
            var model = provider is not null || choice.Model != (_shownModel ?? "") ? choice.Model : null;
            var effort = provider is not null || (choice.Effort ?? "") != (_shownEffort ?? "") ? choice.Effort ?? "" : null;
            if (provider is null && model is null && effort is null) return;
            await ConfigureAsync(provider: provider, model: model, effort: effort);
        }
        RefreshHeader();
    }

    // ---- the tools a chat may use ----

    /// <summary>
    /// Where a new chat's tool choices are kept until its first message creates it (then they move to the chat).
    /// </summary>
    private string _draftTools = NewDraftTools();
    private static string NewDraftTools() => "draft-" + Guid.NewGuid().ToString("N")[..10];

    /// <summary>The id tool choices are kept under: the chat, or the draft of the chat not sent yet.</summary>
    private string ToolsChatId => _chatId ?? _draftTools;

    /// <summary>
    /// The chat's tools: a profile (a named set) or none, then every category, pack and tool with a check box. A change
    /// applies to this chat only, and is written only where it differs from what the chat would get anyway.
    /// </summary>
    private Control ToolsList()
    {
        if (Ai.ToolHost is not { } host) return new TextBlock { Text = "Install the MCP tools plugin (Settings → Plugins) for tools." };
        var providerId = Current?.ProviderId ?? _shownProvider ?? "";
        var chatId = ToolsChatId;
        var scope = new AiToolScope(providerId, chatId, Current?.Folder ?? _pendingFolder ?? Ai.DefaultFolder);
        void Redraw() => ((Flyout)_tools.Flyout!).Content = ToolsList();

        // The profile: the chat's own, or what its provider (else avamux) uses.
        var choice = host.ChatProfile(chatId);
        var inherited = host.ProfileFor(scope with { ChatId = null });
        var profiles = new ComboBox { MinWidth = 260 };
        profiles.Items.Add(new ComboBoxItem { Content = $"As the provider and avamux say ({inherited?.Name ?? "no profile"})", Tag = (string?)null });
        profiles.Items.Add(new ComboBoxItem { Content = "No profile: the switches decide", Tag = "" });
        foreach (var p in host.Profiles) profiles.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p.Id, [ToolTip.TipProperty] = p.Description });
        profiles.SelectedItem = profiles.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == choice) ?? profiles.Items[0];
        profiles.SelectionChanged += (_, _) =>
        {
            if (profiles.SelectedItem is not ComboBoxItem item || (string?)item.Tag == host.ChatProfile(chatId)) return;
            host.SetChatProfile(chatId, (string?)item.Tag);
            // Single-tool changes were made against the old set: they go with it.
            foreach (var sw in host.Switches(scope).Where(x => x.ChatOverride)) host.SetForChat(chatId, sw.Key, null);
            Dispatcher.UIThread.Post(Redraw);
        };

        var switches = host.Switches(scope);
        // All of them at once: each category set for this chat (what was set for single tools goes).
        var everything = switches.Where(x => x.Level == 0).Select(x => x.Mode).Distinct().ToList();
        var all = ModePicker(everything.Count == 1 && switches.Where(x => x.Level == 0).All(x => !x.Mixed) ? everything[0] : null, false, mode =>
        {
            foreach (var sw in switches.Where(x => x.Level == 0)) host.SetForChat(chatId, sw.Key, mode);
            Redraw();
        });
        var buttons = Ui.Row(4,
            new TextBlock { Text = "All", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) }, all,
            Ui.TextButton("Reset", () =>
            {
                foreach (var sw in switches.Where(x => x.ChatOverride)) host.SetForChat(chatId, sw.Key, null);
                host.SetChatProfile(chatId, null);
                Redraw();
            }, "Back to what the provider and avamux say"),
            Ui.TextButton("Save as profile…", () => _ = SaveToolsAsProfileAsync(host, scope)));

        var panel = new StackPanel { Spacing = 1, MinWidth = 420 };
        panel.Children.Add(new TextBlock { Text = _chatId is null ? "Tools for the new chat" : "Tools for this chat", FontWeight = FontWeight.SemiBold });
        panel.Children.Add(new TextBlock { Text = "On: used freely. Ask: you are asked each time. Off: not offered.", FontSize = 11.5, Foreground = Ui.Dim, Margin = new Thickness(0, 2, 0, 0) });
        panel.Children.Add(new TextBlock { Text = "Profile", FontSize = 11.5, Foreground = Ui.Dim, Margin = new Thickness(0, 6, 0, 2) });
        panel.Children.Add(profiles);
        panel.Children.Add(new Border { Child = buttons, Margin = new Thickness(0, 6, 0, 2) });
        for (var i = 0; i < switches.Count; i++)
        {
            var sw = switches[i];
            // A category's only pack, named as the category ("Files", "Files"), is not shown twice.
            if (sw.Level == 1 && i > 0 && switches[i - 1].Level == 0 && switches[i - 1].Name == sw.Name
                && !switches.Skip(i + 1).TakeWhile(x => x.Level > 0).Any(x => x.Level == 1)) continue;
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(sw.Level * 18, sw.Level == 0 ? 6 : 0, 8, 0) };
            label.Children.Add(new TextBlock { Text = sw.Name, FontSize = sw.Level == 0 ? 13 : 12, FontWeight = sw.Level < 2 ? FontWeight.SemiBold : FontWeight.Normal, VerticalAlignment = VerticalAlignment.Center });
            if (sw.Risk is AiToolRisk.Destructive) label.Children.Add(new TextBlock { Text = "cannot be undone", FontSize = 11, Foreground = Ui.Tk("danger"), VerticalAlignment = VerticalAlignment.Center });
            if (sw.Mixed) label.Children.Add(new TextBlock { Text = "mixed", FontSize = 11, Foreground = Ui.Dim, VerticalAlignment = VerticalAlignment.Center });
            if (sw.ChatOverride) label.Children.Add(new TextBlock { Text = "changed here", FontSize = 11, Foreground = Ui.Tk("accent"), VerticalAlignment = VerticalAlignment.Center });
            ToolTip.SetTip(label, sw.Description);
            var key = sw.Key;
            var picker = ModePicker(sw.Mixed ? null : sw.Mode, sw.ChatOverride, mode =>
            {
                host.SetForChat(chatId, key, mode);
                Dispatcher.UIThread.Post(Redraw);
            });
            panel.Children.Add(new DockPanel { Margin = new Thickness(0, 1), Children = { picker.Dock(Dock.Right), label } });
        }
        return new ScrollViewer { Content = panel, MaxHeight = 560 };
    }

    /// <summary>Off / Ask / On; clicking the chosen one again on a row set here goes back to what it would be otherwise.</summary>
    internal static StackPanel ModePicker(AiToolMode? current, bool setHere, Action<AiToolMode?> changed)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (var (mode, text, tip) in new[] { (AiToolMode.Off, "Off", "Not offered"), (AiToolMode.Ask, "Ask", "Asks you before each use"), (AiToolMode.On, "On", "Used freely") })
        {
            var b = new Avalonia.Controls.Primitives.ToggleButton { Content = text, IsChecked = current == mode, Padding = new Thickness(9, 2), MinWidth = 42, FontSize = 12, HorizontalContentAlignment = HorizontalAlignment.Center };
            ToolTip.SetTip(b, current == mode && setHere ? tip + " (click again to follow the provider and avamux)" : tip);
            b.Click += (_, _) => changed(current == mode && setHere ? null : mode);
            panel.Children.Add(b);
        }
        return panel;
    }

    /// <summary>Saves the tools this chat has on now as a profile, and gives the chat that profile.</summary>
    private async Task SaveToolsAsProfileAsync(IAiToolHost host, AiToolScope scope)
    {
        var name = await Ui.PromptAsync(Ui.Owner(this), "Save tools as a profile", "Name (\"Read only research\", \"Networking\"…)", "");
        if (string.IsNullOrWhiteSpace(name)) return;
        var tools = host.ToolsFor(scope).ToDictionary(t => "tool:" + t.Tool.Name, t => (AiToolMode?)(t.Ask ? AiToolMode.Ask : AiToolMode.On));
        var saved = host.SaveProfile(new AiToolProfile("", name.Trim(), "", tools));
        foreach (var sw in host.Switches(scope).Where(x => x.ChatOverride)) host.SetForChat(scope.ChatId!, sw.Key, null);
        host.SetChatProfile(scope.ChatId!, saved.Id);
        Ui.Toast(this, "Profile saved", $"{saved.Name}: {tools.Count} tools. Settings → Plugins → MCP tools edits it.");
    }

    // ---- the model server a pi chat needs ----

    /// <summary>Whether the local server the chosen pi provider and model talk to answers; when not, a bar offers to start one.</summary>
    private void CheckServer()
    {
        // A check still running is for what was chosen before: this one runs when it is done.
        if (_serverChecking) { _serverAgain = true; return; }
        if (_serverStarting || !IsEffectivelyVisible) return;
        var (config, model) = ServerChoice();
        if (config is null) { _serverBar.IsVisible = false; return; }
        _serverChecking = true;
        _serverAgain = false;
        Task.Run(() => App.Services.Workloads.CheckEndpointAsync(config, model)).ContinueWith(t => Dispatcher.UIThread.Post(() =>
        {
            _serverChecking = false;
            // The provider or model changed while it ran: what it found is about something no longer shown.
            if (_serverAgain || ServerChoice() is var (nowConfig, nowModel) && (nowConfig?.Id != config.Id || nowModel != model)) { CheckServer(); return; }
            var check = t.IsCompletedSuccessfully ? t.Result : null;
            if (check is null || check.Answering) { _serverBar.IsVisible = false; return; }
            var harness = HarnessProvider.Runs(config.Kind);
            var whose = check.Name is { Length: > 0 } name ? harness ? name : $"{config.Name}'s provider {name}" : config.Name;
            _serverText.Text = check.Serving is { } other
                ? $"Port {check.Port} is serving {other}, not {check.Name ?? "this chat's model"}. Start it there (that stops {other}):"
                : check.Profiles.Count > 0
                ? $"Nothing answers on port {check.Port} ({whose}). Start a model server there:"
                : $"Nothing answers on port {check.Port} ({whose}), and no profile in AI Workloads serves that port.";
            // An avamux chat's model is a profile: that is the one to start. Otherwise keep what was picked, if it is still offered.
            var wanted = harness && model is { } m && m.StartsWith("profile:", StringComparison.Ordinal) ? m["profile:".Length..] : null;
            var keep = wanted is not null && check.Profiles.Any(p => p.Id == wanted) ? wanted
                : check.Serving is null && _serverProfiles.SelectedItem is ComboBoxItem { Tag: string sel } && check.Profiles.Any(p => p.Id == sel) ? sel : check.Profiles.FirstOrDefault()?.Id;
            _fillingServer = true;
            try
            {
                _serverProfiles.ItemsSource = check.Profiles.Select(p => new ComboBoxItem { Content = p.Name + (p.Context > 0 ? $" · {p.Context / 1024}K" : ""), Tag = p.Id }).ToList();
                _serverProfiles.SelectedItem = _serverProfiles.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == keep);
            }
            finally { _fillingServer = false; }
            _serverProfiles.IsVisible = _serverStart.IsVisible = check.Profiles.Count > 0;
            _serverBar.IsVisible = true;
        }));
    }

    private void ServerSoon() => (_serverSoon ??= Ui.Debounced(CheckServer, 300))();

    /// <summary>The provider and model the header shows now.</summary>
    private (AiProviderConfig? Config, string? Model) ServerChoice()
    {
        var config = _shownProvider is { } p ? Ai.Config(p) : null;
        return (config, _shownModel is { Length: > 0 } m ? m : config?.Model);
    }

    private async Task StartServerAsync()
    {
        if (_serverProfiles.SelectedItem is not ComboBoxItem { Tag: string id } || App.Services.Workloads.Profile(id) is not { } profile) return;
        _serverStarting = true;
        _serverStart.IsEnabled = false;
        _serverText.Text = $"Starting {profile.Name}…";
        try { await WorkloadsPage.StartProfileAsync(this, profile, askContext: false); }
        finally
        {
            _serverStarting = false;
            _serverStart.IsEnabled = true;
            CheckServer();
        }
    }

    /// <summary>What a new chat will use, as the header's dropdowns and folder show it, before the first message.</summary>
    private void UpdateEmpty()
    {
        if (_chatId is not null) return;
        if (MediaChat)
        {
            _empty.Text = MediaEmptyText();
            return;
        }
        if (HelpChat)
        {
            var on = ModelName(HelpProvider.ProviderId, _shownModel) is { Length: > 0 } m ? m : "the first chat model that runs";
            _empty.Text = "Ask anything about avamux: what a page or setting does, which of your models and settings suit a job, " +
                "a prompt for a picture, how to edit or combine pictures, where logs are kept, why something failed.\n" +
                $"It answers from avamux's documentation and your setup, on {on} (choose another above). It cannot see your screen or act: paste what it needs to see.";
            return;
        }
        if (_shownProvider is not { } id || Ai.Config(id) is not { } config)
        {
            _empty.Text = "No AI provider is set up. Add one under Settings → AI Chat (Claude Code and pi are there to start with).";
            return;
        }
        var provider = config.Name;
        var model = ModelName(id, _shownModel) is { Length: > 0 } name ? $" ({name})" : "";
        _empty.Text = $"Type a message below to start a conversation with {provider}{model}.\nIt works in {_pendingFolder ?? Ai.DefaultFolder}.";
    }

    /// <summary>Runs a header change once the event that asked for it is over, and says when it fails.</summary>
    private void Later(Func<Task> work) => Dispatcher.UIThread.Post(async () =>
    {
        try { await work(); }
        catch (Exception ex) { Ui.Toast(this, "AI Chat", ex.GetBaseException().Message); }
    });

    /// <summary>Learns a provider's model names (for the header), and shows them when they come.</summary>
    private async Task LoadModelsAsync(AiProviderConfig config)
    {
        _modelNames[config.Id] = [];
        IReadOnlyList<AiModel> models;
        try { models = await Ai.ModelsAsync(config.Id); }
        catch { _modelNames.Remove(config.Id); return; }
        _modelNames[config.Id] = models.Where(m => m.Id.Length > 0).GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First().Name);
        RefreshChoice();
        UpdateEmpty();
    }

    internal async Task ConfigureAsync(string? provider = null, string? model = null, string? effort = null, string? folder = null)
    {
        if (_chatId is not { } id)
        {
            // No chat yet: the choice applies to the one the next message starts.
            if (provider is not null)
            {
                App.Services.Config.Set("ai.chatProvider", System.Text.Json.Nodes.JsonValue.Create(provider));
                // A model or effort picked for the last provider does not carry over to another.
                _pendingModel = _pendingEffort = null;
            }
            _pendingModel = model ?? _pendingModel;
            _pendingEffort = effort ?? _pendingEffort;
            _pendingFolder = folder ?? _pendingFolder;
            if (provider is not null || folder is not null) RefreshHeader();
            else { UpdateEmpty(); RefreshBusy(); }
            // Another model may need another server: the bar that offers to start one follows.
            if (model is not null) ServerSoon();
            return;
        }
        await RunAsync(() => Chats.ConfigureAsync(id, provider, model, effort, folder));
        RefreshHeader();
    }

    private string? _pendingModel, _pendingEffort, _pendingFolder;

    private async Task ChooseFolderAsync()
    {
        var folders = await Ui.Owner(this).StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "The folder the agent works in", AllowMultiple = false });
        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } path) return;
        await ConfigureAsync(folder: path);
        RefreshHeader();
    }

    // ---- sending ----

    /// <summary>Runs a chat operation, telling the user when it fails.</summary>
    internal async Task RunAsync(Func<Task> work)
    {
        try { await work(); }
        catch (Exception ex) { Ui.Toast(this, "AI Chat", ex.GetBaseException().Message); }
        finally { RefreshBusy(); }
    }

    private async Task SendAsync(bool steer = true)
    {
        var text = (_input.Text ?? "").Trim();
        if (text.Length == 0 && _attachments.Count == 0 && _pendingFiles.Count == 0) return;
        if (_chatId is null)
        {
            if (Ai.Providers.Count == 0 && !MediaChat) { Ui.Toast(this, "No AI provider is set up", "Add one under Settings → AI Chat."); return; }
            var chat = Chats.Create(new AiChatRequest
            {
                ProviderId = MediaChat ? Avamux.Core.Media.MediaProvider.ProviderId : _shownProvider,
                Model = _pendingModel ?? (MediaChat ? Avamux.Core.Media.MediaModes.Image : null), Effort = _pendingEffort, WorkingDirectory = _pendingFolder,
            });
            _pendingModel = _pendingEffort = _pendingFolder = null;
            // Settings chosen before the first message become the chat's.
            foreach (var (k, v) in _pendingMedia) Chats.SetMediaSetting(chat.Id, k, v);
            _pendingMedia.Clear();
            // Tools chosen before the first message become the chat's.
            try { Ai.ToolHost?.MoveChat(_draftTools, chat.Id); } catch (Exception ex) { Avamux.Core.Logging.Log.Warn("ai", "Could not keep the chat's tools: " + ex.Message); }
            _draftTools = NewDraftTools();
            Open(chat.Id);
            foreach (var f in _pendingFiles) AttachFile(f);
            _pendingFiles.Clear();
        }
        var id = _chatId!;
        var attachments = _attachments.ToList();
        _attachments.Clear();
        _chips.Children.Clear();
        _input.Text = "";
        _stick = true;
        if (Chats.IsBusy(id))
        {
            // The reply is still being written: this steers it, or waits for it.
            await Chats.QueueAsync(id, text, attachments, steer);
            RefreshQueued();
            return;
        }
        var send = Chats.SendTypedAsync(id, text, attachments); // the chat's owner (a plugin) may add to it
        RefreshBusy();
        await RunAsync(() => send);
    }

    private void OnInputKey(object? sender, KeyEventArgs e)
    {
        // Tab takes the first prompt template offered.
        if (e.Key == Key.Tab && e.KeyModifiers == KeyModifiers.None && _slash.IsVisible && _slashFirst is { } first)
        {
            e.Handled = true;
            UseSlash(first);
            return;
        }
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            e.Handled = true;
            // Alt+Enter: while a reply is being written, send this after it rather than steering it.
            if (_send.IsEnabled) _ = SendAsync(steer: !e.KeyModifiers.HasFlag(KeyModifiers.Alt));
            return;
        }
        var paste = e.Key == Key.V && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)) || e.Key == Key.Insert && e.KeyModifiers == KeyModifiers.Shift;
        if (!paste) return;
        e.Handled = true;
        _ = PasteAsync();
    }

    // ---- prompt templates ----

    private (string Folder, DateTime At, List<HarnessTemplates.Template> List)? _templates;
    private string? _slashFirst;

    private List<HarnessTemplates.Template> Templates(string folder)
    {
        if (_templates is { } t && t.Folder == folder && DateTime.UtcNow - t.At < TimeSpan.FromSeconds(10)) return t.List;
        var list = HarnessTemplates.Load(folder, Ai.Dir);
        _templates = (folder, DateTime.UtcNow, list);
        return list;
    }

    /// <summary>While "/name" is being typed in an avamux chat: the prompt templates (and /compact) it could be, to click or Tab to.</summary>
    private void ShowSlash()
    {
        var text = _input.Text ?? "";
        var providerId = Current?.ProviderId ?? _shownProvider;
        var harness = providerId is not null && Ai.Config(providerId) is { } cfg && Ai.Kind(cfg.Kind) is HarnessProvider;
        _slashFirst = null;
        if (!harness || !text.StartsWith('/') || text.Any(char.IsWhiteSpace)) { _slash.IsVisible = false; return; }
        var typed = text[1..];
        var offers = new List<(string Name, string? Hint, string Description)> { ("compact", "[what to focus on]", "Summarize the conversation so far, and go on from the summary") };
        offers.AddRange(Templates(Current?.Folder ?? _pendingFolder ?? Ai.DefaultFolder).Select(t => (t.Name, t.Hint, t.Description)));
        var matches = offers.Where(o => o.Name.StartsWith(typed, StringComparison.OrdinalIgnoreCase)).Take(8).ToList();
        _slash.Children.Clear();
        if (matches.Count == 0 || matches.Count == 1 && matches[0].Name == typed) { _slash.IsVisible = false; return; }
        _slashFirst = matches[0].Name;
        foreach (var (name, hint, description) in matches)
        {
            var line = new TextBlock { FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
            line.Inlines!.Add(new Avalonia.Controls.Documents.Run("/" + name) { FontWeight = FontWeight.SemiBold });
            if (hint is { Length: > 0 }) line.Inlines.Add(new Avalonia.Controls.Documents.Run("  " + hint) { Foreground = Ui.Dim });
            if (description.Length > 0) line.Inlines.Add(new Avalonia.Controls.Documents.Run("  —  " + description) { Foreground = Ui.Dim });
            var button = new Button { Content = line, Classes = { "flat" }, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 3) };
            var n = name;
            button.Click += (_, _) => UseSlash(n);
            _slash.Children.Add(button);
        }
        ToolTip.SetTip(_slash, "Tab takes the first");
        _slash.IsVisible = true;
    }

    private void UseSlash(string name)
    {
        _input.Text = "/" + name + " ";
        _input.CaretIndex = _input.Text.Length;
        _slash.IsVisible = false;
        FocusInput();
    }

    /// <summary>Paste: copied files and pictures become attachments; text goes into the box.</summary>
    private async Task PasteAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var files = await ClipboardFiles.FilesAsync(top);
            if (files.Count > 0) { foreach (var f in files) AttachFile(f); return; }
            var text = top.Clipboard is { } c ? await c.TryGetTextAsync() : null;
            if (string.IsNullOrEmpty(text) && await ClipboardFiles.PngAsync(top) is { } png)
            {
                AttachBytes(png, $"Pasted image {DateTime.Now:yyyyMMdd-HHmmss}.png");
                return;
            }
            if (!string.IsNullOrEmpty(text))
            {
                var at = _input.CaretIndex;
                var current = _input.Text ?? "";
                var start = Math.Min(_input.SelectionStart, _input.SelectionEnd);
                var end = Math.Max(_input.SelectionStart, _input.SelectionEnd);
                if (end > start) { current = current.Remove(start, end - start); at = start; }
                _input.Text = current.Insert(Math.Min(at, current.Length), text);
                _input.CaretIndex = Math.Min(at, current.Length) + text.Length;
            }
        }
        catch (Exception ex) { Ui.Toast(this, "Could not paste", ex.GetBaseException().Message); }
    }

    private static IReadOnlyList<string> Dropped(DragEventArgs e) =>
        e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).Where(p => p is not null && File.Exists(p)).Select(p => p!).ToList() ?? [];

    private async Task PickFilesAsync()
    {
        var files = await Ui.Owner(this).StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Attach pictures or files", AllowMultiple = true });
        foreach (var f in files) if (f.TryGetLocalPath() is { } p) AttachFile(p);
    }

    private void AttachFile(string path)
    {
        if (_chatId is not { } id) { _pendingFiles.Add(path); AddChip(new AiChatAttachment(path, Avamux.Core.Web.WebServer.MimeOf(path), System.IO.Path.GetFileName(path)), pending: true); return; }
        try { var a = Chats.Attach(id, path); _attachments.Add(a); AddChip(a); }
        catch (Exception ex) { Ui.Toast(this, "Could not attach " + System.IO.Path.GetFileName(path), ex.Message); }
    }

    private void AttachBytes(byte[] data, string name)
    {
        if (_chatId is null)
        {
            var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), name);
            File.WriteAllBytes(tmp, data);
            AttachFile(tmp);
            return;
        }
        var a = Chats.AttachBytes(_chatId, data, name);
        _attachments.Add(a);
        AddChip(a);
    }

    private void AddChip(AiChatAttachment a, bool pending = false)
    {
        Control preview = a.IsImage ? ChatMessageView.Picture(a.Path, a.Name, 90, 64) : new TextBlock { Text = "📎 " + a.Name, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        Border chip = null!;
        var remove = Ui.IconButton(Icons.Close, "Remove", () =>
        {
            _chips.Children.Remove(chip);
            if (pending) _pendingFiles.Remove(a.Path); else _attachments.Remove(a);
        });
        chip = new Border
        {
            Background = Ui.Tk("bgDeep"), CornerRadius = Ui.R(6), Padding = new Thickness(6, 3), Margin = new Thickness(0, 0, 6, 0),
            Child = Ui.Row(4, preview, remove),
        };
        ToolTip.SetTip(chip, a.Path);
        _chips.Children.Add(chip);
    }

    // ---- questions and permission requests ----

    private void RefreshCards()
    {
        _cards.Children.Clear();
        if (_chatId is not { } id) return;
        foreach (var r in Chats.Requests(id))
            _cards.Children.Add(r.Request switch
            {
                AiPermissionRequest p => PermissionCard(id, p),
                AiQuestionRequest q => QuestionCard(id, q),
                _ => new Panel(),
            });
    }

    private static Border Card(Control child, string token) => new()
    {
        Background = new SolidColorBrush(Ui.Color(token), 0.12), BorderBrush = Ui.Tk(token), BorderThickness = new Thickness(1), CornerRadius = Ui.R(8),
        Padding = new Thickness(12, 10), Child = child,
    };

    private Control PermissionCard(string chatId, AiPermissionRequest p)
    {
        var reason = new TextBox { PlaceholderText = "Why not (optional, passed on)", MinWidth = 220 };
        Task Answer(AiDecision d) => RunAsync(() => Chats.AnswerAsync(chatId, p.Id, new AiAnswer { Decision = d, Reason = d == AiDecision.Deny && reason.Text is { Length: > 0 } t ? t : null }));
        var allow = Ui.TextButton("Allow", () => _ = Answer(AiDecision.Allow));
        allow.Classes.Add("accent");
        var body = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Ui.Row(8, new PathIcon { Data = Icons.Lock, Width = 14, Height = 14, Foreground = Ui.Tk("warn") }, new TextBlock { Text = $"Allow {p.Tool}?", FontWeight = FontWeight.SemiBold }),
                new SelectableTextBlock { Text = p.Summary, FontFamily = Ui.Mono, FontSize = 12, TextWrapping = TextWrapping.Wrap },
            },
        };
        if (p.InputJson is { Length: > 2 } json && json.Length > p.Summary.Length + 20)
            body.Children.Add(new Expander { Header = "Details", Content = new SelectableTextBlock { Text = PrettyJson(json), FontFamily = Ui.Mono, FontSize = 11.5, TextWrapping = TextWrapping.Wrap } });
        body.Children.Add(Ui.Row(6, allow, Ui.TextButton("Allow for this chat", () => _ = Answer(AiDecision.AllowForSession), $"Allow {p.Tool} for the rest of this conversation"),
            Ui.TextButton("Deny", () => _ = Answer(AiDecision.Deny)), reason));
        return Card(body, "warn");
    }

    private static string PrettyJson(string json)
    {
        try { return System.Text.Json.Nodes.JsonNode.Parse(json)!.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }); } catch { return json; }
    }

    private Control QuestionCard(string chatId, AiQuestionRequest q)
    {
        var body = new StackPanel { Spacing = 10 };
        var answers = new Dictionary<string, Func<string?>>();
        foreach (var question in q.Questions)
        {
            var part = new StackPanel { Spacing = 6 };
            var head = Ui.Row(8, new PathIcon { Data = Icons.HelpCircle, Width = 14, Height = 14, Foreground = Ui.Tk("accent") });
            if (question.Header is { Length: > 0 } h) head.Children.Add(Ui.Chip(h, Ui.Tk("accent"), 11));
            head.Children.Add(new TextBlock { Text = question.Question, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, MaxWidth = 700 });
            part.Children.Add(head);
            var other = new TextBox { PlaceholderText = question.Options.Count > 0 ? "Or type an answer of your own" : "Your answer", MinWidth = 300 };
            var picked = new HashSet<string>();
            if (question.Options.Count > 0)
            {
                var options = new WrapPanel();
                foreach (var o in question.Options)
                {
                    var label = o.Label;
                    Control choice;
                    if (question.MultiSelect)
                    {
                        var box = new CheckBox { Content = label };
                        box.IsCheckedChanged += (_, _) => { if (box.IsChecked == true) picked.Add(label); else picked.Remove(label); };
                        choice = box;
                    }
                    else
                    {
                        var button = Ui.TextButton(label, () =>
                        {
                            // One question with single choices: a click answers it.
                            if (q.Questions.Count == 1) _ = RunAsync(() => Chats.AnswerAsync(chatId, q.Id, new AiAnswer { Answers = { [question.Question] = label } }));
                            else { picked.Clear(); picked.Add(label); }
                        });
                        choice = button;
                    }
                    if (o.Description is { Length: > 0 } d) ToolTip.SetTip(choice, d);
                    choice.Margin = new Thickness(0, 0, 6, 6);
                    options.Children.Add(choice);
                    if (o.Description is { Length: > 0 } desc && q.Questions.Count == 1 && !question.MultiSelect && question.Options.Count <= 4)
                        ToolTip.SetTip(choice, desc);
                }
                part.Children.Add(options);
            }
            part.Children.Add(other);
            answers[question.Question] = () => other.Text is { Length: > 0 } typed ? typed : picked.Count > 0 ? string.Join(", ", picked) : null;
            body.Children.Add(part);
        }
        var submit = Ui.TextButton("Answer", () =>
        {
            var given = answers.ToDictionary(a => a.Key, a => a.Value());
            if (given.Values.Any(v => v is null)) { Ui.Toast(this, "Answer every question first"); return; }
            _ = RunAsync(() => Chats.AnswerAsync(chatId, q.Id, new AiAnswer { Answers = given.ToDictionary(x => x.Key, x => x.Value!) }));
        });
        submit.Classes.Add("accent");
        body.Children.Add(Ui.Row(6, submit, Ui.TextButton("Skip", () => _ = RunAsync(() => Chats.AnswerAsync(chatId, q.Id, new AiAnswer { Decision = AiDecision.Deny, Reason = "The user chose not to answer." })))));
        return Card(body, "accent");
    }

    // ---- reading aloud as replies are written ----

    private void AutoSpeak()
    {
        if (!App.Services.Config.Settings.Speech.AutoSpeak || !App.Services.Speech.Enabled) return;
        if (Current?.Owner is not null) return; // its plugin reads it aloud, in its own voice
        var last = _rows.LastOrDefault()?.Message;
        if (last is null || last.Role != "assistant") return;
        if (_autoSpokenId != last.Id)
        {
            if (!last.IsWriting) return; // only replies being written now
            _autoSpokenId = last.Id;
            App.Services.Speech.Stop();
            _autoSpoken = App.Services.Speech.Stream(last.Id);
            _ = App.Services.Speech.StartAsync();
        }
        _autoSpoken?.Update(last.Text);
        if (!last.IsWriting) { _autoSpoken?.Finish(); _autoSpoken = null; }
    }

    // ---- managing ----

    private async Task RenameAsync(string? id)
    {
        if (id is null || Chats.Find(id) is not { } c) return;
        var title = await Ui.PromptAsync(Ui.Owner(this), "Rename chat", "Title", c.Title);
        if (!string.IsNullOrWhiteSpace(title)) Chats.Rename(id, title);
        if (id == _chatId) _title.Text = Chats.Get(id).Title;
    }

    private async Task DeleteAsync(string id)
    {
        if (Chats.Find(id) is not { } c) return;
        if (!await Ui.ConfirmAsync(Ui.Owner(this), "Delete chat", $"Delete \"{c.Title}\" and its attachments?")) return;
        await RunAsync(() => Chats.DeleteAsync(id));
        if (id == _chatId) { var next = Chats.List().FirstOrDefault(); if (next is not null) Open(next.Id); else ShowEmpty(); }
    }
}

/// <summary>How full the conversation's context is: a ring and a percentage, the numbers in the tooltip.</summary>
public sealed class ContextRing : UserControl
{
    private readonly Arc _arc = new() { Width = 20, Height = 20, StrokeThickness = 3, StartAngle = -90, SweepAngle = 0 };
    private readonly TextBlock _text = new() { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Foreground = Ui.Dim };

    public ContextRing()
    {
        var back = new Ellipse { Width = 20, Height = 20, Stroke = Ui.Tk("lineSoft"), StrokeThickness = 3 };
        Content = Ui.Row(5, new Panel { Children = { back, _arc }, VerticalAlignment = VerticalAlignment.Center }, _text);
        VerticalAlignment = VerticalAlignment.Center;
        Set(null, null, null);
    }

    public void Set(long? tokens, long? window, double? cost)
    {
        IsVisible = tokens is not null;
        if (tokens is not { } t) return;
        var fraction = window is > 0 ? Math.Clamp((double)t / window.Value, 0, 1) : 0;
        _arc.SweepAngle = 360 * fraction;
        _arc.Stroke = Ui.Tk(fraction > 0.85 ? "error" : fraction > 0.6 ? "warn" : "accent");
        _text.Text = window is > 0 ? $"{fraction * 100:0}%" : $"{t / 1000.0:0.#}k";
        ToolTip.SetTip(this, $"Context: {t:N0} tokens" + (window is > 0 ? $" of {window:N0}" : "") + (cost is > 0 ? $"\nCost so far: ${cost:0.0000}" : ""));
    }
}

/// <summary>Opens conversations in the window's AI Chat page (for AI Actions and <c>avamux ai chat new</c>).</summary>
public sealed class AppChatHost(MainWindow window) : IAiChatHost
{
    public Task<string> OpenChatAsync(AiChatRequest request) => Dispatcher.UIThread.InvokeAsync(() =>
    {
        window.Navigate("chat");
        var page = window.Page<ChatPage>("chat") ?? throw new InvalidOperationException("AI Chat is not available.");
        return page.OpenNew(request);
    }).GetTask();

    public Task ShowChatAsync(string chatId) => Dispatcher.UIThread.InvokeAsync(() =>
    {
        window.Navigate("chat");
        window.Page<ChatPage>("chat")?.Open(chatId);
    }).GetTask();

    public Task<IPluginWindow> ShowChatWindowAsync(string chatId, string title, PluginWindowOptions options) => Dispatcher.UIThread.InvokeAsync(() =>
    {
        var w = new PluginWindow(title, new ChatPage(only: chatId), options);
        w.ShowPlaced();
        return (IPluginWindow)w;
    }).GetTask();

    public object CreateChatView(string chatId, bool overlay) => new ChatPage(only: chatId, overlay: overlay);
}
