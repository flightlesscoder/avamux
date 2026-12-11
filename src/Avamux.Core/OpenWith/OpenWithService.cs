using Avamux.Core.Logging;

namespace Avamux.Core.OpenWith;

/// <summary>Where avamux stands in the system's "Open with" lists, and what adding or removing it means here.</summary>
/// <param name="Supported">Whether avamux can add itself on this system.</param>
/// <param name="CanRemove">Whether this system lets avamux reliably take back what it added (macOS does not).</param>
/// <param name="Kinds">The kinds avamux added and that are still there.</param>
/// <param name="Missing">Kinds avamux added that are gone now (the entry was rewritten or the app rebuilt): adding again puts them back.</param>
/// <param name="Target">What the system's entry points at: the desktop file, or the app bundle.</param>
/// <param name="Program">The program it runs.</param>
/// <param name="About">What adding does here and whether it can be undone, in a few sentences.</param>
public sealed record OpenWithStatus(bool Supported, bool CanRemove, IReadOnlyList<string> Kinds, IReadOnlyList<string> Missing,
    string? Target, string? Program, string About);

/// <summary>What adding or removing did, and what it found and left alone (things avamux did not write).</summary>
public sealed record OpenWithResult(IReadOnlyList<string> Kinds, IReadOnlyList<string> Done, IReadOnlyList<string> Left);

/// <summary>Exactly what avamux wrote, so that removing takes back that and nothing else. Kept in &lt;data&gt;/open-with.json.</summary>
public sealed class OpenWithManifest
{
    public string Platform { get; set; } = "";
    public List<string> Kinds { get; set; } = [];
    /// <summary>Linux: the desktop file the MIME types were added to.</summary>
    public string? DesktopFile { get; set; }
    /// <summary>Linux: avamux made the desktop file itself (none was installed), so removing deletes it.</summary>
    public bool CreatedFile { get; set; }
    /// <summary>Linux: the Exec line before avamux added %F to it, and the line it wrote.</summary>
    public string? OriginalExec { get; set; }
    public string? WrittenExec { get; set; }
    /// <summary>Linux: the MIME types avamux added to the desktop file (ones already there are not avamux's).</summary>
    public List<string> MimeTypes { get; set; } = [];
    /// <summary>Linux: defaults avamux wrote into mimeapps.list (type → the app that opened it before), so adding avamux did not change them.</summary>
    public Dictionary<string, string> Pinned { get; set; } = [];
    /// <summary>Linux: there was no mimeapps.list until avamux wrote one.</summary>
    public bool CreatedMimeApps { get; set; }
    /// <summary>macOS: the app bundle whose Info.plist was changed.</summary>
    public string? Bundle { get; set; }
}

/// <summary>One system's way of listing avamux under "Open with".</summary>
public interface IOpenWithPlatform
{
    string Name { get; }
    OpenWithStatus Status(OpenWithManifest manifest);
    Task<OpenWithResult> ApplyAsync(OpenWithManifest manifest, IReadOnlyList<FileKind> kinds);
    Task<OpenWithResult> RemoveAsync(OpenWithManifest manifest);
}

/// <summary>
/// Adds avamux to (and on Linux removes it from) the system's "Open with" lists for the kinds of file chosen in
/// Settings → Open with avamux. Only what avamux itself wrote is ever taken back; see <see cref="OpenWithManifest"/>.
/// </summary>
public sealed class OpenWithService
{
    private readonly string _manifestFile;
    private readonly object _gate = new();
    public IOpenWithPlatform Platform { get; }

    public OpenWithService(AppPaths paths, IOpenWithPlatform? platform = null)
    {
        _manifestFile = paths.StateFile("open-with");
        Platform = platform ?? ForThisSystem();
    }

    public event Action? Changed;

