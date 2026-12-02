using System.Globalization;
using Avamux.Core.Workloads;

namespace Avamux.Core.Media;

/// <summary>
/// One way to run a preset: "Fast", "Balanced", "High quality" (or any name a plugin gives). An option can run on
/// another workload than the preset's (a bigger quant of the model, the 14B model instead of the 5B one) and add its
/// own settings (steps, size). A preset without options runs as it is ("Default"). The options are listed lightest
/// first; "Auto" picks the last one whose memory fits now.
/// </summary>
public sealed class MediaPresetOption
{
    /// <summary>Its id: <see cref="MediaOptionLevels"/>' fast, balanced, quality, or any other.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>A workload profile's id to run on instead of the preset's; empty: the preset's.</summary>
    public string Profile { get; set; } = "";
    /// <summary>The workload when a picture is given (a first frame): an image-to-video model; empty: <see cref="Profile"/>.</summary>
    public string ImageProfile { get; set; } = "";
    /// <summary>Its settings, over the preset's (a chat's own still win).</summary>
    public Dictionary<string, string> Settings { get; set; } = [];
    /// <summary>
    /// About how much memory it needs, in GB: its weights in system RAM and on the card together. Shown in the picker
    /// (with what is free now), and what <see cref="MediaOptionLevels.Auto"/> goes by. Null: not known.
    /// </summary>
    public double? MemoryGb { get; set; }

    public MediaPresetOption Clone() => new()
    {
        Id = Id, Name = Name, Description = Description, Profile = Profile, ImageProfile = ImageProfile, Settings = new(Settings), MemoryGb = MemoryGb,
    };
}

/// <summary>The usual option ids, so presets of different plugins line up; any other id works too.</summary>
public static class MediaOptionLevels
{
    /// <summary>Not an option of its own: the best option whose memory fits now (else the lightest).</summary>
    public const string Auto = "auto";
    public const string Default = "default", Fast = "fast", Balanced = "balanced", Quality = "quality";

    public static string Label(string id) => id switch
    {
        Auto => "Auto", Default => "Default", Fast => "Fast", Balanced => "Balanced", Quality => "High quality",
        _ => id.Length > 0 ? char.ToUpperInvariant(id[0]) + id[1..] : id,
    };
}

/// <summary>What a preset resolves to for one job: the option used (null: none), and why it was chosen.</summary>
public sealed record MediaOptionChoice(MediaPreset Preset, MediaPresetOption? Option, string? Note);

