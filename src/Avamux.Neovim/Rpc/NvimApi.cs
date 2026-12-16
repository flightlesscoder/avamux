namespace Avamux.Neovim.Rpc;

/// <summary>The API calls avim uses, typed (FVim's neovim.fs members).</summary>
public sealed class NvimApi(RpcChannel rpc)
{
    public RpcChannel Channel => rpc;

    /// <summary>Attaches as a UI with rgb colours and the line grid; nvim then draws into a grid of this size.</summary>
    public Task UiAttachAsync(int cols, int rows, IReadOnlyDictionary<string, object?>? extra = null)
    {
        var opts = new Dictionary<string, object?> { ["rgb"] = true, ["ext_linegrid"] = true, ["ext_hlstate"] = false };
        if (extra is not null) foreach (var (k, v) in extra) opts[k] = v;
        return rpc.CallAsync("nvim_ui_attach", cols, rows, opts);
    }

    public void UiTryResize(int cols, int rows) => rpc.Notify("nvim_ui_try_resize", cols, rows);
    public void UiSetFocus(bool focused) => rpc.Notify("nvim_ui_set_focus", focused);
    public void UiSetOption(string name, object? value) => rpc.Notify("nvim_ui_set_option", name, value);

    /// <summary>Queues keys in nvim's notation (<c>&lt;C-x&gt;</c>); sent without waiting for an answer.</summary>
    public void Input(string keys) => rpc.Notify("nvim_input", keys);

    /// <summary>Pastes text as nvim's own paste does (any mode: normal, insert, the command line, terminal buffers).</summary>
    public void Paste(string text) => rpc.Notify("nvim_paste", text, true, -1);

    /// <summary>A mouse event: button left/right/middle/wheel/move, action press/drag/release (wheel: up/down/left/right), modifiers as "C-S".</summary>
    public void InputMouse(string button, string action, string modifiers, int grid, int row, int col) =>
        rpc.Notify("nvim_input_mouse", button, action, modifiers, grid, row, col);

    public Task<object?> CommandAsync(string command) => rpc.CallAsync("nvim_command", command);
    public Task<object?> ExecLuaAsync(string code, params object?[] args) => rpc.CallAsync("nvim_exec_lua", code, args);
    public Task<object?> EvalAsync(string expr) => rpc.CallAsync("nvim_eval", expr);
    public Task<object?> SetVarAsync(string name, object? value) => rpc.CallAsync("nvim_set_var", name, value);

    /// <summary>[channel id, api metadata].</summary>
    public async Task<long> ChannelIdAsync() => (await ApiInfoAsync().ConfigureAwait(false)).Channel;

    /// <summary>This channel's id and the UI options (ext_*) this nvim knows.</summary>
    public async Task<(long Channel, IReadOnlySet<string> UiOptions)> ApiInfoAsync()
    {
        var info = await rpc.CallAsync("nvim_get_api_info").ConfigureAwait(false) as object?[];
        var channel = info is { Length: > 0 } ? MsgPack.ToLong(info[0]) : 0;
        var options = new HashSet<string>();
        if (info is { Length: > 1 } && info[1] is Dictionary<string, object?> meta && meta.GetValueOrDefault("ui_options") is object?[] list)
            foreach (var o in list) if (o is string name) options.Add(name);
        return (channel, options);
    }

    /// <summary>The mode, as { mode = "n", blocking = false }.</summary>
    public async Task<(string Mode, bool Blocking)> GetModeAsync()
    {
        var m = await rpc.CallAsync("nvim_get_mode").ConfigureAwait(false) as Dictionary<string, object?>;
        return (m?.GetValueOrDefault("mode") as string ?? "", m?.GetValueOrDefault("blocking") is true);
    }
}
