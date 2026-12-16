using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Avamux.Core.Logging;
using Avamux.Plugins;

namespace Avamux.Core.Plugins;

/// <summary>
/// The processes one plugin starts, kept together so they end with it. On Linux with a systemd user session each one
/// runs in a scope of its own inside a slice for the plugin (<c>avamux_&lt;avamux pid&gt;_&lt;plugin&gt;.slice</c>):
/// whatever they start in turn, even in sessions of their own, stays in that slice, and ending the slice ends all of
/// it. A small sentinel in the slice ends it too when avamux is gone without having done so (it crashed or was
/// killed). Elsewhere, the processes are followed by their parents, which misses one whose parent ended first.
/// </summary>
public sealed class PluginProcesses : IPluginProcesses
{
    private const int SigTerm = 15, SigKill = 9;

    private readonly string _pluginId;
    private readonly string _folder;
    private readonly object _gate = new();
    private readonly List<Process> _started = [];
    private readonly Dictionary<int, ulong> _seen = []; // without a slice: pid → start time of every process seen under ours
    private readonly string _slice;
    private Process? _sentinel;
    private string? _sliceDir;
    private int _count;

    private readonly int _owner;

    /// <param name="owner">The process whose end ends them (avamux; tests give another).</param>
    public PluginProcesses(string pluginId, string folder, int? owner = null)
    {
        _pluginId = pluginId;
        _folder = folder;
        _owner = owner ?? Environment.ProcessId;
        var name = new string(pluginId.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());
        _slice = $"avamux_{_owner}_{name}";
    }

    /// <summary>Whether a systemd user session is there to keep the processes together (else they are followed by parent).</summary>
    public bool Contained => SystemdAvailable();

    /// <summary>The slice's unit name, when there is one.</summary>
    public string? Slice => Contained ? _slice + ".slice" : null;

