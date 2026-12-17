using Avamux.Core.Awake;
using Avamux.Core.Browser;
using Avamux.Core.Commands;
using Avamux.Core.Config;
using Avamux.Core.Dashboard;
using Avamux.Core.Events;
using Avamux.Core.GitActivity;
using Avamux.Core.Logging;
using Avamux.Core.Nav;
using Avamux.Core.Plugins;
using Avamux.Core.Ai;
using Avamux.Core.Repos;
using Avamux.Core.Search;
using Avamux.Core.SystemInfo;
using Avamux.Core.Theming;
using Avamux.Core.Terminal;
using Avamux.Core.Watching;
using Avamux.Core.Web;
using Avamux.Core.Wiki;

namespace Avamux.Core;

/// <summary>Composition root: every long-lived service of a running avamux instance.</summary>
public sealed class AppServices : IAsyncDisposable
{
    private IAppHost _host = new NullAppHost();

    public AppServices(AppPaths? paths = null)
    {
        Paths = paths ?? new AppPaths();
        Config = new ConfigService(Paths);
        ApplyLogSettings();
        Config.Changed += ApplyLogSettings;
        Logs = new LogStore(Paths, Config);
        Crashes = new CrashReports(Paths);
        ThemeFiles = new ThemeStore(Paths.ThemesDir, publish: true);
        Ui = new UiStateStore(Paths, () => Config.Settings.Wiki.RememberedPositions);
        Keys = new Keys.KeyFileStore(Paths);
        Sounds = new SoundService(Paths, Config);
        Terminals = new TerminalManager(Paths, Config);
        Caffeine = new CaffeineService(Terminals, () => Config.Settings.Caffeine);
        Caffeine.Expired += () => Host.Notify("Caffeine is off", "The time is up; the computer can sleep again.");
        Config.Changed += () => Caffeine.Tick();
        Watches = new WatchService(Paths, Config);
        Events = new EventService(Paths, Config);
        Wiki = new WikiService(Paths, () => (long)(Config.Settings.Wiki.ClickToPreviewMegabytes * 1048576));
        Repos = new RepoService(Paths, Config);
        Tags = new WikiTagIndex(Wiki, Paths);
        Repos.AddBuiltIn(Wiki.Repo);
        Nav = new NavService(Paths);
        Activity = new GitActivityService(Paths);
        ActivitySources.RepositoriesPage = () => Repos.Items.Select(r => (r.Name, r.Path));
        Disks = new DiskScanService(Paths);
        Browser = new BrowserService(Paths, Config);
        Web = new WebServer(this);
        Dashboard = new DashboardService(this);
        Search = new SearchService(this);
        Plugins = new PluginService(this);
        Editors = new Editing.EditorService(Config, () => Plugins.EditorProviders());
        Ai = new AiService(this);
        Speech = new SpeechService(this);
        Workloads = new Workloads.WorkloadService(this);
        Media = new Media.MediaService(this);
        OpenWith = new OpenWith.OpenWithService(Paths);
        Recent = new OpenWith.RecentFiles(Paths, () => Config.Settings.Recent);
        Workloads.Notice += (title, message) => Host.Notify(title, message);
        // A chat on the avamux harness whose server is not answering gets the bar that starts it.
        Workloads.EndpointResolvers.Add(Ai.Harness.EndpointOf);
        Commands = CommandRegistry.Build(this);

        // Theme sounds for the things worth hearing about.
        Events.Fired += (item, phase, _) => Sounds.Play(item.Kind == EventKind.Timer ? SoundEvent.Timer : phase == "end" ? SoundEvent.EventEnd : SoundEvent.EventStart);
        Watches.ResultChanged += item => { if (item.LastChecked is not null && item.Notified) Sounds.Play(WatchService.IsPullRequestKind(item.Kind) ? SoundEvent.PullRequest : SoundEvent.WatchChanged); };
        Terminals.AgentWaiting += session =>
        {
            // Nothing to announce when that very tab is already in front of the user.
            if (Host.CurrentPage == "terminals" && Host.SelectedTerminal == TerminalManager.TabOf(session.Id)) return;
            Sounds.Play(SoundEvent.AgentWaiting);
            if (Config.Settings.Terminal.NotifyAgentWaiting) Host.Notify($"{session.Agent ?? "Agent"} is waiting for input", session.Title);
        };
        Nav.AttentionRequested += (page, message) =>
        {
            Sounds.Play(SoundEvent.AgentWaiting);
            Host.Notify($"{page.Name} needs attention", message);
        };
    }

