using System.Globalization;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Ports;

/// <summary>
/// macOS (best effort: written without a Mac to test on): the sockets from lsof's field output, the processes from
/// ps. Without an administrator, lsof lists the user's own processes only, as on Linux.
/// </summary>
internal sealed class MacPorts : IPortSource
{
    private const string Fields = "pcuLtPnT";

    public async Task<List<SocketEntry>> SocketsAsync(bool connections)
    {
        var r = await Proc.RunAsync("lsof", ["-nP", "+c", "0", "-iTCP", "-iUDP", "-F", Fields], TimeSpan.FromSeconds(20));
        // lsof says 1 when some of what it was asked about was not found; what it found is still printed.
        if (r.ExitCode > 1 || r.TimedOut) throw new InvalidOperationException("lsof: " + r.Problem);
        return ParseLsof(r.Stdout).Where(s => s.Listening || connections).ToList();
    }

    /// <summary>lsof -F output: a "p" line starts a process (c, u, L follow), then each socket's P, n and T lines.</summary>
    public static List<SocketEntry> ParseLsof(string output)
    {
        var list = new List<SocketEntry>();
        int? pid = null, uid = null;
        string? command = null;
        string? proto = null, name = null, state = null, type = null;
        void Flush()
        {
            if (proto is null || name is null) { proto = name = state = type = null; return; }
            var v6 = type == "IPv6";
            var arrow = name.IndexOf("->", StringComparison.Ordinal);
            var (address, port) = Split(arrow >= 0 ? name[..arrow] : name, v6);
            var (remote, remotePort) = arrow >= 0 ? Split(name[(arrow + 2)..], v6) : ("", 0);
            var p = proto.ToLowerInvariant();
            var st = state ?? (p == "udp" ? (arrow >= 0 ? "ESTABLISHED" : "BOUND") : "");
            if (port >= 0 && st.Length > 0)
                list.Add(new SocketEntry { Proto = p, Address = address, Port = port, RemoteAddress = remote, RemotePort = remotePort, State = st, Uid = uid, Pid = pid, ProcessName = command });
            proto = name = state = type = null;
        }
        foreach (var raw in output.Split('\n'))
        {
            if (raw.Length == 0) continue;
            var value = raw[1..];
            switch (raw[0])
            {
                case 'p': Flush(); pid = int.TryParse(value, out var p) ? p : null; command = null; uid = null; break;
                case 'c': command = value; break;
                case 'u': uid = int.TryParse(value, out var u) ? u : null; break;
                case 'f': Flush(); break;
                case 't': type = value; break;
                case 'P': proto = value; break;
                case 'n': name = value; break;
                case 'T' when value.StartsWith("ST=", StringComparison.Ordinal): state = value[3..]; break;
            }
        }
        Flush();
        return list;
    }

    /// <summary>"*:631", "127.0.0.1:631", "[::1]:631" as address and port.</summary>
    private static (string, int) Split(string endpoint, bool v6)
    {
        var colon = endpoint.LastIndexOf(':');
        if (colon < 0) return (endpoint, -1);
        var address = endpoint[..colon].Trim('[', ']');
        if (address == "*") address = v6 ? "::" : "0.0.0.0";
        return (address, int.TryParse(endpoint[(colon + 1)..], out var port) ? port : -1);
    }