    public Process Start(ProcessStartInfo start)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (start.UseShellExecute) throw new ArgumentException("A plugin's processes are started without the shell (UseShellExecute = false).");
        ChildEnvironment.Repair(start.Environment);
        Process p;
        if (Contained)
        {
            EnsureSentinel();
            var psi = Copy(start, "systemd-run");
            foreach (var a in ScopeArgs()) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add(start.FileName);
            if (start.ArgumentList.Count > 0) foreach (var a in start.ArgumentList) psi.ArgumentList.Add(a);
            else if (!string.IsNullOrWhiteSpace(start.Arguments)) throw new ArgumentException("Give the arguments as ArgumentList, not Arguments.");
            p = Process.Start(psi) ?? throw new InvalidOperationException($"{start.FileName} did not start.");
        }
        else p = Process.Start(start) ?? throw new InvalidOperationException($"{start.FileName} did not start.");
        lock (_gate) { _started.RemoveAll(x => { try { return x.HasExited; } catch { return true; } }); _started.Add(p); }
        Log.Info("plugin", $"{_pluginId} started {Path.GetFileName(start.FileName)} (pid {p.Id}{(Contained ? ", in " + _slice + ".slice" : "")})");
        return p;
    }

    private IEnumerable<string> ScopeArgs() =>
        [.. RunArgs, $"--slice={_slice}.slice", $"--unit={_slice}_{Interlocked.Increment(ref _count)}", "--"];

    /// <summary>
    /// systemd-run's own options for every scope. It expands ${VARIABLES} in the command line by default (systemd 254
    /// and later), which would change arguments that hold a $: switched off where it can be.
    /// </summary>
    private static string[] RunArgs => NoExpand.Value ? ["--user", "--scope", "--quiet", "--collect", "--expand-environment=no"] : ["--user", "--scope", "--quiet", "--collect"];

    private static readonly Lazy<bool> NoExpand = new(() =>
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("systemd-run", ["--help"]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            var help = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            return help.Contains("--expand-environment", StringComparison.Ordinal);
        }
        catch { return false; }
    });

    /// <summary>Copies what matters of a start: redirection, folder, environment.</summary>
    private static ProcessStartInfo Copy(ProcessStartInfo from, string program)
    {
        var to = new ProcessStartInfo(program)
        {
            UseShellExecute = false, WorkingDirectory = from.WorkingDirectory, CreateNoWindow = from.CreateNoWindow,
            RedirectStandardInput = from.RedirectStandardInput, RedirectStandardOutput = from.RedirectStandardOutput, RedirectStandardError = from.RedirectStandardError,
            StandardOutputEncoding = from.StandardOutputEncoding, StandardErrorEncoding = from.StandardErrorEncoding, StandardInputEncoding = from.StandardInputEncoding,
        };
        to.Environment.Clear();
        foreach (var (k, v) in from.Environment) to.Environment[k] = v;
        return to;
    }

    public string Wrapper
    {
        get
        {
            var file = Path.Combine(_folder, ".run-in-group.sh");
            var body = new StringBuilder("#!/bin/sh\n# Written by avamux: runs a program among the processes of the plugin ").Append(_pluginId).Append(", so it ends with them.\n");
            if (Contained)
            {
                EnsureSentinel();
                body.Append("exec systemd-run ").Append(string.Join(' ', RunArgs)).Append(" --slice=").Append(_slice).Append(".slice -- \"$@\"\n");
            }
            else body.Append("exec \"$@\"\n");
            lock (_gate)
            {
                if (!File.Exists(file) || File.ReadAllText(file) != body.ToString())
                {
                    File.WriteAllText(file, body.ToString());
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }
            return file;
        }
    }

    /// <summary>The process in the slice that ends it when avamux is gone, started with the first process.</summary>
    private void EnsureSentinel()
    {
        lock (_gate)
        {
            if (_sentinel is { HasExited: false }) return;
            // Its cgroup is <slice>/<its scope>; the slice's cgroup.kill ends everything in it, the sentinel too.
            var script = $"""
                tail --pid={_owner} -f /dev/null 2>/dev/null
                cg=/sys/fs/cgroup$(cut -d: -f3- /proc/self/cgroup)
                slice=${"{"}cg%/*{"}"}
                case "$slice" in
                  */{_slice}.slice)
                    for d in "$slice"/*/; do [ "${"{"}d%/{"}"}" = "$cg" ] || echo 1 > "$d/cgroup.kill"; done
                    systemctl --user stop --no-block {_slice}.slice ;;
                esac
                """;
            var psi = new ProcessStartInfo("systemd-run") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in RunArgs.Concat([$"--slice={_slice}.slice", $"--unit={_slice}_sentinel{Interlocked.Increment(ref _count)}", "--", "sh", "-c", script]))
                psi.ArgumentList.Add(a);
            try
            {
                _sentinel = Process.Start(psi);
                _sentinel?.StandardInput.Close();
            }
            catch (Exception ex) { Log.Warn("plugin", $"{_pluginId}: no sentinel for its processes: {ex.Message}"); }
        }
    }

    /// <summary>The slice's folder under /sys/fs/cgroup, once a process of it is there.</summary>
    private string? SliceDir()
    {
        if (_sliceDir is not null) return Directory.Exists(_sliceDir) ? _sliceDir : null;
        foreach (var p in Candidates())
        {
            try
            {
                var line = File.ReadAllLines($"/proc/{p}/cgroup").FirstOrDefault(l => l.StartsWith("0::", StringComparison.Ordinal));
                if (line is null) continue;
                var dir = Path.GetDirectoryName("/sys/fs/cgroup" + line[3..])!;
                if (!dir.EndsWith("/" + _slice + ".slice", StringComparison.Ordinal)) continue;
                _sliceDir = dir;
                return dir;
            }
            catch { /* gone */ }
        }
        return null;
    }

    private IEnumerable<int> Candidates()
    {
        lock (_gate)
        {
            var list = _started.Select(Pid).Where(x => x > 0).ToList();
            if (_sentinel is not null && Pid(_sentinel) is > 0 and var s) list.Add(s);
            return list;
        }
    }

    private static int Pid(Process p) { try { return p.HasExited ? 0 : p.Id; } catch { return 0; } }

    /// <summary>Every process id in the slice (in all its scopes), the sentinel's left out.</summary>
    private List<int> SlicePids(string dir)
    {
        var sentinel = _sentinel is not null ? Pid(_sentinel) : 0;
        var pids = new List<int>();
        try
        {
            foreach (var scope in Directory.EnumerateDirectories(dir))
            {
                if (Path.GetFileName(scope).StartsWith(_slice + "_sentinel", StringComparison.Ordinal)) continue;
                foreach (var procs in Directory.EnumerateFiles(scope, "cgroup.procs", SearchOption.AllDirectories))
                    foreach (var l in File.ReadAllLines(procs))
                        if (int.TryParse(l, out var pid) && pid != sentinel) pids.Add(pid);
            }
        }
        catch { /* the slice went away meanwhile */ }
        return pids;
    }

    public IReadOnlyList<PluginProcessInfo> List()
    {
        lock (_gate)
        {
            var pids = SliceDir() is { } dir ? SlicePids(dir) : Follow();
            return pids.Select(Read).OfType<PluginProcessInfo>().OrderBy(p => p.Started).ToList();
        }
    }

    /// <summary>Without a slice: every process under the ones started, noted (so one orphaned later is still ended).</summary>
    private List<int> Follow()
    {
        var children = new Dictionary<int, List<int>>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid) || Stat(pid) is not { } st) continue;
            if (!children.TryGetValue(st.Ppid, out var l)) children[st.Ppid] = l = [];
            l.Add(pid);
        }
        var queue = new Queue<int>(_started.Select(Pid).Where(x => x > 0));
        while (queue.Count > 0)
        {
            var pid = queue.Dequeue();
            if (Stat(pid) is { } st) _seen.TryAdd(pid, st.Start);
            if (children.TryGetValue(pid, out var kids)) foreach (var k in kids) queue.Enqueue(k);
        }
        return _seen.Where(kv => Stat(kv.Key)?.Start == kv.Value).Select(kv => kv.Key).ToList();
    }

    public void StopAll(TimeSpan? grace = null)
    {
        var wait = grace ?? TimeSpan.FromSeconds(1.5);
        List<int> pids;
        string? dir;
        lock (_gate)
        {
            dir = OperatingSystem.IsLinux() ? SliceDir() : null;
            pids = dir is not null ? SlicePids(dir) : OperatingSystem.IsLinux() ? Follow() : _started.Select(Pid).Where(x => x > 0).ToList();
        }
        if (pids.Count == 0 && dir is null) { Forget(); return; }
        foreach (var pid in pids) Kill(pid, SigTerm);
        var until = DateTime.UtcNow + wait;
        while (DateTime.UtcNow < until && (dir is not null ? SlicePids(dir).Count > 0 : pids.Any(Alive))) Thread.Sleep(50);
        lock (_gate)
        {
            if (dir is not null)
            {
                // Whatever did not end by itself, and the sentinel: everything in the slice.
                try { File.WriteAllText(Path.Combine(dir, "cgroup.kill"), "1"); }
                catch (Exception ex) { Log.Warn("plugin", $"{_pluginId}: cgroup.kill: {ex.Message}"); foreach (var pid in SlicePids(dir)) Kill(pid, SigKill); }
                // The empty slice would stay listed by systemd: taken away (not waited for).
                try { Process.Start(new ProcessStartInfo("systemctl", ["--user", "stop", "--no-block", _slice + ".slice"]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })?.Dispose(); }
                catch { /* it goes with the session */ }
            }
            else
            {
                foreach (var pid in Follow()) Kill(pid, SigKill);
                foreach (var p in _started) try { if (!p.HasExited) p.Kill(true); } catch { }
            }
        }
        Forget();
        Log.Info("plugin", $"{_pluginId}: its processes ended");
    }

    private void Forget()
    {
        lock (_gate)
        {
            foreach (var p in _started) p.Dispose();
            _started.Clear();
            _seen.Clear();
            if (_sentinel is { } s) { try { if (!s.HasExited) s.Kill(); } catch { } s.Dispose(); }
            _sentinel = null;
            _sliceDir = null;
        }
    }

    private static bool Alive(int pid) => Stat(pid) is { State: not 'Z' };

    private sealed record StatLine(char State, int Ppid, ulong Utime, ulong Stime, ulong Start);

    private static StatLine? Stat(int pid)
    {
        try
        {
            var s = File.ReadAllText($"/proc/{pid}/stat");
            var f = s[(s.LastIndexOf(')') + 2)..].Split(' ');
            return new StatLine(f[0][0], int.Parse(f[1]), ulong.Parse(f[11]), ulong.Parse(f[12]), ulong.Parse(f[19]));
        }
        catch { return null; }
    }

    private static readonly double TicksPerSecond = 100; // USER_HZ on Linux
    private static readonly Lazy<DateTime> Boot = new(() =>
    {
        try { return DateTime.Now - TimeSpan.FromSeconds(double.Parse(File.ReadAllText("/proc/uptime").Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture)); }
        catch { return DateTime.Now; }
    });

    private static PluginProcessInfo? Read(int pid)
    {
        if (Stat(pid) is not { } st || st.State == 'Z') return null;
        string name, cmd;
        long rss = 0;
        try { name = File.ReadAllText($"/proc/{pid}/comm").Trim(); } catch { return null; }
        try { cmd = Encoding.UTF8.GetString(File.ReadAllBytes($"/proc/{pid}/cmdline")).TrimEnd('\0').Replace('\0', ' '); } catch { cmd = ""; }
        try { rss = long.Parse(File.ReadAllText($"/proc/{pid}/statm").Split(' ')[1]) * Environment.SystemPageSize; } catch { }
        return new PluginProcessInfo(pid, st.Ppid, name, cmd.Length > 0 ? cmd : name, rss, (st.Utime + st.Stime) / TicksPerSecond, Boot.Value + TimeSpan.FromSeconds(st.Start / TicksPerSecond));
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SysKill(int pid, int sig);

    private static void Kill(int pid, int sig)
    {
        if (pid <= 1 || pid == Environment.ProcessId) return;
        try { SysKill(pid, sig); } catch { }
    }

    private static bool? _systemd;

    /// <summary>A systemd user manager to start scopes in (AVAMUX_NO_SYSTEMD_SCOPES=1 says there is none: tests of the fallback).</summary>
    private static bool SystemdAvailable()
    {
        if (Environment.GetEnvironmentVariable("AVAMUX_NO_SYSTEMD_SCOPES") == "1") return false;
        if (_systemd is { } known) return known;
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        var ok = OperatingSystem.IsLinux() && runtime is { Length: > 0 } && Directory.Exists(Path.Combine(runtime, "systemd"))
                 && (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Any(d => File.Exists(Path.Combine(d, "systemd-run")));
        if (ok)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo("systemctl", ["--user", "is-system-running"]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
                var state = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit(3000);
                ok = state is "running" or "degraded" or "starting";
            }
            catch { ok = false; }
        }
        _systemd = ok;
        return ok;
    }
}
