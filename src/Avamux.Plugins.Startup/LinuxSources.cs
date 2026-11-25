using System.Text.RegularExpressions;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Startup;

/// <summary>
/// XDG autostart: .desktop files in ~/.config/autostart (the user's) and /etc/xdg/autostart (everyone's). A file of
/// the user's with the same name as a system one replaces it for the user, which is how a system entry is switched
/// off: a copy saying Hidden=true. Every desktop that follows the standard (KDE, GNOME, Xfce, Cinnamon…) reads these.
/// </summary>
internal sealed class XdgAutostartSource(StartupEnv env) : IStartupSource
{
    /// <summary>Marks a file avamux wrote only to switch a system entry off: switching it on again deletes the file.</summary>
    public const string OverrideKey = "X-Avamux-Override";
    /// <summary>The command line and delay as the user wrote them (Exec= wraps them in a shell with a sleep).</summary>
    public const string CommandKey = "X-Avamux-Command", DelayKey = "X-Avamux-Delay";

    public string Kind => "autostart";
    public string Title => "Autostart (desktop entries)";
    public bool Available => !env.Mac;

    private IEnumerable<string> SystemDirs => env.ConfigDirs.Select(d => Path.Combine(d, "autostart"));

    private static IEnumerable<string> Files(string dir) =>
        Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.desktop") : [];

    public Task<List<StartupItem>> ListAsync(bool everything)
    {
        var system = new Dictionary<string, string>(StringComparer.Ordinal);
        // The first directory listed wins (XDG_CONFIG_DIRS is in order of preference).
        foreach (var dir in SystemDirs)
            foreach (var f in Files(dir))
                system.TryAdd(Path.GetFileName(f), f);
        var user = Files(env.UserAutostart).ToDictionary(f => Path.GetFileName(f), f => f, StringComparer.Ordinal);
        var items = new List<StartupItem>();
        foreach (var name in system.Keys.Union(user.Keys).Order(StringComparer.OrdinalIgnoreCase))
        {
            var mine = user.GetValueOrDefault(name);
            var theirs = system.GetValueOrDefault(name);
            DesktopEntry entry;
            try { entry = DesktopEntry.Load(mine ?? theirs!); }
            catch (Exception ex) { items.Add(new StartupItem { Id = Kind + ":" + name, Source = Kind, Name = name, Note = "could not be read: " + ex.Message, Location = mine ?? theirs }); continue; }
            if (entry.Get("Type") is { } type && type != "Application") continue;
            var hidden = entry.GetBool("Hidden", false) || !entry.GetBool("X-GNOME-Autostart-enabled", true);
            var shown = entry.ShownOn(env.Desktops);
            var exec = entry.Get("Exec") ?? "";
            var notes = new List<string>();
            if (!shown) notes.Add("not for this desktop" + (entry.GetList("OnlyShowIn") is { Count: > 0 } only ? $" (only {string.Join(", ", only)})" : ""));
            if (exec.Contains("flatpak run", StringComparison.Ordinal) || entry.Get("X-Flatpak") is not null) notes.Add("Flatpak");
            if (mine is not null && theirs is not null && entry.Get(OverrideKey) is null) notes.Add("your copy of a system entry");
            var command = entry.Get(CommandKey) ?? DesktopEntry.Display(exec);
            items.Add(new StartupItem
            {
                Id = Kind + ":" + name, Source = Kind, Name = entry.Get("Name") ?? Path.GetFileNameWithoutExtension(name),
                Command = command, Description = entry.Get("Comment") ?? "", Location = mine ?? theirs,
                Enabled = !hidden && shown, Scope = theirs is not null ? "system" : "user", CanToggle = shown,
                CanEdit = mine is not null && theirs is null, CanRemove = mine is not null && theirs is null,
                Note = string.Join("; ", notes), EditCommand = command, Cwd = entry.Get("Path"),
                Delay = int.TryParse(entry.Get(DelayKey) ?? entry.Get("X-GNOME-Autostart-Delay"), out var d) ? d : 0,
            });
        }
        return Task.FromResult(items);
    }

    private string FileName(StartupItem item) => item.Id[(Kind.Length + 1)..];

