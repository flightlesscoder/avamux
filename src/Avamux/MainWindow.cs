using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avamux.Core.Commands;
using Avamux.Core.Nav;
using Avamux.Views;

namespace Avamux;

public sealed class MainWindow : AppWindow
{
    private sealed record NavItem(string Key, string Label, string Tip, Geometry Icon);

    private static readonly NavItem[] NavItems =
    [
        new("terminals", "Terminals", "Terminals", Icons.Console),
        new("search", "Search", "Search everything", Icons.Magnify),
        new("today", "Today", "Open today's daily note in the wiki", Icons.CalendarToday),
        new("open", "Open", "Open a file or folder, or one opened recently\nDrop files or folders here to open them", Icons.FolderOpen),
        new("settings", "Settings", "Settings", Icons.Cog),
        new("watching", "Watching", "Watching", Icons.Eye),
        new("events", "Events", "Events", Icons.CalendarClock),
        new("dashboard", "Dashboard", "Dashboard", Icons.ViewDashboard),
        new("logs", "Logs", "Logs", Icons.TextBoxOutline),
        new("wiki", "Wiki", "Wiki", Icons.BookOpenVariant),
        new("repositories", "Repos", "Repositories", Icons.SourceBranch),
        new("activity", "Git Activity", "Git Activity: where the work goes across every repository of an organisation", Icons.ChartLine),
        new("interactive", "C# Interactive", "C# Interactive: run C# inside the running avamux", Icons.CodeBraces),
        new("caffeine", "Caffeine", "Caffeine: keep the computer awake", Icons.Coffee),
        new("system", "System", "System: CPU, memory, GPU, and what takes the space on each disk", Icons.Chip),
        new("chat", "AI Chat", "AI Chat", Icons.Forum),
        new("workloads", "AI Workloads", "AI Workloads: model servers, agents, queues and models on disk", Icons.Server),
    ];

