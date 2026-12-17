using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using Avamux.Core;
using Avamux.Core.Diagnostics;
using Avamux.Core.Ipc;
using Avamux.Core.Logging;

namespace Avamux;

public partial class App : Application
{
    public static AppServices Services { get; private set; } = null!;
    private IpcServer? _ipc;
    private PosixSignalRegistration? _sigterm;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Resources["MonoFont"] = Views.Ui.Mono;
    }

    /// <summary>Files avamux was started with (avamux --open …), opened once the window is up.</summary>
    public static (List<string> Paths, string? As) PendingOpen { get; set; } = ([], null);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Timeline.Note("ui toolkit ready");
            // GTK starts later, when a web view or file dialog first needs it, and then spoils WAYLAND_DISPLAY for the
            // programs avamux starts (see ChildEnvironment): put it back soon after, wherever that happened.
            if (OperatingSystem.IsLinux())
                new Avalonia.Threading.DispatcherTimer(TimeSpan.FromSeconds(2), Avalonia.Threading.DispatcherPriority.Background, (_, _) => Avamux.Core.ChildEnvironment.Repair()).Start();
            // macOS hands files from Finder (Open With, a double-click, a drop on the Dock icon) to the running app as
            // events, at launch too; they wait for the window (see OpenFiles).
            if (this.TryGetFeature<IActivatableLifetime>() is { } activatable)
                activatable.Activated += (_, e) =>
                {
                    if (e is FileActivatedEventArgs files)
                        Views.OpenFiles.Open(files.Files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList());
                };
            if (PendingOpen.Paths.Count > 0) Views.OpenFiles.Open(PendingOpen.Paths, PendingOpen.As);
            Services = new AppServices();
            Timeline.Note("services created");
            Log.Info("app", $"avamux starting (pid {Environment.ProcessId}, data {Services.Paths.DataDir})");
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                // Code typed into C# Interactive that throws later (in an event handler, say) reports there.
                if (Avamux.Scripting.InteractivePage.TryReport(e.Exception)) { e.Handled = true; return; }
                // Keep the app alive on UI-thread exceptions, but leave a crash report.
                var file = Log.WriteCrash(Services.Paths.CrashDir, "UI thread", e.Exception);
                Log.Error("app", $"Unhandled UI exception (report: {file})", e.Exception);
                e.Handled = true;
                if (file is not null) Views.CrashDialog.ShowLive(file, e.Exception);
            };
            Log.CrashContext = CrashContext;
            Views.WebViewDispatchGuard.Install();
            // Themed now, so the crash dialog below looks like the rest of avamux.
            Views.ThemeManager.Initialize(this);
            Services.Config.Changed += () => Dispatcher.UIThread.Post(() => Views.ThemeManager.Apply(this));
            ReportLastCrash(desktop);
            Services.Plugins.Ui = new Views.AppPluginUi();
            // avamux's own editor, for every place that edits text (Settings → Editors; plugins add others, such as avim).
            Services.Editors.BuiltIn = new Views.BuiltInEditorProvider();
            // They ship switched off; Settings → Plugins (or `avamux plugin enable <id>`) switches them on.
            Services.Plugins.AddBuiltIn(() => new Avamux.Plugins.AiActions.AiActionsPlugin(), startsOff: true);
            Services.Plugins.AddBuiltIn(() => new Avamux.Plugins.Startup.StartupPlugin(), startsOff: true);
            Services.Plugins.AddBuiltIn(() => new Avamux.Plugins.Dock.DockPlugin(), startsOff: true);
            Services.Plugins.AddBuiltIn(() => new Avamux.Plugins.Ports.PortsPlugin(), startsOff: true);
            // The web server must be listening before any web view navigates to it.
            Services.StartAsync().GetAwaiter().GetResult();
            Timeline.Note("services started");
            Views.CommandPalette.Install();
            Views.AppKeys.Install();
            // Super+` / ⌘` through avamux's windows, and on macOS the menu bar (File, Window) on every window.
            Views.AppWindows.Install();
            Views.TextBoxClear.Install();
            Views.TextBoxEditing.Install();
            var window = new MainWindow();
            Timeline.Note("window created");
            if (OperatingSystem.IsMacOS())
            {
                // The Mac's recent list (the menu bar comes with every window, see MacMenuBar).
                Services.Recent.SystemList = new Views.MacRecentDocuments();
            }
            window.Opened += (_, _) =>
            {
                Timeline.NoteOnce("window opened");
                Views.OpenFiles.Ready();
                window.RequestAnimationFrame(_ => Timeline.NoteOnce("first frame"));
            };
            Services.Host = new AppHost(window, desktop);
            Services.Ai.ChatHost = new Views.AppChatHost(window);
            Services.Media.EditorHost = path => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { Views.ImageEditor.Open(path, owner: window); }).GetTask();
            desktop.MainWindow = window;
            // Closing the main window quits avamux, even with a plugin's or a detached tab's window still open: left
            // running without it, the next launch hands over to a process that cannot show it again.
            desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnMainWindowClose;
            Avamux.Browser.BrowserHost.Instance.Start();
            Avamux.Core.Terminal.TerminalManager.TabOf = Views.TerminalLayout.TabOf;
            if (_ipc is null)
            {
                _ipc = new IpcServer(Services.Paths.SocketPath, Services.Commands);
                _ipc.Start();
            }
            Timeline.Note("commands ready");
            desktop.ShutdownRequested += (_, _) => Shutdown();
            desktop.Exit += (_, _) => Shutdown();
            QuitOnSigterm(desktop);
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// How the last run ended. A crash report not shown yet (one written for a run that ended without a word
    /// included) comes up now, before anything starts, so a crash at startup cannot hide it; it can also start this
    /// run without plugins.
    /// </summary>
    private void ReportLastCrash(IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            var report = Services.Crashes.CheckLastRun(Services.Config.Settings.Logs.ShowCrashReports);
            Timeline.Note("last run checked");
            if (report is null) return;
            Log.Info("app", $"Showing the crash report {report.Name}");
            // Answer on the socket while it is up, so starting avamux again finds this one instead of starting a second.
            _ipc = new IpcServer(Services.Paths.SocketPath, Services.Commands);
            _ipc.Start();
            // The dialog is the only window yet: closing it must not end the app (the main window sets this again).
            desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnExplicitShutdown;
            var outcome = Views.CrashDialog.ShowAtStartup(report);
            Timeline.Note("crash report closed");
            if (outcome == Views.CrashDialog.Outcome.WithoutPlugins) Services.Plugins.SkipThisRun = true;
            if (outcome == Views.CrashDialog.Outcome.Quit)
            {
                // Nothing has started yet but the socket.
                Log.Info("app", "Quit while the crash report was open");
                _ipc.Dispose();
                Services.Crashes.MarkCleanExit();
                Timeline.Save();
                Environment.Exit(0);
            }
        }
        catch (Exception ex) { Log.Error("app", "Could not check how the last run ended", ex); }
    }

    /// <summary>What a crash report says about the app beyond the error: the page in front, the theme, the plugins on.</summary>
    private static string CrashContext()
    {
        var lines = new List<string>();
        try { lines.Add("Page: " + Services.Host.CurrentPage); } catch { }
        try { lines.Add("Theme: " + Services.Config.Settings.Theme.Name); } catch { }
        try
        {
            var on = Services.Plugins.Entries.Where(e => e.Enabled && e.Source != Avamux.Core.Plugins.PluginSource.Page).Select(e => $"{e.Id} {e.Version}".Trim()).ToList();
            lines.Add("Plugins on: " + (on.Count == 0 ? "none" : string.Join(", ", on)) + (Services.Plugins.SkipThisRun ? " (not loaded this run)" : ""));
        }
        catch { }
        return string.Join('\n', lines);
    }

    /// <summary>
    /// SIGTERM (kill, logging out, systemd) quits as closing the window does, without asking about AI servers. Asked
    /// for explicitly: once the window's web views have switched .NET's own signal handling on, a SIGTERM nobody
    /// registered for is taken and dropped, and avamux would keep running.
    /// </summary>
    private void QuitOnSigterm(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (OperatingSystem.IsWindows()) return;
        _sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            if (Volatile.Read(ref _down) == 1) return;
            Log.Info("app", "SIGTERM: quitting");
            Dispatcher.UIThread.Post(() => desktop.Shutdown());
            // Should the UI thread be too stuck to get to it, end anyway.
            _ = Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ =>
            {
                Log.Warn("app", "SIGTERM: still running after 10 s, exiting");
                Services.Crashes.MarkCleanExit();
                Environment.Exit(143);
            }, TaskScheduler.Default);
        });
    }

    private int _down;
    private void Shutdown()
    {
        if (Interlocked.Exchange(ref _down, 1) == 1) return;
        Timeline.Note("shutdown started");
        Log.Info("app", "avamux shutting down");
        _ipc?.Dispose();
        _sigterm?.Dispose();
        try
        {
            // Closed on the thread pool: this runs on the UI thread, which waits here, and continuations of the web
            // server's shutdown that came back to the UI thread would wait for it in turn until the time ran out.
            if (!Task.Run(() => Services.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(3))) Timeline.Note("services still closing after 3 s");
        }
        catch { }
        Timeline.Note("services closed");
        Services.Crashes.MarkCleanExit();
        Timeline.Save();
    }
}
