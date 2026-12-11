using System.Globalization;
using System.Reflection;
using System.Text;

namespace Avamux.Core.Logging;

/// <summary>A crash report read back from logs/crashes, with what the dialog needs to say about it.</summary>
/// <param name="Fatal">avamux ended with it (false: an error on the UI thread it survived).</param>
/// <param name="UncleanExit">No report of its own: the run ended without closing normally (native crash, out of memory, killed).</param>
/// <param name="RanFor">How long that run had been going when it ended, when known.</param>
/// <param name="MoreUnseen">Other reports not shown yet, besides this one.</param>
public sealed record CrashReport(string Path, string Name, DateTime Time, string Source, string Summary, string Text, bool Fatal, bool UncleanExit, TimeSpan? RanFor, int MoreUnseen)
{
    /// <summary>A run that ends this soon after it starts may well end the same way when started again.</summary>
    public bool EarlyInRun => Fatal && RanFor is { } t && t < CrashReports.EarlyCrash;
}

/// <summary>
/// Notices crashes. Each run leaves a marker in the data folder (running.json) that a normal close removes; a marker
/// still there at the next start means that run ended without closing, and when it wrote no crash report of its own
/// one is written for it from what is left (the app log, a core dump). Remembers which reports were shown, so each is
/// shown once.
/// </summary>
public sealed class CrashReports(AppPaths paths)
{
    public const string Repository = "https://github.com/flightlesscoder/avamux";
    public static readonly TimeSpan EarlyCrash = TimeSpan.FromMinutes(2);
    private const string UncleanSource = "unexpected exit";
    private readonly object _gate = new();

    private string MarkerFile => paths.StateFile("running");
    private string SeenFile => paths.StateFile("crash-reports");

    private sealed class Marker
    {
        public int Pid { get; set; }
        public DateTime Started { get; set; }
        public string Version { get; set; } = "";
    }

    private sealed class SeenState
    {
        public List<string> Seen { get; set; } = [];
    }

    /// <summary>avamux's version, with the commit it was built from when the build knows it.</summary>
    public static string Version { get; } =
        typeof(CrashReports).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(CrashReports).Assembly.GetName().Version?.ToString() ?? "?";

    /// <summary>
    /// Looks at how the last run ended and leaves this run's marker. Returns the newest report not shown yet (writing
    /// one first for a run that ended without a word), or null; from then on every report there counts as shown. With <paramref name="show"/> off, every report counts
    /// as shown, so switching the dialog on later does not bring up old ones.
    /// </summary>
    public CrashReport? CheckLastRun(bool show, DateTime? thisRunStarted = null)
    {
        var started = thisRunStarted ?? System.Diagnostics.Process.GetCurrentProcess().StartTime;
        lock (_gate)
        {
            var seen = LoadSeen(out var firstTime);
            var last = JsonUtil.LoadFile<Marker>(MarkerFile);
            var quiet = new List<string>();
            if (last.Pid > 0 && last.Pid != Environment.ProcessId && !ReportsOf(last.Pid).Any())
            {
                var rebooted = BootTime() is { } boot && boot > last.Started;
                var path = WriteUncleanExit(last, started, rebooted);
                // After a restart of the computer it was most likely a power cut or a forced restart, not avamux: kept in Logs, not shown.
                if (path is not null && rebooted) quiet.Add(System.IO.Path.GetFileName(path));
            }
            WriteMarker(started);
            var reports = AllReports().ToList();
            // The first time (and with the dialog off), what is there already counts as shown.
            if (firstTime || !show) { seen.UnionWith(reports.Select(System.IO.Path.GetFileName)!); SaveSeen(seen); return null; }
            seen.UnionWith(quiet);
            var unseen = reports.Where(r => !seen.Contains(System.IO.Path.GetFileName(r))).ToList();
            // One dialog for them all: the newest is shown, the rest count as seen with it (the dialog points to
            // Logs → Crashes for them). Otherwise every start would bring up the next one, many from one bad run.
            seen.UnionWith(unseen.Select(System.IO.Path.GetFileName)!);
            SaveSeen(seen);
            if (unseen.Count == 0) return null;
            var report = Read(unseen[0], last.Pid == PidOf(unseen[0]) ? last.Started : null);
            return report is null ? null : report with { MoreUnseen = unseen.Count - 1 };
        }
    }

    /// <summary>This run is closing normally: no report is needed for it next time.</summary>
    public void MarkCleanExit()
    {
        try { File.Delete(MarkerFile); } catch { }
    }

    public void MarkSeen(string name)
    {
        lock (_gate)
        {
            var seen = LoadSeen(out _);
            if (seen.Add(name)) SaveSeen(seen);
        }
    }

