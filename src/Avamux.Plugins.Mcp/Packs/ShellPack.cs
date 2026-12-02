using System.Diagnostics;
using System.Text;
using Avamux.Plugins;
using static Avamux.Plugins.Mcp.Packs.ToolKit;

namespace Avamux.Plugins.Mcp.Packs;

/// <summary>A shell, as pi has it: bash in the chat's folder, output and errors together, the end of it kept.</summary>
internal static class ShellPack
{
    public static AiToolPack Create() => new()
    {
        Id = "shell", Name = "Shell", Category = AiToolCategories.Shell,
        Description = "Run bash commands in the chat's folder.",
        Tools = [Bash()],
    };

    private static AiTool Bash() => new()
    {
        Name = "bash",
        Description = $"Execute a bash command in the current working directory. Returns stdout and stderr. Output is truncated to last {MaxLines} lines or {MaxBytes / 1024}KB (whichever is hit first). If truncated, full output is saved to a temp file. Optionally provide a timeout in seconds.",
        Snippet = "Execute bash commands (ls, grep, find, etc.)",
        InputSchema = Schema(("command", "string", "Bash command to execute", true), ("timeout", "number", "Timeout in seconds (optional, no default timeout)", false)),
        Risk = AiToolRisk.Execute,
        Run = call => Guard(() => RunAsync(call)),
    };

    internal static async Task<AiToolResult> RunAsync(AiToolCall call)
    {
        var command = Require(call.Input, "command");
        var timeout = Int(call.Input, "timeout") is > 0 and var t ? TimeSpan.FromSeconds(t) : (TimeSpan?)null;
        var dir = Path.Combine(call.StateDirectory ?? Path.GetTempPath(), "tool-output");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"bash-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.log");

        var psi = new ProcessStartInfo("bash")
        {
            RedirectStandardOutput = true, RedirectStandardInput = true, RedirectStandardError = false, UseShellExecute = false,
            WorkingDirectory = Directory.Exists(call.WorkingDirectory) ? call.WorkingDirectory : Environment.CurrentDirectory,
        };
        // One stream, in the order things were printed: errors go where output goes.
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("exec 2>&1\n" + command);
        psi.Environment["AVAMUX_TOOL"] = "bash";
        using var p = Process.Start(psi) ?? throw new IOException("bash did not start.");
        p.StandardInput.Close();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(call.Cancel);
        if (timeout is { } limit) cts.CancelAfter(limit);
        var timedOut = false;
        await using (var output = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            var copy = p.StandardOutput.BaseStream.CopyToAsync(output, CancellationToken.None);
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                timedOut = !call.Cancel.IsCancellationRequested;
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }
            // Something it started in the background may hold the output open: stop reading after a moment.
            await Task.WhenAny(copy, Task.Delay(TimeSpan.FromSeconds(2)));
        }
        call.Cancel.ThrowIfCancellationRequested();

        string text;
        await using (var read = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            // Only the end matters: read at most the last few MB.
            if (read.Length > 4 * 1024 * 1024) read.Seek(-4 * 1024 * 1024, SeekOrigin.End);
            text = await new StreamReader(read, Encoding.UTF8).ReadToEndAsync();
        }
        var lines = SplitLines(text);
        var (kept, shown, cut) = Tail(lines);
        var total = cut ? CountLines(file) : lines.Count;
        if (!cut) File.Delete(file);
        var sb = new StringBuilder(kept.Length == 0 ? "(no output)" : kept);
        if (cut) sb.Append($"\n\n[Showing the last {shown} of {total} lines. Full output: {file}]");
        if (timedOut) return AiToolResult.Error(sb.Append($"\n\nCommand timed out after {timeout!.Value.TotalSeconds:0} seconds").ToString());
        if (p.ExitCode != 0) return AiToolResult.Error(sb.Append($"\n\nCommand exited with code {p.ExitCode}").ToString());
        return AiToolResult.Ok(sb.ToString());
    }

    private static int CountLines(string file)
    {
        var n = 0;
        foreach (var _ in File.ReadLines(file)) n++;
        return n;
    }
}
