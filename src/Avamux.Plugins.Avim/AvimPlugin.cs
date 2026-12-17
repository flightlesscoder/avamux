using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avamux.Neovim;
using Avamux.Neovim.Rpc;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Avim;

/// <summary>
/// avim: Neovim inside avamux. One navigation entry with one nvim (as FVim is one window with one nvim), its own
/// section in Settings, `avamux avim …` commands, palette actions, and a question before quitting with unsaved changes.
/// </summary>
public sealed class AvimPlugin : IAvamuxPlugin
{
    internal const string EditorIcon = "M14.6,16.6L19.2,12L14.6,7.4L16,6L22,12L16,18L14.6,16.6M9.4,16.6L4.8,12L9.4,7.4L8,6L2,12L8,18L9.4,16.6Z";

    private AvimHost? _host;

    public string Id => "avim";
    public string Name => "avim";
    public string Description => "Neovim inside avamux: a page with one nvim, your config and plugins (LazyVim included), keys, mouse and fonts as in a GUI.";

    internal AvimHost? Host => _host;

    public void Activate(IPluginContext context)
    {
        var host = _host = new AvimHost(context);
        var look = new Look(context);
        context.AddPage(new PluginPage
        {
            Id = "avim", Name = "avim", Icon = EditorIcon, Tip = "Neovim, with your config",
            CreateView = () => new AvimPage(host, look),
        });
        context.AddSettingsSection(new PluginSettingsSection
        {
            Id = "avim", Title = "avim", Icon = EditorIcon, Words = ["neovim", "nvim", "vim", "editor", "lazyvim", "guifont"],
            CreateView = () => new SettingsView(host, look),
        });
        context.AddQuitCheck(host.QuitCheckAsync);
        foreach (var c in Commands(host)) context.AddCommand(c);
        context.AddAction(new PluginAction
        {
            Id = "restart", Title = "Restart avim", Icon = "refresh", Page = "avim", Words = ["neovim", "nvim"],
            Run = () => host.RestartAsync(),
        });
        context.AddAction(new PluginAction
        {
            Id = "open-file", Title = "avim: Open File…", Icon = "folder-open", Page = "avim", Words = ["neovim", "nvim", "edit"],
            Run = () => OpenFileAsync(host),
        });
        context.AddAction(new PluginAction
        {
            Id = "settings", Title = "avim: Settings", Icon = "cog", Page = "avim", Words = ["neovim", "nvim", "font", "mouse"],
            Run = () => { context.Navigate("settings:avim"); return Task.CompletedTask; },
        });
    }

    public void Deactivate()
    {
        var host = _host;
        _host = null;
        if (host is null) return;
        // :qa! first, then avamux ends the plugin's programs anyway.
        try { host.StopAsync().Wait(TimeSpan.FromSeconds(3)); }
        catch (AggregateException) { }
    }

    private static async Task OpenFileAsync(AvimHost host)
    {
        host.Context.Navigate("avim");
        if (host.Page is not { } page || TopLevel.GetTopLevel(page) is not { } top) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Open in avim", AllowMultiple = false });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        await host.OpenAsync(path);
    }