    public Task SetEnabledAsync(StartupItem item, bool enabled)
    {
        var name = FileName(item);
        var mine = Path.Combine(env.UserAutostart, name);
        var theirs = SystemDirs.Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
        if (File.Exists(mine))
        {
            var entry = DesktopEntry.Load(mine);
            if (enabled && theirs is not null && entry.Get(OverrideKey) is not null) { File.Delete(mine); return Task.CompletedTask; }
            entry.Set("Hidden", enabled ? null : "true");
            if (enabled && !entry.GetBool("X-GNOME-Autostart-enabled", true)) entry.Set("X-GNOME-Autostart-enabled", null);
            entry.Save(mine);
        }
        else if (theirs is not null && !enabled)
        {
            // The system's entry, for this user only: a copy of it, switched off.
            var copy = DesktopEntry.Load(theirs);
            copy.Set("Hidden", "true");
            copy.Set(OverrideKey, "true");
            copy.Save(mine);
        }
        return Task.CompletedTask;
    }

    public Task RemoveAsync(StartupItem item)
    {
        var mine = Path.Combine(env.UserAutostart, FileName(item));
        if (!item.CanRemove || !File.Exists(mine)) throw new InvalidOperationException($"{item.Name} is not one of your own entries; switch it off instead.");
        File.Delete(mine);
        return Task.CompletedTask;
    }

    /// <summary>Writes a new entry; returns its id.</summary>
    public string Add(StartupSpec spec)
    {
        Directory.CreateDirectory(env.UserAutostart);
        var slug = Regex.Replace(spec.Name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0) slug = "startup";
        var file = Path.Combine(env.UserAutostart, slug + ".desktop");
        for (var i = 2; File.Exists(file) || SystemDirs.Any(d => File.Exists(Path.Combine(d, Path.GetFileName(file)))); i++)
            file = Path.Combine(env.UserAutostart, $"{slug}-{i}.desktop");
        var entry = DesktopEntry.NewApplication(spec.Name.Trim());
        Write(entry, spec);
        entry.Save(file);
        return Kind + ":" + Path.GetFileName(file);
    }

    public Task UpdateAsync(StartupItem item, StartupSpec spec)
    {
        if (!item.CanEdit || item.Location is null) throw new InvalidOperationException($"{item.Name} is not one of your own entries.");
        var entry = DesktopEntry.Load(item.Location);
        entry.Set("Name", spec.Name.Trim());
        Write(entry, spec);
        entry.Save(item.Location);
        return Task.CompletedTask;
    }

    /// <summary>
    /// The command through sh, so it can be any command line; with a delay, a sleep first (only some desktops know
    /// X-GNOME-Autostart-Delay, so the sleep is what makes it work everywhere).
    /// </summary>
    private static void Write(DesktopEntry entry, StartupSpec spec)
    {
        var command = spec.Command.Trim();
        if (command.Length == 0) throw new ArgumentException("Give a command to run.");
        entry.Set("Exec", DesktopEntry.ExecOfShell(spec.Delay > 0 ? $"sleep {spec.Delay}; exec {command}" : command));
        entry.Set(CommandKey, command);
        entry.Set(DelayKey, spec.Delay > 0 ? spec.Delay.ToString() : null);
        entry.Set("Path", spec.Cwd.Trim().Length > 0 ? spec.Cwd.Trim() : null);
        entry.Set("Comment", spec.Comment.Trim().Length > 0 ? spec.Comment.Trim() : null);
        entry.Set("Terminal", "false");
        entry.Set("Hidden", null);
        entry.Set("X-GNOME-Autostart-enabled", null);
    }
}

/// <summary>
/// systemd services and timers: the user's (systemctl --user), which can be switched on and off, started and stopped;
/// with "everything", also the system's that are switched on, read-only.
/// </summary>
internal sealed class SystemdSource(StartupEnv env) : IStartupSource
{
    public string Kind => "systemd";
    public string Title => "Services (systemd)";
    public bool Available => !env.Mac && Proc.Exists("systemctl");

    private string UserUnits => Path.Combine(env.ConfigHome, "systemd", "user");

    private static readonly string[] Fixed = ["static", "masked", "masked-runtime", "generated", "transient", "indirect", "alias", "bad"];

