using Avalonia.Input;
using Avamux.Neovim;
using Avamux.Neovim.Text;

namespace Avamux.Plugins.Avim;

/// <summary>
/// The one nvim of the avim page and what it is shown with: the settings, the session and the view. The page shows
/// the view; commands and actions reach nvim through here, whether the page has been shown yet or not. Used on the UI
/// thread unless a member says otherwise.
/// </summary>
internal sealed class AvimHost
{
    private readonly IPluginContext _context;
    private readonly string _settingsFile;
    private NeovimView? _view;
    private readonly List<NeovimView> _editorViews = [];
    private List<KeyGesture> _hostKeys = [];
    private string? _runtime;

    public AvimHost(IPluginContext context)
    {
        _context = context;
        _settingsFile = Path.Combine(context.DataDirectory, "settings.json");
        Settings = AvimSettings.Load(_settingsFile);
        ParseHostKeys();
        Pool = new NvimPool(this);
        context.SettingsChanged += ApplyLookAll; // the terminal font may have changed
        context.ThemeChanged += Recolour;
    }

    /// <summary>The nvims running now, with their profiles, for colouring them when the theme changes.</summary>
    private readonly List<(NeovimSession Session, string Profile)> _live = [];

    /// <summary>The theme tokens nvim is coloured with (Runtime/lua/avamux/init.lua's theme()).</summary>
    internal static readonly string[] ColorTokens =
    [
        "bg", "bgDeep", "bgEditor", "bgSide", "panel", "panelHi", "cell", "cellSel", "line", "lineSoft", "lineStrong", "scroll",
        "text", "textStrong", "textSoft", "textMute", "textCode", "dim", "faint", "ghost", "accent", "link", "linkHi", "onAccent",
        "ok", "okHi", "warn", "error", "errorHi", "purple", "cyan", "orange", "addBg", "delBg", "hunkBg",
    ];

    /// <summary>The theme's colours by token, as #rrggbb. On the UI thread.</summary>
    internal static Dictionary<string, object?> ThemeColors(IPluginContext context)
    {
        var colors = new Dictionary<string, object?>();
        foreach (var token in ColorTokens)
        {
            var hex = context.ThemeColor(token).Trim().TrimStart('#');
            if (hex.Length == 8) hex = hex[2..]; // #aarrggbb
            if (hex.Length == 6) colors[token] = "#" + hex.ToLowerInvariant();
        }
        return colors;
    }

    /// <summary>The theme changed (or the setting did): nvims coloured by it are coloured again.</summary>
    private void Recolour()
    {
        if (_live.Count == 0) return;
        var colors = ThemeColors(_context);
        foreach (var (session, profile) in _live.ToList())
            if (session.State == SessionState.Running && Settings.AvamuxColors(Settings.Profile(profile)))
                // Before VimEnter, nvim asks for the colours itself (Runtime/plugin/avamux.lua).
                session.Api?.Channel.Notify("nvim_exec_lua", "if vim.v.vim_did_enter == 1 then require('avamux').theme(...) end", new object?[] { colors });
    }

    /// <summary>Where editors get their nvim (and the spares).</summary>
    public NvimPool Pool { get; }
    /// <summary>The editors open in avamux's places now (each with an nvim of its own).</summary>
    public List<AvimEditor> Editors { get; } = [];
    public AvimEditor? Editor(int id) => Editors.FirstOrDefault(e => e.Id == id);

    public IPluginContext Context => _context;
    public AvimSettings Settings { get; private set; }
    public NeovimSession? Session { get; private set; }
    /// <summary>The page, once shown: it gives the view a place on screen.</summary>
    public AvimPage? Page { get; set; }

    /// <summary>On the UI thread: a session started, exited or failed.</summary>
    public event Action? StateChanged;
    /// <summary>On the UI thread, after the settings were saved.</summary>
    public event Action? SettingsSaved;

    public NeovimView View
    {
        get
        {
            if (_view is not null) return _view;
            _view = new NeovimView();
            ApplyLook(_view);
            return _view;
        }
    }

    /// <summary>A view for an editor, with avim's look; kept in step with the settings until <see cref="ForgetView"/>.</summary>
    public NeovimView NewView()
    {
        var v = new NeovimView();
        ApplyLook(v);
        _editorViews.Add(v);
        return v;
    }

