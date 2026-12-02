using System.Globalization;

namespace Avamux.Core.SystemInfo;

/// <summary>One process as the process viewer lists it.</summary>
/// <param name="Cpu">Share of the whole machine's CPU since the previous sample, 0 to 1 (null on the first sample).</param>
/// <param name="Memory">Resident memory in bytes.</param>
public sealed record ProcessRow(int Pid, int ParentPid, string Name, string User, double? Cpu, long Memory, int Threads, char State, string CommandLine, DateTime? Started);

/// <summary>Which column the process list is sorted by.</summary>
public enum ProcessSort { Cpu, Memory, Name, Pid, User, Threads }

/// <summary>
/// Takes samples of every process: CPU share (from the CPU time used between two samples), memory, threads, owner
/// and command line. It reads nothing between samples, so it costs nothing while the viewer is not on screen.
/// On Linux it reads /proc directly; elsewhere it uses <see cref="System.Diagnostics.Process"/>.
/// </summary>
public sealed class ProcessTable
{
    private const double TicksPerSecond = 100; // USER_HZ is 100 on every Linux avamux runs on
    private static readonly long BootSeconds = ReadBootTime();

    private sealed record Known(long StartTicks, string User, string CommandLine, string Name);

    private readonly Dictionary<int, (long Ticks, long StartTicks)> _previous = [];
    private readonly Dictionary<int, Known> _known = [];
    private readonly Dictionary<int, (TimeSpan Cpu, DateTime Start)> _previousManaged = [];
    private readonly Dictionary<uint, string> _users = [];
    private DateTime _previousAt;

    /// <summary>The number of processes in the last sample.</summary>
    public int Count { get; private set; }

    public IReadOnlyList<ProcessRow> Sample()
    {
        try { return OperatingSystem.IsLinux() ? SampleProc() : SampleManaged(); }
        catch (Exception ex) { Logging.Log.Warn("system", "Could not list processes: " + ex.Message); return []; }
    }

    /// <summary>Forgets the previous sample, so the next one starts afresh (after the viewer was away for a while).</summary>
    public void Reset()
    {
        _previous.Clear();
        _previousManaged.Clear();
        _previousAt = default;
    }

    public static IEnumerable<ProcessRow> Sorted(IEnumerable<ProcessRow> rows, ProcessSort by, bool descending)
    {
        var ordered = by switch
        {
            ProcessSort.Cpu => rows.OrderBy(r => r.Cpu ?? -1).ThenBy(r => r.Memory),
            ProcessSort.Memory => rows.OrderBy(r => r.Memory).ThenBy(r => r.Cpu ?? -1),
            ProcessSort.Name => rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Pid),
            ProcessSort.User => rows.OrderBy(r => r.User, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            ProcessSort.Threads => rows.OrderBy(r => r.Threads).ThenBy(r => r.Pid),
            _ => rows.OrderBy(r => r.Pid),
        };
        return descending ? ordered.Reverse() : ordered;
    }

    /// <summary>Whether a column reads best from the biggest down (figures) or from A up (names).</summary>
    public static bool DescendingByDefault(ProcessSort by) => by is ProcessSort.Cpu or ProcessSort.Memory or ProcessSort.Threads;

    /// <summary>Rows whose name, command line, owner or process id contain <paramref name="filter"/>.</summary>
    public static IEnumerable<ProcessRow> Filter(IEnumerable<ProcessRow> rows, string? filter)
    {
        var f = filter?.Trim();
        if (string.IsNullOrEmpty(f)) return rows;
        return rows.Where(r => r.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || r.CommandLine.Contains(f, StringComparison.OrdinalIgnoreCase)
                               || r.User.Contains(f, StringComparison.OrdinalIgnoreCase) || r.Pid.ToString(CultureInfo.InvariantCulture) == f);
    }

    // ---- Linux ----

