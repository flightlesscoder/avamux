using System.Net;
using System.Net.Sockets;

namespace Avamux.Plugins.Ports;

/// <summary>Who can reach a listening socket, from the address it is bound to.</summary>
internal enum Reach
{
    /// <summary>Loopback: only programs on this computer.</summary>
    Local,
    /// <summary>One network address of this computer (a LAN, a VPN): whoever is on that network.</summary>
    Network,
    /// <summary>Every address (0.0.0.0, ::): every network this computer is on.</summary>
    Everywhere,
}

/// <summary>One socket as the system lists it.</summary>
internal sealed class SocketEntry
{
    /// <summary>"tcp" or "udp".</summary>
    public required string Proto { get; init; }
    public required string Address { get; init; }
    public required int Port { get; init; }
    public string RemoteAddress { get; init; } = "";
    public int RemotePort { get; init; }
    /// <summary>LISTEN, BOUND (UDP waiting for anyone), ESTABLISHED, CLOSE_WAIT…</summary>
    public required string State { get; init; }
    public int? Uid { get; init; }
    /// <summary>The socket's inode (Linux), which ties it to the process holding it; 0 when unknown.</summary>
    public long Inode { get; init; }
    public int? Pid { get; set; }
    public string? ProcessName { get; set; }
    public bool Listening => State is "LISTEN" or "BOUND";
}

/// <summary>A process, as far as it can be read (other users' processes hide some of it).</summary>
internal sealed class ProcessInfo
{
    public int Pid { get; init; }
    public int PPid { get; init; }
    public string Name { get; init; } = "";
    public string? Exe { get; init; }
    public string CommandLine { get; init; } = "";
    public string? Cwd { get; init; }
    public string User { get; init; } = "";
    public int? Uid { get; init; }
    public DateTime? Started { get; init; }
    public long? RssBytes { get; init; }
    public int? Threads { get; init; }
    /// <summary>The systemd unit it runs in ("cups.service", "app-flatpak-…scope"), and whether it is the user's own.</summary>
    public string? Unit { get; init; }
    public bool UserUnit { get; init; }
    /// <summary>The Flatpak app it belongs to ("org.mozilla.firefox").</summary>
    public string? Flatpak { get; init; }
    /// <summary>The container it runs in (an id from podman or docker).</summary>
    public string? Container { get; init; }
}

/// <summary>A row of the list: the sockets of one process on one port (IPv4 and IPv6, every address), or one connection.</summary>
internal sealed class PortRow
{
    public required string Proto { get; init; }
    public required int Port { get; init; }
    public required string State { get; init; }
    public List<string> Addresses { get; init; } = [];
    /// <summary>For a connection: the other end, "address:port".</summary>
    public string Remote { get; init; } = "";
    public int? Pid { get; init; }
    public string? ProcessName { get; init; }
    public int? Uid { get; init; }
    public string User { get; init; } = "";
    public ProcessInfo? Process { get; set; }
    /// <summary>The container publishing this port, when a container engine's proxy holds it.</summary>
    public string? Container { get; set; }

    public bool Listening => State is "LISTEN" or "BOUND";
    public Reach Reach => Addresses.Select(Net.ReachOf).DefaultIfEmpty(Reach.Local).Max();
    public string? Known => WellKnown.Name(Proto, Port);
    public string Key => $"{Proto}/{Port}/{Pid}/{State}/{Remote}/{string.Join(",", Addresses)}";
    public string Who => ProcessName is { Length: > 0 } n ? n : Uid is not null ? $"(a process of {User})" : "(unknown)";
}

/// <summary>Addresses: who can reach one, how to write one with its port.</summary>
internal static class Net
{
    public static Reach ReachOf(string address)
    {
        var a = address.Trim('[', ']');
        var percent = a.IndexOf('%');
        if (percent >= 0) a = a[..percent];
        if (a is "*" or "") return Reach.Everywhere;
        if (!IPAddress.TryParse(a, out var ip)) return Reach.Network;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return Reach.Local;
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return Reach.Everywhere;
        return Reach.Network;
    }

    public static string WithPort(string address, int port) =>
        address.Contains(':') && !address.StartsWith('[') ? $"[{address}]:{port}" : $"{address}:{port}";

    public static string Describe(Reach r) => r switch
    {
        Reach.Local => "this computer only",
        Reach.Network => "one network",
        _ => "every network",
    };

