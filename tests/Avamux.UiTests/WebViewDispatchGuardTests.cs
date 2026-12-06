using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avamux.Views;

namespace Avamux.UiTests;

/// <summary>
/// Avalonia's web views hand native callbacks to the UI thread through an internal WebViewDispatcher whose InvokeAsync
/// is async void: a cancelled (dispatcher shut down) or failed call ended the process. The guard replaces it.
/// </summary>
public sealed class WebViewDispatchGuardTests
{
    private static readonly Type DispatcherType = typeof(NativeWebView).Assembly.GetType("Avalonia.Controls.WebViewDispatcher", true)!;

    private static void Call(string name, Action action) =>
        DispatcherType.GetMethod(name, BindingFlags.Public | BindingFlags.Static, [typeof(Action)])!.Invoke(null, [action]);

    [AvaloniaFact]
    public void Callbacks_still_reach_the_ui_thread_failures_stay_there_and_none_run_after_shutdown()
    {
        WebViewDispatchGuard.Install();
        Assert.Equal("WebViewDispatchGuardImpl", DispatcherType.GetProperty("Current")!.GetValue(null)!.GetType().Name);

        var ran = 0;
        Call("InvokeAsync", () => ran++);
        Call("Invoke", () => ran++);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, ran);

        // A handler's exception goes to the UI thread's handler (which keeps avamux alive), not the thread pool.
        Exception? seen = null;
        DispatcherUnhandledExceptionEventHandler onUi = (_, e) => { seen = e.Exception; e.Handled = true; };
        Dispatcher.UIThread.UnhandledException += onUi;
        try
        {
            Call("InvokeAsync", () => throw new InvalidOperationException("from a handler"));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("from a handler", seen?.Message);
            Call("Invoke", () => throw new InvalidOperationException("sync handler")); // logged, not thrown
        }
        finally { Dispatcher.UIThread.UnhandledException -= onUi; }

        WebViewDispatchGuard.SimulateShutdown = true;
        try
        {
            Call("InvokeAsync", () => ran++);
            Call("Invoke", () => ran++);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, ran);
        }
        finally { WebViewDispatchGuard.SimulateShutdown = false; }
    }
}
