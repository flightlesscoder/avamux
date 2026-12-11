using System.Text.RegularExpressions;
using Avamux.Core.Config;
using Avamux.Core.Logging;

namespace Avamux.Core.Terminal;

/// <summary>
/// A way to start a terminal tab: a shell or program, a command line to run in it, a folder, environment variables,
/// and a look of its own. Kept in the settings (<c>terminal.profiles</c>), so a folder's avamux.json can add its own.
/// </summary>
public sealed class TerminalProfile
{
    /// <summary>Shown in the new-tab menu; also what <c>avamux terminal new --profile</c> takes.</summary>
    public string Name { get; set; } = "";
    /// <summary>The program to start: a shell (zsh, pwsh, /usr/bin/fish) or anything else. Empty: terminal.shell, else $SHELL.</summary>
    public string Shell { get; set; } = "";
    /// <summary>Arguments for <see cref="Shell"/>. Empty for a shell: a login shell (bash, zsh, fish).</summary>
    public List<string> Args { get; set; } = [];
    /// <summary>A command line the shell runs (ssh me@host, distrobox enter dev). The tab ends when it does. Empty: the shell itself.</summary>
    public string Command { get; set; } = "";
    /// <summary>Folder to start in; <c>~</c> is the home folder. Empty: the home folder.</summary>
    public string Cwd { get; set; } = "";
    /// <summary>Environment variables added for the tab (or replacing the app's).</summary>
    public Dictionary<string, string> Env { get; set; } = new();
    /// <summary>A colour marking the tab, as #rrggbb. Empty: none.</summary>
    public string Color { get; set; } = "";
    /// <summary>The look of its terminal; empty or 0 follows the terminal settings.</summary>
    public string FontFamily { get; set; } = "";
    public double FontSize { get; set; }
    public string Background { get; set; } = "";
    public string Foreground { get; set; } = "";
    /// <summary>Only offered on this system: <c>linux</c> or <c>macos</c>. Empty: everywhere.</summary>
    public string Platform { get; set; } = "";

    /// <summary>Found on this machine (an installed shell, a distrobox) rather than written in the settings.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Detected { get; init; }

    /// <summary>For a found one, the heading it is listed under in menus (<see cref="TerminalProfiles.AgentsGroup"/>); null: shells and containers.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Group { get; init; }

    public TerminalProfile Clone()
    {
        var c = (TerminalProfile)MemberwiseClone();
        c.Args = [.. Args];
        c.Env = new Dictionary<string, string>(Env);
        return c;
    }

    /// <summary>What the profile runs, for lists.</summary>
    public string Summary => Command.Length > 0 ? Command : Shell.Length > 0 ? string.Join(' ', new[] { Shell }.Concat(Args)) : "(your shell)";

    public bool ForThisSystem => Platform.Trim().ToLowerInvariant() switch
    {
        "" => true,
        "linux" => OperatingSystem.IsLinux(),
        "macos" or "mac" or "osx" or "darwin" => OperatingSystem.IsMacOS(),
        "windows" => OperatingSystem.IsWindows(),
        _ => false,
    };
}

/// <summary>Font and colours a tab has of its own; null fields follow the terminal settings.</summary>
public sealed record TerminalLook(string? FontFamily = null, double? FontSize = null, string? Background = null, string? Foreground = null)
{
    public bool IsEmpty => FontFamily is null && FontSize is null && Background is null && Foreground is null;
}

/// <summary>The profiles offered for new tabs: the user's, the shells, containers and coding agents found here, and a fallback.</summary>
public static partial class TerminalProfiles
{
    /// <summary>Used when no profile is configured, or the one asked for is missing: the shell from the settings.</summary>
    public static TerminalProfile Fallback { get; } = new() { Name = "Shell" };