    public static bool IsV6(string address) => IPAddress.TryParse(address.Trim('[', ']'), out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6;
}

/// <summary>What ports are usually for (the common ones on desktops and for developers).</summary>
internal static class WellKnown
{
    private static readonly Dictionary<int, string> Tcp = new()
    {
        [20] = "FTP data", [21] = "FTP", [22] = "SSH", [23] = "Telnet", [25] = "SMTP mail", [53] = "DNS", [80] = "HTTP", [110] = "POP3 mail",
        [111] = "RPC portmapper", [139] = "NetBIOS (Samba)", [143] = "IMAP mail", [389] = "LDAP", [443] = "HTTPS", [445] = "SMB file sharing (Samba)",
        [465] = "SMTP mail (TLS)", [548] = "AFP file sharing", [587] = "mail submission", [631] = "IPP printing (CUPS)", [993] = "IMAP mail (TLS)", [995] = "POP3 mail (TLS)",
        [1433] = "SQL Server", [1716] = "KDE Connect / GSConnect", [1883] = "MQTT", [2049] = "NFS", [3000] = "dev web server", [3306] = "MySQL / MariaDB",
        [3389] = "Remote Desktop (RDP)", [4000] = "dev web server", [4200] = "Angular dev server", [5000] = "dev web server / AirPlay", [5173] = "Vite dev server",
        [5432] = "PostgreSQL", [5672] = "RabbitMQ", [5900] = "VNC remote desktop", [6379] = "Redis", [6443] = "Kubernetes API", [6463] = "Discord RPC",
        [7000] = "AirPlay", [8000] = "dev web server", [8080] = "HTTP (alternate)", [8081] = "HTTP (alternate)", [8384] = "Syncthing web UI", [8443] = "HTTPS (alternate)",
        [8888] = "Jupyter / HTTP (alternate)", [9000] = "dev server / PHP-FPM", [9090] = "Cockpit / Prometheus", [9100] = "printer (JetDirect) / node exporter",
        [9200] = "Elasticsearch", [11434] = "Ollama", [22000] = "Syncthing", [24800] = "Barrier / Synergy", [27017] = "MongoDB", [27036] = "Steam (local streaming)",
        [27040] = "Steam (local downloads)", [57621] = "Spotify (local)",
    };

    private static readonly Dictionary<int, string> Udp = new()
    {
        [53] = "DNS", [67] = "DHCP server", [68] = "DHCP client", [123] = "NTP time", [137] = "NetBIOS names (Samba)", [138] = "NetBIOS (Samba)",
        [443] = "QUIC / HTTP/3", [546] = "DHCPv6 client", [547] = "DHCPv6 server", [1716] = "KDE Connect / GSConnect", [1900] = "SSDP / UPnP discovery",
        [3702] = "WS-Discovery", [5353] = "mDNS (Avahi / Bonjour)", [5355] = "LLMNR name lookup", [21027] = "Syncthing discovery", [22000] = "Syncthing (QUIC)",
        [27036] = "Steam (local discovery)", [51820] = "WireGuard", [41641] = "Tailscale", [57621] = "Spotify (local)",
    };

    public static string? Name(string proto, int port) =>
        (proto == "udp" ? Udp : Tcp).TryGetValue(port, out var n) ? n
        : proto == "tcp" && port is >= 1714 and <= 1764 ? "KDE Connect / GSConnect"
        : proto == "udp" && port is >= 1714 and <= 1764 ? "KDE Connect / GSConnect" : null;
}

/// <summary>What a system offers: its sockets and processes, and the ways to act on them.</summary>
internal interface IPortSource
{
    /// <param name="connections">Also connections (established and the like), not only what listens.</param>
    Task<List<SocketEntry>> SocketsAsync(bool connections);
    Task<ProcessInfo?> ProcessAsync(int pid);
    /// <summary>Every process started by this one, and by those, and so on (not the process itself).</summary>
    Task<List<int>> DescendantsAsync(int pid);
    /// <summary>The sockets' owners as an administrator sees them (asks for a password): socket key → (pid, name).</summary>
    Task<Dictionary<string, (int Pid, string Name)>> AdminOwnersAsync();
    /// <summary>The key <see cref="AdminOwnersAsync"/> uses for a socket.</summary>
    string AdminKey(SocketEntry s);
}

/// <summary>The rows of the Ports page and of `avamux ports`, from a system's sockets.</summary>
internal sealed class PortCatalog(IPortSource source)
{
    private readonly Dictionary<string, (int Pid, string Name)> _admin = new();
    private readonly object _lock = new();

    public IPortSource Source => source;

