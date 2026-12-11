using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avamux.Core;
using Avamux.Core.Ipc;
using Avamux.Core.Logging;

namespace Avamux;

internal static class Program
{
    [DllImport("libc", SetLastError = true)]
    private static extern int setenv(string name, string value, int overwrite);

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] is not ("--gui" or "--open")) return Cli.RunAsync(args).GetAwaiter().GetResult();

        Avamux.Core.Diagnostics.Timeline.Note("main");
        var paths = new AppPaths();
        // avamux --open [--as <way>] <files…>: what the desktop's "Open with" runs (its Exec line ends in --open %F).
        var (open, openAs) = args.Length > 0 && args[0] == "--open" ? OpenArgs(args[1..]) : ([], null);
        // Only one instance: if one answers on the socket, bring it forward and leave.
        if (IpcClient.IsRunningAsync(paths.SocketPath).GetAwaiter().GetResult())
        {
            if (open.Count > 0)
            {
                var request = new JsonObject { ["paths"] = new JsonArray(open.Select(p => (JsonNode)p).ToArray()) };
                if (openAs is not null) request["as"] = openAs;
                var answer = IpcClient.SendAsync(paths.SocketPath, "open", request).GetAwaiter().GetResult();
                if (answer?["ok"]?.GetValue<bool>() != true) Console.Error.WriteLine("Could not open: " + (answer?["error"]?.GetValue<string>() ?? "no answer"));
                Avamux.Core.Diagnostics.Timeline.Save();
                return 0;
            }
            IpcClient.SendAsync(paths.SocketPath, "app activate", new JsonObject()).GetAwaiter().GetResult();
            Console.WriteLine("avamux is already running; brought it to the front. Use `avamux /?` for commands.");
            Avamux.Core.Diagnostics.Timeline.Note("handed over to the running instance");
            Avamux.Core.Diagnostics.Timeline.Save();
            return 0;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.WriteCrash(paths.CrashDir, "AppDomain.UnhandledException", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Error("app", "Unobserved task exception", e.Exception); e.SetObserved(); };

        if (OperatingSystem.IsLinux())
        {
            // WebKitGTK's DMA-BUF renderer shows a blank view on NVIDIA's proprietary driver. These must be in the
            // native environment (Environment.SetEnvironmentVariable only changes .NET's copy) before GTK loads.
            if (Environment.GetEnvironmentVariable("AVAMUX_WEBKIT_GPU") != "1")
            {
                setenv("WEBKIT_DISABLE_DMABUF_RENDERER", "1", 0);
                setenv("WEBKIT_DISABLE_COMPOSITING_MODE", "1", 0);
            }
            // Once JavaScriptCore starts in this process (any JS result read back from a page), it takes over SIGSEGV for
            // WebAssembly bounds checks and VM traps and hands .NET only what it does not want. .NET turns SIGSEGV into
            // NullReferenceException, and through JSC's handler that ends in a runaway signal recursion: one null reference,
            // even a caught one, killed avamux with a stack overflow (2026-11-26, switching a plugin off). With both off, JSC
            // leaves SIGSEGV, SIGBUS, SIGILL and SIGFPE to .NET; only its GC's SIGUSR1 remains (which .NET does not use).
            setenv("JSC_useWasmFaultSignalHandler", "0", 0);
            setenv("JSC_usePollingTraps", "1", 0);
        }

        App.PendingOpen = (open, openAs);
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            Avamux.Core.Diagnostics.Timeline.Note("exit");
            if (OperatingSystem.IsLinux()) ExitWithoutExitHandlers(0);
            return 0;
        }
        catch (Exception ex)
        {
            var file = Log.WriteCrash(paths.CrashDir, "Main", ex);
            Console.Error.WriteLine($"avamux crashed: {ex.Message}\nCrash report: {file}");
            return 1;
        }
    }

    /// <summary>The files after --open (made absolute: they are relative to where avamux was started), and a --as way to open them.</summary>
    private static (List<string> Paths, string? As) OpenArgs(string[] rest)
    {
        var files = new List<string>();
        string? how = null;
        for (var i = 0; i < rest.Length; i++)
        {
            if (rest[i] == "--as" && i + 1 < rest.Length) { how = rest[++i]; continue; }
            if (rest[i].StartsWith("--as=", StringComparison.Ordinal)) { how = rest[i][5..]; continue; }
            if (rest[i].Length == 0) continue;
            // A file: URL (a desktop that passes %U-style arguments) is a path too.
            var path = rest[i].StartsWith("file://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(rest[i], UriKind.Absolute, out var u) ? u.LocalPath : rest[i];
            files.Add(Path.GetFullPath(path));
        }
        return (files, how);
    }

    [DllImport("libc", EntryPoint = "_exit")]
    private static extern void _exit(int status);

    /// <summary>
    /// Ends the process once avamux has shut down, without libc's exit handlers. WebKitGTK registers one that disposes
    /// its web context, and it runs on the main thread, while WebKit's objects belong to the GTK thread that Avalonia's
    /// web views run on. WTF asserts on the foreign atom-string table and aborts. About one quit in six ended in
    /// SIGABRT and a core dump (2026-12-06), after the clean-exit marker, so the crash dialog never showed it. All of
    /// avamux's own shutdown has already run by now (services closed, logs written), and nothing in avamux hooks
    /// ProcessExit.
    /// </summary>
    private static void ExitWithoutExitHandlers(int code)
    {
        Avamux.Core.Diagnostics.Timeline.Save();
        try { Console.Out.Flush(); Console.Error.Flush(); } catch { }
        _exit(code);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}
