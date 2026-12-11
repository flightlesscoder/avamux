using Avamux.Core;
using Avamux.Core.Logging;

namespace Avamux.Tests;

public class CrashReportTests
{
    // A pid that is not this process's: the run before.
    private const int LastPid = 4_000_001;

    private static void LeaveMarker(AppPaths paths, DateTime started, int pid = LastPid) =>
        File.WriteAllText(paths.StateFile("running"), $$"""{ "pid": {{pid}}, "started": "{{started:O}}", "version": "0.0.1" }""");

    private static string WriteReport(AppPaths paths, DateTime at, int pid, string source = "AppDomain.UnhandledException", string error = "System.InvalidOperationException: it broke")
    {
        var path = Path.Combine(paths.CrashDir, $"crash-{at:yyyyMMdd-HHmmss}-{pid}.log");
        File.WriteAllText(path, $"{at:O}\nSource: {source}\nVersion: 0.0.1\nRan for: 00:00:30\nOS: test\n\n{error}\n   at Avamux.Views.Thing.Do() in /home/someone/avamux/Thing.cs:line 3\n\n--- recent log ---\nline\n");
        File.SetLastWriteTime(path, at);
        return path;
    }

    [Fact]
    public void The_first_start_takes_the_reports_already_there_as_shown()
    {
        using var box = new Sandbox();
        WriteReport(box.Paths, DateTime.Now.AddDays(-3), 123);
        var crashes = new CrashReports(box.Paths);
        Assert.Null(crashes.CheckLastRun(show: true));
        // And a normal close leaves nothing for the next start.
        crashes.MarkCleanExit();
        Assert.Null(new CrashReports(box.Paths).CheckLastRun(show: true));
    }

    [Fact]
    public void A_report_left_by_the_last_run_is_shown_once()
    {
        using var box = new Sandbox();
        var crashes = new CrashReports(box.Paths);
        crashes.CheckLastRun(show: true);
        crashes.MarkCleanExit();

        var started = DateTime.Now.AddMinutes(-1);
        LeaveMarker(box.Paths, started);
        WriteReport(box.Paths, started.AddSeconds(30), LastPid);
        var report = crashes.CheckLastRun(show: true);
        Assert.NotNull(report);
        Assert.True(report.Fatal);
        Assert.False(report.UncleanExit);
        Assert.Equal("System.InvalidOperationException: it broke", report.Summary);
        Assert.True(report.EarlyInRun);
        crashes.MarkSeen(report.Name);
        // Only one report for that run: no "unexpected exit" one beside it.
        Assert.Single(crashes.AllReports());

        crashes.MarkCleanExit();
        Assert.Null(crashes.CheckLastRun(show: true));
    }

    [Fact]
    public void A_run_that_ended_without_a_report_gets_one_from_its_log()
    {
        using var box = new Sandbox();
        var crashes = new CrashReports(box.Paths);
        crashes.CheckLastRun(show: true);

        var started = DateTime.Now.AddMinutes(-10);
        LeaveMarker(box.Paths, started);
        var at = started.AddMinutes(5);
        File.WriteAllText(Path.Combine(box.Paths.AppLogsDir, $"avamux-{at:yyyyMMdd}.log"),
            $"{started.AddMinutes(-30):yyyy-MM-dd HH:mm:ss.fff} [INFO ] app: an older run\n" +
            $"{started:yyyy-MM-dd HH:mm:ss.fff} [INFO ] app: avamux starting\n" +
            $"{at:yyyy-MM-dd HH:mm:ss.fff} [ERROR] web: about to go\n   at Somewhere()\n");
        var report = crashes.CheckLastRun(show: true, thisRunStarted: DateTime.Now);
        Assert.NotNull(report);
        Assert.True(report.UncleanExit);
        Assert.True(report.Fatal);
        Assert.Equal("unexpected exit", report.Source);
        Assert.Contains($"pid {LastPid}", report.Text);
        Assert.Contains("about to go", report.Text);
        Assert.Contains("   at Somewhere()", report.Text);
        Assert.DoesNotContain("an older run", report.Text);
        // It ran for the five minutes up to its last line.
        Assert.InRange(report.RanFor!.Value.TotalSeconds, 299, 301);
        Assert.False(report.EarlyInRun);
        Assert.EndsWith($"-{LastPid}.log", report.Name);
    }