    public bool WasSeen(string name) { lock (_gate) return LoadSeen(out _).Contains(name); }

    /// <summary>Reads a report from logs/crashes.</summary>
    public CrashReport? Read(string path, DateTime? runStarted = null)
    {
        string text;
        try { text = File.ReadAllText(path); } catch { return null; }
        var name = System.IO.Path.GetFileName(path);
        var source = Header(text, "Source") ?? "?";
        var time = DateTime.TryParse(text.Split('\n', 2)[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : File.GetLastWriteTime(path);
        var unclean = source == UncleanSource;
        var ranFor = Header(text, "Ran for") is { } r && TimeSpan.TryParse(r, CultureInfo.InvariantCulture, out var rf) ? rf
            : runStarted is { } s && time > s ? time - s : (TimeSpan?)null;
        return new CrashReport(path, name, time, source, Summary(text, unclean), text, Fatal: source != "UI thread", unclean, ranFor, 0);
    }

    /// <summary>Every report, newest first.</summary>
    public IEnumerable<string> AllReports() =>
        Directory.Exists(paths.CrashDir)
            ? new DirectoryInfo(paths.CrashDir).EnumerateFiles("crash-*.log").OrderByDescending(f => f.LastWriteTimeUtc).Select(f => f.FullName)
            : [];

    private IEnumerable<string> ReportsOf(int pid) => AllReports().Where(p => PidOf(p) == pid);

    private static int PidOf(string path)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(path);
        return int.TryParse(stem[(stem.LastIndexOf('-') + 1)..], out var pid) ? pid : 0;
    }

    private static string? Header(string text, string key)
    {
        foreach (var line in text.Split('\n'))
        {
            if (line.Length == 0) break;
            if (line.StartsWith(key + ": ", StringComparison.Ordinal)) return line[(key.Length + 2)..].Trim();
        }
        return null;
    }

    /// <summary>The body's first line: the exception and its message, or what became of a run that wrote nothing.</summary>
    private static string Summary(string text, bool unclean)
    {
        var body = text.Split("\n\n", 2) is [_, var rest] ? rest : text;
        var first = body.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
        if (unclean) return "avamux ended without closing normally";
        return first.Length > 200 ? first[..200] + "…" : first;
    }

    // ---- a run that ended without a report ----

    private string? WriteUncleanExit(Marker last, DateTime thisRunStarted, bool rebooted)
    {
        try
        {
            var ended = LastLogTime(last.Started, thisRunStarted) ?? last.Started;
            var ranFor = TimeSpan.FromSeconds(Math.Round(Math.Max(0, (ended - last.Started).TotalSeconds)));
            var sb = new StringBuilder();
            sb.Append(CultureInfo.InvariantCulture, $"{ended:O}\nSource: {UncleanSource}\nVersion: {(last.Version.Length > 0 ? last.Version : Version)}\n");
            sb.Append(CultureInfo.InvariantCulture, $"Ran for: {ranFor:c}\n");
            AppendEnvironment(sb);
            sb.Append(CultureInfo.InvariantCulture, $"\navamux (pid {last.Pid}, started {last.Started:yyyy-MM-dd HH:mm:ss}) did not close normally, and wrote no crash report of its own: ");
            sb.Append("something outside its own code ended it. That can be a crash in native code (WebKitGTK, the graphics driver, SkiaSharp), ");
            sb.Append("the system ending it for want of memory, or being killed.\n");
            sb.Append(CultureInfo.InvariantCulture, $"The last line it logged was at {ended:yyyy-MM-dd HH:mm:ss}.\n");
            if (rebooted) sb.Append("The computer has restarted since, so it may have been a power cut or a forced restart instead.\n");
            if (!rebooted && NativeDetails(last.Pid, last.Started) is { Length: > 0 } native) sb.Append('\n').Append(native);
            sb.Append("\n--- app log before it ended ---\n");
            sb.Append(string.Join('\n', LogBefore(last.Started, thisRunStarted, 200)));
            sb.Append('\n');
            Directory.CreateDirectory(paths.CrashDir);
            var path = System.IO.Path.Combine(paths.CrashDir, $"crash-{ended:yyyyMMdd-HHmmss}-{last.Pid}.log");
            File.WriteAllText(path, sb.ToString());
            File.SetLastWriteTime(path, ended);
            Log.Warn("app", $"The last run (pid {last.Pid}) did not close normally; wrote {path}");
            return path;
        }
        catch (Exception ex) { Log.Error("app", "Could not write a report for the last run", ex); return null; }
    }

    /// <summary>The app log lines written between two times (the last run's), oldest first.</summary>
    private IEnumerable<string> LogBefore(DateTime from, DateTime until, int max)
    {
        var lines = new List<string>();
        try
        {
            var files = new DirectoryInfo(paths.AppLogsDir).EnumerateFiles("avamux-*.log")
                .Where(f => f.LastWriteTime >= from.AddMinutes(-1)).OrderBy(f => f.LastWriteTimeUtc);
            foreach (var f in files)
            {
                using var stream = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                var keep = false;
                while (reader.ReadLine() is { } line)
                {
                    // A line without a time of its own (a stack trace's) goes with the line before it.
                    if (LineTime(line) is { } t) keep = t >= from.AddSeconds(-1) && t < until;
                    if (keep) { lines.Add(line); if (lines.Count > max * 4) lines.RemoveRange(0, lines.Count - max); }
                }
            }
        }
        catch { }
        return lines.TakeLast(max);
    }

    private DateTime? LastLogTime(DateTime from, DateTime until) =>
        LogBefore(from, until, 400).Select(LineTime).LastOrDefault(t => t is not null);

    private static DateTime? LineTime(string line) =>
        line.Length >= 23 && DateTime.TryParseExact(line[..23], "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;

    /// <summary>What the system kept about how the process ended: a core dump's signal and stack, an out-of-memory kill.</summary>
    private static string NativeDetails(int pid, DateTime started)
    {
        var sb = new StringBuilder();
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var dump = Run("coredumpctl", ["info", pid.ToString(CultureInfo.InvariantCulture), "--no-pager"]);
                if (dump.ExitCode == 0 && dump.Stdout.Trim().Length > 0)
                    sb.Append(CultureInfo.InvariantCulture, $"--- core dump (coredumpctl info {pid}) ---\n").Append(Trim(CoreDumpSummary(dump.Stdout), 150)).Append('\n');
                var since = "@" + new DateTimeOffset(started).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
                var kernel = Run("journalctl", ["-k", "--since", since, "--no-pager", "-q", "-o", "short-iso"]);
                var oom = kernel.Stdout.Split('\n').Where(l => l.Contains($"process {pid} ", StringComparison.Ordinal) || l.Contains($"pid={pid},", StringComparison.Ordinal) || l.Contains($"pid {pid} ", StringComparison.Ordinal)).Take(10).ToList();
                if (oom.Count > 0) sb.Append("--- kernel log about it ---\n").Append(string.Join('\n', oom)).Append('\n');
            }
            else if (OperatingSystem.IsMacOS())
            {
                var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", "DiagnosticReports");
                var ips = Directory.Exists(dir)
                    ? new DirectoryInfo(dir).EnumerateFiles("avamux*").Where(f => f.LastWriteTime >= started).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()
                    : null;
                if (ips is not null) sb.Append(CultureInfo.InvariantCulture, $"--- {ips.Name} ---\n").Append(Trim(File.ReadAllText(ips.FullName), 120)).Append('\n');
            }
        }
        catch { }
        return sb.ToString();
    }

