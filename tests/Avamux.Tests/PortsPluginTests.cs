extern alias ports;
using ports::Avamux.Plugins.Ports;
using ports::Avamux.Plugins.Shared;

namespace Avamux.Tests;

/// <summary>The Ports plugin: sockets from /proc/net, their processes, lsof and ss output, containers, and killing.</summary>
[Collection("fake processes")]
public sealed class PortsPluginTests : IDisposable
{
    private readonly Sandbox _box = new();
    private readonly string _proc;

    public PortsPluginTests()
    {
        _proc = Path.Combine(_box.Root, "proc");
        Proc.Fake = (program, args) => new ProcResult(1, "", program + " is not here in tests", false);
        File.WriteAllText(Path.Combine(_box.Root, "passwd"), "root:x:0:0::/root:/bin/sh\nme:x:1000:1000::/home/me:/bin/bash\n");
        File.WriteAllText(Path.Combine(_box.Root, "lib-passwd"), "systemd-resolve:x:990:990::/:/sbin/nologin\n");
        Users.PasswdFiles = [Path.Combine(_box.Root, "passwd"), Path.Combine(_box.Root, "lib-passwd")];
        Users.Forget();
    }

    public void Dispose()
    {
        Proc.Fake = null;
        Signals.Fake = null;
        Users.PasswdFiles = ["/etc/passwd", "/usr/lib/passwd"];
        Users.Forget();
        _box.Dispose();
    }

    private const string Header = "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n";

    [Fact]
    public void Kernel_addresses_are_read_in_their_byte_order()
    {
        Assert.Equal(("127.0.0.1", 631), LinuxPorts.Endpoint("0100007F:0277", false));
        Assert.Equal(("0.0.0.0", 22), LinuxPorts.Endpoint("00000000:0016", false));
        Assert.Equal(("192.168.1.20", 8080), LinuxPorts.Endpoint("1401A8C0:1F90", false));
        Assert.Equal(("::1", 22), LinuxPorts.Endpoint("00000000000000000000000001000000:0016", true));
        Assert.Equal(("::", 5353), LinuxPorts.Endpoint("00000000000000000000000000000000:14E9", true));
        Assert.Equal(("127.0.0.1", 8080), LinuxPorts.Endpoint("0000000000000000FFFF00000100007F:1F90", true)); // IPv4 in IPv6
    }

    [Fact]
    public void Who_can_reach_a_socket_follows_its_address()
    {
        Assert.Equal(Reach.Local, Net.ReachOf("127.0.0.1"));
        Assert.Equal(Reach.Local, Net.ReachOf("127.0.0.53"));
        Assert.Equal(Reach.Local, Net.ReachOf("::1"));
        Assert.Equal(Reach.Everywhere, Net.ReachOf("0.0.0.0"));
        Assert.Equal(Reach.Everywhere, Net.ReachOf("::"));
        Assert.Equal(Reach.Everywhere, Net.ReachOf("*"));
        Assert.Equal(Reach.Network, Net.ReachOf("192.168.1.20"));
        Assert.Equal(Reach.Network, Net.ReachOf("fe80::1%eth0"));
        Assert.Equal("[::1]:22", Net.WithPort("::1", 22));
        Assert.Equal("IPP printing (CUPS)", WellKnown.Name("tcp", 631));
        Assert.Equal("mDNS (Avahi / Bonjour)", WellKnown.Name("udp", 5353));
        Assert.Equal("KDE Connect / GSConnect", WellKnown.Name("tcp", 1739));
        Assert.Null(WellKnown.Name("tcp", 47123));
    }

    private void Put(string rel, string text)
    {
        var f = Path.Combine(_proc, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, text);
    }

