using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Avamux.Neovim.Rpc;

/// <summary>An nvim program and its version.</summary>
public sealed record NvimInstall(string Path, Version Version, string VersionText);

/// <summary>
/// Finds nvim: a path given in settings, then PATH, then the usual places, since a desktop launch may not have the
/// shell's PATH. Only 0.10 and newer are used.
/// </summary>
public static partial class NvimLocator
{
    public static readonly Version Minimum = new(0, 10, 0);

    /// <summary>The places looked in after PATH.</summary>
    public static IEnumerable<string> UsualPlaces()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            yield return Path.Combine(pf, "Neovim", "bin", "nvim.exe");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Neovim", "bin", "nvim.exe");
            yield break;
        }
        yield return "/home/linuxbrew/.linuxbrew/bin/nvim";
        yield return "/opt/homebrew/bin/nvim";
        yield return "/usr/local/bin/nvim";
        yield return "/opt/local/bin/nvim"; // MacPorts
        yield return Path.Combine(home, ".local", "bin", "nvim");
        yield return Path.Combine(home, "bin", "nvim");
        yield return Path.Combine(home, ".nix-profile", "bin", "nvim");
        yield return "/run/current-system/sw/bin/nvim"; // NixOS, nix-darwin
        yield return "/nix/var/nix/profiles/default/bin/nvim";
        yield return "/usr/bin/nvim";
        yield return "/snap/bin/nvim";
        // The release archive, unpacked as its README says.
        yield return "/opt/nvim-linux-x86_64/bin/nvim";
        yield return "/opt/nvim-linux-arm64/bin/nvim";
        yield return "/opt/nvim-macos-arm64/bin/nvim";
        yield return "/opt/nvim-macos-x86_64/bin/nvim";
        yield return "/Applications/Neovim.app/Contents/MacOS/nvim";
    }

    /// <summary>Every candidate in order: the configured path (when given), PATH, then the usual places, without repeats.</summary>
    public static IEnumerable<string> Candidates(string? configured)
    {
        var seen = new HashSet<string>();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var c = ExpandHome(configured.Trim());
            if (seen.Add(c)) yield return c;
            yield break;
        }
        var exe = OperatingSystem.IsWindows() ? "nvim.exe" : "nvim";
        // On macOS, the login shell's PATH first: an app started from the Dock has almost none.
        foreach (var dir in LoginShell.Merge(LoginShell.Path, Environment.GetEnvironmentVariable("PATH")).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = Path.Combine(dir, exe);
            if (File.Exists(p) && seen.Add(p)) yield return p;
        }
        foreach (var p in UsualPlaces())
            if (File.Exists(p) && seen.Add(p)) yield return p;
    }

    /// <summary>Finds a usable nvim, or explains why there is none.</summary>
    public static (NvimInstall? Found, string? Problem) Find(string? configured)
    {
        string? problem = null;
        var any = false;
        foreach (var c in Candidates(configured))
        {
            any = true;
            var (install, why) = Probe(c);
            if (install is not null && install.Version >= Minimum) return (install, null);
            problem ??= install is not null
                ? $"{c} is Neovim {install.VersionText}; avim needs {Minimum.Major}.{Minimum.Minor} or newer."
                : $"{c}: {why}";
        }
        if (!any) problem = string.IsNullOrWhiteSpace(configured)
            ? "Neovim (nvim) was not found on PATH or in the usual places. Install it, or set its path in Settings → avim."
            : $"{configured} was not found.";
        return (null, problem);
    }

    /// <summary>Runs <c>nvim --version</c> and reads the version.</summary>
    public static (NvimInstall? Install, string? Problem) Probe(string path)
    {
        if (!File.Exists(path)) return (null, "not found");
        try
        {
            var psi = new ProcessStartInfo(path) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("--version");
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(5000)) { try { p.Kill(true); } catch { } return (null, "did not answer --version"); }
            // A wrapper script may print before nvim does: take the first line that names a version.
            var lines = output.Result.Split('\n');
            foreach (var line in lines)
                if (ParseVersion(line) is { } v) return (new NvimInstall(path, v.Version, v.Text), null);
            return (null, $"not Neovim (said '{lines.FirstOrDefault()?.Trim()}')");
        }
        catch (Exception e) { return (null, e.Message); }
    }

    /// <summary>Reads "NVIM v0.13.0-dev+12-gabc" → 0.13.0.</summary>
    public static (Version Version, string Text)? ParseVersion(string line)
    {
        var m = VersionRx().Match(line);
        if (!m.Success) return null;
        return (new Version(int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value)), m.Groups[1].Value);
    }

    [GeneratedRegex(@"NVIM\s+v?((\d+)\.(\d+)\.(\d+)\S*)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionRx();

    public static string ExpandHome(string p) =>
        p == "~" || p.StartsWith("~/") ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + p[1..] : p;
}
