namespace Avamux.Core.OpenWith;

/// <summary>What a file is, for telling the user about one avamux cannot open.</summary>
/// <param name="Size">Bytes, or null for a folder or one that could not be read.</param>
/// <param name="Mime">Its MIME type, as the system sees it (null when it could not tell).</param>
/// <param name="Description">What the system calls this kind of file ("Zip archive"), or null.</param>
/// <param name="DefaultApp">The app the system opens it with, by name, or null when there is none (or it could not tell).</param>
public sealed record FileFacts(string Path, long? Size, DateTime? Modified, string? Mime, string? Description, string? DefaultApp)
{
    /// <summary>A size as people read it: 512 bytes, 14 KB, 3.2 MB.</summary>
    public static string Bytes(long n) => n switch
    {
        < 1024 => n == 1 ? "1 byte" : $"{n} bytes",
        < 1024 * 1024 => $"{n / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{n / 1048576.0:0.#} MB",
        _ => $"{n / 1073741824.0:0.##} GB",
    };

    /// <summary>
    /// Finds out what it can, each step on its own and quickly: the size and date from the file, the type from the
    /// desktop (xdg-mime, else file), what it is called (gio, else file's description; the Mac's Spotlight), and the
    /// default app (xdg-mime and the app's desktop file). Whatever cannot be found stays null.
    /// </summary>
    public static async Task<FileFacts> OfAsync(string path)
    {
        long? size = null;
        DateTime? modified = null;
        try
        {
            if (File.Exists(path)) { var info = new FileInfo(path); size = info.Length; modified = info.LastWriteTime; }
            else if (Directory.Exists(path)) modified = Directory.GetLastWriteTime(path);
        }
        catch { }
        string? mime = null, description = null, app = null;
        if (OperatingSystem.IsLinux())
        {
            mime = Line(await RunAsync("xdg-mime", "query", "filetype", path)) ?? Line(await RunAsync("file", "--brief", "--mime-type", path));
            description = GioDescription(await RunAsync("gio", "info", "-a", "standard::description", path)) ?? Line(await RunAsync("file", "--brief", path));
            if (mime is not null && Line(await RunAsync("xdg-mime", "query", "default", mime)) is { } desktop) app = DesktopName(desktop) ?? desktop.Replace(".desktop", "");
        }
        else if (OperatingSystem.IsMacOS())
        {
            mime = Line(await RunAsync("file", "--brief", "--mime-type", path));
            description = Line(await RunAsync("mdls", "-raw", "-name", "kMDItemKind", path)) is { } kind && kind != "(null)" ? kind : Line(await RunAsync("file", "--brief", path));
        }
        // libmagic's word for bytes it cannot place says nothing the type does not.
        if (description is "data" or "empty") description = null;
        return new FileFacts(path, size, modified, mime, description, app);
    }

    private static string? Line(string? output) => output?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() is { Length: > 0 } l ? l : null;

    /// <summary>gio prints "attributes:\n  standard::description: Zip archive".</summary>
    private static string? GioDescription(string? output) =>
        output?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("standard::description:", StringComparison.Ordinal)) is { } line
            ? line["standard::description:".Length..].Trim() is { Length: > 0 } d ? d : null : null;

    /// <summary>The Name= of an installed app's desktop file, looked for where the desktop looks.</summary>
    internal static string? DesktopName(string desktopFile)
    {
        var home = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } h ? h : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        var dirs = (Environment.GetEnvironmentVariable("XDG_DATA_DIRS") is { Length: > 0 } d ? d : "/usr/local/share:/usr/share").Split(':', StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in new[] { home }.Concat(dirs).Append("/var/lib/flatpak/exports/share").Append(System.IO.Path.Combine(home, "flatpak", "exports", "share")))
        {
            var file = System.IO.Path.Combine(dir, "applications", desktopFile);
            if (!File.Exists(file)) continue;
            try
            {
                var inEntry = false;
                foreach (var raw in File.ReadLines(file))
                {
                    var line = raw.Trim();
                    if (line.StartsWith('[')) { if (inEntry) break; inEntry = line == "[Desktop Entry]"; continue; }
                    if (inEntry && line.StartsWith("Name=", StringComparison.Ordinal)) return line[5..].Trim();
                }
            }
            catch { }
        }
        return null;
    }

    private static async Task<string?> RunAsync(string program, params string[] args)
    {
        try
        {
            var r = await Shell.RunAsync(program, args, env: new Dictionary<string, string> { ["LC_ALL"] = "C.UTF-8" }, timeout: TimeSpan.FromSeconds(3));
            return r.TimedOut || r.ExitCode != 0 ? null : r.Stdout;
        }
        catch { return null; }
    }
}