    public AppPaths Paths { get; }
    public ConfigService Config { get; }
    public LogStore Logs { get; }
    /// <summary>Crash reports: how the last run ended, and which reports were shown.</summary>
    public CrashReports Crashes { get; }
    public UiStateStore Ui { get; }
    /// <summary>The user's key file (which-key paths now, shortcuts later).</summary>
    public Keys.KeyFileStore Keys { get; }
    public SoundService Sounds { get; }
    /// <summary>Themes loaded from JSON / YAML files in the themes folder.</summary>
    public ThemeStore ThemeFiles { get; }
    public SearchService Search { get; }
    public TerminalManager Terminals { get; }
    /// <summary>Keeps the computer awake on request.</summary>
    public CaffeineService Caffeine { get; }
    public WatchService Watches { get; }
    public EventService Events { get; }
    public WikiService Wiki { get; }
    /// <summary>Which wiki pages carry which #tags.</summary>
    public WikiTagIndex Tags { get; }
    public RepoService Repos { get; }
    public NavService Nav { get; }
    /// <summary>Git Activity: commits across whole organisations, read in the background.</summary>
    public GitActivityService Activity { get; }
    /// <summary>Disk space scans (System → a volume's map), kept running and saved whatever the windows do.</summary>
    public DiskScanService Disks { get; }
    /// <summary>The `avamux browser` commands; the panes themselves are the UI's.</summary>
    public BrowserService Browser { get; }
    public WebServer Web { get; }
    /// <summary>Plugins: built-in ones, those in the plugins folder, and page plugins.</summary>
    public PluginService Plugins { get; }
    /// <summary>The editors places that edit text can use (Settings → Editors): avamux's own and plugins' (avim).</summary>
    public Editing.EditorService Editors { get; }
    /// <summary>AI chat providers and the conversations with them.</summary>
    public AiService Ai { get; }
    /// <summary>Speaking replies aloud with Kokoro (off until switched on).</summary>
    public SpeechService Speech { get; }
    /// <summary>AI Workloads: model servers, queue jobs, agents and tasks, profiles that start servers, models on disk.</summary>
    public Workloads.WorkloadService Workloads { get; }
    /// <summary>Media work (pictures, video, speech, transcription, vision, receipts) on the workloads that serve it.</summary>
    public Media.MediaService Media { get; }
    public DashboardService Dashboard { get; }
    /// <summary>avamux in the system's "Open with" lists (Settings → Open with avamux).</summary>
    public OpenWith.OpenWithService OpenWith { get; }
    /// <summary>What was opened recently: files, folders and wiki pages (the Open button, Open Recent, `avamux recent`).</summary>
    public OpenWith.RecentFiles Recent { get; }
    public CommandRegistry Commands { get; }
    public DateTime Started { get; } = DateTime.Now;

    public IAppHost Host
    {
        get => _host;
        set { _host = value; Watches.Host = value; Events.Host = value; }
    }

    private void ApplyLogSettings()
    {
        var s = Config.Settings.Logs;
        Log.Configure(Paths.AppLogsDir, (long)s.MaxFileSizeMb * 1024 * 1024, Enum.TryParse<LogLevel>(s.Level, true, out var l) ? l : LogLevel.Info);
    }

    /// <summary>Starts background work: web server, config watching, watch checks, the event scheduler, log retention.</summary>
    public async Task StartAsync()
    {
        await Web.StartAsync();
        Config.Watch();
        Keys.Watch();
        Activity.Watch();
        ThemeFiles.Watch();
        Caffeine.Start();
        Logs.Start();
        Plugins.Start(); // before watches start checking: plugins add watch kinds
        Watches.Start();
        Events.Start();
        Tags.Start();
        Workloads.Start();
    }

    public async ValueTask DisposeAsync()
    {
        // Each step is noted on the timeline, so a slow shutdown shows which part held it up.
        void Step(string name, Action close) { close(); Diagnostics.Timeline.Note("closed: " + name); }
        Step("ui state", Ui.Save);
        Step("plugins", Plugins.Stop);
        await Speech.DisposeAsync();
        Diagnostics.Timeline.Note("closed: speech");
        await Workloads.DisposeAsync();
        Diagnostics.Timeline.Note("closed: workloads");
        await Ai.DisposeAsync();
        Diagnostics.Timeline.Note("closed: ai");
        Step("disk scans", Disks.Dispose);
        Step("git activity", Activity.Dispose);
        Step("watches", Watches.Dispose);
        Step("events", Events.Dispose);
        Step("caffeine", Caffeine.Dispose);
        Step("terminals", Terminals.Dispose);
        Step("wiki tags", Tags.Dispose);
        await Web.DisposeAsync();
        Diagnostics.Timeline.Note("closed: web server");
        Step("config", Config.Dispose);
        Step("keys", Keys.Dispose);
        Step("themes", ThemeFiles.Dispose);
    }
}