    [Fact]
    public void With_the_dialog_off_reports_count_as_shown()
    {
        using var box = new Sandbox();
        var crashes = new CrashReports(box.Paths);
        crashes.CheckLastRun(show: true);
        LeaveMarker(box.Paths, DateTime.Now.AddMinutes(-1));
        WriteReport(box.Paths, DateTime.Now.AddSeconds(-20), LastPid);
        Assert.Null(crashes.CheckLastRun(show: false));
        // Switched back on, the old one does not come up.
        Assert.Null(crashes.CheckLastRun(show: true));
    }

    [Fact]
    public void The_newest_unseen_report_is_shown_with_a_count_of_the_rest()
    {
        using var box = new Sandbox();
        var crashes = new CrashReports(box.Paths);
        crashes.CheckLastRun(show: true);
        crashes.MarkCleanExit();
        WriteReport(box.Paths, DateTime.Now.AddMinutes(-5), Environment.ProcessId, source: "UI thread", error: "System.Exception: first");
        WriteReport(box.Paths, DateTime.Now.AddMinutes(-4), Environment.ProcessId, source: "UI thread", error: "System.Exception: second");
        var report = crashes.CheckLastRun(show: true);
        Assert.NotNull(report);
        Assert.Equal("System.Exception: second", report.Summary);
        Assert.False(report.Fatal);
        Assert.Equal(1, report.MoreUnseen);
        // The next start does not bring up the older one: it was counted with the one shown.
        Assert.Null(crashes.CheckLastRun(show: true));
    }

    [Fact]
    public void The_issue_link_fills_in_a_template_without_the_home_folder()
    {
        using var box = new Sandbox();
        var crashes = new CrashReports(box.Paths);
        var path = WriteReport(box.Paths, DateTime.Now, 7, error: "System.InvalidOperationException: it broke in /home/someone/notes");
        var report = crashes.Read(path)!;
        var url = CrashReports.IssueUrl(report, "/home/someone");
        Assert.StartsWith(CrashReports.Repository + "/issues/new?title=", url);
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);
        Assert.Equal("Crash: System.InvalidOperationException: it broke in ~/notes", query["title"]);
        var body = query["body"]!;
        Assert.Contains("## What happened", body);
        Assert.Contains("## Steps to reproduce", body);
        Assert.Contains("- Version: 0.0.1", body);
        Assert.Contains("~/avamux/Thing.cs", body);
        Assert.DoesNotContain("/home/someone", body);
        // The recent log stays in the full report.
        Assert.DoesNotContain("recent log", body);

        // What the system kept about a native crash goes in; the app log does not.
        var native = Path.Combine(box.Paths.CrashDir, "crash-20261201-100000-9.log");
        File.WriteAllText(native, "2026-12-01T10:00:00\nSource: unexpected exit\nVersion: 0.0.1\n\navamux did not close normally.\n\n--- core dump (coredumpctl info 9) ---\nSignal: 11 (SEGV)\n#0 webkit_thing\n\n--- app log before it ended ---\nsecret line\n");
        var nativeBody = System.Web.HttpUtility.ParseQueryString(new Uri(CrashReports.IssueUrl(crashes.Read(native)!, "/home/someone")).Query)["body"]!;
        Assert.Contains("Signal: 11 (SEGV)", nativeBody);
        Assert.DoesNotContain("secret line", nativeBody);

        // A huge stack is cut to fit an address GitHub accepts.
        var big = WriteReport(box.Paths, DateTime.Now.AddSeconds(1), 8, error: "System.Exception: deep\n" + string.Concat(Enumerable.Range(0, 3000).Select(i => $"   at Frame{i}()\n")));
        var longUrl = CrashReports.IssueUrl(crashes.Read(big)!, "/home/someone");
        Assert.True(longUrl.Length <= 7500, longUrl.Length.ToString());
        Assert.Contains("more lines in the full report", System.Web.HttpUtility.ParseQueryString(new Uri(longUrl).Query)["body"]);
    }

    [Fact]
    public void A_crash_report_says_what_the_app_was_doing()
    {
        using var box = new Sandbox();
        Log.CrashContext = () => "Page: wiki\nPlugins on: none";
        try
        {
            var path = Log.WriteCrash(box.Paths.CrashDir, "UI thread", new InvalidOperationException("boom"));
            var text = File.ReadAllText(path!);
            Assert.Contains("Source: UI thread", text);
            Assert.Contains("Ran for: ", text);
            Assert.Contains("Page: wiki", text);
            Assert.Contains("System.InvalidOperationException: boom", text);
            var report = new CrashReports(box.Paths).Read(path!)!;
            Assert.False(report.Fatal);
            Assert.Equal("System.InvalidOperationException: boom", report.Summary);
        }
        finally { Log.CrashContext = null; }
    }
}