    private void Process(int pid, int ppid, string comm, string cmdline, int uid, string cgroup, params long[] sockets)
    {
        Put($"{pid}/comm", comm + "\n");
        Put($"{pid}/cmdline", cmdline.Replace(' ', '\0') + "\0");
        Put($"{pid}/status", $"Name:\t{comm}\nPPid:\t{ppid}\nUid:\t{uid}\t{uid}\t{uid}\t{uid}\nVmRSS:\t   2048 kB\nThreads:\t3\n");
        // pid (comm) state ppid … field 22 is the start time in ticks since boot.
        Put($"{pid}/stat", $"{pid} ({comm}) S {ppid} 1 1 0 -1 0 0 0 0 0 0 0 0 0 20 0 3 0 36000 0 0");
        Put($"{pid}/cgroup", cgroup);
        Directory.CreateDirectory(Path.Combine(_proc, pid.ToString(), "fd"));
        var fd = 3;
        foreach (var inode in sockets) File.CreateSymbolicLink(Path.Combine(_proc, pid.ToString(), "fd", (fd++).ToString()), $"socket:[{inode}]");
    }

    [Fact]
    public async Task Sockets_are_tied_to_their_processes_and_grouped_into_rows()
    {
        Put("stat", "cpu  1 2 3\nbtime 1764000000\n");
        Put("net/tcp", Header +
            "   0: 0100007F:B7D3 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 111 1 0 100 0 0 10 0\n" +   // 47059, mine
            "   1: 00000000:0016 00000000:0000 0A 00000000:00000000 00:00000000 00000000     0        0 222 1 0 100 0 0 10 0\n" +   // ssh, root's
            "   2: 0100007F:B7D3 0100007F:9C40 01 00000000:00000000 00:00000000 00000000  1000        0 333 1 0 20 4 30 10 -1\n" +   // a connection
            "   3: 0100007F:B7D3 0100007F:9C41 06 00000000:00000000 03:00000F9F 00000000     0        0 0 3\n");                        // TIME_WAIT: nobody's
        Put("net/tcp6", Header +
            "   0: 00000000000000000000000001000000:B7D3 00000000000000000000000000000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 444 1 0 100 0 0 10 0\n");
        Put("net/udp", Header +
            "   0: 3500007F:0035 00000000:0000 07 00000000:00000000 00:00000000 00000000   990        0 555 2 0 0\n");                // DNS stub, another user's
        Process(4242, 1, "devserver", "node server.js --port 47059", 1000, "0::/user.slice/user-1000.slice/user@1000.service/app.slice/devserver.service\n", 111, 333, 444);
        Process(4243, 4242, "worker", "node worker.js", 1000, "0::/user.slice/user-1000.slice/user@1000.service/app.slice/devserver.service\n");
        Process(4300, 4243, "helper", "helper", 1000, "0::/user.slice/user-1000.slice/user@1000.service/app.slice/devserver.service\n");

        var source = new LinuxPorts(_proc);
        var sockets = await source.SocketsAsync(connections: false);
        Assert.Equal(4, sockets.Count);                                         // listening only; TIME_WAIT never
        Assert.All(sockets.Where(s => s.Inode is 111 or 444), s => Assert.Equal(4242, s.Pid));
        Assert.Null(sockets.Single(s => s.Port == 22).Pid);                    // root's: not readable
        Assert.Equal("BOUND", sockets.Single(s => s.Proto == "udp").State);

        var catalog = new PortCatalog(source);
        var rows = await catalog.ReadAsync(connections: true);
        var mine = rows.Single(r => r.Port == 47059 && r.Listening);
        Assert.Equal(["127.0.0.1", "::1"], mine.Addresses);                    // IPv4 and IPv6 in one row
        Assert.Equal(Reach.Local, mine.Reach);
        Assert.Equal("devserver", mine.Who);
        Assert.Equal("me", mine.User);
        Assert.Equal("node server.js --port 47059", mine.Process!.CommandLine);
        Assert.Equal("devserver.service", mine.Process.Unit);
        Assert.True(mine.Process.UserUnit);
        Assert.Equal(2048 * 1024, mine.Process.RssBytes);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1764000000).LocalDateTime.AddSeconds(360), mine.Process.Started);
        var ssh = rows.Single(r => r.Port == 22);
        Assert.Equal(Reach.Everywhere, ssh.Reach);
        Assert.Equal("(a process of root)", ssh.Who);
        Assert.Equal("systemd-resolve", rows.Single(r => r.Proto == "udp").User);   // from the second passwd file
        var connection = rows.Single(r => !r.Listening);
        Assert.Equal("127.0.0.1:40000", connection.Remote);
        Assert.Equal(4242, connection.Pid);

        Assert.Equal([4243, 4300], await source.DescendantsAsync(4242));
        var helper = await source.ProcessAsync(4300);
        Assert.Equal(["worker", "devserver"], (await Lookup.AncestorsAsync(source, helper!)).Select(p => p.Name).Take(2));

        // An administrator's ss tells whose the root socket is; later reads keep it.
        Proc.Fake = (program, args) => program switch
        {
            "pkexec" when args.Contains("-tuapnHe") => new ProcResult(0,
                "tcp   LISTEN 0      128          0.0.0.0:22        0.0.0.0:*    users:((\"sshd\",pid=812,fd=3)) ino:222 sk:1 cgroup:/system.slice/sshd.service <->\n", "", false),
            _ when args.SequenceEqual(["--exists"]) => new ProcResult(0, "", "", false),
            _ => new ProcResult(1, "", "", false),
        };
        Assert.Equal(1, await catalog.LookUpOwnersAsync());
        Proc.Fake = (program, args) => new ProcResult(1, "", "", false);
        ssh = (await catalog.ReadAsync(connections: false)).Single(r => r.Port == 22);
        Assert.Equal(812, ssh.Pid);
        Assert.Equal("sshd", ssh.Who);
    }

    [Fact]
    public void A_processes_cgroup_names_its_service_flatpak_or_container()
    {
        Assert.Equal(("cups.service", false, null, null), LinuxPorts.FromCgroup("0::/system.slice/cups.service\n"));
        Assert.Equal(("syncthing.service", true, null, null), LinuxPorts.FromCgroup("0::/user.slice/user-1000.slice/user@1000.service/app.slice/syncthing.service"));
        var flatpak = LinuxPorts.FromCgroup("0::/user.slice/user-1000.slice/user@1000.service/app.slice/app-flatpak-org.mozilla.firefox-12345.scope");
        Assert.Equal("org.mozilla.firefox", flatpak.Flatpak);
        Assert.Equal("0123456789ab", LinuxPorts.FromCgroup("0::/machine.slice/libpod-0123456789abcdef0123.scope/container").Container);
        var manager = LinuxPorts.FromCgroup("0::/user.slice/user-1000.slice/user@1000.service/init.scope");
        Assert.Equal("init.scope", manager.Unit);                             // never the manager, user@1000.service, itself
        Assert.True(manager.UserUnit);
        Assert.False(Lookup.IsService("app-org.kde.konsole-1234.scope"));
        Assert.True(Lookup.IsService("cups.service"));
    }

    [Fact]
    public void Lsof_field_output_becomes_sockets()
    {
        const string output = "p631\nccupsd\nu0\nLroot\nf5\ntIPv4\nPTCP\nn127.0.0.1:631\nTST=LISTEN\nTQR=0\nf6\ntIPv6\nPTCP\nn[::1]:631\nTST=LISTEN\n" +
                              "p900\ncmDNSResponder\nu65\nf7\ntIPv4\nPUDP\nn*:5353\nf8\ntIPv6\nPUDP\nn*:5353\n" +
                              "p1500\ncSafari\nu501\nf20\ntIPv4\nPTCP\nn192.168.1.20:52000->17.253.1.1:443\nTST=ESTABLISHED\n";
        var sockets = MacPorts.ParseLsof(output);
        Assert.Equal(5, sockets.Count);
        var rows = PortCatalog.Group(sockets);
        var cups = rows.Single(r => r.Port == 631);
        Assert.Equal(["127.0.0.1", "::1"], cups.Addresses);
        Assert.Equal("cupsd", cups.Who);
        var mdns = rows.Single(r => r.Port == 5353);
        Assert.Equal("BOUND", mdns.State);
        Assert.Equal(["0.0.0.0", "::"], mdns.Addresses);
        Assert.Equal(Reach.Everywhere, mdns.Reach);
        var safari = rows.Single(r => !r.Listening);
        Assert.Equal("17.253.1.1:443", safari.Remote);
        Assert.Equal(52000, safari.Port);
    }

    [Fact]
    public void Container_engines_say_which_container_publishes_a_port()
    {
        var podman = Lookup.ParsePodman("""[{"Id":"abcdef0123456789","Names":["web"],"Ports":[{"host_ip":"","container_port":80,"host_port":8080,"range":1,"protocol":"tcp"},{"host_ip":"","container_port":53,"host_port":5300,"range":2,"protocol":"udp"}]}]""");
        Assert.Equal("web", podman[("tcp", 8080)]);
        Assert.Equal("web", podman[("udp", 5301)]);
        var docker = Lookup.ParseDocker("""{"Names":"db","Ports":"0.0.0.0:5432->5432/tcp, :::5432->5432/tcp"}""" + "\n" + """{"Names":"range","Ports":"0.0.0.0:7000-7001->7000-7001/udp"}""");
        Assert.Equal("db", docker[("tcp", 5432)]);
        Assert.Equal("range", docker[("udp", 7001)]);
        Assert.True(Lookup.IsContainerProxy("rootlessport"));
        Assert.False(Lookup.IsContainerProxy("nginx"));
    }

    [Fact]
    public void Killing_asks_politely_or_not_and_says_what_was_not_allowed()
    {
        var sent = new List<(int Pid, int Signal)>();
        Signals.Fake = (pid, signal) => { sent.Add((pid, signal)); return pid switch { 100 => 1, 200 => 3, _ => 0 }; };   // EPERM, ESRCH
        var outcome = Signals.Send([4243, 4242, 100, 200], force: false);
        Assert.Equal([4243, 4242], outcome.Sent);
        Assert.Equal([100], outcome.Denied);
        Assert.Equal([200], outcome.Gone);
        Assert.All(sent, s => Assert.Equal(Signals.Term, s.Signal));
        Signals.Send([4242], force: true);
        Assert.Equal(Signals.Kill, sent[^1].Signal);

        Assert.NotNull(Signals.Refusal(1, []));
        Assert.NotNull(Signals.Refusal(Environment.ProcessId, []));
        Assert.NotNull(Signals.Refusal(77, [Environment.ProcessId, 77]));     // avamux runs inside it
        Assert.Null(Signals.Refusal(4242, [Environment.ProcessId]));
    }

    [Fact]
    public void A_row_is_described_for_people_and_for_ai()
    {
        var row = new PortRow { Proto = "tcp", Port = 631, State = "LISTEN", Addresses = ["127.0.0.1", "::1"], Pid = 812, ProcessName = "cupsd", User = "root" };
        var p = new ProcessInfo { Pid = 812, PPid = 1, Name = "cupsd", CommandLine = "/usr/sbin/cupsd -l", Exe = "/usr/sbin/cupsd", User = "root", Unit = "cups.service", Threads = 1, RssBytes = 5 << 20 };
        var other = new PortRow { Proto = "udp", Port = 631, State = "BOUND", Addresses = ["0.0.0.0"], Pid = 812, ProcessName = "cupsd" };
        var text = Lookup.Describe(row, p, [new ProcessInfo { Pid = 1, Name = "systemd" }], "CUPS Scheduler (enabled)", "cups-2.4", [row, other]);
        Assert.StartsWith("Port 631/tcp (usually IPP printing (CUPS)), listening on 127.0.0.1, ::1: reachable from this computer only", text);
        Assert.Contains("Command: /usr/sbin/cupsd -l", text);
        Assert.Contains("Service: cups.service (the system's): CUPS Scheduler (enabled)", text);
        Assert.Contains("Package: cups-2.4", text);
        Assert.Contains("Memory: 5 MB, 1 thread\n", text);
        Assert.Contains("Started by: systemd (1)", text);
        Assert.Contains("Also listening on: 631/udp", text);

        var unknown = new PortRow { Proto = "tcp", Port = 22, State = "LISTEN", Addresses = ["0.0.0.0"], Uid = 0, User = "root" };
        Assert.Contains("finding it needs an administrator", Lookup.Describe(unknown, null, [], null, null, []));
    }
}
