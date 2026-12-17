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
    private List<KeyGesture> _hostKeys = [];

    public AvimHost(IPluginContext context)
    {
        _context = context;
        _settingsFile = Path.Combine(context.DataDirectory, "settings.json");
        Settings = AvimSettings.Load(_settingsFile);
        ParseHostKeys();
        context.SettingsChanged += () => { if (_view is not null) ApplyLook(); }; // the terminal font may have changed
    }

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
            ApplyLook();
            return _view;
        }
    }

    public bool Running => Session?.State == SessionState.Running;

    public void SaveSettings(AvimSettings settings)
    {
        Settings = settings;
        Settings.Save(_settingsFile);
        ParseHostKeys();
        if (_view is not null) ApplyLook();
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

    private void ApplyLook()
    {
        var v = _view!;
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
        string? shim = null;
        if (Settings.HologramShim)
        {
            try { shim = Shims.HologramPreload(Shims.Extract(_context.DataDirectory)); }
            catch (Exception ex) { _context.Log("avim: the hologram.nvim shim could not be written: " + ex.Message); }
        }
        var session = new NeovimSession(Settings.StartOptions(_context.Processes.Start, shimLua: shim), _context.Post);
        session.Ended += _ => StateChanged?.Invoke();
        session.Log += m => _context.Log(m);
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
        if (_view is not null) ApplyLook();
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
