using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Ports;

/// <summary>
/// Linux: the sockets from /proc/net/{tcp,tcp6,udp,udp6}, tied to processes through the socket links in
/// /proc/&lt;pid&gt;/fd (the user's own processes; an administrator's `ss -p` for the others), and the processes from
/// /proc/&lt;pid&gt;. No programs to run, so it is quick enough to refresh every few seconds.
/// </summary>
internal sealed partial class LinuxPorts(string proc = "/proc") : IPortSource
{
    private static readonly Dictionary<string, string> States = new()
    {
        ["01"] = "ESTABLISHED", ["02"] = "SYN_SENT", ["03"] = "SYN_RECV", ["04"] = "FIN_WAIT1", ["05"] = "FIN_WAIT2", ["06"] = "TIME_WAIT",
        ["07"] = "CLOSE", ["08"] = "CLOSE_WAIT", ["09"] = "LAST_ACK", ["0A"] = "LISTEN", ["0B"] = "CLOSING",
    };

    public Task<List<SocketEntry>> SocketsAsync(bool connections) => Task.Run(() =>
    {
        var list = new List<SocketEntry>();
        foreach (var (file, proto, v6) in new[] { ("tcp", "tcp", false), ("tcp6", "tcp", true), ("udp", "udp", false), ("udp6", "udp", true) })
        {
            var path = Path.Combine(proc, "net", file);
            try { if (File.Exists(path)) list.AddRange(ParseNet(File.ReadAllText(path), proto, v6)); }
            catch { /* not readable: none from it */ }
        }
        // Sockets no process holds any more (TIME_WAIT) are left out: nothing to show or do about them.
        list = list.Where(s => s.Inode != 0 && (s.Listening || connections)).ToList();
        var owners = SocketOwners();
        foreach (var s in list)
            if (owners.TryGetValue(s.Inode, out var o)) { s.Pid = o.Pid; s.ProcessName = o.Name; }
        return list;
    });