    private List<ProcessRow> SampleProc()
    {
        var now = DateTime.UtcNow;
        var seconds = _previousAt == default ? 0 : (now - _previousAt).TotalSeconds;
        var cores = Math.Max(1, Environment.ProcessorCount);
        var page = Environment.SystemPageSize;
        var rows = new List<ProcessRow>(512);
        var seen = new HashSet<int>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) continue;
            try
            {
                var stat = File.ReadAllText(Path.Combine(dir, "stat"));
                var open = stat.IndexOf('(');
                var close = stat.LastIndexOf(')');
                if (open < 0 || close < open) continue;
                var comm = stat[(open + 1)..close];
                var f = stat[(close + 2)..].Split(' ');
                // Fields after the name, counted from 0: state, ppid, … utime 11, stime 12, threads 17, start 19, rss 21.
                var state = f[0].Length > 0 ? f[0][0] : '?';
                var ppid = int.Parse(f[1], CultureInfo.InvariantCulture);
                var ticks = long.Parse(f[11], CultureInfo.InvariantCulture) + long.Parse(f[12], CultureInfo.InvariantCulture);
                var threads = int.Parse(f[17], CultureInfo.InvariantCulture);
                var start = long.Parse(f[19], CultureInfo.InvariantCulture);
                var rss = long.Parse(f[21], CultureInfo.InvariantCulture) * page;
                // Owner and command line do not change while a process lives: read them once per process.
                if (!_known.TryGetValue(pid, out var known) || known.StartTicks != start)
                    _known[pid] = known = Describe(dir, comm, start);
                double? cpu = null;
                if (seconds > 0 && _previous.TryGetValue(pid, out var before) && before.StartTicks == start)
                    cpu = Math.Clamp((ticks - before.Ticks) / TicksPerSecond / seconds / cores, 0, 1);
                else if (seconds > 0) cpu = 0; // started since the last sample: too new to have a share worth showing
                _previous[pid] = (ticks, start);
                seen.Add(pid);
                DateTime? started = BootSeconds > 0 ? DateTimeOffset.FromUnixTimeSeconds(BootSeconds).LocalDateTime.AddSeconds(start / TicksPerSecond) : null;
                rows.Add(new ProcessRow(pid, ppid, known.Name, known.User, cpu, rss, threads, state, known.CommandLine, started));
            }
            catch { /* it ended while we looked */ }
        }
        foreach (var gone in _previous.Keys.Where(k => !seen.Contains(k)).ToList()) { _previous.Remove(gone); _known.Remove(gone); }
        _previousAt = now;
        Count = rows.Count;
        return rows;
    }

    private Known Describe(string dir, string comm, long start)
    {
        var user = "";
        try
        {
            foreach (var line in File.ReadLines(Path.Combine(dir, "status")))
                if (line.StartsWith("Uid:", StringComparison.Ordinal))
                {
                    var uid = uint.Parse(line[4..].Trim().Split('\t', ' ')[0], CultureInfo.InvariantCulture);
                    user = UserName(uid);
                    break;
                }
        }
        catch { }
        var command = "";
        try { command = File.ReadAllText(Path.Combine(dir, "cmdline")).TrimEnd('\0').Replace('\0', ' '); } catch { }
        // The kernel keeps only 15 characters of the name; the program's own file name is the whole of it.
        var name = comm;
        if (comm.Length >= 15 && command.Length > 0)
        {
            var first = Path.GetFileName(command.Split(' ')[0]);
            if (first.StartsWith(comm, StringComparison.Ordinal)) name = first;
        }
        return new Known(start, user, command.Length > 0 ? command : $"[{comm}]", name);
    }

    private string UserName(uint uid)
    {
        if (_users.Count == 0)
        {
            try
            {
                foreach (var line in File.ReadLines("/etc/passwd"))
                {
                    var parts = line.Split(':');
                    if (parts.Length > 2 && uint.TryParse(parts[2], CultureInfo.InvariantCulture, out var id)) _users.TryAdd(id, parts[0]);
                }
            }
            catch { }
        }
        if (!_users.TryGetValue(uid, out var name)) _users[uid] = name = uid.ToString(CultureInfo.InvariantCulture);
        return name;
    }

    private static long ReadBootTime()
    {
        try
        {
            if (!OperatingSystem.IsLinux()) return 0;
            foreach (var line in File.ReadLines("/proc/stat"))
                if (line.StartsWith("btime ", StringComparison.Ordinal)) return long.Parse(line[6..].Trim(), CultureInfo.InvariantCulture);
        }
        catch { }
        return 0;
    }

    // ---- elsewhere ----

    private List<ProcessRow> SampleManaged()
    {
        var now = DateTime.UtcNow;
        var seconds = _previousAt == default ? 0 : (now - _previousAt).TotalSeconds;
        var cores = Math.Max(1, Environment.ProcessorCount);
        var rows = new List<ProcessRow>(512);
        var seen = new HashSet<int>();
        foreach (var p in System.Diagnostics.Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    var pid = p.Id;
                    TimeSpan cpuTime = default;
                    DateTime? start = null;
                    try { cpuTime = p.TotalProcessorTime; } catch { }
                    try { start = p.StartTime; } catch { }
                    double? cpu = null;
                    if (seconds > 0 && _previousManaged.TryGetValue(pid, out var before) && before.Start == (start ?? default))
                        cpu = Math.Clamp((cpuTime - before.Cpu).TotalSeconds / seconds / cores, 0, 1);
                    else if (seconds > 0) cpu = 0;
                    _previousManaged[pid] = (cpuTime, start ?? default);
                    seen.Add(pid);
                    int threads = 0;
                    try { threads = p.Threads.Count; } catch { }
                    long memory = 0;
                    try { memory = p.WorkingSet64; } catch { }
                    var name = p.ProcessName;
                    string command = name;
                    try { command = p.MainModule?.FileName ?? name; } catch { }
                    rows.Add(new ProcessRow(pid, 0, name, "", cpu, memory, threads, 'R', command, start));
                }
                catch { /* it ended while we looked, or is not ours to read */ }
            }
        }
        foreach (var gone in _previousManaged.Keys.Where(k => !seen.Contains(k)).ToList()) _previousManaged.Remove(gone);
        _previousAt = now;
        Count = rows.Count;
        return rows;
    }

    /// <summary>Asks a process to end (force: kills it outright). False with a reason when that was not allowed.</summary>
    public static bool End(int pid, bool force, out string? why)
    {
        why = null;
        if (OperatingSystem.IsWindows())
        {
            try { using var p = System.Diagnostics.Process.GetProcessById(pid); p.Kill(); return true; }
            catch (Exception ex) { why = ex.Message; return false; }
        }
        if (Workloads.ProcessScanner.Signal(pid, force ? Workloads.ProcessScanner.SIGKILL : Workloads.ProcessScanner.SIGTERM)) return true;
        why = System.Runtime.InteropServices.Marshal.GetLastWin32Error() == 1 ? "it belongs to another user" : "it may have ended already";
        return false;
    }
}
