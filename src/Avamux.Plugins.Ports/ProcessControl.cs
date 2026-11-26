using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Ports;

/// <summary>Stopping processes: politely (SIGTERM) or not (SIGKILL), one or with everything they started.</summary>
internal static class Signals
{
    public const int Term = 15, Kill = 9;
    private const int NoPermission = 1, NoSuchProcess = 3;

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SysKill(int pid, int sig);

    /// <summary>Lets tests stand in for kill(2): (pid, signal) → errno, 0 when sent.</summary>
    public static Func<int, int, int>? Fake { get; set; }

    /// <summary>What happened to each process: signalled, not ours to signal, or already gone.</summary>
    public sealed record Outcome(List<int> Sent, List<int> Denied, List<int> Gone);

    /// <summary>
    /// Why a process may not be stopped from here: the system's first process, avamux itself (it would close the
    /// window asking), or what avamux runs in (it would take avamux with it). Null when it may.
    /// </summary>
    public static string? Refusal(int pid, IReadOnlyCollection<int> avamuxAndParents)
    {
        if (pid <= 1) return "That is the system's first process (init): stopping it would stop the computer.";
        if (pid == Environment.ProcessId) return "That is avamux itself.";
        if (avamuxAndParents.Contains(pid)) return "avamux runs inside it, so stopping it would stop avamux too.";
        return null;
    }

    public static Outcome Send(IEnumerable<int> pids, bool force)
    {
        var sent = new List<int>();
        var denied = new List<int>();
        var gone = new List<int>();
        foreach (var pid in pids.Distinct())
        {
            var signal = force ? Kill : Term;
            var errno = Fake is { } fake ? fake(pid, signal) : SysKill(pid, signal) == 0 ? 0 : Marshal.GetLastPInvokeError();
            (errno == 0 ? sent : errno == NoPermission ? denied : errno == NoSuchProcess ? gone : denied).Add(pid);
        }
        return new Outcome(sent, denied, gone);
    }

    /// <summary>Signals processes as an administrator: pkexec on Linux, the password dialog on macOS.</summary>
    public static async Task SendAsAdminAsync(IReadOnlyList<int> pids, bool force)
    {
        var numbers = pids.Select(p => p.ToString(CultureInfo.InvariantCulture)).ToList();
        ProcResult r;
        if (OperatingSystem.IsMacOS())
            r = await Proc.RunAsync("osascript", ["-e", $"do shell script \"/bin/kill -{(force ? "KILL" : "TERM")} {string.Join(' ', numbers)}\" with administrator privileges"], TimeSpan.FromMinutes(2));
        else
        {
            if (!Proc.Exists("pkexec")) throw new InvalidOperationException("pkexec is not installed, so avamux cannot ask for an administrator's password.");
            var kill = File.Exists("/usr/bin/kill") ? "/usr/bin/kill" : "/bin/kill";
            r = await Proc.RunAsync("pkexec", [kill, "-s", force ? "KILL" : "TERM", .. numbers], TimeSpan.FromMinutes(2));
        }
        if (!r.Ok) throw new InvalidOperationException(r.ExitCode is 126 or 127 || r.Stderr.Contains("-128") ? "No password was given." : "kill: " + r.Problem);
    }

    /// <summary>Whether a process is still there.</summary>
    public static bool Alive(int pid) => Fake is { } fake ? fake(pid, 0) == 0 : SysKill(pid, 0) == 0 || Marshal.GetLastPInvokeError() == NoPermission;
}

/// <summary>Looking further into a process: its parents, the service it runs as, the package it came from, the container it serves.</summary>
internal static class Lookup
{
    /// <summary>The processes that started this one, nearest first (up to the first process).</summary>
    public static async Task<List<ProcessInfo>> AncestorsAsync(IPortSource source, ProcessInfo p)
    {
        var list = new List<ProcessInfo>();
        var pid = p.PPid;
        while (pid > 0 && list.Count < 30 && await source.ProcessAsync(pid) is { } parent)
        {
            list.Add(parent);
            if (pid == 1) break;
            pid = parent.PPid;
        }
        return list;
    }

