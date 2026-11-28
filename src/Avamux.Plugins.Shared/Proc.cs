using System.Diagnostics;

namespace Avamux.Plugins.Shared;

/// <summary>What a program printed and how it ended.</summary>
internal sealed record ProcResult(int ExitCode, string Stdout, string Stderr, bool TimedOut)
{
    public bool Ok => ExitCode == 0 && !TimedOut;
    /// <summary>Why it failed, in a line: its error output, else its exit code.</summary>
    public string Problem => TimedOut ? "it took too long" : Stderr.Trim() is { Length: > 0 } e ? e.Split('\n')[0] : $"exit code {ExitCode}";
}

/// <summary>Runs programs for plugins (which do not have avamux's own helpers): arguments as a list, never through a shell unless asked.</summary>
internal static class Proc
{
    /// <summary>Lets tests stand in for real programs: (program, args) → result, or null to run it for real.</summary>
    public static Func<string, IReadOnlyList<string>, ProcResult?>? Fake { get; set; }

    public static async Task<ProcResult> RunAsync(string program, IEnumerable<string> args, TimeSpan? timeout = null, string? stdin = null, CancellationToken ct = default, string? cwd = null)
    {
        var list = args.ToList();
        if (Fake?.Invoke(program, list) is { } faked) return faked;
        var psi = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        if (cwd is not null) psi.WorkingDirectory = cwd;
        foreach (var a in list) psi.ArgumentList.Add(a);
        Process p;
        try { p = Process.Start(psi) ?? throw new InvalidOperationException($"{program} did not start."); }
        catch (System.ComponentModel.Win32Exception ex) { return new ProcResult(127, "", $"{program}: {ex.Message}", false); }
        using (p)
        {
            if (stdin is not null) await p.StandardInput.WriteAsync(stdin);
            p.StandardInput.Close();
            var stdout = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderr = p.StandardError.ReadToEndAsync(CancellationToken.None);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
            var timedOut = false;
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                timedOut = true;
                try { p.Kill(true); } catch { }
            }
            var o = await stdout.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(x => x.IsCompletedSuccessfully ? x.Result : "");
            var e = await stderr.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(x => x.IsCompletedSuccessfully ? x.Result : "");
            return new ProcResult(timedOut ? -1 : p.ExitCode, o, e, timedOut);
        }
    }

    /// <summary>Whether a program is on the PATH (or is a path that exists).</summary>
    public static bool Exists(string program)
    {
        if (Fake is not null) return Fake(program, ["--exists"]) is { ExitCode: 0 };
        if (program.Contains('/')) return File.Exists(program);
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(d => File.Exists(Path.Combine(d, program)));
    }

    /// <summary>Shows a file in the system's file manager, or opens a folder or address.</summary>
    public static void Open(string target)
    {
        try
        {
            var psi = OperatingSystem.IsMacOS() ? new ProcessStartInfo("open") : new ProcessStartInfo("xdg-open");
            psi.ArgumentList.Add(target);
            psi.UseShellExecute = false;
            Process.Start(psi)?.Dispose();
        }
        catch { /* nothing to open it with */ }
    }

    /// <summary>The folder holding a file, opened (selecting the file where the system can).</summary>
    public static void Reveal(string path)
    {
        if (OperatingSystem.IsMacOS())
        {
            try { Process.Start(new ProcessStartInfo("open", ["-R", path]) { UseShellExecute = false })?.Dispose(); return; } catch { }
        }
        Open(Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? path);
    }
}