    internal static IEnumerable<PluginCommand> Commands(AvimHost host)
    {
        NeovimSession Running() => host.Session is { State: SessionState.Running } s
            ? s : throw new InvalidOperationException("avim's Neovim is not running (`avamux avim open` or the avim page starts it).");

        yield return new PluginCommand
        {
            Name = "avim open",
            Help = "Shows the avim page and opens a file in Neovim, or changes to a folder and opens it (LazyVim shows its explorer). Starts nvim when needed.",
            Params = [PluginCommandParam.Arg("path", "A file or folder.", true)],
            Run = async a =>
            {
                var path = Path.GetFullPath(NvimLocator.ExpandHome(a.Require("path")));
                await host.OnUi(async () => { await host.OpenAsync(path); return true; });
                return $"Opened {path} in avim.";
            },
        };
        yield return new PluginCommand
        {
            Name = "avim restart",
            Help = "Ends avim's Neovim (unsaved changes are lost) and starts it again.",
            Run = async _ =>
            {
                await host.OnUi(async () => { host.Context.Navigate("avim"); await host.RestartAsync(); return true; });
                return "avim's Neovim was started again.";
            },
        };
        yield return new PluginCommand
        {
            Name = "avim status",
            Help = "Which nvim avim runs, its version, process, grid size, mode and font.",
            Run = a => host.OnUiValue<JsonNode?>(() =>
            {
                var s = host.Session;
                var (found, problem) = NvimLocator.Find(host.Settings.Path);
                return new JsonObject
                {
                    ["state"] = (s?.State ?? SessionState.NotStarted).ToString().ToLowerInvariant(),
                    ["path"] = s?.Install?.Path ?? found?.Path,
                    ["version"] = s?.Install?.VersionText ?? found?.VersionText,
                    ["problem"] = found is null ? problem : null,
                    ["pid"] = s?.Pid,
                    ["channel"] = s?.ChannelId,
                    ["grid"] = s is null ? null : $"{s.Model.Grid.Width}x{s.Model.Grid.Height}",
                    ["mode"] = s?.Model.Mode,
                    ["title"] = s?.Model.Title,
                    ["folder"] = s?.Model.Folder,
                    ["mouse"] = s is null ? null : $"{host.Settings.Mouse} (nvim: {(s.Model.MouseEnabled ? "on" : "off")})",
                    ["font"] = host.View.Fonts?.Describe(),
                    ["guifont"] = s is null ? null : s.Model.GuiFontSet.Length > 0 ? s.Model.GuiFontSet : "(not set)",
                    ["ended"] = s?.End?.Message,
                };
            }),
        };
        yield return new PluginCommand
        {
            Name = "avim input",
            Help = "Sends keys to avim's Neovim, in nvim's notation (\"ihello<Esc>\", \"<C-w>v\").",
            Params = [PluginCommandParam.RestOf("keys", "The keys.", true)],
            Run = a => host.OnUiValue<JsonNode?>(() => { Running().Input(a.Require("keys")); return null; }),
        };
        yield return new PluginCommand
        {
            Name = "avim exec",
            Help = "Runs Lua in avim's Neovim and prints what it returns (\"return vim.fn.getcwd()\").",
            Params = [PluginCommandParam.RestOf("lua", "The Lua code.", true)],
            Run = async a =>
            {
                var result = await host.OnUi<object?>(() => Running().Api!.ExecLuaAsync(a.Require("lua")));
                return ToJson(result);
            },
        };
        yield return new PluginCommand
        {
            Name = "avim screen",
            Help = "avim's screen as text, with the cursor, mode and size (for checks without pixels).",
            Params = [PluginCommandParam.Switch("json", "As JSON: rows, cursor, mode.")],
            Run = a => host.OnUiValue<JsonNode?>(() =>
            {
                var m = Running().Model;
                if (!a.Flag("json")) return m.Dump();
                var rows = new JsonArray();
                for (var r = 0; r < m.Grid.Height; r++) rows.Add(m.Grid.RowString(r).TrimEnd());
                return new JsonObject
                {
                    ["rows"] = rows, ["cursor"] = new JsonObject { ["row"] = m.CursorRow, ["col"] = m.CursorCol },
                    ["mode"] = m.Mode, ["width"] = m.Grid.Width, ["height"] = m.Grid.Height, ["title"] = m.Title,
                };
            }),
        };
        yield return new PluginCommand
        {
            Name = "avim stats",
            Help = "Key-to-screen figures in milliseconds: input to the flush applied, to the frame drawn, and drawing a frame; and the pictures nvim sent.",
            Params = [PluginCommandParam.Switch("reset", "Start counting afresh.")],
            Run = a => host.OnUiValue<JsonNode?>(() =>
            {
                var s = Running();
                if (a.Flag("reset")) { s.Latency.Reset(); return "Reset."; }
                var (applied, drawn, render) = s.Latency.Snapshot();
                static JsonObject J(LatencyStats.Summary x) => new() { ["count"] = x.Count, ["median"] = Math.Round(x.Median, 2), ["p95"] = Math.Round(x.P95, 2), ["max"] = Math.Round(x.Max, 2) };
                var img = s.Model.Images;
                var images = new JsonObject
                {
                    ["extImages"] = s.ExtImages, ["count"] = img.ImageCount, ["direct"] = img.Direct.Count, ["encodedKB"] = img.EncodedBytes / 1024,
                    ["decodedMB"] = Math.Round(img.DecodedBytes / 1048576.0, 1), ["lastDecodeMs"] = Math.Round(img.LastDecodeMs, 1), ["lastError"] = img.LastError,
                };
                return new JsonObject { ["inputToApplied"] = J(applied), ["inputToDrawn"] = J(drawn), ["frameRender"] = J(render), ["flushes"] = s.Model.Flushes, ["images"] = images };
            }),
        };
    }

    private static JsonNode? ToJson(object? v) => v switch
    {
        null => null,
        string s => s,
        bool b => b,
        long l => l,
        double d => d,
        object?[] a => new JsonArray(a.Select(ToJson).ToArray()),
        Dictionary<string, object?> m => new JsonObject(m.Select(p => KeyValuePair.Create(p.Key, ToJson(p.Value)))),
        _ => v.ToString(),
    };
}