    public void ForgetView(NeovimView v) => _editorViews.Remove(v);

    /// <summary>
    /// A new nvim (not started) of <paramref name="profile"/>, for <paramref name="place"/> ("page" for the avim page, ""
    /// for a spare): avim's shims and avamux's Lua module are loaded before its config, and it can ask avamux things.
    /// </summary>
    public NeovimSession NewSession(string profile, string place)
    {
        var session = new NeovimSession(Settings.StartOptions(_context.Processes.Start, shimLua: StartLua(place, profile), profile: Settings.Profile(profile)), _context.Post);
        var live = (session, profile);
        _live.Add(live);
        session.Ended += _ => _context.Post(() => _live.Remove(live));
        session.Log += m => _context.Log(m);
        session.RequestHandler = (m, a) => AvimRpc.HandleAsync(_context, m, a);
        session.Notified += (m, a) => AvimRpc.OnNotified(_context, m, a);
        return session;
    }

    /// <summary>Lua for nvim's --cmd: the hologram shim (when on) and avamux's module.</summary>
    private string StartLua(string place, string profile)
    {
        var parts = new List<string>();
        try
        {
            parts.Add(Shims.Bootstrap(_runtime ??= Shims.ExtractRuntime(_context.DataDirectory), _context.Version, place));
            if (!Settings.NoteRecent) parts.Add("local t = vim.g.avamux t.recent = false vim.g.avamux = t");
            if (Settings.AvamuxColors(Settings.Profile(profile))) parts.Add("local t = vim.g.avamux t.scheme = 'avamux' vim.g.avamux = t");
        }
        catch (Exception ex) { _context.Log("avim: avamux's Lua module could not be written: " + ex.Message); }
        if (Settings.HologramShim)
        {
            try { parts.Add(Shims.HologramPreload(Shims.Extract(_context.DataDirectory))); }
            catch (Exception ex) { _context.Log("avim: the hologram.nvim shim could not be written: " + ex.Message); }
        }
        return string.Join("; ", parts);
    }

    public bool Running => Session?.State == SessionState.Running;

    public void SaveSettings(AvimSettings settings)
    {
        Settings = settings;
        Settings.Save(_settingsFile);
        ParseHostKeys();
        ApplyLookAll();
        Pool.Clear(); // spares were started with the old settings
        Recolour();
        SettingsSaved?.Invoke();
    }

    private void ParseHostKeys()
    {
        var list = new List<KeyGesture>();
        foreach (var k in Settings.HostKeys)
        {
            try { list.Add(KeyGesture.Parse(k.Trim())); }
            catch { _context.Log($"avim: '{k}' in hostKeys is not a key (write it as Ctrl+PageUp)."); }
        }
        _hostKeys = list;
    }

    /// <summary>Whether a key stays with avamux (it is in hostKeys).</summary>
    public bool IsHostKey(KeyEventArgs e) => _hostKeys.Any(g => g.Matches(e));

    /// <summary>Whether a key avamux takes everywhere (F6, Ctrl+Tab …) should go to nvim instead.</summary>
    public bool WantsKey(string gesture)
    {
        try { return !_hostKeys.Contains(KeyGesture.Parse(gesture)); }
        catch { return true; }
    }

