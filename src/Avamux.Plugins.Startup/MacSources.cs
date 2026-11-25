using System.Security;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Startup;

/// <summary>
/// launchd property lists: ~/Library/LaunchAgents (the user's: switched on and off with launchctl, edited, removed),
/// /Library/LaunchAgents and /Library/LaunchDaemons (everyone's: read-only here).
/// </summary>
internal sealed class LaunchAgentSource(StartupEnv env) : IStartupSource
{
    /// <summary>Labels avamux gives the agents it writes, so it can tell its own from others'.</summary>
    public const string LabelPrefix = "local.avamux.startup.";

    public string Kind => "launchagent";
    public string Title => "Launch agents and daemons";
    public bool Available => env.Mac;

    private string UserDir => Path.Combine(env.Home, "Library", "LaunchAgents");

    private IEnumerable<(string Dir, string Scope, string Note)> Dirs =>
    [
        (UserDir, "user", ""),
        ("/Library/LaunchAgents", "system", "for every user: read-only here"),
        ("/Library/LaunchDaemons", "system", "runs as root: read-only here"),
    ];

    public async Task<List<StartupItem>> ListAsync(bool everything)
    {
        var uid = (await Proc.RunAsync("id", ["-u"])).Stdout.Trim();
        var overrides = ParseDisabled((await Proc.RunAsync("launchctl", ["print-disabled", "gui/" + uid])).Stdout);
        var items = new List<StartupItem>();
        foreach (var (dir, scope, note) in Dirs.Where(d => Directory.Exists(d.Dir)))
        {
            if (scope == "system" && !everything && dir.EndsWith("Daemons", StringComparison.Ordinal)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.plist").Order(StringComparer.OrdinalIgnoreCase))
            {
                var r = await Proc.RunAsync("plutil", ["-convert", "json", "-o", "-", file]);
                if (!r.Ok) { items.Add(new StartupItem { Id = Kind + ":" + file, Source = Kind, Name = Path.GetFileName(file), Location = file, Scope = scope, Note = "could not be read: " + r.Problem }); continue; }
                var agent = Parse(r.Stdout);
                var label = agent.Label ?? Path.GetFileNameWithoutExtension(file);
                var enabled = overrides.TryGetValue(label, out var off) ? !off : !agent.Disabled;
                var notes = new List<string>();
                if (note.Length > 0) notes.Add(note);
                if (!agent.RunAtLoad && !agent.KeepAlive) notes.Add(agent.StartInterval is { } s ? $"every {s} s" : "on demand");
                var mine = scope == "user";
                items.Add(new StartupItem
                {
                    Id = Kind + ":" + label, Source = Kind, Name = label, Command = agent.Command, Location = file, Scope = scope, Enabled = enabled,
                    CanToggle = mine, CanRemove = mine, CanEdit = mine && label.StartsWith(LabelPrefix, StringComparison.Ordinal),
                    Note = string.Join("; ", notes), EditCommand = agent.ShellCommand ?? agent.Command, Cwd = agent.WorkingDirectory, Delay = agent.Delay,
                });
            }
        }
        return items;
    }

    public sealed record Agent(string? Label, string Command, bool Disabled, bool RunAtLoad, bool KeepAlive, int? StartInterval, string? WorkingDirectory, string? ShellCommand, int Delay);

    /// <summary>A property list as <c>plutil -convert json</c> gives it.</summary>
    public static Agent Parse(string json)
    {
        var o = JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        var args = (o["ProgramArguments"] as JsonArray)?.Select(a => a?.ToString() ?? "").ToList() ?? [];
        if (args.Count == 0 && o["Program"]?.ToString() is { } program) args.Add(program);
        string? shell = null;
        var delay = 0;
        // What avamux writes: /bin/sh -c "sleep N; exec command".
        if (args.Count == 3 && args[0] == "/bin/sh" && args[1] == "-c")
        {
            shell = args[2];
            if (Regex.Match(shell, @"^sleep (\d+); exec (.*)$", RegexOptions.Singleline) is { Success: true } m) { delay = int.Parse(m.Groups[1].Value); shell = m.Groups[2].Value; }
        }
        bool Flag(string key) => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        return new Agent(o["Label"]?.ToString(), shell ?? string.Join(' ', args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)), Flag("Disabled"), Flag("RunAtLoad"),
            Flag("KeepAlive") || o["KeepAlive"] is JsonObject, o["StartInterval"] is JsonValue si && si.TryGetValue<int>(out var n) ? n : null,
            o["WorkingDirectory"]?.ToString(), shell, delay);
    }