    /// <summary>Whether owners were looked up as an administrator (kept for the sockets that are still there).</summary>
    public bool HasAdminOwners { get { lock (_lock) return _admin.Count > 0; } }

    /// <summary>Asks for a password and learns which process holds each socket, other users' too.</summary>
    public async Task<int> LookUpOwnersAsync()
    {
        var owners = await source.AdminOwnersAsync();
        lock (_lock)
        {
            _admin.Clear();
            foreach (var (k, v) in owners) _admin[k] = v;
        }
        return owners.Count;
    }

    public async Task<List<PortRow>> ReadAsync(bool connections, bool listening = true)
    {
        var sockets = await source.SocketsAsync(connections);
        lock (_lock)
            foreach (var s in sockets.Where(s => s.Pid is null))
                if (_admin.TryGetValue(source.AdminKey(s), out var owner)) { s.Pid = owner.Pid; s.ProcessName = owner.Name; }
        var rows = Group(sockets.Where(s => s.Listening ? listening : connections));
        var processes = new Dictionary<int, ProcessInfo?>();
        foreach (var pid in rows.Select(r => r.Pid).OfType<int>().Distinct())
            processes[pid] = await source.ProcessAsync(pid);
        foreach (var r in rows) if (r.Pid is { } p) r.Process = processes.GetValueOrDefault(p);
        return rows;
    }

    /// <summary>Sockets as rows: what listens, one per process, protocol and port (all its addresses together); connections one by one.</summary>
    public static List<PortRow> Group(IEnumerable<SocketEntry> sockets, Func<int?, string>? user = null)
    {
        var rows = new List<PortRow>();
        foreach (var g in sockets.GroupBy(s => s.Listening ? $"L/{s.Proto}/{s.Port}/{s.Pid}/{(s.Pid is null ? s.Uid : null)}/{s.State}" : $"C/{s.Proto}/{s.Address}/{s.Port}/{s.RemoteAddress}/{s.RemotePort}/{s.Pid}"))
        {
            var first = g.First();
            rows.Add(new PortRow
            {
                Proto = first.Proto, Port = first.Port, State = first.State, Pid = first.Pid, ProcessName = first.ProcessName, Uid = first.Uid,
                User = user?.Invoke(first.Uid) ?? Users.Name(first.Uid),
                Addresses = g.Select(s => s.Address).Distinct().OrderBy(a => Net.IsV6(a)).ThenBy(a => a, StringComparer.Ordinal).ToList(),
                Remote = first.Listening ? "" : Net.WithPort(first.RemoteAddress, first.RemotePort),
            });
        }
        return rows.OrderBy(r => r.Listening ? 0 : 1).ThenBy(r => r.Port).ThenBy(r => r.Proto, StringComparer.Ordinal).ThenBy(r => r.Pid).ToList();
    }
}

/// <summary>User names by uid, from /etc/passwd (and `id` for the ones it does not list).</summary>
internal static class Users
{
    private static Dictionary<int, string>? _names;

    /// <summary>The passwd files read, in order (Fedora's atomic desktops keep the system's users in /usr/lib/passwd). Tests give their own.</summary>
    public static string[] PasswdFiles { get; set; } = ["/etc/passwd", "/usr/lib/passwd"];

    public static void Forget() => _names = null;

    public static string Name(int? uid)
    {
        if (uid is not { } u) return "";
        _names ??= Read();
        if (_names.TryGetValue(u, out var n)) return n;
        return _names[u] = u == 0 ? "root" : u.ToString();
    }

    private static Dictionary<int, string> Read()
    {
        var map = new Dictionary<int, string>();
        foreach (var file in PasswdFiles)
        {
            try
            {
                if (!File.Exists(file)) continue;
                foreach (var line in File.ReadLines(file))
                {
                    var parts = line.Split(':');
                    if (parts.Length > 2 && int.TryParse(parts[2], out var uid)) map.TryAdd(uid, parts[0]);
                }
            }
            catch { /* not readable: uids as numbers */ }
        }
        // The user running avamux, if passwd does not list them (homed, LDAP).
        try
        {
            if (!OperatingSystem.IsWindows() && Environment.UserName is { Length: > 0 } me && !map.ContainsValue(me))
                foreach (var line in File.Exists("/proc/self/status") ? File.ReadLines("/proc/self/status") : [])
                    if (line.StartsWith("Uid:", StringComparison.Ordinal) && int.TryParse(line[4..].Trim().Split('\t', ' ')[0], out var mine)) map.TryAdd(mine, me);
        }
        catch { }
        return map;
    }
}