    /// <summary>The font when nvim sets no 'guifont': avim's own setting, else avamux's terminal font.</summary>
    public FontSpec BaseFont()
    {
        var terminal = FontSpec.FromList(_context.GetSetting("terminal.fontFamily") ?? "monospace",
            double.TryParse(_context.GetSetting("terminal.fontSize"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 13);
        var size = Settings.FontSize > 0 ? Settings.FontSize : terminal.Size;
        return Settings.Font.Trim().Length > 0 ? FontSpec.FromList(Settings.Font, size).WithFallbacks(terminal) : terminal with { Size = size };
    }

    private void ApplyLookAll()
    {
        if (_view is not null) ApplyLook(_view);
        foreach (var v in _editorViews) ApplyLook(v);
    }

    private void ApplyLook(NeovimView v)
    {
        v.UseGuiFont = Settings.UseGuifont;
        v.MouseEnabled = Settings.MouseOn;
        v.PasteKeys = Settings.PasteKeys;
        v.MacOptionIsMeta = Settings.MacOptionIsMeta;
        v.HostKeyFilter = IsHostKey;
        var font = BaseFont();
        if (v.BaseFont != font) v.BaseFont = font;
    }

    /// <summary>Starts nvim in the view when it is not running (once the view has a size).</summary>
    public void Start()
    {
        if (Session is { State: SessionState.Starting or SessionState.Running }) return;
        var session = NewSession(Pool.ProfileName("page"), "page");
        session.Ended += _ => StateChanged?.Invoke();
        Session = session;
        View.Start(session);
        StateChanged?.Invoke();
        _ = WatchStartAsync(session);
    }

    private async Task WatchStartAsync(NeovimSession session)
    {
        await WaitRunningAsync(session, TimeSpan.FromSeconds(20));
        _context.Post(() => StateChanged?.Invoke());
        if (OperatingSystem.IsMacOS() && session.State == SessionState.Running && session.Api is { } api)
        {
            try { await api.ExecLuaAsync(MacKeys.Lua); }
            catch (Exception ex) { _context.Log("avim: the Cmd keys could not be set: " + ex.Message); }
        }
    }


    private static async Task WaitRunningAsync(NeovimSession session, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (session.State is SessionState.NotStarted or SessionState.Starting && DateTime.UtcNow < until) await Task.Delay(25);
    }

    /// <summary>Ends nvim (discarding changes) and starts it again, with the settings file read again (it may have been edited by hand).</summary>
    public async Task RestartAsync()
    {
        await StopAsync();
        Settings = AvimSettings.Load(_settingsFile);
        ParseHostKeys();
        ApplyLookAll();
        Pool.Clear();
        SettingsSaved?.Invoke();
        Start();
    }

    /// <summary>Asks nvim to quit (:qa!), then kills it after 2 s.</summary>
    public async Task StopAsync()
    {
        var s = Session;
        Session = null;
        if (s is not null)
        {
            try { await s.DisposeAsync(); }
            catch (Exception ex) { _context.Log("avim: stopping nvim: " + ex.Message); }
        }
        StateChanged?.Invoke();
    }

    /// <summary>Shows the page, starts nvim if needed, and opens a file (edits it) or a folder (changes to it and opens it).</summary>
    public async Task OpenAsync(string path)
    {
        var full = Path.GetFullPath(Neovim.Rpc.NvimLocator.ExpandHome(path));
        if (!File.Exists(full) && !Directory.Exists(full) && !Directory.Exists(Path.GetDirectoryName(full)))
            throw new FileNotFoundException($"{path} was not found.");
        _context.Navigate("avim");
        Start();
        if (Session is not { } s) return;
        await WaitRunningAsync(s, TimeSpan.FromSeconds(20));
        if (s.State != SessionState.Running || s.Api is null) throw new InvalidOperationException(s.End?.Message ?? "Neovim did not start.");
        await s.Api.ExecLuaAsync(Directory.Exists(full)
            ? "local p = ... vim.cmd.cd(vim.fn.fnameescape(p)) vim.cmd.edit(vim.fn.fnameescape(p))"
            : "local p = ... vim.cmd.edit(vim.fn.fnameescape(p))", full);
        Page?.FocusView();
    }

    /// <summary>What would be lost by quitting: the modified buffers.</summary>
    public async Task<PluginQuitCheck?> QuitCheckAsync()
    {
        if (Session is not { State: SessionState.Running } s) return null;
        var modified = await s.ModifiedBuffersAsync();
        if (modified.Count == 0) return null;
        return new PluginQuitCheck("Unsaved changes in avim", modified)
        {
            ShowLabel = "Show avim",
            Show = () => { _context.Navigate("avim"); Page?.FocusView(); return Task.CompletedTask; },
        };
    }

    /// <summary>Runs something on the UI thread from a command (thread pool) and waits for it.</summary>
    public Task<T> OnUi<T>(Func<Task<T>> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _context.Post(async () =>
        {
            try { tcs.SetResult(await work()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    public Task<T> OnUiValue<T>(Func<T> work) => OnUi<T>(() => Task.FromResult(work()));
}