    private static readonly string[] CoreDumpNoise = ["Hostname:", "Machine ID:", "Boot ID:", "UID:", "GID:", "Owner UID:", "Control Group:", "Unit:", "User Unit:", "Slice:", "Storage:", "Size on Disk:", "Module "];

    /// <summary>
    /// coredumpctl's account without what does not help (the long list of loaded modules) or should not travel (the
    /// host name, machine and boot ids): the signal, the threads and their stacks.
    /// </summary>
    internal static string CoreDumpSummary(string info) =>
        string.Join('\n', info.Split('\n').Where(l => !CoreDumpNoise.Any(n => l.TrimStart().StartsWith(n, StringComparison.Ordinal))).Select(l => l.TrimEnd()))
            .Replace("\n\n\n", "\n\n", StringComparison.Ordinal);

    /// <summary>
    /// Runs a program and waits for it. On the thread pool: this is called on the UI thread at startup, where waiting
    /// on an await that wants to come back to that thread would never end.
    /// </summary>
    private static Shell.RunResult Run(string file, string[] args) =>
        Task.Run(() => Shell.RunAsync(file, args, timeout: TimeSpan.FromSeconds(4))).GetAwaiter().GetResult();

    private static string Trim(string text, int maxLines)
    {
        var lines = text.TrimEnd().Split('\n');
        return lines.Length <= maxLines ? string.Join('\n', lines) : string.Join('\n', lines.Take(maxLines)) + $"\n… ({lines.Length - maxLines} more lines)";
    }