    /// <summary>The lines of a /proc/net table as sockets.</summary>
    public static List<SocketEntry> ParseNet(string text, string proto, bool v6)
    {
        var list = new List<SocketEntry>();
        foreach (var line in text.Split('\n').Skip(1))
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 10) continue;
            var (local, localPort) = Endpoint(f[1], v6);
            var (remote, remotePort) = Endpoint(f[2], v6);
            var state = States.GetValueOrDefault(f[3].ToUpperInvariant(), f[3]);
            // UDP has no listening state: an unconnected socket is waiting for anyone.
            if (proto == "udp" && state == "CLOSE" && remotePort == 0) state = "BOUND";
            list.Add(new SocketEntry
            {
                Proto = proto, Address = local, Port = localPort, RemoteAddress = remote, RemotePort = remotePort, State = state,
                Uid = int.TryParse(f[7], out var uid) ? uid : null, Inode = long.TryParse(f[9], out var inode) ? inode : 0,
            });
        }
        return list;
    }

    /// <summary>"0100007F:0277" as 127.0.0.1 and 631: the address in the kernel's byte order (each 32-bit word reversed), the port in hex.</summary>
    public static (string Address, int Port) Endpoint(string hex, bool v6)
    {
        var colon = hex.IndexOf(':');
        var port = int.Parse(hex[(colon + 1)..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var a = hex[..colon];
        var bytes = new byte[a.Length / 2];
        for (var word = 0; word < bytes.Length / 4; word++)
            for (var b = 0; b < 4; b++)
                bytes[word * 4 + b] = byte.Parse(a.AsSpan((word * 4 + 3 - b) * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var ip = new IPAddress(bytes);
        if (v6 && ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return (ip.ToString(), port);
    }

    private IEnumerable<int> Pids()
    {
        if (!Directory.Exists(proc)) yield break;
        foreach (var d in Directory.EnumerateDirectories(proc))
            if (int.TryParse(Path.GetFileName(d), out var pid)) yield return pid;
    }

    /// <summary>Which process holds each socket: the socket:[inode] links in every readable /proc/&lt;pid&gt;/fd.</summary>
    private Dictionary<long, (int Pid, string Name)> SocketOwners()
    {
        var map = new Dictionary<long, (int, string)>();
        foreach (var pid in Pids())
        {
            string[] fds;
            try { fds = Directory.GetFiles(Path.Combine(proc, pid.ToString(), "fd")); }
            catch { continue; } // another user's: not readable
            string? name = null;
            foreach (var fd in fds)
            {
                string? target;
                try { target = new FileInfo(fd).LinkTarget; }
                catch { continue; }
                if (target is null || !target.StartsWith("socket:[", StringComparison.Ordinal) || !long.TryParse(target.AsSpan(8, target.Length - 9), out var inode)) continue;
                name ??= Read(pid, "comm")?.Trim() ?? pid.ToString();
                map.TryAdd(inode, (pid, name));
            }
        }
        return map;
    }

    private string? Read(int pid, string file)
    {
        try { return File.ReadAllText(Path.Combine(proc, pid.ToString(), file)); }
        catch { return null; }
    }

    private string? Link(int pid, string file)
    {
        try { return new FileInfo(Path.Combine(proc, pid.ToString(), file)).LinkTarget; }
        catch { return null; }
    }

    private DateTime? _boot;

    private DateTime? Boot()
    {
        if (_boot is not null) return _boot;
        try
        {
            var line = File.ReadLines(Path.Combine(proc, "stat")).FirstOrDefault(l => l.StartsWith("btime ", StringComparison.Ordinal));
            if (line is not null && long.TryParse(line[6..].Trim(), out var seconds)) _boot = DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime;
        }
        catch { }
        return _boot;
    }

    public Task<ProcessInfo?> ProcessAsync(int pid) => Task.FromResult(Process(pid));

    public ProcessInfo? Process(int pid)
    {
        var status = Read(pid, "status");
        if (status is null) return null;
        string? Field(string key) => status.Split('\n').FirstOrDefault(l => l.StartsWith(key + ":", StringComparison.Ordinal))?[(key.Length + 1)..].Trim();
        var uid = Field("Uid") is { } u && int.TryParse(u.Split('\t', ' ')[0], out var x) ? x : (int?)null;
        var name = Read(pid, "comm")?.Trim() ?? Field("Name") ?? pid.ToString();
        var raw = Read(pid, "cmdline") ?? "";
        var cmdline = raw.TrimEnd('\0').Replace('\0', ' ').Trim();
        // The kernel keeps 15 characters of a name: the program's own name, when it starts the same, is the whole of it.
        if (name.Length == 15 && Path.GetFileName(raw.Split('\0')[0]) is { Length: > 15 } full && full.StartsWith(name, StringComparison.Ordinal)) name = full;
        DateTime? started = null;
        if (Read(pid, "stat") is { } stat && stat.LastIndexOf(')') is var close and > 0)
        {
            var rest = stat[(close + 2)..].Split(' ');
            // Field 22 (starttime) in clock ticks since boot; the fields after the name start at field 3.
            if (rest.Length > 19 && long.TryParse(rest[19], out var ticks) && Boot() is { } boot) started = boot.AddSeconds(ticks / 100.0);
        }
        var (unit, userUnit, flatpak, container) = FromCgroup(Read(pid, "cgroup") ?? "");
        return new ProcessInfo
        {
            Pid = pid, PPid = Field("PPid") is { } pp && int.TryParse(pp, out var ppid) ? ppid : 0, Name = name,
            CommandLine = cmdline.Length > 0 ? cmdline : $"[{name}]", Exe = Link(pid, "exe"), Cwd = Link(pid, "cwd"), Uid = uid, User = Users.Name(uid),
            Started = started, RssBytes = Field("VmRSS") is { } rss && long.TryParse(rss.Split(' ')[0], out var kb) ? kb * 1024 : null,
            Threads = Field("Threads") is { } t && int.TryParse(t, out var threads) ? threads : null,
            Unit = unit, UserUnit = userUnit, Flatpak = flatpak, Container = container,
        };
    }

    /// <summary>
    /// What a process's cgroup says about it: its systemd unit (and whether that is in the user's manager), the
    /// Flatpak app it belongs to, the container it runs in.
    /// </summary>
    public static (string? Unit, bool UserUnit, string? Flatpak, string? Container) FromCgroup(string cgroup)
    {
        var path = cgroup.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("0::", StringComparison.Ordinal))?[3..]
                   ?? cgroup.Split('\n').Select(l => l.Split(':', 3)).FirstOrDefault(p => p.Length == 3 && p[1].Contains("systemd"))?[2] ?? "";
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var unit = parts.LastOrDefault(p => p.EndsWith(".service", StringComparison.Ordinal) || p.EndsWith(".scope", StringComparison.Ordinal));
        if (unit is not null && UserManager().IsMatch(unit)) unit = null; // only "user@1000.service", the manager itself
        var userUnit = parts.Any(p => UserManager().IsMatch(p));
        var flatpak = parts.Select(p => FlatpakScope().Match(p)).FirstOrDefault(m => m.Success)?.Groups[1].Value;
        var container = parts.Select(p => ContainerScope().Match(p)).FirstOrDefault(m => m.Success)?.Groups[2].Value is { } id ? id[..Math.Min(12, id.Length)] : null;
        return (unit, userUnit, flatpak, container);
    }

    [GeneratedRegex(@"^user@\d+\.service$")]
    private static partial Regex UserManager();

    [GeneratedRegex(@"^app-flatpak-(.+)-\d+\.scope$")]
    private static partial Regex FlatpakScope();

    [GeneratedRegex(@"^(libpod|docker)-([0-9a-f]{12,})\.scope$")]
    private static partial Regex ContainerScope();

    public Task<List<int>> DescendantsAsync(int pid) => Task.Run(() =>
    {
        var children = new Dictionary<int, List<int>>();
        foreach (var p in Pids())
        {
            if (Read(p, "stat") is not { } stat || stat.LastIndexOf(')') is not (var close and > 0)) continue;
            var rest = stat[(close + 2)..].Split(' ');
            if (rest.Length > 1 && int.TryParse(rest[1], out var parent))
                (children.TryGetValue(parent, out var l) ? l : children[parent] = []).Add(p);
        }
        var all = new List<int>();
        var queue = new Queue<int>([pid]);
        while (queue.Count > 0)
            foreach (var c in children.GetValueOrDefault(queue.Dequeue()) ?? [])
                if (!all.Contains(c)) { all.Add(c); queue.Enqueue(c); }
        return all;
    });

    public string AdminKey(SocketEntry s) => s.Inode.ToString(CultureInfo.InvariantCulture);

    /// <summary>`ss -tuapnHe` run through pkexec (a password dialog): every socket's process, by inode.</summary>
    public async Task<Dictionary<string, (int Pid, string Name)>> AdminOwnersAsync()
    {
        if (!Proc.Exists("pkexec")) throw new InvalidOperationException("pkexec is not installed, so avamux cannot ask for an administrator's password.");
        var ss = new[] { "/usr/sbin/ss", "/usr/bin/ss", "/sbin/ss", "/bin/ss" }.FirstOrDefault(File.Exists) ?? "ss";
        var r = await Proc.RunAsync("pkexec", [ss, "-tuapnHe"], TimeSpan.FromMinutes(2));
        if (r.ExitCode is 126 or 127 && r.Stdout.Length == 0) throw new OperationCanceledException("No password was given.");
        if (!r.Ok && r.Stdout.Length == 0) throw new InvalidOperationException("ss did not run: " + r.Problem);
        return ParseSs(r.Stdout);
    }

    /// <summary>`ss -p -e` lines as inode → the first process holding the socket.</summary>
    public static Dictionary<string, (int Pid, string Name)> ParseSs(string output)
    {
        var map = new Dictionary<string, (int, string)>();
        foreach (var line in output.Split('\n'))
        {
            var inode = Inode().Match(line);
            var user = SsUser().Match(line);
            if (inode.Success && user.Success && inode.Groups[1].Value != "0")
                map.TryAdd(inode.Groups[1].Value, (int.Parse(user.Groups[2].Value, CultureInfo.InvariantCulture), user.Groups[1].Value));
        }
        return map;
    }

    [GeneratedRegex(@"\bino:(\d+)")]
    private static partial Regex Inode();

    [GeneratedRegex(@"users:\(\(""([^""]*)"",pid=(\d+)")]
    private static partial Regex SsUser();
}