    /// <summary><c>launchctl print-disabled</c>: lines of "label" => disabled|enabled (true|false on older systems).</summary>
    public static Dictionary<string, bool> ParseDisabled(string output)
    {
        var result = new Dictionary<string, bool>();
        foreach (Match m in Regex.Matches(output, "\"([^\"]+)\"\\s*=>\\s*(\\w+)"))
            result[m.Groups[1].Value] = m.Groups[2].Value is "disabled" or "true";
        return result;
    }

    private static async Task<string> Uid() => (await Proc.RunAsync("id", ["-u"])).Stdout.Trim();

    private static string Label(StartupItem item) => item.Id[("launchagent:").Length..];

    public async Task SetEnabledAsync(StartupItem item, bool enabled)
    {
        if (item.Scope != "user") throw new InvalidOperationException("Agents for every user are read-only here.");
        var r = await Proc.RunAsync("launchctl", [enabled ? "enable" : "disable", $"gui/{await Uid()}/{Label(item)}"]);
        if (!r.Ok) throw new InvalidOperationException("launchctl: " + r.Problem);
    }

    public async Task RemoveAsync(StartupItem item)
    {
        if (item.Scope != "user" || item.Location is null) throw new InvalidOperationException("Agents for every user are read-only here.");
        await Proc.RunAsync("launchctl", ["bootout", $"gui/{await Uid()}", item.Location]); // not loaded is fine
        File.Delete(item.Location);
    }

