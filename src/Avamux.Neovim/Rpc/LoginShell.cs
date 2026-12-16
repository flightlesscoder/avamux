using System.Diagnostics;

namespace Avamux.Neovim.Rpc;

/// <summary>
/// The PATH the user's login shell sets up. On macOS an app started from the Dock or Finder gets only
/// /usr/bin:/bin:/usr/sbin:/sbin, without Homebrew's or anything the shell's startup files add, so nvim and what it runs
/// (git, rg, node, language servers) would not be found. Neovide asks the login shell the same way.
/// </summary>
public static class LoginShell
{
    private const string Start = "__AVIM_PATH_START__", End = "__AVIM_PATH_END__";
    private static readonly Lazy<string?> Cached = new(Ask);

    /// <summary>The login shell's PATH (asked once, on macOS only; null elsewhere or when the shell gave none in 5 s).</summary>
    public static string? Path => OperatingSystem.IsMacOS() ? Cached.Value : null;

    /// <summary>PATH with the login shell's entries first and the current ones after, without repeats.</summary>
    public static string Merge(string? login, string? current)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var parts = new List<string>();
        foreach (var p in (login ?? "").Split(System.IO.Path.PathSeparator).Concat((current ?? "").Split(System.IO.Path.PathSeparator)))
            if (p.Length > 0 && seen.Add(p)) parts.Add(p);
        return string.Join(System.IO.Path.PathSeparator, parts);
    }

    /// <summary>What lies between the markers in the shell's output (its startup files may print other things).</summary>
    public static string? Between(string output)
    {
        var a = output.IndexOf(Start, StringComparison.Ordinal);
        var b = a < 0 ? -1 : output.IndexOf(End, a + Start.Length, StringComparison.Ordinal);
        if (b < 0) return null;
        var path = output[(a + Start.Length)..b].Trim();
        return path.Length > 0 ? path : null;
    }

    private static string? Ask()
    {
        var shell = Environment.GetEnvironmentVariable("SHELL");
        if (string.IsNullOrWhiteSpace(shell) || !File.Exists(shell)) shell = "/bin/zsh";
        try
        {
            // Interactive as well as login: PATH is often set in ~/.zshrc. Its input is closed, so nothing waits on it.
            var psi = new ProcessStartInfo(shell)
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            };
            foreach (var a in new[] { "-l", "-i", "-c", $"printf '%s%s%s' '{Start}' \"$PATH\" '{End}'" }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            p.StandardInput.Close();
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(5000))
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return null;
            }
            return Between(output.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }
}
