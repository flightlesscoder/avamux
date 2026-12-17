using System.Text.Json.Nodes;
using Avamux.Neovim.Rpc;

namespace Avamux.Plugins.Avim;

/// <summary>
/// What every nvim avim starts can ask avamux (the Lua module's requests that are not about one editor): run an avamux
/// command, and complete one for :Avamux.
/// </summary>
internal static class AvimRpc
{
    public static async Task<object?> HandleAsync(IPluginContext context, string method, object?[] args)
    {
        switch (method)
        {
            case "avamux_command":
            {
                var argv = (args.FirstOrDefault() as object?[] ?? []).Select(a => MsgPack.Describe(a)).ToArray();
                if (argv.Length == 0) throw new ArgumentException("No command given.");
                return ToLua(await context.RunAsync(argv).ConfigureAwait(false));
            }
            case "avamux_colors":
            {
                // The theme is read on the UI thread; nvim waits for it.
                var done = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
                context.Post(() =>
                {
                    try { done.SetResult(AvimHost.ThemeColors(context)); }
                    catch (Exception ex) { done.SetException(ex); }
                });
                return await done.Task.ConfigureAwait(false);
            }
            case "avamux_complete":
            {
                var line = args.Length > 0 ? args[0] as string ?? "" : "";
                var lead = args.Length > 1 ? args[1] as string ?? "" : "";
                return await CompleteAsync(context, line, lead).ConfigureAwait(false);
            }
            default:
                throw new InvalidOperationException($"avamux does not know '{method}'.");
        }
    }

    /// <summary>The module's notifications that are not about one editor: avamux_run runs a command, not waited for.</summary>
    public static void OnNotified(IPluginContext context, string method, object?[] args)
    {
        if (method != "avamux_run") return;
        var argv = (args.FirstOrDefault() as object?[] ?? []).Select(a => MsgPack.Describe(a)).ToArray();
        if (argv.Length == 0) return;
        _ = Task.Run(async () =>
        {
            try { await context.RunAsync(argv).ConfigureAwait(false); }
            catch (Exception ex) { context.Log($"avim: avamux {string.Join(' ', argv)}: {ex.Message}"); }
        });
    }

    /// <summary>Command words that can come next after what is typed: <paramref name="line"/> is everything after :Avamux.</summary>
    private static async Task<object?[]> CompleteAsync(IPluginContext context, string line, string lead)
    {
        var typed = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (lead.Length > 0 && typed.Count > 0) typed.RemoveAt(typed.Count - 1);
        if (typed.Count >= 2) return [];
        var names = new List<string>();
        if (await context.CommandAsync("app commands").ConfigureAwait(false) is JsonArray all)
            foreach (var c in all)
                if (c?["command"]?.GetValue<string>() is { } n) names.Add(n);
        var words = names.Select(n => n.Split(' '))
            .Where(w => w.Length > typed.Count && typed.Select((t, i) => w[i] == t).All(x => x))
            .Select(w => w[typed.Count]).Distinct().Where(w => w.StartsWith(lead, StringComparison.Ordinal)).Order();
        return [.. words];
    }

    /// <summary>A command's JSON result as values msgpack carries to Lua (tables, strings, numbers, booleans).</summary>
    public static object? ToLua(JsonNode? node) => node switch
    {
        null => null,
        JsonObject o => o.ToDictionary(p => p.Key, p => ToLua(p.Value)),
        JsonArray a => a.Select(ToLua).ToArray(),
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<long>(out var l) => l,
        JsonValue v when v.TryGetValue<double>(out var d) => d,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => node.ToJsonString(),
    };
}