    public async Task<List<StartupItem>> ListAsync(bool everything)
    {
        var files = await Proc.RunAsync("systemctl", ["--user", "list-unit-files", "--type=service", "--type=timer", "--no-legend", "--no-pager"]);
        if (!files.Ok) throw new InvalidOperationException("systemctl --user: " + files.Problem);
        var units = await Proc.RunAsync("systemctl", ["--user", "list-units", "--type=service", "--type=timer", "--all", "--no-legend", "--no-pager", "--plain"]);
        var live = ParseUnits(units.Stdout);
        var own = Directory.Exists(UserUnits) ? Directory.EnumerateFiles(UserUnits).Select(Path.GetFileName).ToHashSet()! : new HashSet<string?>();
        var items = new List<StartupItem>();
        foreach (var (unit, state) in ParseUnitFiles(files.Stdout))
        {
            var mine = own.Contains(unit);
            var on = state is "enabled" or "enabled-runtime" or "linked" or "linked-runtime";
            // Templates (foo@.service) start only as instances; units not switched on are many and dull unless asked for.
            if (unit.Contains("@.")) continue;
            if (!everything && !on && !mine) continue;
            if (!everything && !mine && Fixed.Contains(state)) continue;
            live.TryGetValue(unit, out var info);
            items.Add(new StartupItem
            {
                Id = Kind + ":" + unit, Source = Kind, Name = unit, Description = info.Description ?? "",
                Command = info.Description ?? "", Enabled = on, Scope = "user",
                Location = mine ? Path.Combine(UserUnits, unit) : null,
                CanToggle = !Fixed.Contains(state), CanRun = true, Running = info.Active is "active" or "activating" or "reloading",
                CanRemove = mine, Note = state is "enabled" or "disabled" ? "" : state,
            });
        }
        if (everything)
        {
            var system = await Proc.RunAsync("systemctl", ["list-unit-files", "--type=service", "--type=timer", "--state=enabled", "--no-legend", "--no-pager"]);
            if (system.Ok)
            {
                var systemLive = ParseUnits((await Proc.RunAsync("systemctl", ["list-units", "--type=service", "--type=timer", "--all", "--no-legend", "--no-pager", "--plain"])).Stdout);
                foreach (var (unit, state) in ParseUnitFiles(system.Stdout))
                {
                    systemLive.TryGetValue(unit, out var info);
                    items.Add(new StartupItem
                    {
                        Id = Kind + ":system:" + unit, Source = Kind, Name = unit, Description = info.Description ?? "", Command = info.Description ?? "",
                        Enabled = true, Scope = "system", Running = info.Active is "active" or "activating", Note = "system service: read-only here",
                    });
                }
            }
        }
        return items;
    }

    /// <summary>Lines of <c>systemctl list-unit-files --no-legend</c>: unit, state, preset.</summary>
    public static List<(string Unit, string State)> ParseUnitFiles(string output) =>
        output.Split('\n').Select(l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Where(p => p.Length >= 2).Select(p => (p[0], p[1])).ToList();

    /// <summary>Lines of <c>systemctl list-units --plain --no-legend</c>: unit, load, active, sub, description.</summary>
    public static Dictionary<string, (string? Active, string? Description)> ParseUnits(string output)
    {
        var result = new Dictionary<string, (string?, string?)>();
        foreach (var line in output.Split('\n'))
        {
            var p = line.Trim().Split((char[]?)null, 5, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length >= 4) result[p[0]] = (p[2], p.Length == 5 ? p[4].Trim() : null);
        }
        return result;
    }

    private static string Unit(StartupItem item) => item.Scope == "system" ? throw new InvalidOperationException("System services are read-only here.") : item.Id[("systemd:").Length..];

    private static async Task Systemctl(params string[] args)
    {
        var r = await Proc.RunAsync("systemctl", ["--user", .. args]);
        if (!r.Ok) throw new InvalidOperationException($"systemctl --user {string.Join(' ', args)}: {r.Problem}");
    }

    public Task SetEnabledAsync(StartupItem item, bool enabled) => Systemctl(enabled ? "enable" : "disable", Unit(item));

    public Task RunAsync(StartupItem item, bool start) => Systemctl(start ? "start" : "stop", Unit(item));

    public async Task RemoveAsync(StartupItem item)
    {
        if (!item.CanRemove || item.Location is null) throw new InvalidOperationException($"{item.Name} was installed by a package; switch it off instead.");
        var unit = Unit(item);
        await Systemctl("disable", "--now", unit);
        File.Delete(item.Location);
        await Systemctl("daemon-reload");
    }
}

/// <summary>
/// KDE Plasma's own scripts: ~/.config/plasma-workspace/env (run before Plasma starts, to set the environment) and
/// shutdown (run at logout), and Plasma 5's autostart-scripts. A script is switched off by adding ".disabled" to its name.
/// </summary>
internal sealed class PlasmaScriptSource(StartupEnv env) : IStartupSource
{
    private const string Off = ".disabled";
    public string Kind => "plasma";
    public string Title => "Plasma scripts";
    public bool Available => !env.Mac && Folders.Any(f => Directory.Exists(f.Dir));

