namespace Avamux.Core.Media;

/// <summary>
/// Another machine that runs media work on itself (a plugin adds one, see <see cref="MediaService.Runners"/>): what it
/// offers (each a mode on one of its models: "FLUX", "Music"), and a job run there, waiting its turn in that
/// machine's own queue. avamux only asks: the other machine decides when.
/// </summary>
public interface IRemoteMediaRunner
{
    /// <summary>Stable, lower case ("workstation").</summary>
    string Id { get; }
    /// <summary>As people call the machine ("Workstation").</summary>
    string Name { get; }
    /// <summary>What it offers now. Errors mean it is not reachable.</summary>
    Task<IReadOnlyList<RemoteMedia>> ListAsync(CancellationToken ct = default);
    /// <summary>Runs one of its offers with the request's prompt, files and settings; its files are saved in the request's folder.</summary>
    Task<MediaResult> RunAsync(RemoteMedia offer, MediaRequest request, Action<MediaProgress> progress, CancellationToken ct = default);
}

/// <param name="Id">The machine's own id for it.</param>
/// <param name="Mode">One of <see cref="MediaModes"/>.</param>
/// <param name="Ready">Whether it can run now (installed, its files there); <paramref name="Detail"/> says why not.</param>
/// <param name="Heavy">It takes the whole machine while it runs (anything else it is doing pauses).</param>
public sealed record RemoteMedia(string Id, string Name, string Mode, string Description, bool Ready, string? Detail, bool Heavy);

/// <summary>
/// Where media work runs: this machine first (the default), another machine first, or only one of them. Set for
/// avamux (<c>ai.placement</c>), and over it for a preset or a chat (the setting "placement").
/// </summary>
public static class Placement
{
    public const string LocalFirst = "local-first", RemoteFirst = "remote-first", LocalOnly = "local-only", RemoteOnly = "remote-only";
    public static readonly string[] All = [LocalFirst, RemoteFirst, LocalOnly, RemoteOnly];

    public static string Parse(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        null or "" or "auto" or "local" or LocalFirst => LocalFirst,
        RemoteFirst or "remote" => RemoteFirst,
        LocalOnly or "here" => LocalOnly,
        RemoteOnly => RemoteOnly,
        var x => throw new ArgumentException($"'{x}' is not one of {string.Join(", ", All)}."),
    };

    /// <summary>As people read it, with the other machine's name: "This PC first", "Workstation only".</summary>
    public static string Label(string placement, string remote) => placement switch
    {
        RemoteFirst => $"{remote} first", LocalOnly => "This PC only", RemoteOnly => $"{remote} only", _ => "This PC first",
    };
}