    /// <summary>The configured profiles meant for this system, in their order; names are unique (later duplicates are left out).</summary>
    public static List<TerminalProfile> Configured(TerminalSettings settings)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return settings.Profiles.Where(p => p.ForThisSystem && p.Name.Trim().Length > 0 && seen.Add(p.Name.Trim())).ToList();
    }

    /// <summary>
    /// Everything the new-tab menu offers: the configured profiles (or the fallback, when there are none), then what
    /// detection found that is not already there. The first is the default unless terminal.defaultProfile names another.
    /// </summary>
    public static List<TerminalProfile> All(TerminalSettings settings, IEnumerable<TerminalProfile>? detected = null)
    {
        var list = Configured(settings);
        if (list.Count == 0) list.Add(Fallback);
        if (settings.DetectProfiles && detected is not null)
            foreach (var d in detected)
                if (!list.Any(p => string.Equals(p.Name, d.Name, StringComparison.OrdinalIgnoreCase) || SameTarget(p, d))) list.Add(d);
        return list;
    }

    private static bool SameTarget(TerminalProfile a, TerminalProfile b) =>
        a.Command == b.Command && a.Args.SequenceEqual(b.Args) && (a.Shell == b.Shell || Path.GetFileName(a.Shell) == Path.GetFileName(b.Shell) && a.Shell.Length > 0);

    /// <summary>The profile new tabs use without being told: terminal.defaultProfile if it names one, else the first.</summary>
    public static TerminalProfile Default(TerminalSettings settings, IEnumerable<TerminalProfile>? detected = null)
    {
        var all = All(settings, detected);
        return Find(all, settings.DefaultProfile) ?? all[0];
    }

    /// <summary>A profile by name (case ignored), or by its number in the menu (1 is the first).</summary>
    public static TerminalProfile? Find(IReadOnlyList<TerminalProfile> all, string? nameOrNumber)
    {
        if (string.IsNullOrWhiteSpace(nameOrNumber)) return null;
        var key = nameOrNumber.Trim();
        return all.FirstOrDefault(p => string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase))
            ?? (int.TryParse(key, out var n) && n >= 1 && n <= all.Count ? all[n - 1] : null);
    }

    /// <summary>How to start a tab with this profile. <paramref name="cwd"/> and <paramref name="name"/>, when given, win over the profile's.</summary>
    public static TerminalStartOptions Options(TerminalProfile profile, TerminalSettings settings, string homeDir, string? cwd = null, string? name = null)
    {
        var program = profile.Shell.Trim().Length > 0 ? Expand(profile.Shell.Trim(), homeDir) : TerminalManager.DefaultShell(settings);
        var args = profile.Args.ToList();
        if (profile.Command.Trim().Length > 0)
        {
            // Through the shell, so it can be any command line; a login shell, so it has the user's PATH.
            args = Path.GetFileName(program) is "bash" or "zsh" or "fish" ? ["-l", "-c", profile.Command] : [.. args, "-c", profile.Command];
        }
        var folder = cwd ?? (profile.Cwd.Trim().Length > 0 ? Expand(profile.Cwd.Trim(), homeDir) : null);
        var look = new TerminalLook(
            profile.FontFamily.Trim().Length > 0 ? profile.FontFamily.Trim() : null,
            profile.FontSize > 0 ? Math.Clamp(profile.FontSize, 6, 72) : null,
            Theming.Rgb.TryParse(profile.Background, out var bg) ? bg.Hex : null,
            Theming.Rgb.TryParse(profile.Foreground, out var fg) ? fg.Hex : null);
        return new TerminalStartOptions(program, args, folder, name)
        {
            Env = profile.Env.Count > 0 ? new Dictionary<string, string>(profile.Env) : null,
            Profile = profile == Fallback ? null : profile.Name,
            Color = Theming.Rgb.TryParse(profile.Color, out var color) ? color.Hex : null,
            Look = look.IsEmpty ? null : look,
            LoginShell = true,
        };
    }

    private static string Expand(string path, string home) =>
        path == "~" ? home : path.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(home, path[2..]) : path;

    // ---- detection ----

    /// <summary>Shells worth offering, by file name, with how they are shown.</summary>
    private static readonly (string File, string Name)[] KnownShells =
    [
        ("bash", "Bash"), ("zsh", "Zsh"), ("fish", "Fish"), ("pwsh", "PowerShell"), ("nu", "Nushell"), ("xonsh", "Xonsh"),
        ("elvish", "Elvish"), ("ksh", "Korn shell"), ("tcsh", "tcsh"),
    ];

    private static List<TerminalProfile>? _detected;
    private static DateTime _detectedAt;
    private static Task<List<TerminalProfile>>? _detecting;

    private static List<TerminalProfile>? _shellsOnly;

    /// <summary>The heading coding agents (Claude Code, Codex …) found here are listed under.</summary>
    public const string AgentsGroup = "Coding agents";

    /// <summary>Coding agents (AI harnesses that run in a terminal) worth offering, by program name, with how they are shown.</summary>
    private static readonly (string File, string Name)[] KnownAgents =
    [
        ("claude", "Claude Code"), ("codex", "Codex"), ("gemini", "Gemini CLI"), ("opencode", "opencode"), ("aider", "Aider"),
        ("goose", "Goose"), ("amp", "Amp"), ("cursor-agent", "Cursor Agent"), ("copilot", "GitHub Copilot CLI"),
        ("qwen", "Qwen Code"), ("crush", "Crush"), ("droid", "Droid"), ("kiro-cli", "Kiro"), ("pi", "pi"),
    ];

    /// <summary>What the last detection found; until one has finished, the installed shells and agents (quick to find: no programs run).</summary>
    public static IReadOnlyList<TerminalProfile> Detected
    {
        get
        {
            if (_detected is { } done) return done;
            try { return _shellsOnly ??= [.. Shells(ReadShellsFile(), PathDirs()), .. Agents(PathDirs(), AgentDirs())]; }
            catch { return []; }
        }
    }

    /// <summary>
    /// Finds the shells installed here and the distrobox and toolbox containers, at most once a minute (unless
    /// <paramref name="force"/>). Never throws: a tool that is missing or slow just adds nothing.
    /// </summary>
    public static Task<List<TerminalProfile>> DetectAsync(bool force = false)
    {
        lock (KnownShells)
        {
            if (!force && _detected is { } done && DateTime.UtcNow - _detectedAt < TimeSpan.FromMinutes(1)) return Task.FromResult(done);
            return _detecting ??= Task.Run(async () =>
            {
                var found = new List<TerminalProfile>();
                try
                {
                    found.AddRange(Shells(ReadShellsFile(), PathDirs()));
                    found.AddRange(await ContainersAsync());
                    found.AddRange(Agents(PathDirs(), AgentDirs()));
                }
                catch (Exception ex) { Log.Warn("terminal", "Could not look for shells, containers and agents: " + ex.Message); }
                lock (KnownShells) { _detected = found; _detectedAt = DateTime.UtcNow; _detecting = null; }
                return found;
            });
        }
    }

    private static IEnumerable<string> ReadShellsFile()
    {
        try { return File.Exists("/etc/shells") ? File.ReadAllLines("/etc/shells") : []; } catch { return []; }
    }

    private static IEnumerable<string> PathDirs() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>One profile per known shell: from /etc/shells' lines, else the first found on the PATH.</summary>
    public static List<TerminalProfile> Shells(IEnumerable<string> shellsFile, IEnumerable<string> pathDirs, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        var listed = shellsFile.Select(l => l.Trim()).Where(l => l.StartsWith('/')).ToList();
        var dirs = pathDirs.ToList();
        var result = new List<TerminalProfile>();
        foreach (var (file, name) in KnownShells)
        {
            var path = listed.FirstOrDefault(l => Path.GetFileName(l) == file && exists(l))
                ?? dirs.Select(d => Path.Combine(d, file)).FirstOrDefault(exists);
            if (path is not null) result.Add(new TerminalProfile { Name = name, Shell = Path.GetFullPath(path), Detected = true });
        }
        return result;
    }

    /// <summary>
    /// Where agents' installers put them that a desktop session's PATH can lack (avamux started from a launcher has
    /// no ~/.local/bin, say), looked in after the PATH.
    /// </summary>
    private static IEnumerable<string> AgentDirs()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length == 0) yield break;
        foreach (var d in new[] { ".local/bin", ".claude/local", ".npm-global/bin", ".bun/bin", ".cargo/bin", ".opencode/bin", ".deno/bin", ".volta/bin" })
            yield return Path.Combine(home, d);
        yield return "/home/linuxbrew/.linuxbrew/bin";
        yield return "/opt/homebrew/bin";
        yield return "/usr/local/bin";
    }

    /// <summary>
    /// One profile per coding agent installed here, listed under <see cref="AgentsGroup"/>. One on the PATH is run by
    /// name; one found only in <paramref name="moreDirs"/> by its full path.
    /// </summary>
    public static List<TerminalProfile> Agents(IEnumerable<string> pathDirs, IEnumerable<string> moreDirs, Func<string, bool>? exists = null)
    {
        exists ??= IsProgram;
        var dirs = pathDirs.ToList();
        var more = moreDirs.ToList();
        var result = new List<TerminalProfile>();
        foreach (var (file, name) in KnownAgents)
        {
            string? command = dirs.Any(d => exists(Path.Combine(d, file))) ? file : null;
            if (command is null && more.Select(d => Path.Combine(d, file)).FirstOrDefault(exists) is { } full)
                command = full.Contains(' ') ? "'" + full.Replace("'", "'\\''") + "'" : full;
            if (command is not null) result.Add(new TerminalProfile { Name = name, Command = command, Detected = true, Group = AgentsGroup });
        }
        return result;
    }

    private static bool IsProgram(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            return OperatingSystem.IsWindows() || (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch { return false; }
    }

    private static async Task<List<TerminalProfile>> ContainersAsync()
    {
        var result = new List<TerminalProfile>();
        if (!OperatingSystem.IsLinux()) return result;
        var timeout = TimeSpan.FromSeconds(8);
        if (OnPath("distrobox"))
        {
            var r = await Shell.RunAsync("distrobox", ["list", "--no-color"], timeout: timeout);
            if (r.ExitCode == 0)
                foreach (var name in DistroboxNames(r.Stdout))
                    result.Add(new TerminalProfile { Name = "distrobox: " + name, Command = "distrobox enter " + name, Detected = true });
        }
        if (OnPath("toolbox"))
        {
            var r = await Shell.RunAsync("toolbox", ["list", "--containers"], timeout: timeout);
            if (r.ExitCode == 0)
                foreach (var name in ToolboxNames(r.Stdout))
                    if (!result.Any(p => p.Name == "distrobox: " + name))
                        result.Add(new TerminalProfile { Name = "toolbox: " + name, Command = "toolbox enter " + name, Detected = true });
        }
        return result;
    }

    private static bool OnPath(string program) => PathDirs().Any(d => File.Exists(Path.Combine(d, program)));

    /// <summary>Container names from <c>distrobox list</c>: a table of ID | NAME | STATUS | IMAGE.</summary>
    public static List<string> DistroboxNames(string output)
    {
        var names = new List<string>();
        foreach (var line in output.Split('\n'))
        {
            var cells = line.Split('|').Select(c => c.Trim()).ToArray();
            if (cells.Length < 2 || cells[1].Length == 0 || cells[1].Equals("NAME", StringComparison.OrdinalIgnoreCase)) continue;
            if (SafeName().IsMatch(cells[1])) names.Add(cells[1]);
        }
        return names;
    }

    /// <summary>Container names from <c>toolbox list --containers</c>: columns split by two or more spaces, the name second.</summary>
    public static List<string> ToolboxNames(string output)
    {
        var names = new List<string>();
        foreach (var line in output.Split('\n').Skip(1))
        {
            var cells = Columns().Split(line.Trim());
            if (cells.Length >= 2 && SafeName().IsMatch(cells[1])) names.Add(cells[1]);
        }
        return names;
    }

    /// <summary>A container name that can go into a command line as it is.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]*$")]
    private static partial Regex SafeName();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Columns();
}