    public static IOpenWithPlatform ForThisSystem()
    {
        var program = Environment.ProcessPath ?? "avamux";
        if (OperatingSystem.IsLinux()) return new LinuxOpenWith(LinuxOpenWith.Env.FromSystem(program));
        if (OperatingSystem.IsMacOS()) return new MacOpenWith(MacOpenWith.Env.FromSystem(program));
        return new UnsupportedOpenWith();
    }

    private OpenWithManifest Load()
    {
        lock (_gate)
        {
            var m = JsonUtil.LoadFile<OpenWithManifest>(_manifestFile);
            // A record from another system (a data folder carried over) says nothing about this one.
            return m.Platform == Platform.Name ? m : new OpenWithManifest { Platform = Platform.Name };
        }
    }

    private void Save(OpenWithManifest m)
    {
        lock (_gate)
        {
            if (m.Kinds.Count == 0 && m.MimeTypes.Count == 0 && m.Pinned.Count == 0 && !m.CreatedFile && m.WrittenExec is null && !m.CreatedMimeApps)
            {
                if (File.Exists(_manifestFile)) File.Delete(_manifestFile);
            }
            else JsonUtil.SaveFile(_manifestFile, m);
        }
    }

    public OpenWithStatus Status() => Platform.Status(Load());

    /// <summary>Makes avamux listed for exactly these kinds (by id); on a system that cannot remove, kinds added before stay.</summary>
    public async Task<OpenWithResult> ApplyAsync(IEnumerable<string> kindIds)
    {
        var kinds = kindIds.Select(id => FileKinds.Find(id) ?? throw new ArgumentException($"No kind of file '{id}'. Kinds: {string.Join(", ", FileKinds.All.Select(k => k.Id))}."))
            .Distinct().ToList();
        if (!Platform.Status(Load()).Supported) throw new InvalidOperationException(Platform.Status(Load()).About);
        var m = Load();
        var result = await Platform.ApplyAsync(m, kinds);
        m.Platform = Platform.Name;
        Save(m);
        Log.Info("open-with", $"Open with: {string.Join(", ", result.Kinds)}; {string.Join(" ", result.Done)}");
        Changed?.Invoke();
        return result;
    }

    /// <summary>Takes back everything avamux added; says what it found and left.</summary>
    public async Task<OpenWithResult> RemoveAsync()
    {
        var status = Status();
        if (!status.CanRemove) throw new InvalidOperationException(status.About);
        var m = Load();
        var result = await Platform.RemoveAsync(m);
        Save(new OpenWithManifest { Platform = Platform.Name });
        Log.Info("open-with", $"Removed from Open with; {string.Join(" ", result.Done)}");
        Changed?.Invoke();
        return result;
    }

    /// <summary>Runs a program and gives its exit code and output; null when it cannot be started (not installed).</summary>
    internal static async Task<(int Code, string Out, string Err)?> RunAsync(string file, params string[] args)
    {
        try
        {
            var r = await Shell.RunAsync(file, args, env: new Dictionary<string, string> { ["LC_ALL"] = "C" }, timeout: TimeSpan.FromSeconds(60));
            return (r.TimedOut ? -1 : r.ExitCode, r.Stdout, r.Stderr);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException) { return null; }
    }
}

/// <summary>Windows and anything else: not done yet.</summary>
public sealed class UnsupportedOpenWith : IOpenWithPlatform
{
    public string Name => OperatingSystem.IsWindows() ? "windows" : "other";
    public OpenWithStatus Status(OpenWithManifest manifest) => new(false, false, [], [], null, null,
        "avamux cannot add itself to Open with on this system yet (Linux and macOS only). `avamux open <file>` opens files the same way.");
    public Task<OpenWithResult> ApplyAsync(OpenWithManifest manifest, IReadOnlyList<FileKind> kinds) => throw new NotSupportedException(Status(manifest).About);
    public Task<OpenWithResult> RemoveAsync(OpenWithManifest manifest) => throw new NotSupportedException(Status(manifest).About);
}
