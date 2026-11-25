namespace Avamux.Plugins.Startup;

/// <summary>Something that starts when the user logs in (or the computer starts), from whichever place it is kept.</summary>
internal sealed class StartupItem
{
    /// <summary>Stable across lists: the source's kind and its own key ("autostart:foo.desktop", "systemd:syncthing.service").</summary>
    public required string Id { get; init; }
    /// <summary>The source's kind (see <see cref="IStartupSource.Kind"/>).</summary>
    public required string Source { get; init; }
    public required string Name { get; init; }
    /// <summary>What it runs, as a person would read it.</summary>
    public string Command { get; init; } = "";
    public string Description { get; init; } = "";
    /// <summary>The file it is kept in, if any.</summary>
    public string? Location { get; init; }
    public bool Enabled { get; init; }
    /// <summary>"user": the user's own; "system": installed for everyone (read-only, unless the source can override it for the user).</summary>
    public string Scope { get; init; } = "user";
    public bool CanToggle { get; init; }
    public bool CanEdit { get; init; }
    public bool CanRemove { get; init; }
    /// <summary>Whether it can be started and stopped now (a service), and whether it is running.</summary>
    public bool CanRun { get; init; }
    public bool? Running { get; init; }
    /// <summary>Something worth knowing: "not on this desktop", "Flatpak", "at logout"…</summary>
    public string Note { get; init; } = "";
    /// <summary>For editing: the command line as written, its folder and delay.</summary>
    public string? EditCommand { get; init; }
    public string? Cwd { get; init; }
    public int Delay { get; init; }
}

/// <summary>A new or changed startup entry, as the user writes it.</summary>
internal sealed record StartupSpec(string Name, string Command, string Cwd = "", int Delay = 0, string Comment = "");

/// <summary>One place startup entries are kept.</summary>
internal interface IStartupSource
{
    /// <summary>Short and stable: "autostart", "systemd", "plasma", "cron", "launchagent", "loginitem"…</summary>
    string Kind { get; }
    /// <summary>The heading its entries are listed under.</summary>
    string Title { get; }
    /// <summary>Whether it applies on this computer (an empty list then means none, not "cannot tell").</summary>
    bool Available { get; }
    /// <param name="everything">Also the entries usually left out (system services, units not switched on).</param>
    Task<List<StartupItem>> ListAsync(bool everything);
    Task SetEnabledAsync(StartupItem item, bool enabled);
    Task RemoveAsync(StartupItem item);
    Task RunAsync(StartupItem item, bool start) => throw new InvalidOperationException($"{item.Name} cannot be started or stopped from here.");
    Task UpdateAsync(StartupItem item, StartupSpec spec) => throw new InvalidOperationException($"{item.Name} cannot be edited from here.");
}

/// <summary>Where things are: the real ones, or a test's.</summary>
internal sealed record StartupEnv(string Home, string ConfigHome, IReadOnlyList<string> ConfigDirs, IReadOnlyList<string> Desktops, bool Mac)
{
    public static StartupEnv Current()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } c ? c : Path.Combine(home, ".config");
        var dirs = (Environment.GetEnvironmentVariable("XDG_CONFIG_DIRS") is { Length: > 0 } d ? d : "/etc/xdg").Split(':', StringSplitOptions.RemoveEmptyEntries);
        return new StartupEnv(home, configHome, dirs, Shared.DesktopEntry.CurrentDesktops(), OperatingSystem.IsMacOS());
    }

    public string UserAutostart => Path.Combine(ConfigHome, "autostart");
}

/// <summary>Every source for this system, and what applies to all of them.</summary>
internal sealed class StartupCatalog
{
    public StartupEnv Env { get; }
    public IReadOnlyList<IStartupSource> Sources { get; }
    public AvamuxAtLogin Avamux { get; }

    public StartupCatalog(StartupEnv env)
    {
        Env = env;
        Sources = env.Mac
            ? [new LaunchAgentSource(env), new LoginItemSource()]
            : [new XdgAutostartSource(env), new SystemdSource(env), new PlasmaScriptSource(env), new CronRebootSource()];
        Avamux = new AvamuxAtLogin(env);
    }

    /// <summary>Every entry of every source that applies; a source that fails adds a line saying so instead.</summary>
    public async Task<(List<StartupItem> Items, List<string> Problems)> ListAsync(bool everything)
    {
        var (items, problems, _) = await ReadAsync(everything);
        return (items, problems);
    }

    /// <summary>Every entry, the lines about sources that failed, and those sources' kinds.</summary>
    public async Task<(List<StartupItem> Items, List<string> Problems, List<string> Failed)> ReadAsync(bool everything)
    {
        var items = new List<StartupItem>();
        var problems = new List<string>();
        var failed = new List<string>();
        var lists = Sources.Where(s => s.Available).Select(async s =>
        {
            try { return (s, list: await s.ListAsync(everything), error: (string?)null); }
            catch (Exception ex) { return (s, list: new List<StartupItem>(), error: ex.GetBaseException().Message); }
        }).ToList();
        foreach (var (source, list, error) in await Task.WhenAll(lists))
        {
            items.AddRange(list);
            if (error is null) continue;
            problems.Add($"{source.Title}: {error}");
            failed.Add(source.Kind);
        }
        return (items, problems, failed);
    }

    public IStartupSource SourceOf(StartupItem item) => Sources.First(s => s.Kind == item.Source);

    public async Task<StartupItem> FindAsync(string idOrName)
    {
        var (items, _) = await ListAsync(everything: true);
        return items.FirstOrDefault(i => i.Id == idOrName)
            ?? items.FirstOrDefault(i => string.Equals(i.Name, idOrName, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"No startup entry '{idOrName}'. `avamux startup list --all` lists them with their ids.");
    }

    /// <summary>Adds an entry of the user's own: an autostart file on Linux, a LaunchAgent on macOS.</summary>
    public Task<string> AddAsync(StartupSpec spec) =>
        Env.Mac ? ((LaunchAgentSource)Sources[0]).AddAsync(spec) : Task.FromResult(((XdgAutostartSource)Sources[0]).Add(spec));
}