    private IEnumerable<(string Dir, string When)> Folders =>
    [
        (Path.Combine(env.ConfigHome, "plasma-workspace", "env"), "before Plasma starts"),
        (Path.Combine(env.ConfigHome, "autostart-scripts"), "at login"),
        (Path.Combine(env.ConfigHome, "plasma-workspace", "shutdown"), "at logout"),
    ];

    public Task<List<StartupItem>> ListAsync(bool everything)
    {
        var items = new List<StartupItem>();
        foreach (var (dir, when) in Folders.Where(f => Directory.Exists(f.Dir)))
            foreach (var file in Directory.EnumerateFiles(dir).Order(StringComparer.OrdinalIgnoreCase))
            {
                var off = file.EndsWith(Off, StringComparison.Ordinal);
                var name = Path.GetFileName(off ? file[..^Off.Length] : file);
                items.Add(new StartupItem
                {
                    Id = $"{Kind}:{Path.GetFileName(dir)}/{name}", Source = Kind, Name = name, Command = (off ? file[..^Off.Length] : file),
                    Location = file, Enabled = !off, CanToggle = true, CanRemove = true, Note = when,
                });
            }
        return Task.FromResult(items);
    }

    public Task SetEnabledAsync(StartupItem item, bool enabled)
    {
        var file = item.Location ?? throw new InvalidOperationException("No file.");
        var on = file.EndsWith(Off, StringComparison.Ordinal) ? file[..^Off.Length] : file;
        var target = enabled ? on : on + Off;
        if (target != file) File.Move(file, target);
        return Task.CompletedTask;
    }

    public Task RemoveAsync(StartupItem item)
    {
        File.Delete(item.Location ?? throw new InvalidOperationException("No file."));
        return Task.CompletedTask;
    }
}

/// <summary>@reboot lines of the user's crontab (read-only here: the crontab is edited with crontab -e).</summary>
internal sealed class CronRebootSource : IStartupSource
{
    public string Kind => "cron";
    public string Title => "Cron (@reboot)";
    public bool Available => Proc.Exists("crontab");

    public async Task<List<StartupItem>> ListAsync(bool everything)
    {
        var r = await Proc.RunAsync("crontab", ["-l"]);
        return r.Ok ? Parse(r.Stdout) : []; // "no crontab for …" is not a problem
    }

    public static List<StartupItem> Parse(string crontab)
    {
        var items = new List<StartupItem>();
        foreach (var raw in crontab.Split('\n'))
        {
            var line = raw.Trim();
            var off = line.StartsWith('#');
            var body = line.TrimStart('#').Trim();
            if (!body.StartsWith("@reboot", StringComparison.Ordinal) || body.Length <= 7 || !char.IsWhiteSpace(body[7])) continue;
            var command = body[7..].Trim();
            items.Add(new StartupItem
            {
                Id = "cron:" + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(command)))[..10].ToLowerInvariant(),
                Source = "cron", Name = command.Split(' ')[0], Command = command, Enabled = !off, Note = "edit with crontab -e",
            });
        }
        return items;
    }

    public Task SetEnabledAsync(StartupItem item, bool enabled) => throw new InvalidOperationException("Crontab lines are changed with crontab -e.");
    public Task RemoveAsync(StartupItem item) => throw new InvalidOperationException("Crontab lines are changed with crontab -e.");
}