    /// <summary>avamux and the processes it runs in, which are not to be stopped from here.</summary>
    public static async Task<HashSet<int>> AvamuxAndParentsAsync(IPortSource source)
    {
        var set = new HashSet<int> { Environment.ProcessId };
        if (await source.ProcessAsync(Environment.ProcessId) is { } me)
            foreach (var a in await AncestorsAsync(source, me)) set.Add(a.Pid);
        return set;
    }

    /// <summary>The installed package a program file belongs to (rpm, dpkg, pacman; Homebrew on macOS), or null.</summary>
    public static async Task<string?> PackageOfAsync(string? exe)
    {
        if (exe is null || !exe.StartsWith('/')) return null;
        if (OperatingSystem.IsMacOS())
            return exe.Contains("/Cellar/", StringComparison.Ordinal) ? "Homebrew: " + exe.Split("/Cellar/")[1].Split('/')[0] : exe.StartsWith("/System/", StringComparison.Ordinal) || exe.StartsWith("/usr/", StringComparison.Ordinal) ? "macOS" : null;
        if (Proc.Exists("rpm"))
        {
            var r = await Proc.RunAsync("rpm", ["-qf", exe], TimeSpan.FromSeconds(10));
            if (r.Ok && !r.Stdout.Contains("not owned", StringComparison.Ordinal)) return r.Stdout.Trim().Split('\n')[0];
        }
        if (Proc.Exists("dpkg"))
        {
            var r = await Proc.RunAsync("dpkg", ["-S", exe], TimeSpan.FromSeconds(10));
            if (r.Ok) return r.Stdout.Trim().Split('\n')[0].Split(':')[0];
        }
        if (Proc.Exists("pacman"))
        {
            var r = await Proc.RunAsync("pacman", ["-Qo", exe], TimeSpan.FromSeconds(10));
            if (r.Ok) return r.Stdout.Trim().Split(" is owned by ").LastOrDefault();
        }
        return null;
    }

