namespace Avamux.Core;

/// <summary>
/// Keeps avamux's environment right for the programs it starts. Avalonia, when it starts GTK (for a web view or a file
/// dialog), sets WAYLAND_DISPLAY in .NET's copy of the environment to a path that does not exist, so GTK keeps to X11.
/// GTK reads the process's own environment, which is left alone; .NET's copy is what programs started from avamux
/// inherit, and with it, Wayland programs among them (wl-copy, Wayland apps opened from a terminal) could not reach
/// the compositor.
/// </summary>
public static class ChildEnvironment
{
    private const string FakeWayland = "/proc/fake-display-to-prevent-wayland-initialization-by-gtk3";
    private static string? _wayland;
    private static bool _waylandKnown;

    public static bool IsFakeWayland(string? value) => value is not null && value.StartsWith("/proc/fake-display", StringComparison.Ordinal);

    /// <summary>Puts WAYLAND_DISPLAY in .NET's environment back as it was when avamux started, if GTK's start changed it.</summary>
    public static void Repair()
    {
        if (!OperatingSystem.IsLinux() || !IsFakeWayland(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))) return;
        Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", RealWaylandDisplay());
    }

    /// <summary>The same for an environment about to be given to a program (a ProcessStartInfo's, a terminal's).</summary>
    public static void Repair(IDictionary<string, string?> env)
    {
        if (!OperatingSystem.IsLinux() || !env.TryGetValue("WAYLAND_DISPLAY", out var v) || !IsFakeWayland(v)) return;
        if (RealWaylandDisplay() is { } real) env["WAYLAND_DISPLAY"] = real;
        else env.Remove("WAYLAND_DISPLAY");
    }

    /// <inheritdoc cref="Repair(IDictionary{string, string?})"/>
    public static void RepairValues(IDictionary<string, string> env)
    {
        if (!OperatingSystem.IsLinux() || !env.TryGetValue("WAYLAND_DISPLAY", out var v) || !IsFakeWayland(v)) return;
        if (RealWaylandDisplay() is { } real) env["WAYLAND_DISPLAY"] = real;
        else env.Remove("WAYLAND_DISPLAY");
    }

    /// <summary>
    /// WAYLAND_DISPLAY as avamux was given it (from /proc/self/environ, which keeps the environment the process started
    /// with), or, when that was the fake one too (avamux started from such a program), the compositor's socket in
    /// XDG_RUNTIME_DIR. Null when there is no Wayland.
    /// </summary>
    public static string? RealWaylandDisplay()
    {
        if (_waylandKnown) return _wayland;
        string? found = null;
        try
        {
            foreach (var entry in File.ReadAllText("/proc/self/environ").Split('\0'))
                if (entry.StartsWith("WAYLAND_DISPLAY=", StringComparison.Ordinal)) found = entry["WAYLAND_DISPLAY=".Length..];
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        if (IsFakeWayland(found) || string.IsNullOrEmpty(found)) found = SocketInRuntimeDir();
        _wayland = found;
        _waylandKnown = true;
        return found;
    }

    private static string? SocketInRuntimeDir()
    {
        if (Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") != "wayland") return null;
        var dir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
        try
        {
            return Directory.EnumerateFiles(dir, "wayland-*").Select(Path.GetFileName).OfType<string>()
                .Where(n => !n.EndsWith(".lock", StringComparison.Ordinal)).Order(StringComparer.Ordinal).FirstOrDefault();
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static string Fake => FakeWayland;

    /// <summary>For tests: forget what was found.</summary>
    internal static void Reset() { _wayland = null; _waylandKnown = false; }
}
