using System.Reflection;
using System.Reflection.Emit;
using Avalonia.Controls;
using Avalonia.Threading;
using Avamux.Core.Logging;

namespace Avamux.Views;

/// <summary>
/// Keeps a web view's late callbacks from killing avamux.
///
/// Avalonia's web views (Avalonia.Controls.WebView 12.1) hand their native callbacks (focus in or out, a page drawn,
/// navigation finished, a script message) to the UI thread through an internal <c>WebViewDispatcher</c>, whose
/// <c>InvokeAsync</c> is <c>async void</c> and awaits <c>Dispatcher.UIThread.InvokeAsync</c>. Once the UI dispatcher
/// has shut down, every such call is aborted, the awaited task is cancelled, and the cancellation is rethrown on the
/// thread pool, where nothing can catch it: avamux ended with an unhandled TaskCanceledException (and a crash report
/// at the next start) whenever WebKit had something to say while it quit (2026-12-06). An exception from a handler
/// went the same way at any time.
///
/// <c>WebViewDispatcher.Current</c> is a public setter on an internal type with virtual handlers, so this puts in a
/// subclass, made at run time (the type is internal), whose handlers post instead: after shutdown the call is dropped,
/// and a handler's exception goes to the UI thread's own unhandled-exception handler like any other.
/// </summary>
public static class WebViewDispatchGuard
{
    private static volatile bool s_down;
    private static int s_dropNoted;

    public static void Install()
    {
        try
        {
            var baseType = typeof(NativeWebView).Assembly.GetType("Avalonia.Controls.WebViewDispatcher", throwOnError: true)!;
            var current = baseType.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)
                ?? throw new MissingMemberException(baseType.FullName, "Current");
            var instance = Activator.CreateInstance(BuildSubclass(baseType))!;
            current.SetValue(null, instance);
            Dispatcher.UIThread.ShutdownStarted += (_, _) => s_down = true;
        }
        catch (Exception ex)
        {
            // A later Avalonia may have changed this; web views then work as before, only without the guard.
            Log.Warn("web", $"Could not guard web view callbacks: {ex.Message}");
        }
    }

    private static bool Down => s_down || SimulateShutdown || Environment.HasShutdownStarted;

    /// <summary>For tests: behave as if the UI dispatcher had shut down.</summary>
    internal static bool SimulateShutdown { get; set; }

    /// <summary>Stands in for <c>WebViewDispatcher.InvokeAsyncHandler</c>; the returned task never fails.</summary>
    public static Task InvokeAsync(Action action)
    {
        if (!Down) Dispatcher.UIThread.Post(action, default(DispatcherPriority));
        else if (Interlocked.Exchange(ref s_dropNoted, 1) == 0) Log.Info("web", "Dropping web view callbacks: avamux is quitting");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stands in for <c>WebViewDispatcher.InvokeHandler</c>, which native callbacks call and wait on: an exception out
    /// of one ends the process, so none leaves here.
    /// </summary>
    public static void Invoke(Action action)
    {
        if (Down) return;
        try { Dispatcher.UIThread.Invoke(action); }
        catch (Exception ex) when (Down) { Log.Info("web", $"Web view callback dropped while quitting: {ex.Message}"); }
        catch (Exception ex) { Log.Error("web", "Web view callback failed", ex); }
    }

    /// <summary>
    /// <c>class WebViewDispatchGuardImpl : WebViewDispatcher</c> overriding <c>InvokeAsyncHandler</c> and
    /// <c>InvokeHandler</c> with the methods above. The runtime honours IgnoresAccessChecksTo in a dynamic assembly
    /// (as DispatchProxy relies on), which lets it derive from the internal type.
    /// </summary>
    private static Type BuildSubclass(Type baseType)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Avamux.WebViewDispatchGuard"), AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("Avamux.WebViewDispatchGuard");

        var attr = module.DefineType("System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute",
            TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed, typeof(Attribute));
        var attrCtor = attr.DefineConstructor(MethodAttributes.Public, CallingConventions.HasThis, [typeof(string)]);
        var il = attrCtor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, typeof(Attribute).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes)!);
        il.Emit(OpCodes.Ret);
        attr.CreateType();
        assembly.SetCustomAttribute(new CustomAttributeBuilder(attrCtor, [baseType.Assembly.GetName().Name!]));

        var type = module.DefineType("Avamux.WebViewDispatchGuardImpl", TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed, baseType);
        type.DefineDefaultConstructor(MethodAttributes.Public);
        Override(type, baseType, "InvokeAsyncHandler", nameof(InvokeAsync));
        Override(type, baseType, "InvokeHandler", nameof(Invoke));
        return type.CreateType();
    }

    private static void Override(TypeBuilder type, Type baseType, string name, string target)
    {
        var baseMethod = baseType.GetMethod(name, BindingFlags.Public | BindingFlags.Instance, [typeof(Action)])
            ?? throw new MissingMethodException(baseType.FullName, name);
        if (!baseMethod.IsVirtual) throw new MissingMethodException(baseType.FullName, name + " (not virtual)");
        var method = type.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            baseMethod.ReturnType, [typeof(Action)]);
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, typeof(WebViewDispatchGuard).GetMethod(target, BindingFlags.Public | BindingFlags.Static)!);
        il.Emit(OpCodes.Ret);
        type.DefineMethodOverride(method, baseMethod);
    }
}