    /// <summary>A systemd unit's description and whether it starts by itself: "CUPS Scheduler (enabled)".</summary>
    public static async Task<string?> UnitAsync(string unit, bool user)
    {
        if (!Proc.Exists("systemctl")) return null;
        var r = await Proc.RunAsync("systemctl", [.. user ? new[] { "--user" } : [], "show", unit, "-p", "Description", "-p", "UnitFileState", "-p", "FragmentPath", "-p", "TriggeredBy"], TimeSpan.FromSeconds(10));
        if (!r.Ok) return null;
        var props = r.Stdout.Split('\n').Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1].Trim());
        var b = new StringBuilder(props.GetValueOrDefault("Description") ?? unit);
        if (props.GetValueOrDefault("UnitFileState") is { Length: > 0 } state) b.Append($" ({state})");
        if (props.GetValueOrDefault("TriggeredBy") is { Length: > 0 } by) b.Append($", started on demand by {by}");
        if (props.GetValueOrDefault("FragmentPath") is { Length: > 0 } file) b.Append($"; {file}");
        return b.ToString();
    }

    /// <summary>Stops a systemd unit (a system one asks for a password through polkit) or a launchd job.</summary>
    public static async Task StopUnitAsync(ProcessInfo p)
    {
        if (p.Unit is not { } unit) throw new InvalidOperationException($"{p.Name} does not run as a service.");
        ProcResult r = OperatingSystem.IsMacOS()
            ? await Proc.RunAsync("launchctl", ["stop", unit], TimeSpan.FromSeconds(30))
            : await Proc.RunAsync("systemctl", [.. p.UserUnit ? new[] { "--user" } : [], "stop", unit], TimeSpan.FromMinutes(2));
        if (!r.Ok) throw new InvalidOperationException($"Could not stop {unit}: {r.Problem}");
    }

    /// <summary>The containers publishing ports on this computer (podman and docker): host port and protocol → container name.</summary>
    public static async Task<Dictionary<(string Proto, int Port), string>> ContainerPortsAsync()
    {
        var map = new Dictionary<(string, int), string>();
        if (Proc.Exists("podman"))
        {
            var r = await Proc.RunAsync("podman", ["ps", "--format", "json"], TimeSpan.FromSeconds(15));
            if (r.Ok) foreach (var (k, v) in ParsePodman(r.Stdout)) map.TryAdd(k, v);
        }
        if (Proc.Exists("docker"))
        {
            var r = await Proc.RunAsync("docker", ["ps", "--format", "{{json .}}"], TimeSpan.FromSeconds(15));
            if (r.Ok) foreach (var (k, v) in ParseDocker(r.Stdout)) map.TryAdd(k, v);
        }
        return map;
    }

    public static Dictionary<(string Proto, int Port), string> ParsePodman(string json)
    {
        var map = new Dictionary<(string, int), string>();
        try
        {
            foreach (var c in JsonNode.Parse(json) as JsonArray ?? [])
            {
                var name = (c?["Names"] as JsonArray)?.FirstOrDefault()?.ToString() ?? c?["Id"]?.ToString()?[..12] ?? "container";
                foreach (var p in c?["Ports"] as JsonArray ?? [])
                {
                    var host = p?["host_port"]?.GetValue<int>() ?? 0;
                    var range = p?["range"]?.GetValue<int>() ?? 1;
                    var proto = p?["protocol"]?.ToString() ?? "tcp";
                    for (var i = 0; i < Math.Max(1, range); i++) map.TryAdd((proto, host + i), name);
                }
            }
        }
        catch { /* not what was expected: none */ }
        return map;
    }

    /// <summary>docker ps lines: "Ports":"0.0.0.0:8080->80/tcp, :::8080->80/tcp".</summary>
    public static Dictionary<(string Proto, int Port), string> ParseDocker(string lines)
    {
        var map = new Dictionary<(string, int), string>();
        foreach (var line in lines.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var c = JsonNode.Parse(line);
                var name = c?["Names"]?.ToString() ?? "container";
                foreach (var part in (c?["Ports"]?.ToString() ?? "").Split(',', StringSplitOptions.TrimEntries))
                {
                    var arrow = part.IndexOf("->", StringComparison.Ordinal);
                    if (arrow < 0) continue;
                    var host = part[..arrow];
                    var hostPort = host[(host.LastIndexOf(':') + 1)..];
                    var proto = part[(part.LastIndexOf('/') + 1)..];
                    var dash = hostPort.IndexOf('-');
                    if (dash > 0 && int.TryParse(hostPort[..dash], out var from) && int.TryParse(hostPort[(dash + 1)..], out var to))
                        for (var p = from; p <= to; p++) map.TryAdd((proto, p), name);
                    else if (int.TryParse(hostPort, out var port)) map.TryAdd((proto, port), name);
                }
            }
            catch { /* not a container line */ }
        }
        return map;
    }

    /// <summary>The programs container engines use to publish ports, so a row can name the container instead.</summary>
    public static bool IsContainerProxy(string? name) =>
        name is "rootlessport" or "rootlessport-child" or "conmon" or "pasta" or "pasta.avx2" or "slirp4netns" or "docker-proxy" or "com.docker.backend" or "vpnkit-bridge" or "gvproxy";

    /// <summary>
    /// Whether a unit is a service to speak of: a .service (on macOS any launchd label), not a scope (a session, a
    /// terminal tab, an app started from the desktop, which systemd only groups).
    /// </summary>
    public static bool IsService(string? unit) => unit is { Length: > 0 } && (OperatingSystem.IsMacOS() || unit.EndsWith(".service", StringComparison.Ordinal));

    /// <summary>The time since, in words: "3 h", "2 days".</summary>
    public static string Ago(DateTime t)
    {
        var d = DateTime.Now - t;
        return d.TotalMinutes < 1 ? "just now" : d.TotalHours < 1 ? $"{(int)d.TotalMinutes} min ago" : d.TotalDays < 1 ? $"{(int)d.TotalHours} h ago" : $"{(int)d.TotalDays} days ago";
    }

    public static string Bytes(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):0.0} GB" : b >= 1 << 20 ? $"{b / (double)(1 << 20):0} MB" : $"{b / 1024.0:0} KB";

    /// <summary>
    /// Everything known about a row and its process, as text: for the details window, to copy, and to ask AI about.
    /// </summary>
    public static string Describe(PortRow row, ProcessInfo? p, IReadOnlyList<ProcessInfo> parents, string? unit, string? package, IReadOnlyList<PortRow> others)
    {
        var b = new StringBuilder();
        if (row.Listening)
        {
            b.Append($"Port {row.Port}/{row.Proto}");
            if (row.Known is { } known) b.Append($" (usually {known})");
            b.Append($", {(row.State == "BOUND" ? "open" : "listening")} on {string.Join(", ", row.Addresses)}: reachable from {Net.Describe(row.Reach)}\n");
        }
        else b.Append($"Connection {row.Proto} {Net.WithPort(row.Addresses.FirstOrDefault() ?? "", row.Port)} → {row.Remote} ({row.State})\n");
        if (row.Container is { } container) b.Append($"Published by the container: {container}\n");
        if (p is null)
        {
            b.Append(row.Pid is { } pid ? $"Process: {row.ProcessName} (pid {pid}), gone or not readable\n" : $"Process: not known (a process of {row.User}; finding it needs an administrator)\n");
            return b.ToString();
        }
        b.Append($"Process: {p.Name} (pid {p.Pid}), user {p.User}\n");
        b.Append($"Command: {p.CommandLine}\n");
        if (p.Exe is { } exe) b.Append($"Program: {exe}\n");
        if (p.Cwd is { } cwd) b.Append($"Folder: {cwd}\n");
        if (p.Started is { } started) b.Append($"Started: {started:yyyy-MM-dd HH:mm} ({Ago(started)})\n");
        if (p.RssBytes is { } rss) b.Append($"Memory: {Bytes(rss)}" + (p.Threads is { } t ? $", {t} thread{(t == 1 ? "" : "s")}" : "") + "\n");
        if (IsService(p.Unit)) b.Append($"Service: {p.Unit} ({(p.UserUnit ? "your own" : "the system's")})" + (unit is not null ? $": {unit}" : "") + "\n");
        if (p.Flatpak is { } app) b.Append($"Flatpak app: {app}\n");
        if (p.Container is { } c) b.Append($"In container: {c}\n");
        if (package is not null) b.Append($"Package: {package}\n");
        if (parents.Count > 0) b.Append($"Started by: {string.Join(" ← ", parents.Select(a => $"{a.Name} ({a.Pid})"))}\n");
        var more = others.Where(o => o.Pid == p.Pid && o.Key != row.Key && o.Listening).Select(o => $"{o.Port}/{o.Proto}").Distinct().ToList();
        if (more.Count > 0) b.Append($"Also listening on: {string.Join(", ", more)}\n");
        return b.ToString();
    }

    /// <summary>The system, for an AI to know what it is looking at: "Fedora Linux 43 (KDE Plasma)".</summary>
    public static string SystemName()
    {
        if (OperatingSystem.IsMacOS()) return "macOS " + Environment.OSVersion.Version;
        try
        {
            var name = File.ReadLines("/etc/os-release").FirstOrDefault(l => l.StartsWith("PRETTY_NAME=", StringComparison.Ordinal))?[12..].Trim('"');
            var desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP");
            return (name ?? "Linux") + (desktop is { Length: > 0 } ? $" ({desktop})" : "");
        }
        catch { return "Linux"; }
    }
}