    private readonly Dictionary<string, Control> _pages = new();
    private readonly ListBox _nav = new() { Classes = { "nav" }, Background = Brushes.Transparent, Padding = new Thickness(0, 8), SelectionMode = SelectionMode.Single };
    private readonly Panel _pageHost = new();
    private readonly Grid _main;
    private readonly ContentControl _boss = new() { IsVisible = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private string? _realTitle;
    private readonly List<Window> _hiddenForBoss = [];
    private readonly StackPanel _toasts = new() { Spacing = 8 };
    private readonly Popup _toastPopup;
    private string _navSignature = "";
    private bool _buildingNav;
    /// <summary>What each custom page that has been opened was running, to tell when it has to be started afresh.</summary>
    private readonly Dictionary<string, string> _customSignatures = new();

    private static NavService Custom => App.Services.Nav;
    private static Avamux.Core.Plugins.PluginService Plugins => App.Services.Plugins;
    /// <summary>The plugin page each open plugin page was built from: a plugin switched off and on again registers a new one.</summary>
    private readonly Dictionary<string, Avamux.Plugins.PluginPage> _pluginPages = new();

    public MainWindow()
    {
        Title = "avamux";
        Icon = AppIcon.Window;
        Width = 1320; Height = 840; MinWidth = 720; MinHeight = 420;
        // Toasts live in a popup (its own window) so they show above the native web views.
        _toastPopup = new Popup
        {
            PlacementTarget = _pageHost, Placement = PlacementMode.AnchorAndGravity, PlacementAnchor = Avalonia.Controls.Primitives.PopupPositioning.PopupAnchor.BottomRight,
            PlacementGravity = Avalonia.Controls.Primitives.PopupPositioning.PopupGravity.TopLeft, HorizontalOffset = -18, VerticalOffset = -18, IsLightDismissEnabled = false, Child = _toasts,
        };
        _main = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Children =
            {
                new Border { Background = Ui.Tk("bgDeep"), BorderBrush = Ui.Tk("lineSoft"), BorderThickness = new Thickness(0, 0, 1, 0), Child = _nav },
                _pageHost.At(0, 1),
                _toastPopup.At(0, 1),
            },
        };
        // The boss screen sits over everything; the pages stay where they are (hidden), so terminals keep running.
        Body = new Panel { Children = { _main, _boss } };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (BossKey() is { } key && key.Matches(e) || _boss.IsVisible && e.Key == Avalonia.Input.Key.Escape) { e.Handled = true; ToggleBoss(null); }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        App.Services.Caffeine.Changed += () => Dispatcher.UIThread.Post(BuildNav);
        // The keyboard in the navigation bar: ↑ ↓ Home End move through the pages without opening each one on the
        // way; Enter or Space opens the one with the keyboard and gives the keyboard to it.
        _nav.AddHandler(KeyDownEvent, (_, e) =>
        {
            var entries = _nav.Items.OfType<ListBoxItem>().Where(i => i.IsVisible).ToList();
            if (entries.Count == 0 || e.KeyModifiers != Avalonia.Input.KeyModifiers.None) return;
            var at = entries.FindIndex(i => i.IsFocused);
            if (at < 0) at = Math.Max(0, entries.FindIndex(i => i.IsSelected));
            var to = e.Key switch
            {
                Avalonia.Input.Key.Down => (at + 1) % entries.Count, Avalonia.Input.Key.Up => (at - 1 + entries.Count) % entries.Count,
                Avalonia.Input.Key.Home => 0, Avalonia.Input.Key.End => entries.Count - 1, _ => -1,
            };
            if (to >= 0) { e.Handled = true; entries[to].Focus(Avalonia.Input.NavigationMethod.Directional); return; }
            if (e.Key is Avalonia.Input.Key.Enter or Avalonia.Input.Key.Space)
            {
                e.Handled = true;
                var chosen = entries[at];
                if (ReferenceEquals(_nav.SelectedItem, chosen)) { if (chosen.Tag is string k) Show(k); }
                else _nav.SelectedItem = chosen;
                FocusPage();
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Regions.Mark(_nav, "Navigation", FocusNav);
        Regions.Mark(_pageHost, "Page", () => _pages.GetValueOrDefault(CurrentPage) is { } p && Regions.FocusFirst(p));
        _nav.SelectionChanged += (_, _) =>
        {
            if (_buildingNav || _nav.SelectedItem is not ListBoxItem { Tag: string key } entry) return;
            if (!IsAction(key)) { Show(key); return; }
            // "Today" and "Open" are actions, not pages: the entry of the page shown keeps the selection (today's
            // note may open in a wiki window, leaving this page in front), so the next click on it is a change again.
            // (Later, not inside the list's own selection change.)
            Dispatcher.UIThread.Post(() =>
            {
                _buildingNav = true;
                try { _nav.SelectedItem = NavEntry(CurrentPage); }
                finally { _buildingNav = false; }
                if (key == "open") OpenMenu.Show(entry);
                else OpenToday();
            });
        };
        // Terminals exists from the start so sessions created over IPC have a view to attach to.
        Terminals = new TerminalsPage();
        _pages["terminals"] = Terminals;
        _pageHost.Children.Add(Terminals);
        FollowTitle(Terminals);
        BuildNav();
        App.Services.Config.Changed += () => Dispatcher.UIThread.Post(BuildNav);
        Custom.Changed += () => Dispatcher.UIThread.Post(SyncCustomPages);
        Custom.MarksChanged += () => Dispatcher.UIThread.Post(BuildNav);
        Custom.ReloadRequested += page => Dispatcher.UIThread.Post(() => ReloadCustomPage(page.Key));
        Plugins.Changed += () => Dispatcher.UIThread.Post(SyncPluginPages);
        // Looking at the window is looking at the page in it: whatever it wanted attention for has been seen.
        Activated += (_, _) => { TaskbarAlert.Clear(this); if (IsCustom(CurrentPage)) Custom.ClearAttention(CurrentPage); };
        Ui.ThemeChanged += () => (_pages.GetValueOrDefault(CurrentPage) as IPage)?.OnShown();
        var start = App.Services.Config.Settings.Ui.StartPage;
        Navigate(ResolvePage(start) is { } first && IsShown(first) ? first : "terminals");
    }

    public TerminalsPage Terminals { get; }

    public bool BossShowing => _boss.IsVisible;

    private static Avalonia.Input.KeyGesture? BossKey()
    {
        var text = App.Services.Config.Settings.Ui.BossKey;
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return Avalonia.Input.KeyGesture.Parse(text.Trim()); } catch { return null; }
    }

    /// <summary>Shows (true), hides (false) or toggles (null) the boss screen.</summary>
    public void ToggleBoss(bool? show)
    {
        var want = show ?? !_boss.IsVisible;
        if (want == _boss.IsVisible) return;
        var ui = App.Services.Config.Settings.Ui;
        if (want)
        {
            var kind = BossScreen.Kinds.Contains(ui.BossScreen.Trim().ToLowerInvariant()) ? ui.BossScreen.Trim().ToLowerInvariant() : "spreadsheet";
            _boss.Content = BossScreen.Build(kind);
            _realTitle = Title;
            Title = BossScreen.TitleFor(kind);
            _toastPopup.IsOpen = false;
            _main.IsVisible = false;
            _boss.IsVisible = true;
            Avamux.Browser.BrowserHost.Instance.Sync();
            App.Services.Sounds.Quiet = true;
            if (ui.BossHidesWindows && Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime life)
                foreach (var w in life.Windows.Where(w => w != this && w.IsVisible && w.WindowState != WindowState.Minimized).ToList())
                {
                    _hiddenForBoss.Add(w);
                    w.WindowState = WindowState.Minimized;
                }
            _boss.Focus();
        }
        else
        {
            _boss.IsVisible = false;
            _boss.Content = null;
            _main.IsVisible = true;
            Avamux.Browser.BrowserHost.Instance.Sync();
            Title = _realTitle ?? "avamux";
            _realTitle = null;
            UpdateTitle();
            App.Services.Sounds.Quiet = false;
            foreach (var w in _hiddenForBoss) w.WindowState = WindowState.Normal;
            _hiddenForBoss.Clear();
            Activate();
            (_pages.GetValueOrDefault(CurrentPage) as IPage)?.OnShown();
        }
    }
    public string CurrentPage { get; private set; } = "terminals";
    /// <summary>The page shown before the current one (for "go back to the last page").</summary>
    public string? PreviousPage { get; private set; }

    public T? Page<T>(string key) where T : Control => GetOrCreate(key) as T;

    /// <summary>A page that has been made already (shown at least once), without making it.</summary>
    public T? MadePage<T>(string key) where T : Control => _pages.GetValueOrDefault(key) as T;

    /// <summary>The pages in the navigation, in its order: key, name and icon (the command palette's "Go to").</summary>
    public IReadOnlyList<(string Key, string Label, Geometry Icon)> Destinations() =>
        NavItems.Where(i => IsShown(i.Key) && !IsAction(i.Key)).Select(i => (i.Key, i.Tip.Split(':')[0], (Geometry)i.Icon))
            .Concat(Plugins.Pages().Select(p => (PluginKey(p.Page), p.Page.Name, PluginIcon(p.Page))))
            .Concat(Custom.Pages.Where(p => p.Enabled).Select(p => (p.Key, p.Name, (Geometry)CustomPages.IconFor(p)))).ToList();

    /// <summary>The AI pages are only in the navigation when switched on under Settings → AI Workloads.</summary>
    private static bool IsShown(string key)
    {
        if (IsCustom(key)) return Custom.Find(key) is { Enabled: true };
        if (IsPlugin(key)) return Plugins.FindPage(key) is not null;
        var ai = App.Services.Config.Settings.Ai;
        return key switch { "chat" => ai.Chat, "workloads" => ai.Workloads, "open" => App.Services.Config.Settings.Recent.NavButton, _ => true };
    }

    /// <summary>Entries of the navigation that do something rather than show a page.</summary>
    private static bool IsAction(string key) => key is "today" or "open";

    private static bool IsCustom(string key) => key.StartsWith(CustomPage.KeyPrefix, StringComparison.Ordinal);
    private static bool IsPlugin(string key) => key.StartsWith(Avamux.Core.Plugins.PluginService.PageKeyPrefix, StringComparison.Ordinal);
    private static string PluginKey(Avamux.Plugins.PluginPage page) => Avamux.Core.Plugins.PluginService.PageKeyPrefix + page.Id;
    private static Geometry PluginIcon(Avamux.Plugins.PluginPage page) => Icons.Resolve(page.Icon) ?? Icons.Puzzle;

    /// <summary>The key of a page given as a built-in name, a custom page's key, or a custom page's name. Null when there is none.</summary>
    private static string? ResolvePage(string page) =>
        page == "today" || CommandRegistry.Pages.Contains(page) ? page
        : Custom.Find(page) is { Enabled: true } custom ? custom.Key
        : Plugins.FindPage(page) is { } plugin ? PluginKey(plugin) : null;

    private void BuildNav()
    {
        var settings = App.Services.Config.Settings;
        var mini = settings.Ui.NavStyle.Trim().Equals("mini", StringComparison.OrdinalIgnoreCase);
        var custom = Custom.Pages.Where(p => p.Enabled).ToList();
        var pluginPages = Plugins.Pages().Select(p => p.Page).ToList();
        var caffeine = App.Services.Caffeine.Status;
        var signature = $"{mini}|{settings.Ai.Chat}|{settings.Ai.Workloads}|{settings.Recent.NavButton}|{caffeine.Mode}|{caffeine.Holding}|" +
                        string.Join("|", custom.Select(p => $"{p.Id}\u001f{p.Name}\u001f{p.Icon}\u001f{p.Kind}\u001f{Custom.Attention(p.Id)}\u001f{Custom.Badge(p.Id)}")) + "|plugins|" +
                        string.Join("|", pluginPages.Select(p => $"{p.Id}\u001f{p.Name}\u001f{p.Icon}"));
        if (signature == _navSignature) return;
        _navSignature = signature;
        _buildingNav = true;
        try
        {
            _nav.Items.Clear();
            _nav.Width = mini ? 46 : 92;
            _nav.Classes.Set("mini", mini);
            var items = NavItems.Where(i => IsShown(i.Key)).Select(i => (Item: i, Page: (CustomPage?)null))
                .Concat(pluginPages.Select(p => (Item: new NavItem(PluginKey(p), p.Name, p.Tip.Length > 0 ? $"{p.Name}\n{p.Tip}" : p.Name, PluginIcon(p)), Page: (CustomPage?)null)))
                .Concat(custom.Select(p => (Item: new NavItem(p.Key, p.Name, $"{p.Name}\n{p.Target}", CustomPages.IconFor(p)), Page: (CustomPage?)p)));
            foreach (var (item, page) in items)
            {
                var content = new StackPanel { Spacing = 4, Margin = new Thickness(0, mini ? 8 : 9), HorizontalAlignment = HorizontalAlignment.Center };
                Control icon = new PathIcon { Data = item.Icon, Width = mini ? 17 : 22, Height = mini ? 17 : 22 };
                var tip = item.Tip;
                if (item.Key == "caffeine" && caffeine.Mode != Avamux.Core.Awake.CaffeineMode.Off)
                {
                    icon = new Panel { Children = { icon, new Border
                    {
                        Width = 9, Height = 9, CornerRadius = new CornerRadius(4.5), Background = Ui.Tk(caffeine.Holding ? "ok" : "faint"),
                        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -5, -9, 0), IsHitTestVisible = false,
                    } } };
                    tip += "\n" + caffeine.Describe(DateTime.Now);
                }
                if (page is not null && Mark(page) is { } mark)
                {
                    icon = new Panel { Children = { icon, mark } };
                    if (Custom.Attention(page.Id) is { } wants) tip += "\n" + (wants.Length > 0 ? wants : "Needs attention");
                }
                content.Children.Add(icon);
                if (!mini) content.Children.Add(new TextBlock { Text = item.Label, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 76, TextTrimming = TextTrimming.CharacterEllipsis });
                var entry = new ListBoxItem { Tag = item.Key, Content = content, HorizontalContentAlignment = HorizontalAlignment.Center };
                // Files and folders dropped on Open open in avamux.
                if (item.Key == "open") OpenFiles.AcceptDrops(entry, highlight: on => entry.Background = on ? Ui.Tk("cellSel") : null);
                Avalonia.Automation.AutomationProperties.SetName(entry, item.Label);
                ToolTip.SetTip(entry, tip);
                ToolTip.SetPlacement(entry, PlacementMode.Right);
                if (mini) ToolTip.SetShowDelay(entry, 200);
                _nav.Items.Add(entry);
            }
            _nav.SelectedItem = NavEntry(CurrentPage);
        }
        finally { _buildingNav = false; }
        // The page that was showing may just have been switched off.
        if (!IsShown(CurrentPage)) Navigate("terminals");
    }

    /// <summary>The mark on a custom page's icon: its badge, or a dot while it wants attention. Null when it has neither.</summary>
    private static Control? Mark(CustomPage page)
    {
        var wants = Custom.Attention(page.Id) is not null;
        var badge = Custom.Badge(page.Id);
        if (!wants && badge is null) return null;
        var mark = new Border
        {
            Background = Ui.Tk(wants ? "warn" : "accent"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -5, -9, 0), IsHitTestVisible = false,
        };
        if (badge is null) { mark.Width = 9; mark.Height = 9; mark.CornerRadius = new CornerRadius(4.5); }
        else
        {
            mark.CornerRadius = new CornerRadius(7); mark.Padding = new Thickness(4, 0); mark.MinWidth = 14; mark.Height = 14;
            mark.Child = new TextBlock { Text = badge, FontSize = 9.5, FontWeight = FontWeight.SemiBold, Foreground = Ui.OnAccent, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        }
        return mark;
    }

    /// <summary>
    /// Brings the window in line with the custom pages after they changed: the navigation is rebuilt, and a page
    /// that was removed, switched off or pointed at something else is closed (its terminal ends, its plugin is
    /// let go). A page that is still wanted is opened again the next time it is shown.
    /// </summary>
    private void SyncCustomPages()
    {
        var wanted = Custom.Pages.Where(p => p.Enabled).ToDictionary(p => p.Key);
        var reopen = false;
        foreach (var key in _pages.Keys.Where(IsCustom).ToList())
        {
            if (wanted.TryGetValue(key, out var page) && _customSignatures.GetValueOrDefault(key) == page.Signature) continue;
            CloseCustomPage(key);
            if (key == CurrentPage) reopen = true;
        }
        BuildNav();
        if (reopen && IsShown(CurrentPage)) Show(CurrentPage);
    }

    /// <summary>After plugins changed: pages of plugins switched off (or switched on again, with a new page) are closed and disposed.</summary>
    private void SyncPluginPages()
    {
        var reopen = false;
        foreach (var key in _pages.Keys.Where(IsPlugin).ToList())
        {
            if (Plugins.FindPage(key) is { } now && _pluginPages.GetValueOrDefault(key) == now) continue;
            CloseCustomPage(key);
            if (key == CurrentPage) reopen = true;
        }
        BuildNav();
        if (reopen && IsShown(CurrentPage)) Show(CurrentPage);
    }

    private void CloseCustomPage(string key)
    {
        if (!_pages.Remove(key, out var page)) return;
        _customSignatures.Remove(key);
        _pluginPages.Remove(key);
        _pageHost.Children.Remove(page);
        try { (page as IDisposable)?.Dispose(); }
        catch (Exception ex) { Avamux.Core.Logging.Log.Error("page", $"Closing {key} failed", ex); }
    }

    private void ReloadCustomPage(string key)
    {
        if (!_pages.ContainsKey(key)) return; // not open: it starts fresh when it is next shown
        CloseCustomPage(key);
        if (key == CurrentPage && IsShown(key)) Show(key);
    }

    private ListBoxItem? NavEntry(string key) => _nav.Items.OfType<ListBoxItem>().FirstOrDefault(i => (string?)i.Tag == key);

    private Control GetOrCreate(string key)
    {
        if (_pages.TryGetValue(key, out var page)) return page;
        if (IsCustom(key) && Custom.Find(key) is { } custom)
        {
            try { page = CustomPages.Create(custom); }
            catch (Exception ex)
            {
                Avamux.Core.Logging.Log.Error("page", $"Could not open '{custom.Name}'", ex);
                page = CustomPages.Message(CustomPages.IconFor(custom), $"{custom.Name} could not be opened", ex.GetBaseException().Message, "Try again", () => Custom.Reload(custom.Id));
            }
            _customSignatures[key] = custom.Signature;
        }
        else if (IsPlugin(key) && Plugins.FindPage(key) is { } plugin)
        {
            try
            {
                page = plugin.CreateView() as Control ?? throw new InvalidOperationException("The plugin's page is not an Avalonia control.");
            }
            catch (Exception ex)
            {
                Avamux.Core.Logging.Log.Error("page", $"Could not open the plugin page '{plugin.Name}'", ex);
                page = CustomPages.Message(PluginIcon(plugin), $"{plugin.Name} could not be opened", ex.GetBaseException().Message);
            }
            _pluginPages[key] = plugin;
        }
        else page = key switch
        {
            "search" => new SearchPage(),
            "settings" => new SettingsPage(),
            "watching" => new WatchingPage(),
            "events" => new EventsPage(),
            "dashboard" => new DashboardPage(),
            "logs" => new LogsPage(),
            "wiki" => new WikiPage(),
            "repositories" => new RepositoriesPage(),
            "activity" => new GitActivityPage(),
            "interactive" => new Avamux.Scripting.InteractivePage(),
            "caffeine" => new CaffeinePage(),
            "system" => new SystemPage(),
            "chat" => new ChatPage(),
            "workloads" => new WorkloadsPage(),
            _ => new TextBlock { Text = key },
        };
        page.IsVisible = false;
        _pages[key] = page;
        _pageHost.Children.Add(page);
        FollowTitle(page);
        return page;
    }

    /// <summary>The window's title follows what the page in view is showing.</summary>
    private void FollowTitle(Control page)
    {
        page.PropertyChanged += (sender, e) =>
        {
            if (e.Property == PageTitle.DetailProperty && ReferenceEquals(sender, _pages.GetValueOrDefault(CurrentPage))) UpdateTitle();
        };
        // A plugin page says what it shows through the contract.
        if (page is Avamux.Plugins.IPageTitle titled)
        {
            PageTitle.SetDetail(page, titled.PageDetail);
            titled.PageDetailChanged += () => PageTitle.SetDetail(page, titled.PageDetail);
        }
    }

    /// <summary>The window's title: "avamux", the page's name, then what the page in view shows.</summary>
    private void UpdateTitle()
    {
        var page = _pages.GetValueOrDefault(CurrentPage);
        var title = PageTitle.Compose(page is null ? null : PageTitle.GetDetail(page), PageName(CurrentPage));
        // Under the boss screen the title stays disguised; the real one comes back with the page.
        if (_boss.IsVisible) _realTitle = title; else Title = title;
    }

    private string? PageName(string key) =>
        Destinations().FirstOrDefault(d => d.Key == key).Label
        ?? NavItems.FirstOrDefault(i => i.Key == key)?.Tip.Split(':')[0];

    /// <summary>Moves the keyboard to the navigation bar, as F6 does (and shows where it went).</summary>
    public void EnterNav() => Regions.Enter(_nav);

    /// <summary>Gives the keyboard to the navigation bar's entry for the page shown.</summary>
    public bool FocusNav()
    {
        var entry = _nav.SelectedItem as ListBoxItem ?? _nav.Items.OfType<ListBoxItem>().FirstOrDefault();
        return entry?.Focus(Avalonia.Input.NavigationMethod.Directional) ?? false;
    }

    /// <summary>
    /// Gives the keyboard to the page shown: what it is for (<see cref="IPage.FocusDefault"/>), else its first region,
    /// else the first thing in it. Done once the window is really the active one: going to a page from the which-key
    /// panel or the palette brings the window back first, and focus given before that never reaches a web view.
    /// </summary>
    public void FocusPage()
    {
        void Give()
        {
            if (_pages.GetValueOrDefault(CurrentPage) is not { IsVisible: true } page) return;
            if (page is IPage p && p.FocusDefault()) return;
            try { if (page is Avamux.Plugins.IPageFocus pf && pf.FocusDefault()) return; }
            catch (Exception ex) { Avamux.Core.Logging.Log.Warn("page", $"{CurrentPage}: {ex.Message}"); }
            var inner = Regions.In(this).Where(r => Avalonia.VisualTree.VisualExtensions.GetVisualAncestors(r).Contains(page) || ReferenceEquals(r, page)).ToList();
            if (inner.Count > 0) Regions.Enter(inner[0]); else Regions.FocusFirst(page);
        }
        Dispatcher.UIThread.Post(Give, DispatcherPriority.Background);
        if (IsActive) return;
        // Again when the window comes back to the front, as the desktop then hands the keyboard to the window itself.
        void OnActivated(object? s, EventArgs e) { Activated -= OnActivated; Dispatcher.UIThread.Post(Give, DispatcherPriority.Background); }
        Activated += OnActivated;
        DispatcherTimer.RunOnce(() => Activated -= OnActivated, TimeSpan.FromSeconds(2));
    }

    public void Navigate(string key)
    {
        // "page:part": the page, then the part of it (a tab, an item) for pages that have parts.
        if (key.IndexOf(':') is var colon and > 0 && ResolvePage(key[..colon]) is { } owner && CommandRegistry.Pages.Contains(owner))
        {
            Navigate(owner);
            if (Page<Control>(owner) is ISubPage sub) sub.OpenPart(key[(colon + 1)..]);
            return;
        }
        if (ResolvePage(key) is { } resolved) key = resolved;
        if (key == "today") { OpenToday(); return; }
        // A page whose navigation entry is hidden can still be shown (from the CLI, say); nothing is selected then.
        if (NavEntry(key) is not { } item) { if (CommandRegistry.Pages.Contains(key)) { _buildingNav = true; _nav.SelectedItem = null; _buildingNav = false; Show(key); } return; }
        if (!ReferenceEquals(_nav.SelectedItem, item)) _nav.SelectedItem = item; else Show(key);
    }

    /// <summary>
    /// Opens today's daily note in the wiki, creating it when it does not exist yet: in the wiki last worked in, which
    /// may be a wiki window of its own (it comes to the front), or else in the Wiki page.
    /// </summary>
    public void OpenToday()
    {
        Ui.Try(this, () =>
        {
            var note = App.Services.Wiki.EnsureDailyNote(DateTime.Now, App.Services.Config.Settings.Wiki);
            if (WikiPage.LastUsed is { } last && TopLevel.GetTopLevel(last) is WikiWindow window)
            {
                last.Open(note);
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                window.Activate();
                last.FocusActive();
                return;
            }
            Navigate("wiki");
            Page<WikiPage>("wiki")?.Open(note);
        }, "Could not open today's note");
    }

    private void Show(string key)
    {
        var page = GetOrCreate(key);
        Avamux.Core.Diagnostics.Timeline.Note("page shown", key);
        var leaving = CurrentPage != key && _pages.GetValueOrDefault(CurrentPage) is ICustomPage { } old && old is Control { IsVisible: true } ? old : null;
        var leavingPlugin = CurrentPage != key && IsPlugin(CurrentPage) && _pages.GetValueOrDefault(CurrentPage) is Avamux.Plugins.IPageVisibility gone ? gone : null;
        foreach (var p in _pages.Values) p.IsVisible = ReferenceEquals(p, page);
        // Before the hidden pages' web views are taken off screen: browser panes kept alive move to the parking layer.
        Avamux.Browser.BrowserHost.Instance.Sync();
        if (CurrentPage != key) PreviousPage = CurrentPage;
        CurrentPage = key;
        UpdateTitle();
        leaving?.OnHidden();
        (page as IPage)?.OnShown();
        try { leavingPlugin?.OnHidden(); if (IsPlugin(key)) (page as Avamux.Plugins.IPageVisibility)?.OnShown(); }
        catch (Exception ex) { Avamux.Core.Logging.Log.Warn("page", $"{key}: {ex.Message}"); }
        if (IsCustom(key)) Custom.ClearAttention(key);
    }

    public void Toast(string title, string message) => Toast(title, message, null);

    /// <summary>A notification shown recently: what it said, its button (if it had one), and a way to take it away.</summary>
    public sealed record Notice(string Title, string Message, (string Label, Action Run)? Action, DateTime At, Action Remove)
    {
        public bool Done { get; set; }
    }

    private readonly List<Notice> _notices = [];

    /// <summary>The notifications of this run, newest first (the last 30).</summary>
    public IReadOnlyList<Notice> Notices => Enumerable.Reverse(_notices).ToList();

    /// <summary>Takes every notification off the screen.</summary>
    public void DismissNotices() { foreach (var n in _notices.ToList()) n.Remove(); }

    /// <summary>A toast with a button (Force the swap …): it stays until clicked or closed, rather than going by itself.</summary>
    public void Toast(string title, string message, (string Label, Action Run)? action)
    {
        var body = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, Foreground = Ui.Tk("text"), TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Foreground = Ui.Tk("textSoft"), IsVisible = message.Length > 0 },
            },
        };
        var toast = new Border
        {
            Background = Ui.Tk("panelHi"), BorderBrush = Ui.Tk("lineStrong"), BorderThickness = new Thickness(1),
            CornerRadius = Ui.R(8), Padding = new Thickness(14, 10), MaxWidth = 380,
            Child = body,
        };
        void Remove()
        {
            _toasts.Children.Remove(toast);
            if (_toasts.Children.Count == 0) _toastPopup.IsOpen = false;
        }
        Notice? notice = null;
        notice = new Notice(title, message, action is { } act ? (act.Label, () => { Remove(); notice!.Done = true; act.Run(); }) : null, DateTime.Now, Remove);
        _notices.Add(notice);
        if (_notices.Count > 30) _notices.RemoveAt(0);
        if (action is { } a)
        {
            var button = new Button { Content = a.Label, Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
            button.Classes.Add("accent");
            button.Click += (_, e) => { e.Handled = true; Remove(); notice.Done = true; a.Run(); };
            var close = new Button { Content = "Close", Margin = new Thickness(8, 8, 0, 0) };
            close.Click += (_, e) => { e.Handled = true; Remove(); };
            body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { button, close } });
        }
        else toast.PointerPressed += (_, _) => Remove();
        _toasts.Children.Add(toast);
        while (_toasts.Children.Count > 4) _toasts.Children.RemoveAt(0);
        _toastPopup.IsOpen = IsVisible;
        // One with a button waits for it (a while), so there is time to decide.
        DispatcherTimer.RunOnce(Remove, TimeSpan.FromSeconds(action is null ? 6 : 60));
    }

    private bool _quitAsked;

    /// <summary>
    /// When the window is closed by hand, avamux asks once before quitting about what would be lost: work in plugins
    /// (their quit checks: avim's unsaved buffers) and servers avamux started that are still running ("Close AI
    /// servers?": stop them, leave them running, or stay). Servers outlive avamux otherwise, as model servers started
    /// any other way do.
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_quitAsked && e.CloseReason == WindowCloseReason.WindowClosing && !e.IsProgrammatic
            && (App.Services.Workloads.MayHaveStarted || Plugins.Entries.Any(p => p.QuitChecks.Count > 0) || Views.EditorWindow.Unsaved().Count > 0))
        {
            e.Cancel = true;
            _ = AskBeforeQuitAsync();
        }
        base.OnClosing(e);
    }

    private async Task AskBeforeQuitAsync()
    {
        _quitAsked = true;
        var losing = (await Plugins.QuitChecksAsync()).Select(l => l.Check).ToList();
        if (Views.EditorWindow.Unsaved() is { Count: > 0 } unsaved)
            losing.Insert(0, new Avamux.Plugins.PluginQuitCheck("Unsaved changes in editor windows", unsaved)
            {
                ShowLabel = unsaved.Count == 1 ? "Show the Editor" : "Show the Editors",
                Show = () => { Views.EditorWindow.RaiseUnsaved(); return Task.CompletedTask; },
            });
        IReadOnlyList<Avamux.Core.Workloads.WorkloadEntry> running = [];
        if (App.Services.Workloads.MayHaveStarted)
        {
            try { running = await Task.Run(() => App.Services.Workloads.RunningStartedByAvamuxAsync()).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { running = []; }
        }
        if (running.Count == 0 && losing.Count == 0) { Close(); return; }
        var list = new StackPanel { Spacing = 3 };
        foreach (var check in losing)
        {
            list.Children.Add(Ui.Apply(Ui.Text(check.Title, size: 13), t => t.FontWeight = FontWeight.SemiBold));
            foreach (var line in check.Lines.Take(12)) list.Children.Add(Ui.Text("• " + line, size: 12.5));
            if (check.Lines.Count > 12) list.Children.Add(Ui.Text($"… and {check.Lines.Count - 12} more", "dim", 12));
        }
        if (running.Count > 0)
        {
            if (losing.Count > 0) list.Children.Add(Ui.Apply(Ui.Text(running.Count == 1 ? "avamux started this server, and it is still running:" : "avamux started these servers, and they are still running:", size: 13), t => { t.FontWeight = FontWeight.SemiBold; t.Margin = new Thickness(0, 8, 0, 0); }));
            foreach (var e in running)
                list.Children.Add(Ui.Text("• " + e.Info.Name + (e.Info.VramMiB is { } v ? $" ({v / 1024.0:0.0} GB of GPU memory)" : ""), size: 12.5));
            if (App.Services.Workloads.HeldLeases.Count > 0)
                list.Children.Add(Ui.Text("Leases avamux holds on other machines for them end when avamux quits.", "dim", 12));
        }
        var choices = new List<(string Label, bool Accent)> { ("Cancel", false) };
        var shows = losing.Where(c => c.Show is not null && c.ShowLabel is not null).ToList();
        foreach (var show in shows) choices.Add((show.ShowLabel!, false));
        var quitAt = choices.Count;
        if (running.Count > 0)
        {
            choices.Add((losing.Count > 0 ? "Discard, Leave Servers Running" : "Leave Running", false));
            choices.Add((losing.Count > 0 ? "Discard, Stop Servers and Quit" : "Stop and Quit", true));
        }
        else choices.Add(("Discard and Quit", true));
        string title = losing.Count == 0 ? "Close AI servers?" : "Quit avamux?";
        string message = losing.Count == 0
            ? running.Count == 1 ? "avamux started this server, and it is still running:" : "avamux started these servers, and they are still running:"
            : "Quitting now would lose this:";
        var choice = await Ui.ChoiceAsync(this, title, message, list, [.. choices]);
        if (choice is null or 0) { _quitAsked = false; return; }
        if (choice < quitAt)
        {
            _quitAsked = false;
            try { await shows[choice.Value - 1].Show!(); }
            catch (Exception ex) { Avamux.Core.Logging.Log.Warn("plugin", "Showing what would be lost: " + ex.Message); }
            return;
        }
        if (running.Count > 0 && choice == quitAt + 1)
        {
            Toast("Stopping AI servers", "avamux quits when they have stopped.");
            try { await Task.Run(() => App.Services.Workloads.StopAllStartedAsync()).WaitAsync(TimeSpan.FromSeconds(90)); }
            catch (Exception ex) { Avamux.Core.Logging.Log.Warn("workloads", "Stopping servers on quit: " + ex.Message); }
        }
        Close();
    }
}

/// <summary>Pages that want to refresh when they become visible.</summary>
public interface IPage
{
    void OnShown();

    /// <summary>
    /// Gives the keyboard to what the page is for (the terminal, the open document, the prompt) when it is gone to
    /// from the keyboard. False leaves it to the window: the page's first region, or the first thing that takes it.
    /// </summary>
    bool FocusDefault() => false;
}

/// <summary>A page with parts (tabs, items) that navigation can open: <c>avamux app nav page:part</c>.</summary>
public interface ISubPage
{
    void OpenPart(string part);
}