    /// <summary>When the computer last started, when that can be told.</summary>
    private static DateTime? BootTime()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var line = File.ReadLines("/proc/stat").FirstOrDefault(l => l.StartsWith("btime ", StringComparison.Ordinal));
                if (line is not null && long.TryParse(line[6..].Trim(), out var secs)) return DateTimeOffset.FromUnixTimeSeconds(secs).LocalDateTime;
            }
            else if (OperatingSystem.IsMacOS())
            {
                // { sec = 1764800000, usec = 0 } Thu Dec  4 …
                var r = Run("sysctl", ["-n", "kern.boottime"]);
                var m = System.Text.RegularExpressions.Regex.Match(r.Stdout, @"sec = (\d+)");
                if (m.Success) return DateTimeOffset.FromUnixTimeSeconds(long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).LocalDateTime;
            }
        }
        catch { }
        return null;
    }

    /// <summary>The lines about the machine every report carries.</summary>
    public static void AppendEnvironment(StringBuilder sb)
    {
        sb.Append(CultureInfo.InvariantCulture, $"OS: {System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})\n");
        sb.Append(CultureInfo.InvariantCulture, $"Runtime: .NET {Environment.Version}\n");
        if (OperatingSystem.IsLinux())
        {
            var desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP");
            var session = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE");
            if (!string.IsNullOrEmpty(desktop) || !string.IsNullOrEmpty(session)) sb.Append(("Desktop: " + desktop + " " + session).TrimEnd()).Append('\n');
        }
    }

    // ---- state ----

    private void WriteMarker(DateTime started)
    {
        try { JsonUtil.SaveFile(MarkerFile, new Marker { Pid = Environment.ProcessId, Started = started, Version = Version }); }
        catch (Exception ex) { Log.Warn("app", "Could not write running.json: " + ex.Message); }
    }

    private HashSet<string> LoadSeen(out bool firstTime)
    {
        firstTime = !File.Exists(SeenFile);
        return [.. JsonUtil.LoadFile<SeenState>(SeenFile).Seen];
    }

    private void SaveSeen(HashSet<string> seen)
    {
        // Only names of reports still there; the rest went with retention.
        var present = AllReports().Select(System.IO.Path.GetFileName).ToHashSet();
        try { JsonUtil.SaveFile(SeenFile, new SeenState { Seen = seen.Where(present.Contains).Order(StringComparer.Ordinal).ToList()! }); }
        catch { }
    }

    // ---- reporting it ----

    /// <summary>
    /// A new-issue page on GitHub with a template filled in from the report: the error and the top of its stack,
    /// the version and the system, with the home folder written as ~. Kept short enough for a URL; the full report is
    /// for the user to attach.
    /// </summary>
    public static string IssueUrl(CrashReport report, string homeDir)
    {
        string Private(string s) => homeDir.Length > 1 ? s.Replace(homeDir, "~", StringComparison.Ordinal) : s;
        var text = Private(report.Text);
        var header = text.Split("\n\n", 2)[0].Split('\n').Skip(1).Where(l => l.Contains(": ", StringComparison.Ordinal)).ToList();
        var body = text.Split("\n\n", 2) is [_, var rest] ? rest : "";
        // The error, and what the system kept (a core dump's stack); the app log stays in the full report.
        var sections = body.Split("\n--- ");
        var details = string.Join("\n\n--- ", sections.Where((part, i) => i == 0 || !(part.StartsWith("recent log", StringComparison.Ordinal) || part.StartsWith("app log", StringComparison.Ordinal))).Select(p => p.Trim())).Trim();
        var title = report.UncleanExit ? "Crash: avamux ended without closing normally" : "Crash: " + Private(report.Summary);
        if (title.Length > 120) title = title[..119] + "…";

        string Build(string detail) =>
            "## What happened\n<!-- What were you doing when it happened? Does it happen again? -->\n\n\n" +
            "## Steps to reproduce\n1. \n2. \n\n" +
            "## Crash report\n" + string.Join('\n', header.Select(h => "- " + h)) + "\n\n" +
            "```\n" + detail + "\n```\n\n" +
            "<!-- The full report (with the app log from before it happened) is in Logs → Crashes as " + report.Name +
            ". Attach it if you can: save it from the crash dialog, read it for anything private, and drag it here. -->\n";

        // GitHub turns away very long addresses: keep the details to what fits.
        var lines = details.Split('\n');
        var take = lines.Length;
        string Url(string b) => $"{Repository}/issues/new?title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(b)}";
        var url = Url(Build(details));
        while (url.Length > 7500 && take > 1)
        {
            take = Math.Max(1, take * 3 / 4);
            url = Url(Build(string.Join('\n', lines.Take(take)) + $"\n… ({lines.Length - take} more lines in the full report)"));
        }
        if (url.Length > 7500) url = Url(Build(lines[0][..Math.Min(lines[0].Length, 500)]));
        return url;
    }
}
