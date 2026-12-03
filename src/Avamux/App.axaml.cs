using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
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

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Timeline.Note("ui toolkit ready");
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
            };
            Services.Plugins.Ui = new Views.AppPluginUi();
            // They ship switched off; Settings → Plugins (or `avamux plugin enable <id>`) switches them on.
            Services.Plugins.AddBuiltIn(() => new Avamux.Plugins.AiActions.AiActionsPlugin(), startsOff: true);
            Services.Plugins.AddBuiltIn(() => new Avamux.Plugins.Startup.StartupPlugin(), startsOff: true);
            Services.Plugins.AddBuiltIn(() => new Avamux.Plugins.Dock.DockPlugin(), startsOff: true);
            Services.Plugins.AddBuiltIn(() => new Avamux.Plugins.Ports.PortsPlugin(), startsOff: true);
            // The web server must be listening before any web view navigates to it.
            Services.StartAsync().GetAwaiter().GetResult();
            Timeline.Note("services started");
            Views.ThemeManager.Initialize(this);
            Services.Config.Changed += () => Dispatcher.UIThread.Post(() => Views.ThemeManager.Apply(this));
            Views.CommandPalette.Install();
            Views.AppKeys.Install();
            var window = new MainWindow();
            Timeline.Note("window created");
            window.Opened += (_, _) =>
            {
                Timeline.NoteOnce("window opened");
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
            _ipc = new IpcServer(Services.Paths.SocketPath, Services.Commands);
            _ipc.Start();
            Timeline.Note("commands ready");
            desktop.ShutdownRequested += (_, _) => Shutdown();
            desktop.Exit += (_, _) => Shutdown();
            QuitOnSigterm(desktop);
        }
        base.OnFrameworkInitializationCompleted();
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
        Timeline.Save();
    }
}