    public async Task<string> AddAsync(StartupSpec spec)
    {
        Directory.CreateDirectory(UserDir);
        var slug = Regex.Replace(spec.Name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        var label = LabelPrefix + (slug.Length > 0 ? slug : "startup");
        for (var i = 2; File.Exists(Path.Combine(UserDir, label + ".plist")); i++) label = $"{LabelPrefix}{slug}-{i}";
        await File.WriteAllTextAsync(Path.Combine(UserDir, label + ".plist"), Plist(label, spec));
        return Kind + ":" + label;
    }

    public async Task UpdateAsync(StartupItem item, StartupSpec spec)
    {
        if (!item.CanEdit || item.Location is null) throw new InvalidOperationException($"{item.Name} was not added here.");
        await File.WriteAllTextAsync(item.Location, Plist(Label(item), spec));
    }

    /// <summary>A launch agent that runs a command line once at login, through /bin/sh (after a sleep, with a delay).</summary>
    public static string Plist(string label, StartupSpec spec)
    {
        var command = spec.Command.Trim();
        if (command.Length == 0) throw new ArgumentException("Give a command to run.");
        return Plist(label, ["/bin/sh", "-c", spec.Delay > 0 ? $"sleep {spec.Delay}; exec {command}" : command], spec.Cwd);
    }

    /// <summary>A launch agent that runs a program with these arguments once at login.</summary>
    public static string Plist(string label, IReadOnlyList<string> argv, string cwd = "")
    {
        var b = new StringBuilder();
        b.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        b.AppendLine("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">");
        b.AppendLine("<plist version=\"1.0\">\n<dict>");
        b.AppendLine($"\t<key>Label</key>\n\t<string>{SecurityElement.Escape(label)}</string>");
        b.AppendLine("\t<key>ProgramArguments</key>\n\t<array>");
        foreach (var arg in argv) b.AppendLine($"\t\t<string>{SecurityElement.Escape(arg)}</string>");
        b.AppendLine("\t</array>");
        b.AppendLine("\t<key>RunAtLoad</key>\n\t<true/>");
        if (cwd.Trim().Length > 0) b.AppendLine($"\t<key>WorkingDirectory</key>\n\t<string>{SecurityElement.Escape(cwd.Trim())}</string>");
        b.AppendLine("</dict>\n</plist>");
        return b.ToString();
    }
}

/// <summary>Login items (System Settings → General → Login Items), through System Events. They can be removed, not paused.</summary>
internal sealed class LoginItemSource : IStartupSource
{
    public string Kind => "loginitem";
    public string Title => "Login items";
    public bool Available => OperatingSystem.IsMacOS();

    private const string ListScript = "JSON.stringify(Application('System Events').loginItems().map(i => ({ name: i.name(), path: i.path(), hidden: i.hidden() })))";

    public async Task<List<StartupItem>> ListAsync(bool everything)
    {
        var r = await Proc.RunAsync("osascript", ["-l", "JavaScript", "-e", ListScript], TimeSpan.FromSeconds(30));
        if (!r.Ok) throw new InvalidOperationException("System Events: " + r.Problem + " (avamux may need permission under Privacy & Security → Automation)");
        return Parse(r.Stdout);
    }

    public static List<StartupItem> Parse(string json) =>
        (JsonNode.Parse(json) as JsonArray ?? []).OfType<JsonObject>().Select(o => new StartupItem
        {
            Id = "loginitem:" + o["name"], Source = "loginitem", Name = o["name"]?.ToString() ?? "", Command = o["path"]?.ToString() ?? "",
            Location = o["path"]?.ToString(), Enabled = true, CanRemove = true, Note = o["hidden"]?.GetValue<bool>() == true ? "starts hidden" : "",
        }).ToList();

    public Task SetEnabledAsync(StartupItem item, bool enabled) => throw new InvalidOperationException("Login items can be removed, not paused.");

    public async Task RemoveAsync(StartupItem item)
    {
        var name = item.Id["loginitem:".Length..];
        var script = $"Application('System Events').loginItems.byName({System.Text.Json.JsonSerializer.Serialize(name)}).delete()";
        var r = await Proc.RunAsync("osascript", ["-l", "JavaScript", "-e", script], TimeSpan.FromSeconds(30));
        if (!r.Ok) throw new InvalidOperationException("System Events: " + r.Problem);
    }
}

/// <summary>Starting avamux itself when the user logs in: an autostart entry on Linux, a launch agent on macOS. Off unless switched on.</summary>
internal sealed class AvamuxAtLogin(StartupEnv env)
{
    public const string DesktopFile = "avamux.desktop";
    public const string AgentLabel = "local.avamux.app";

    private string LinuxFile => Path.Combine(env.UserAutostart, DesktopFile);
    private string MacFile => Path.Combine(env.Home, "Library", "LaunchAgents", AgentLabel + ".plist");

    /// <summary>How avamux is started: its executable, or dotnet with its DLL when run that way.</summary>
    public static List<string> SelfCommand()
    {
        var exe = Environment.ProcessPath ?? "avamux";
        if (Path.GetFileNameWithoutExtension(exe) == "dotnet" && System.Reflection.Assembly.GetEntryAssembly()?.Location is { Length: > 0 } dll) return [exe, dll];
        return [exe];
    }

    public bool IsOn
    {
        get
        {
            if (env.Mac) return File.Exists(MacFile);
            if (!File.Exists(LinuxFile)) return false;
            var e = DesktopEntry.Load(LinuxFile);
            return !e.GetBool("Hidden", false) && e.GetBool("X-GNOME-Autostart-enabled", true);
        }
    }

    public void Set(bool on, IReadOnlyList<string>? command = null)
    {
        var argv = command ?? SelfCommand();
        if (env.Mac)
        {
            if (!on) { if (File.Exists(MacFile)) File.Delete(MacFile); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(MacFile)!);
            File.WriteAllText(MacFile, LaunchAgentSource.Plist(AgentLabel, argv));
            return;
        }
        if (!on) { if (File.Exists(LinuxFile)) File.Delete(LinuxFile); return; }
        var entry = File.Exists(LinuxFile) ? DesktopEntry.Load(LinuxFile) : DesktopEntry.NewApplication("avamux");
        entry.Set("Comment", "Terminals, the wiki and the rest, started at login");
        entry.Set("Exec", DesktopEntry.ExecOf(argv));
        entry.Set("Terminal", "false");
        entry.Set("Hidden", null);
        entry.Set("X-GNOME-Autostart-enabled", null);
        entry.Save(LinuxFile);
    }
}