    public async Task<ProcessInfo?> ProcessAsync(int pid)
    {
        var r = await Proc.RunAsync("ps", ["-o", "pid=,ppid=,uid=,rss=,lstart=", "-p", pid.ToString(CultureInfo.InvariantCulture)], TimeSpan.FromSeconds(5));
        if (!r.Ok || r.Stdout.Trim().Length == 0) return null;
        var f = r.Stdout.Trim().Split(' ', 5, StringSplitOptions.RemoveEmptyEntries);
        var args = (await Proc.RunAsync("ps", ["-o", "command=", "-p", pid.ToString(CultureInfo.InvariantCulture)], TimeSpan.FromSeconds(5))).Stdout.Trim();
        var comm = (await Proc.RunAsync("ps", ["-o", "comm=", "-p", pid.ToString(CultureInfo.InvariantCulture)], TimeSpan.FromSeconds(5))).Stdout.Trim();
        var cwd = await Proc.RunAsync("lsof", ["-a", "-p", pid.ToString(CultureInfo.InvariantCulture), "-d", "cwd", "-Fn"], TimeSpan.FromSeconds(5));
        int? uid = f.Length > 2 && int.TryParse(f[2], out var u) ? u : null;
        DateTime? started = f.Length > 4 && DateTime.TryParseExact(string.Join(' ', f[4].Split(' ', StringSplitOptions.RemoveEmptyEntries)), "ddd MMM d HH:mm:ss yyyy",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var s) ? s : null;
        return new ProcessInfo
        {
            Pid = pid, PPid = f.Length > 1 && int.TryParse(f[1], out var pp) ? pp : 0, Uid = uid, User = await MacUserAsync(uid),
            RssBytes = f.Length > 3 && long.TryParse(f[3], out var kb) ? kb * 1024 : null, Started = started,
            Name = Path.GetFileName(comm), Exe = comm.StartsWith('/') ? comm : null, CommandLine = args.Length > 0 ? args : comm,
            Cwd = cwd.Stdout.Split('\n').FirstOrDefault(l => l.StartsWith('n'))?[1..],
            Unit = await LaunchdLabelAsync(pid),
        };
    }

    private static readonly Dictionary<int, string> Names = new();

    private static async Task<string> MacUserAsync(int? uid)
    {
        if (uid is not { } u) return "";
        if (Names.TryGetValue(u, out var n)) return n;
        var r = await Proc.RunAsync("id", ["-nu", u.ToString(CultureInfo.InvariantCulture)], TimeSpan.FromSeconds(5));
        return Names[u] = r.Ok ? r.Stdout.Trim() : u.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The launchd job a process runs as (its label), from `launchctl procinfo` (often needs an administrator) — else none.</summary>
    private static async Task<string?> LaunchdLabelAsync(int pid)
    {
        var r = await Proc.RunAsync("launchctl", ["procinfo", pid.ToString(CultureInfo.InvariantCulture)], TimeSpan.FromSeconds(5));
        if (!r.Ok) return null;
        var line = r.Stdout.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("label = ", StringComparison.Ordinal));
        return line?[8..].Trim();
    }

    public async Task<List<int>> DescendantsAsync(int pid)
    {
        var r = await Proc.RunAsync("ps", ["-A", "-o", "pid=,ppid="], TimeSpan.FromSeconds(10));
        var children = new Dictionary<int, List<int>>();
        foreach (var line in r.Stdout.Split('\n'))
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length == 2 && int.TryParse(f[0], out var p) && int.TryParse(f[1], out var parent))
                (children.TryGetValue(parent, out var l) ? l : children[parent] = []).Add(p);
        }
        var all = new List<int>();
        var queue = new Queue<int>([pid]);
        while (queue.Count > 0)
            foreach (var c in children.GetValueOrDefault(queue.Dequeue()) ?? [])
                if (!all.Contains(c)) { all.Add(c); queue.Enqueue(c); }
        return all;
    }

    public string AdminKey(SocketEntry s) => $"{s.Proto}/{s.Address}/{s.Port}/{s.RemoteAddress}/{s.RemotePort}";

    /// <summary>lsof as an administrator, through the system's password dialog.</summary>
    public async Task<Dictionary<string, (int Pid, string Name)>> AdminOwnersAsync()
    {
        var r = await Proc.RunAsync("osascript", ["-e", $"do shell script \"/usr/sbin/lsof -nP +c 0 -iTCP -iUDP -F {Fields}\" with administrator privileges"], TimeSpan.FromMinutes(2));
        if (!r.Ok && r.Stdout.Length == 0) throw r.Stderr.Contains("-128") ? new OperationCanceledException("No password was given.") : new InvalidOperationException("lsof did not run: " + r.Problem);
        var map = new Dictionary<string, (int, string)>();
        foreach (var s in ParseLsof(r.Stdout.Replace('\r', '\n')))
            if (s.Pid is { } pid) map.TryAdd(AdminKey(s), (pid, s.ProcessName ?? pid.ToString(CultureInfo.InvariantCulture)));
        return map;
    }
}