/// <summary>Memory free for a job now: system RAM available, the card's free memory, and what idle media servers hold.</summary>
public sealed record MediaMemory(double RamGb, double VramGb, double ServersGb)
{
    /// <summary>What a job may count on: free RAM and card, plus what the servers it would stop hold.</summary>
    public double FreeGb => RamGb + VramGb + ServersGb;

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{FreeGb:0} GB free now ({RamGb:0} GB RAM, {VramGb:0.#} GB on the card")
        + (ServersGb >= 1 ? string.Create(CultureInfo.InvariantCulture, $", {ServersGb:0} GB in model servers it would stop)") : ")");
}

public sealed partial class MediaService
{
    /// <summary>
    /// The preset as one job runs it: the option's workload and settings applied (settings over the preset's), and a
    /// picture-to-video workload when a picture is given. <paramref name="optionId"/> empty: the preset's option with
    /// the id "default", else its first; "auto": the best that fits in memory now (<see cref="MemoryNowAsync"/>).
    /// </summary>
    public async Task<MediaOptionChoice> ResolveOptionAsync(MediaPreset preset, string? optionId, bool hasPicture = false, CancellationToken ct = default)
    {
        var auto = preset.Options.Count > 0 && (optionId ?? "").Trim().Equals(MediaOptionLevels.Auto, StringComparison.OrdinalIgnoreCase);
        return ResolveOption(preset, optionId, hasPicture, auto ? await MemoryNowAsync(ct) : null);
    }

    /// <summary><see cref="ResolveOptionAsync"/> with the memory known (for "auto"; none known: the lightest option).</summary>
    public static MediaOptionChoice ResolveOption(MediaPreset preset, string? optionId, bool hasPicture, MediaMemory? memory)
    {
        var p = preset.Clone();
        MediaPresetOption? option = null;
        string? note = null;
        if (p.Options.Count > 0)
        {
            var id = optionId?.Trim() ?? "";
            if (id.Equals(MediaOptionLevels.Auto, StringComparison.OrdinalIgnoreCase))
            {
                var fits = memory is null ? null : p.Options.LastOrDefault(o => o.MemoryGb is not { } need || need <= memory.FreeGb);
                option = fits ?? p.Options[0];
                note = fits is null
                    ? $"Auto: none fits ({memory?.ToString() ?? "memory not known"}); {option.Name} is the lightest."
                    : $"Auto: {option.Name}" + (option.MemoryGb is { } n ? string.Create(CultureInfo.InvariantCulture, $" (needs about {n:0} GB; {memory})") : "") + ".";
            }
            else
            {
                option = id.Length == 0
                    ? p.Options.FirstOrDefault(o => o.Id.Equals(MediaOptionLevels.Default, StringComparison.OrdinalIgnoreCase)) ?? p.Options[0]
                    : p.Options.FirstOrDefault(o => o.Id.Equals(id, StringComparison.OrdinalIgnoreCase) || o.Name.Equals(id, StringComparison.OrdinalIgnoreCase))
                      ?? throw new ArgumentException($"{p.Name} has no option '{id}' (it has {string.Join(", ", p.Options.Select(o => o.Id))}, and auto).");
            }
            foreach (var (k, v) in option.Settings) p.Settings[k] = v;
            if (option.Profile.Length > 0) p.Profile = option.Profile;
            if (option.ImageProfile.Length > 0) p.ImageProfile = option.ImageProfile;
        }
        // A first frame given: the image-to-video workload, when it has one.
        if (hasPicture && p.ImageProfile.Length > 0) p.Profile = p.ImageProfile;
        return new MediaOptionChoice(p, option, note);
    }

    /// <summary>The options a preset offers in the picker: its own, with Auto first when two or more say how much memory they need.</summary>
    public static IReadOnlyList<(string Id, string Name, string Tip)> OptionChoices(MediaPreset preset)
    {
        var list = new List<(string, string, string)>();
        if (preset.Options.Count == 0) return list;
        if (preset.Options.Count(o => o.MemoryGb is not null) >= 2)
            list.Add((MediaOptionLevels.Auto, "Auto", "The best of these whose memory fits when the job starts (what is free in RAM and on the card, counting idle model servers it would stop)."));
        foreach (var o in preset.Options)
            list.Add((o.Id, o.Name.Length > 0 ? o.Name : MediaOptionLevels.Label(o.Id),
                o.Description + (o.MemoryGb is { } gb ? string.Create(CultureInfo.InvariantCulture, $"\nNeeds about {gb:0} GB of RAM and card memory together.") : "")));
        return list;
    }

    /// <summary>
    /// Memory a media job can count on now: RAM the kernel says is available, the card's free memory, and what the
    /// model servers avamux started on the card hold (a job swaps those out before it starts its own).
    /// </summary>
    public async Task<MediaMemory> MemoryNowAsync(CancellationToken ct = default)
    {
        if (MemoryForTests is { } fixedMemory) return fixedMemory();
        double ram = 0, vram = 0, servers = 0;
        try
        {
            foreach (var line in File.ReadLines("/proc/meminfo"))
                if (line.StartsWith("MemAvailable:", StringComparison.Ordinal) && long.TryParse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], out var kb))
                    ram = kb / 1048576.0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try
        {
            var overview = await _app.Workloads.RecentAsync(TimeSpan.FromSeconds(5), ct);
            vram = overview.Gpu.FreeMiB / 1024.0;
            foreach (var e in overview.Items)
                if (e.Info.ByAvamux && e.Info.Kind == global::Avamux.Plugins.WorkloadKind.Server && e.Info.State is global::Avamux.Plugins.WorkloadState.Running or global::Avamux.Plugins.WorkloadState.Busy
                    && e.Info.Id.StartsWith("profile:", StringComparison.Ordinal) && _app.Workloads.Profile(e.Info.Id["profile:".Length..]) is { Group: "gpu" })
                    servers += ((e.Info.RamMiB ?? (e.Info.Pid is { } pid ? RssMiB(pid) : null) ?? 0) + (e.Info.VramMiB ?? 0)) / 1024.0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return new MediaMemory(ram, vram, servers);
    }

    /// <summary>For tests: the memory to report instead of this machine's.</summary>
    internal Func<MediaMemory>? MemoryForTests { get; set; }

    private static long? RssMiB(int pid)
    {
        try
        {
            foreach (var line in File.ReadLines($"/proc/{pid}/status"))
                if (line.StartsWith("VmRSS:", StringComparison.Ordinal) && long.TryParse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], out var kb))
                    return kb / 1024;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }
}
