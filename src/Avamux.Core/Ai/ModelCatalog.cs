using System.Globalization;
using System.Text.RegularExpressions;
using Avamux.Core.Media;
using Avamux.Core.Workloads;
using Avamux.Plugins;

namespace Avamux.Core.Ai;

/// <summary>What a tag on a model says, for its colour: running or not, what it can do, where it runs, a warning.</summary>
public static class TagKind
{
    public const string On = "on", Off = "off", Ability = "ability", Where = "where", Warn = "warn", Attribute = "attribute";
}

public sealed record ModelTag(string Text, string Kind = TagKind.Attribute, string? Tip = null);

public enum ModelRunState { None, Running, Loading, Stopped }

/// <summary>
/// One choice in the chat's model picker, described: a provider's model, or a media preset (a mode on a workload).
/// What it can do and is (tags), its context, how much of the card it takes, where it runs and whether it runs now,
/// and how to write for it.
/// </summary>
public sealed class ModelInfo
{
    /// <summary>The provider's model id, or the preset's id.</summary>
    public string Id { get; init; } = "";
    public string Name { get; set; } = "";
    /// <summary>A line under the name: the file, the workload it runs on.</summary>
    public string? Subtitle { get; set; }
    public string? Description { get; set; }
    /// <summary>The heading it is listed under ("Running", "This PC", another machine, a pi provider …).</summary>
    public string Group { get; set; } = "";
    public List<ModelTag> Tags { get; } = [];
    public long? Context { get; set; }
    /// <summary>What the model itself can take (its training), when more than it is given.</summary>
    public long? ContextMax { get; set; }
    /// <summary>How much of the card it takes, short ("21.4 GB", "≈ 19 GB"); <see cref="VramDetail"/> says how that is known.</summary>
    public string? Vram { get; set; }
    public string? VramDetail { get; set; }
    public string Where { get; set; } = "";
    public ModelRunState State { get; set; }
    public string? StateText { get; set; }
    /// <summary>The AI Workloads profile to start it with, when it is not running.</summary>
    public string? StartProfile { get; set; }
    /// <summary>The workload to stop, when it runs (its id as AI Workloads lists it).</summary>
    public string? StopWorkload { get; set; }
    /// <summary>How to write for it: tags or sentences, what to leave out, sizes (image models above all).</summary>
    public string? Hints { get; set; }
    public List<KeyValuePair<string, string>> Facts { get; } = [];

    public void Tag(string text, string kind = TagKind.Attribute, string? tip = null)
    {
        if (!Tags.Any(t => t.Text.Equals(text, StringComparison.OrdinalIgnoreCase))) Tags.Add(new ModelTag(text, kind, tip));
    }

    public void Fact(string label, string? value) { if (!string.IsNullOrWhiteSpace(value)) Facts.Add(new(label, value)); }
}

/// <summary>Describes the choices the chat's model picker shows (see <see cref="ModelInfo"/>).</summary>
public static class ModelCatalog
{
    // ---- a provider's models ----

    /// <summary>A provider's models, described (what AI Workloads knows of each is asked once for all).</summary>
    public static async Task<IReadOnlyList<ModelInfo>> ForProviderAsync(AppServices app, string providerId, CancellationToken ct = default)
    {
        var config = app.Ai.GetConfig(providerId);
        var models = await app.Ai.ModelsAsync(providerId);
        var overview = await OverviewAsync(app, ct);
        return models.Select(m => Describe(app, config, m, overview)).ToList();
    }

    private static async Task<WorkloadOverview?> OverviewAsync(AppServices app, CancellationToken ct)
    {
        try { return await app.Workloads.RecentAsync(TimeSpan.FromSeconds(10), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    public static ModelInfo Describe(AppServices app, AiProviderConfig config, AiModel m, WorkloadOverview? overview)
    {
        var info = new ModelInfo { Id = m.Id, Name = m.Name, Context = m.ContextWindow };
        if (m.Thinking) info.Tag("Thinking", TagKind.Ability, "It thinks before it answers: Effort sets how much.");
        if (m.Images) info.Tag("Vision", TagKind.Ability, "It can look at pictures you attach.");
        switch (config.Kind)
        {
            case HarnessProvider.KindId or HelpProvider.KindId: DescribeHarness(app, config, m, info, overview); break;
            case "pi":
                var slash = m.Id.IndexOf('/');
                info.Where = slash > 0 ? $"pi's provider {m.Id[..slash]}" : "pi's default";
                info.Group = slash > 0 ? m.Id[..slash] : "";
                if (slash > 0) info.Subtitle = m.Id;
                break;
            case "claude-code":
                info.Where = "Anthropic, through Claude Code";
                info.Tag("API", TagKind.Where, "Runs on Anthropic's servers: nothing on this PC's card.");
                break;
            default:
                info.Where = config.Name;
                break;
        }
        if (m.Note is { Length: > 0 } note && info.Description is null && note is not ("running" or "not running" or "API")
            && !note.StartsWith(info.Where, StringComparison.Ordinal)) info.Description = char.ToUpperInvariant(note[0]) + note[1..] + ".";
        if (m.Id.Length == 0) { info.Description ??= "The provider's own default model."; info.Group = ""; }
        info.Hints ??= ChatHints(info);
        return info;
    }

    private static void DescribeHarness(AppServices app, AiProviderConfig config, AiModel m, ModelInfo info, WorkloadOverview? overview)
    {
        if (m.Id.StartsWith("profile:", StringComparison.Ordinal) && app.Workloads.Profile(m.Id["profile:".Length..]) is { } profile)
        {
            info.Name = profile.Name;
            DescribeProfile(app, profile, info, overview, chat: true);
            info.Group = info.State == ModelRunState.Running ? "Running" : profile.Kind == WorkloadProfile.Api ? "APIs" : "This PC";
            return;
        }
        if (m.Id.StartsWith("remote:", StringComparison.Ordinal))
        {
            HarnessProvider.Target t;
            try { t = app.Ai.Harness.Resolve(config, m.Id); }
            catch (InvalidOperationException ex) { info.Tag("Not reachable", TagKind.Warn, ex.Message); return; }
            var r = t.RemoteModel;
            var machine = t.Remote!.Name;
            info.Name = r?.Name ?? info.Name;
            info.Where = machine;
            info.Group = machine;
            info.Subtitle = $"{r?.Id} on {machine}";
            info.Tag(machine, TagKind.Where, $"Runs on {machine}: each reply is a job in its queue.");
            if (r is null) return;
            info.Context ??= r.Context;
            if (r.Images) info.Tag("Vision", TagKind.Ability, "It can look at pictures you attach.");
            if (r.Heavy) info.Tag($"Takes all of {machine}", TagKind.Warn, $"Each reply takes the whole of {machine} (anything else it is doing pauses), and waits while something else runs there.");
            else info.Tag("Light", TagKind.Ability, $"Answers beside whatever else runs on {machine}.");
            if (r.Loaded is { } loaded)
            {
                info.State = loaded ? ModelRunState.Running : ModelRunState.Stopped;
                info.StateText = loaded ? $"Loaded on {machine}" : $"Not loaded: {machine} loads it for the first reply";
            }
            if (r.Bytes is > 0 and var b) { info.Vram = Gb(b); info.VramDetail = $"Its files on {machine} ({Gb(b)}), on that machine's card: none of this PC's."; }
            info.Description = r.Description;
            return;
        }
        if (m.Id.StartsWith("url:", StringComparison.Ordinal))
        {
            var t = app.Ai.Harness.Resolve(config, m.Id);
            info.Where = t.BaseUrl;
            info.Subtitle = t.BaseUrl;
            var entry = overview?.Items.FirstOrDefault(e => e.Info.Endpoint is { } ep && ep.TrimEnd('/').StartsWith(t.BaseUrl, StringComparison.OrdinalIgnoreCase));
            if (entry is not null)
            {
                info.State = ModelRunState.Running;
                info.StateText = $"Running: {entry.Info.Name}" + (entry.Info.Pid is { } pid ? $" (pid {pid})" : "");
                info.Group = "Running";
                if (entry.Info.VramMiB is > 0 and var mib) { info.Vram = Gb(mib * 1048576); info.VramDetail = "What it uses of the card now."; }
                info.Context ??= entry.Info.Context;
                if (entry.Info.Actions.Any(a => a.Id == WorkloadActions.Stop)) info.StopWorkload = entry.Id;
                info.Tag("Running", TagKind.On);
            }
            else info.Group = "Servers";
            return;
        }
        info.Where = config.Option("url", HarnessProvider.DefaultUrl);
    }

    /// <summary>
    /// A workload profile's part: whether it runs (and what to start or stop), its files and what they are, its context,
    /// and how much of the card it takes (measured when it runs or ran, else reckoned from its files and arguments).
    /// </summary>
    internal static ModelFile? DescribeProfile(AppServices app, WorkloadProfile profile, ModelInfo info, WorkloadOverview? overview, bool chat)
    {
        var entry = overview?.Items.FirstOrDefault(e => e.SourceId == WorkloadService.LocalSourceId && e.Info.ProfileId == profile.Id && e.Info.Kind != WorkloadKind.Job);
        var api = profile.Kind == WorkloadProfile.Api;
        if (api)
        {
            info.Where = profile.Url.Length > 0 ? profile.Url : "an API";
            info.Tag("API", TagKind.Where, "A hosted API: nothing on this PC's card.");
        }
        else
        {
            var running = entry?.Info.State is WorkloadState.Running or WorkloadState.Busy;
            var loading = entry?.Info.State is WorkloadState.Starting or WorkloadState.Loading;
            info.State = running ? ModelRunState.Running : loading ? ModelRunState.Loading : ModelRunState.Stopped;
            info.StateText = running ? $"Running on port {profile.Port}" + (entry!.Info.Pid is { } pid ? $" (pid {pid})" : "")
                : loading ? "Starting…" : chat ? "Not running: start it here, or from the bar above the message box once it is the chat's" : "Not running: started when a job needs it";
            info.Tag(running ? "Running" : loading ? "Starting" : "Not running", running || loading ? TagKind.On : TagKind.Off);
            if (!running && !loading) info.StartProfile = profile.Id;
            if (running && entry!.Info.Actions.Any(a => a.Id == WorkloadActions.Stop)) info.StopWorkload = entry.Id;
        }

        var args = ServerArgs.Of(profile);
        var main = (profile.Model.Length > 0 ? profile.Model : args.Model) is { Length: > 0 } path ? app.Workloads.Models.Info(path) : null;
        var extras = args.Files.Where(f => main is null || !SamePath(f, main.Path)).Select(f => app.Workloads.Models.Info(f)).OfType<ModelFile>()
            .GroupBy(f => f.Path).Select(g => g.First()).ToList();
        if (!api) info.Where = args.Rpc ? "This PC, with another machine's card over RPC" : "This PC";
        if (args.Rpc || profile.NeedsRpc.Count > 0) info.Tag("RPC", TagKind.Where, "Part of it runs on another machine's card, over llama.cpp's RPC.");
        if (profile.ImportedFrom is { } from) info.Tag("from " + from, TagKind.Attribute, $"A profile {from} keeps.");
        if (!api && args.GpuLayers == 0) info.Tag("CPU", TagKind.Attribute, "It keeps off the card (no layers on it).");

        if (main is not null)
        {
            info.Subtitle = Path.GetFileName(main.Path) + (main.Shards > 1 ? $" (+{main.Shards - 1} more parts)" : "");
            if (main.Size is { Length: > 0 } size) info.Tag(size);
            if (main.Quant is { Length: > 0 } quant) info.Tag(quant, TagKind.Attribute, "How the weights are packed: fewer bits are smaller and a little worse.");
            if (main.Experts is > 1 and var experts) info.Tag("MoE", TagKind.Attribute, $"A mixture of experts ({experts} of them): only a few work on each token, so it runs faster than its size.");
            if (args.ExpertsOnCpu && main.Experts is > 1) info.Tag("Experts in RAM", TagKind.Attribute, "Its experts stay in RAM (--cpu-moe / -ot exps=CPU): the card holds the rest.");
            if (chat && main.Thinking) info.Tag("Thinking", TagKind.Ability, "Its chat template thinks before answering: Effort sets how much (off skips it).");
            if (chat && main.Tools) info.Tag("Tools", TagKind.Ability, "Its chat template takes tools: it can use the ones the Tools button allows.");
            if (main.Family is { Length: > 0 } family && !chat && main.Kind is not (ModelKinds.Chat or null)) info.Tag(FamilyLabel(family), TagKind.Attribute, "The model family, from the file itself.");
            info.Fact("File", main.Path);
            info.Fact("Size on disk", Gb(main.Bytes));
            info.Fact("Format", main.Format + (main.Architecture is { } arch ? $" ({arch})" : ""));
            if (main.Layers is > 0) info.Fact("Layers", main.Layers.Value.ToString(CultureInfo.InvariantCulture));
            if (main.Experts is > 1) info.Fact("Experts", main.Experts.Value.ToString(CultureInfo.InvariantCulture));
            if (main.Title is { Length: > 0 } title && !title.Equals(profile.Name, StringComparison.OrdinalIgnoreCase)) info.Fact("Model", title);
        }
        foreach (var x in extras)
        {
            if (x.Projector) info.Tag(x.Projects == "audio" ? "Audio" : "Vision", TagKind.Ability, x.Projects == "audio" ? "It can listen to recordings you attach (its projector)." : "It can look at pictures you attach (its projector).");
            info.Fact(Role(x, args), Path.GetFileName(x.Path) + $" ({Gb(x.Bytes)})");
        }
        if (args.DraftModel) info.Tag("Draft model", TagKind.Attribute, "A small model guesses ahead and the big one checks: faster replies, the same text.");

        if (chat && !api)
        {
            info.Context ??= profile.Context > 0 ? profile.Context : args.Context ?? entry?.Info.Context;
            if (main?.ContextLength is > 0 and var max && (info.Context is null || max > info.Context)) info.ContextMax = max;
        }

        // How much of the card: what it uses now, else last time, else reckoned.
        var estimate = api ? null : Footprint(main, extras, args, chat ? info.Context : null);
        if (entry?.Info.VramMiB is > 0 and var now)
        {
            info.Vram = Gb(now * 1048576L);
            info.VramDetail = "What it uses of the card now." + (estimate is { } e1 ? " " + e1.Detail : "");
        }
        else if (app.Workloads.LastVramMiB(profile.Id) is { } last)
        {
            info.Vram = Gb(last * 1048576L);
            info.VramDetail = "What it used of the card the last time it ran." + (estimate is { } e2 ? " " + e2.Detail : "");
        }
        else if (estimate is { } e)
        {
            info.Vram = e.Short;
            info.VramDetail = e.Detail;
        }
        var card = overview?.Gpu.Gpus.Count > 0 ? overview.Gpu.Gpus.Max(g => g.TotalMiB) * 1048576L : 0;
        if (card > 0 && estimate?.Bytes is { } need && need > card && entry is null)
            info.Tag("Bigger than the card", TagKind.Warn, $"About {Gb(need)} against the card's {Gb(card)}: it may not start, or spill into RAM and run slowly.");
        if (profile.Notes.Length > 0) info.Description = profile.Notes;
        return main;
    }

    private static bool SamePath(string a, string b)
    {
        try { return Path.GetFullPath(AiService.ExpandHome(a)) == Path.GetFullPath(b) || WorkloadService.RealPath(AiService.ExpandHome(a)) == WorkloadService.RealPath(b); }
        catch { return false; }
    }

    private static string Role(ModelFile f, ServerArgs args) =>
        args.Roles.TryGetValue(f.Path, out var role) ? role
        : f.Kind switch
        {
            ModelKinds.Projector => "Projector", ModelKinds.Vae => "VAE", ModelKinds.TextEncoder => "Text encoder", ModelKinds.Lora => "LoRA", _ => "Also loads",
        };

    // ---- how much of the card ----

    /// <summary>
    /// Reckons what a server takes of the card from its files and arguments: the weights it puts there, its
    /// projector and the other files it loads, and the context's KV cache. Null when nothing is known.
    /// </summary>
    internal static (string Short, string Detail, long? Bytes)? Footprint(ModelFile? main, IReadOnlyList<ModelFile> extras, ServerArgs args, long? context)
    {
        if (main is null && extras.Count == 0) return null;
        var parts = new List<string>();
        long total = 0;
        var known = true;
        if (main is not null)
        {
            if (args.ExpertsOnCpu && main.Experts is > 1)
            {
                if (main.ExpertShare is { } share && main.Layers is > 0 and var all)
                {
                    // --n-cpu-moe N keeps the experts of the first N layers in RAM; the others go on the card.
                    var inRam = args.CpuMoeLayers is { } n ? Math.Min(1.0, (double)n / all) : 1.0;
                    var ram = (long)(main.Bytes * share * inRam);
                    total += main.Bytes - ram;
                    parts.Add($"the model {Gb(main.Bytes - ram)} of its {Gb(main.Bytes)} (the experts{(args.CpuMoeLayers is { } k && k < all ? $" of {k} of its {all} layers" : "")}, {Gb(ram)}, stay in RAM)");
                }
                else
                {
                    parts.Add($"the model's {Gb(main.Bytes)} file, but its experts (most of it) stay in RAM, so the card holds much less");
                    known = false;
                }
            }
            else if (args.GpuLayers == 0)
                return ("none", $"It keeps off the card: the model ({Gb(main.Bytes)}) and its context stay in RAM.", 0);
            else if (args.GpuLayers is { } ngl && main.Layers is > 0 and var layers && ngl < layers)
            {
                var part = main.Bytes * ngl / (layers + 1);
                total += part;
                parts.Add($"{ngl} of its {layers} layers on the card (about {Gb(part)} of the {Gb(main.Bytes)} model)");
            }
            else
            {
                total += main.Bytes;
                parts.Add($"the model {Gb(main.Bytes)}");
            }
        }
        foreach (var x in extras)
        {
            total += x.Bytes;
            parts.Add($"{Role(x, args).ToLowerInvariant()} {Gb(x.Bytes)}");
        }
        if (main is { KvHeads: > 0, KeyLength: > 0, Layers: > 0 } && context is > 0 && args.GpuLayers != 0)
        {
            // The context of the layers on the card is kept there; that of the others in RAM.
            var onCard = args.GpuLayers is { } g && g < main.Layers ? (double)g / main.Layers.Value : 1.0;
            var kv = (long)(onCard * (main.AttentionLayers ?? main.Layers.Value) * context.Value * main.KvHeads.Value
                * (main.KeyLength.Value * CacheBytes(args.CacheK) + (main.ValueLength ?? main.KeyLength).Value * CacheBytes(args.CacheV)));
            total += kv;
            var cache = args.CacheK is { } k ? $", cache {k}{(args.CacheV is { } v && v != k ? "/" + v : "")}" : "";
            parts.Add($"the context ({Tokens(context.Value)} tokens{cache}) {(main.SlidingWindow is > 0 ? "up to " : "")}{Gb(kv)}");
        }
        else if (main is { Kind: ModelKinds.Chat or null, Format: "gguf" } && context is > 0 && args.GpuLayers != 0) parts.Add("and the context (how much it takes per token is not known)");
        if (args.MaxVramGb is { } cap)
            return ($"at most {cap.ToString("0.#", CultureInfo.InvariantCulture)} GB", $"Its server keeps to {cap.ToString("0.#", CultureInfo.InvariantCulture)} GB of the card (--max-vram), moving parts in and out: {string.Join(", ", parts)}.", (long)(cap * 1e9));
        var detail = "Reckoned from its files: " + string.Join(", ", parts) + (known ? ", and some working room." : ".");
        if (!known) return ("less than " + Gb(Math.Max(total, main?.Bytes ?? 0) + (main?.Bytes ?? 0) / 4), detail, null);
        if (main is { Format: "gguf", Kind: ModelKinds.Chat or null }) total += 400L * 1048576; // llama.cpp's compute buffers
        return ("≈ " + Gb(total), detail, total);
    }

    private static double CacheBytes(string? type) => type?.ToLowerInvariant() switch
    {
        "f32" => 4, "q8_0" => 34.0 / 32, "q5_1" => 24.0 / 32, "q5_0" => 22.0 / 32, "q4_1" => 20.0 / 32, "q4_0" => 18.0 / 32, "iq4_nl" => 18.0 / 32, _ => 2,
    };

    public static string Gb(long bytes) => bytes >= 1e9 ? (bytes / 1e9).ToString(bytes >= 1e10 ? "0" : "0.#", CultureInfo.InvariantCulture) + " GB"
        : (bytes / 1e6).ToString("0", CultureInfo.InvariantCulture) + " MB";

    public static string Tokens(long n) => n >= 1_000_000 ? (n / 1_048_576.0).ToString("0.#", CultureInfo.InvariantCulture) + "M"
        : n >= 1000 ? (n % 1024 == 0 ? (n / 1024).ToString(CultureInfo.InvariantCulture) : (n / 1000.0).ToString("0.#", CultureInfo.InvariantCulture)) + "k" : n.ToString(CultureInfo.InvariantCulture);

    // ---- media presets ----

    /// <summary>A mode's presets (the plain mode first), described.</summary>
    public static async Task<IReadOnlyList<ModelInfo>> ForMediaModeAsync(AppServices app, string mode, CancellationToken ct = default)
    {
        var overview = await OverviewAsync(app, ct);
        List<(IRemoteMediaRunner Runner, RemoteMedia Offer)> offers = [];
        try { offers = await app.Media.OffersAsync(false, ct); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        return app.Media.Presets.Where(p => p.Mode == mode).Select(p => DescribePreset(app, p, overview, offers)).ToList();
    }

    public static ModelInfo DescribePreset(AppServices app, MediaPreset preset, WorkloadOverview? overview, IReadOnlyList<(IRemoteMediaRunner Runner, RemoteMedia Offer)> offers)
    {
        var mode = MediaModes.Get(preset.Mode);
        var info = new ModelInfo
        {
            Id = preset.Id, Name = preset.Name, Description = preset.Description.Length > 0 ? preset.Description : mode.Description,
            Group = preset.Group ?? preset.From switch { "avamux" => "The mode", null => "Yours", var f => f },
        };
        string? family = null;
        if (preset.Profile.StartsWith(MediaService.RemotePrefix, StringComparison.Ordinal))
        {
            var key = preset.Profile[MediaService.RemotePrefix.Length..];
            var (runner, offer) = offers.FirstOrDefault(o => $"{o.Runner.Id}:{o.Offer.Id}" == key);
            var machine = runner?.Name ?? key.Split(':')[0];
            info.Where = machine;
            info.Tag(machine, TagKind.Where, $"Runs on {machine}, as a job in its queue.");
            info.Subtitle = $"{offer?.Name ?? key} on {machine}";
            if (offer is not null)
            {
                info.State = offer.Ready ? ModelRunState.None : ModelRunState.Stopped;
                if (!offer.Ready) info.Tag("Not ready", TagKind.Warn, offer.Detail ?? $"{machine} cannot run it now.");
                if (offer.Heavy) info.Tag($"Takes all of {machine}", TagKind.Warn, $"It takes the whole of {machine} while it runs (anything else it is doing pauses), and waits while something else runs there.");
                else info.Tag("Light", TagKind.Ability, $"Runs beside whatever else runs on {machine}.");
                info.StateText = offer.Ready ? $"Ready on {machine}" : offer.Detail;
            }
            family = FamilyOf(offer?.Name ?? preset.Name);
        }
        else if (preset.Profile == MediaService.Kokoro || preset.Mode == MediaModes.Speech && preset.Profile.Length == 0 && !app.Workloads.ProfilesFor(mode.Capability).Any())
        {
            info.Where = "This PC";
            info.Subtitle = "Kokoro, avamux's own voice";
            info.Tag("Kokoro", TagKind.Attribute, "avamux's own voice: small, on this PC.");
            if (app.Speech.ProblemsOf(SpeechEngine.KokoroId).Count > 0) info.Tag("Not set up", TagKind.Warn, "Kokoro is not set up: Settings → Speech.");
            family = "kokoro";
        }
        else
        {
            var profile = preset.Profile.Length > 0 ? app.Workloads.Profile(preset.Profile)
                : preset.Mode == MediaModes.Edit ? EditModels.Order(app.Workloads.ProfilesFor(mode.Capability), EditOperations.Instruct).FirstOrDefault()
                : app.Workloads.ProfilesFor(mode.Capability).FirstOrDefault();
            if (profile is null)
            {
                info.Tag(preset.Profile.Length > 0 ? "Its workload is gone" : "Nothing serves it", TagKind.Warn,
                    preset.Profile.Length > 0 ? $"The profile '{preset.Profile}' is not in AI Workloads any more." : $"No AI Workloads profile here serves {mode.Name.ToLowerInvariant()}: add one (AI Workloads → Profiles).");
                info.Where = "Nowhere yet";
            }
            else
            {
                var main = DescribeProfile(app, profile, info, overview, chat: false);
                info.Subtitle = (preset.Profile.Length > 0 ? "Runs on " : "Runs on the best for the mode: ") + profile.Name;
                family = (main is { Kind: not (ModelKinds.Chat or null) } ? main.Family : null) ?? FamilyOf(profile.Name);
                if (preset.Mode == MediaModes.Edit)
                {
                    var style = EditModels.StyleOf(profile);
                    info.Tag(EditModels.Label(style), TagKind.Ability, EditModels.Tip(style));
                }
                if (profile.Notes.Length > 0 && preset.Description.Length > 0) info.Description = preset.Description;
            }
        }
        if (family is { Length: > 0 } && !info.Tags.Any(t => t.Text == FamilyLabel(family))) info.Tag(FamilyLabel(family), TagKind.Attribute, "The model family.");
        if (preset.Private) info.Tag("Private", TagKind.Attribute, "Its chats are private: not titled from what is in them, left out of `avamux ai chat`, pictures hidden until shown; a prompt helper only on your own machines.");
        info.Tag(preset.From switch { "avamux" => "avamux", null => "Yours", var f => f }, TagKind.Attribute, preset.From is null ? "A preset of yours." : $"Comes with {preset.From}.");
        foreach (var s in mode.Settings)
            if (preset.Settings.GetValueOrDefault(s.Key) is { Length: > 0 } v) info.Fact(s.Name, v);
        if (preset.PromptHelper is { Length: > 0 } helper) info.Fact("Prompt helper", app.Ai.Config(helper)?.Name ?? helper);
        if (preset.SystemPrompt is { Length: > 0 } system) info.Fact(preset.Mode is MediaModes.Image or MediaModes.Video ? "Helper's instruction" : "Instruction", system);
        info.Hints = PromptHints.For(preset.Mode, family, preset);
        return info;
    }

    /// <summary>The family a name says ("WAI Illustrious", "Chroma Fine", "SD 1.5"), for names that are not files.</summary>
    internal static string? FamilyOf(string name)
    {
        var n = name.ToLowerInvariant();
        if (ModelKinds.FromName(n).Family is { } f) return f;
        if (n.Contains("sd 1.5") || n.Contains("sd1.5") || n.Contains("stable diffusion 1")) return "sd1";
        if (n.Contains("wai")) return "sdxl (illustrious)";
        if (n.Contains("xl")) return "sdxl";
        return null;
    }

    public static string FamilyLabel(string family) => family switch
    {
        "sdxl (illustrious)" => "SDXL · Illustrious", "sdxl (pony)" => "SDXL · Pony", "sdxl (noobai)" => "SDXL · NoobAI", "sdxl" => "SDXL",
        "sd1" => "SD 1.5", "sd3" => "SD 3", "flux" => "FLUX", "chroma" => "Chroma", "wan" => "Wan", "ltx" => "LTX", "pixart" => "PixArt",
        "auraflow" => "AuraFlow", "auraflow (pony v7)" => "Pony V7", "kokoro" => "Kokoro", "chatterbox" => "Chatterbox", "xtts" => "XTTS",
        "whisper" => "Whisper", "piper" => "Piper", "flux (kontext)" => "FLUX · Kontext", "flux (fill)" => "FLUX · Fill", "flux2" => "FLUX.2",
        "qwen-image" => "Qwen-Image", "qwen-image (edit)" => "Qwen-Image-Edit", "qwen-image (2.1)" => "Qwen-Image 2.1", "flux3" => "FLUX.3",
        _ => family.Length > 0 ? char.ToUpperInvariant(family[0]) + family[1..] : family,
    };

    // ---- hints ----

    private static string? ChatHints(ModelInfo info)
    {
        var lines = new List<string>();
        if (info.Tags.Any(t => t.Text == "Thinking")) lines.Add("It thinks before it answers. Effort sets how much; off answers straight away (quicker, less careful).");
        if (info.Tags.Any(t => t.Text == "Vision")) lines.Add("Attach or paste pictures and ask about them: describe, read the text, compare.");
        if (info.Tags.Any(t => t.Text == "Audio")) lines.Add("Attach a recording and ask about it, or ask for a transcript.");
        if (info.Tags.FirstOrDefault(t => t.Text.StartsWith("Takes all of ", StringComparison.Ordinal)) is { } heavy) lines.Add(heavy.Tip!);
        if (info.Context is > 0 and < 16384) lines.Add($"Its context is small ({Tokens(info.Context.Value)} tokens): long chats get compacted early, and big files may not fit.");
        return lines.Count > 0 ? string.Join("\n\n", lines) : null;
    }
}

/// <summary>Writing for a media model: what its family reads best, its sizes, and what a preset adds to every prompt.</summary>
public static class PromptHints
{
    public static string? For(string mode, string? family, MediaPreset? preset = null)
    {
        var parts = new List<string>();
        if (mode == MediaModes.Edit)
        {
            parts.Add(EditFamily(family) ?? Mode(mode)!);
            // A model that paints from a description reads it as it always does.
            if (EditFamily(family) is null && Family(MediaModes.Image, family) is { } style) parts.Add("Describing what goes there:\n" + style);
        }
        else if (Family(mode, family) is { } f) parts.Add(f);
        else if (Mode(mode) is { } m) parts.Add(m);
        if (preset?.Settings.GetValueOrDefault("prefix") is { Length: > 0 } prefix)
            parts.Add($"Every prompt starts with “{prefix}” (the preset's): write only the rest.");
        if (preset?.Settings.GetValueOrDefault("negative") is { Length: > 0 } negative)
            parts.Add($"It already leaves out “{negative}”.");
        if (preset?.PromptHelper is { Length: > 0 } && mode is MediaModes.Image or MediaModes.Video)
            parts.Add("A prompt helper rewrites what you write first, so plain sentences are fine here.");
        return parts.Count > 0 ? string.Join("\n\n", parts) : null;
    }

    private static string? Family(string mode, string? family) => family switch
    {
        "sdxl (illustrious)" or "sdxl (noobai)" =>
            "Trained on Danbooru tags: write comma-separated tags, not sentences.\n" +
            "• Start with quality tags: masterpiece, best quality, amazing quality\n" +
            "• Then who and how many: 1girl, solo / 2boys\n" +
            "• How they look: long hair, blue eyes, school uniform, smile\n" +
            "• What they do and where: sitting, reading, classroom, window, sunlight\n" +
            "• The framing: upper body, from side, close-up\n" +
            "An artist's or a character's name as a tag sets the style or the character.\n" +
            "Leave out: lowres, worst quality, bad anatomy, bad hands, jpeg artifacts, watermark.\n" +
            "About 1024×1024 is native (832×1216 portrait, 1216×832 landscape).",
        "sdxl (pony)" =>
            "Pony wants its score tags first: score_9, score_8_up, score_7_up\n" +
            "• Then a source: source_anime, source_cartoon, source_furry, source_pony\n" +
            "• And a rating: rating_safe, rating_questionable, rating_explicit\n" +
            "• Then Danbooru-style tags: 1girl, solo, long hair, smile, outdoors\n" +
            "Leave out: score_4, score_5, score_6, lowres, bad anatomy.\n" +
            "About 1024×1024 is native.",
        "sdxl" =>
            "SDXL reads short phrases and keywords: the subject, the setting, the light, then the style and medium (photo, oil painting, 3d render, anime).\n" +
            "Leave out: blurry, lowres, deformed, watermark.\n" +
            "About 1024×1024 is native (832×1216, 1216×832); smaller pictures come out worse.",
        "sd1" =>
            "SD 1.5 works best with comma-separated keywords and a good negative prompt.\n" +
            "• Subject first, then details, setting, light, style: a red fox, snow, forest, golden hour, detailed, photo\n" +
            "Leave out: lowres, blurry, bad anatomy, extra fingers, watermark, text.\n" +
            "512×512 is native (512×768 portrait); bigger sizes repeat the subject.",
        "flux" =>
            "FLUX reads whole sentences: describe the picture as you would to a painter — the subject and what it does, where, the light, the camera or the style.\n" +
            "It can write short text in the picture: put the words in quotes.\n" +
            "It needs no negative prompt and little guidance.",
        "chroma" =>
            "Chroma (built on FLUX) reads plain sentences best: the subject, the setting, the light and the style, as you would describe a photo or a painting.\n" +
            "Unlike FLUX it follows a negative prompt and real guidance (about 4), and wants more steps (26 or so).\n" +
            "Tags work too, but sentences give better pictures.",
        "sd3" => "SD 3 reads natural sentences, and can write text in the picture (put the words in quotes).",
        "pixart" or "auraflow" or "auraflow (pony v7)" => "It reads natural sentences: describe the picture in plain words, subject first.",
        "wan" =>
            "Wan reads a paragraph: who or what, the action and how it moves, the setting, then the camera (slow pan left, close-up, tracking shot) and the style.\n" +
            "Keep to one shot, and describe motion rather than a list of things. With a first frame attached, say what happens next.",
        "ltx" =>
            "LTX-Video likes long, detailed prompts in plain sentences: start with the main action, then movements and gestures, how the people and things look, the background, the camera angle and movement, the light and colours.\n" +
            "LTX-2 makes the sound too: say what is heard (what someone says, in quotes; the sounds; the music), and it is made with the picture.\n" +
            "Frames are a multiple of 8 plus 1 (17, 33, 49 … 121 is 5 s at 24 a second); sizes a multiple of 32.",
        "kokoro" =>
            "It speaks the text as written; punctuation sets the pauses.\n" +
            "Voices are named by language and voice: af_heart, af_bella, af_nova, am_adam, am_michael (American), bf_emma, bm_george (British) … — the first letter is the language, the second f or m.",
        "chatterbox" => "It copies a voice from a clip you attach: 5–15 seconds of one person speaking clearly. Without one it uses its own voice.",
        "xtts" => "It copies a voice from a reference clip (6 seconds or more, clean), and speaks many languages: set Language.",
        "piper" => "A small, quick voice; it speaks the text as written.",
        "whisper" => Mode(MediaModes.Transcription),
        _ => null,
    };

    private static string? EditFamily(string? family) => family switch
    {
        "flux (kontext)" =>
            "Kontext follows instructions about the picture: say what to change, and what to keep (“make the car red, keep everything else the same”).\n" +
            "• Name things by how they look (“the woman in the blue coat”), not “her”.\n" +
            "• Text in the picture: replace 'OPEN' with 'CLOSED' (the words in quotes).\n" +
            "• Styles: “turn it into a watercolour, keep the composition”.\n" +
            "One change a message works best: the next message edits the result. Guidance about 1 (2.5 for a stronger change).",
        "qwen-image (edit)" =>
            "Qwen-Image-Edit follows plain instructions (“give him a red jacket”, “remove the horse”, “make it night”), and is very good with text in pictures and with keeping people's faces.\n" +
            "• 2509 and 2511 take several pictures: attach more and name them (“put the jacket from picture 2 on the man in picture 1”).\n" +
            "• Say what to keep when it matters (“keep her pose and the background”).\n" +
            "Guidance about 2.5. It is a big model: slow on a 12 GB card.",
        "flux2" =>
            "FLUX.2 edits by instruction and takes several reference pictures: say what to change (“make it winter”), or how to combine them (“the person from picture 1 in the room from picture 2”).\n" +
            "Write plain sentences; klein is quick (4 steps) and dev is finer. Guidance about 1.",
        "flux3" =>
            "FLUX.3 Klein edits by instruction and takes up to 10 reference pictures: say what to change and what to keep (“make it night, keep the people”), or how to combine them (“the cat from picture 2 on the sofa in picture 1”).\n" +
            "Write full sentences describing the result; text to put in the picture goes in quotes. 16 steps at guidance 1.",
        "qwen-image (2.1)" =>
            "Qwen-Image 2.1 edits by instruction (“make the jacket red”, “remove the car”) and takes up to 10 reference pictures (“the lamp from picture 2 on the desk in picture 1”); very good with text in pictures.\n" +
            "Turbo is 8 steps at guidance 1.",
        "flux (fill)" =>
            "FLUX Fill paints the marked area from a description, not an instruction: mark the area, then describe what should be there (“a red leather jacket”, or the whole scene).\n" +
            "It is the best at making a picture larger: describe the whole scene as it should look.",
        _ => null,
    };

    private static string? Mode(string mode) => mode switch
    {
        MediaModes.Edit =>
            "Say what to change in the chat's last picture (or attach one).\n" +
            "• With an edit model (Kontext, Qwen-Image-Edit, Qwen-Image 2.1, FLUX.2, FLUX.3), write an instruction: “give him a red jacket”, “remove the horse”, “make it night”.\n" +
            "• With other models, mark the area (in the editor: Edit… on a picture, or Find), then describe what goes there; Remove fills it with what is around it.\n" +
            "• Make larger (expand) adds room around the picture: 16:9, 1.5x, or pixels; describe the whole scene.\n" +
            "Each message edits the result of the last, so go one change at a time.",
        MediaModes.Image => "Describe the picture: the subject, the setting, the light and the style. Attach a picture to change it instead (Change sets how much).",
        MediaModes.Video => "Describe one shot: what moves and how, the setting, and the camera. Attach a first frame to start from it.",
        MediaModes.Speech => "Write what to say; punctuation sets the pauses. Attach a clip to copy a voice, where the engine can.",
        MediaModes.Transcription => "Attach audio or video (any format: avamux converts it). Set Language when you know it; Times writes when each part was said.",
        MediaModes.Vision => "Attach one or more pictures and ask: describe it, read the text in it, compare them. Detail sets how thorough the answer is.",
        MediaModes.Receipts => "Attach a photo or scan of one receipt, flat and readable. The reply has the shop, the date, each item and its price, the total, and the same as JSON.",
        MediaModes.Music =>
            "Describe the music as tags: genre, mood, instruments, tempo and voice (synthwave, dreamy, analog synths, 100 bpm, female vocals).\n" +
            "Put words under Lyrics, with sections marked [verse], [chorus], [bridge]; leave Lyrics empty for an instrumental.",
        _ => null,
    };
}

/// <summary>
/// What a model server's arguments say (its own, its command line, its start script): the files it loads and what for,
/// how much goes on the card, the context, the cache's type.
/// </summary>
internal sealed partial class ServerArgs
{
    public string? Model { get; private set; }
    public List<string> Files { get; } = [];
    public Dictionary<string, string> Roles { get; } = [];
    public long? Context { get; private set; }
    public int? GpuLayers { get; private set; }
    public bool ExpertsOnCpu { get; private set; }
    /// <summary>--n-cpu-moe N: the experts of the first N layers stay in RAM (null: all of them, or none).</summary>
    public int? CpuMoeLayers { get; private set; }
    public string? CacheK { get; private set; }
    public string? CacheV { get; private set; }
    public double? MaxVramGb { get; private set; }
    public bool Rpc { get; private set; }
    public bool DraftModel { get; private set; }

    [GeneratedRegex("\"([^\"]*)\"|'([^']*)'|(\\S+)")]
    private static partial Regex Token();

    private static readonly string[] ModelExtensions = [".gguf", ".safetensors", ".ckpt", ".bin", ".onnx", ".pth"];

    public static ServerArgs Of(WorkloadProfile p)
    {
        var tokens = new List<string>(p.Args);
        tokens.AddRange(p.StartArgs);
        tokens.AddRange(Split(p.Command));
        if (p.StartScript.Length > 0)
            try
            {
                var file = new FileInfo(AiService.ExpandHome(p.StartScript));
                if (file.Exists && file.Length < 128 * 1024)
                    tokens.AddRange(File.ReadAllLines(file.FullName).Where(l => !l.TrimStart().StartsWith('#')).SelectMany(Split));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return Parse(tokens);
    }

    private static IEnumerable<string> Split(string line) =>
        Token().Matches(line).Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value);

    internal static ServerArgs Parse(IReadOnlyList<string> raw)
    {
        var a = new ServerArgs();
        var tokens = raw.SelectMany(t => t.StartsWith("--", StringComparison.Ordinal) && t.Contains('=') ? t.Split('=', 2) : [t]).Select(t => t.Trim().TrimEnd(';', '\\')).ToList();
        string? Next(int i) => i + 1 < tokens.Count ? tokens[i + 1] : null;
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            var v = Next(i);
            switch (t)
            {
                case "-m" or "--model" or "--diffusion-model": if (v is not null && a.AddFile(v, null)) a.Model ??= v; break;
                case "--mmproj": if (v is not null) a.AddFile(v, "Projector"); break;
                case "-md" or "--model-draft": if (v is not null) { a.AddFile(v, "Draft model"); a.DraftModel = true; } break;
                case "--vae": if (v is not null) a.AddFile(v, "VAE"); break;
                case "--clip_l" or "--clip_g" or "--t5xxl" or "--llm" or "--clip_vision" or "--qwen2vl": if (v is not null) a.AddFile(v, "Text encoder"); break;
                case "-c" or "--ctx-size": if (long.TryParse(v, out var c) && c > 0) a.Context = c; break;
                case "-ngl" or "--n-gpu-layers" or "--gpu-layers": if (int.TryParse(v, out var n)) a.GpuLayers = n; else if (v is "all" or "auto") a.GpuLayers = null; break;
                case "--cpu-moe" or "-cmoe": a.ExpertsOnCpu = true; break;
                case "--n-cpu-moe" or "-ncmoe": if (int.TryParse(v, out var k) && k > 0) { a.ExpertsOnCpu = true; a.CpuMoeLayers = k; } break;
                case "--device" or "-dev": if (v is "none") a.GpuLayers = 0; break;
                case "-ot" or "--override-tensor": if (v is not null && v.Contains("exps", StringComparison.OrdinalIgnoreCase) && v.Contains("CPU", StringComparison.OrdinalIgnoreCase)) a.ExpertsOnCpu = true; break;
                case "-ctk" or "--cache-type-k": a.CacheK = v; break;
                case "-ctv" or "--cache-type-v": a.CacheV = v; break;
                case "--max-vram": if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var g) && g > 0) a.MaxVramGb = g; break;
                case "--rpc": a.Rpc = true; break;
                default:
                    if (ModelExtensions.Contains(Path.GetExtension(t).ToLowerInvariant()) && !t.Contains('$') && (t.StartsWith('/') || t.StartsWith('~')))
                        a.AddFile(t, null);
                    break;
            }
        }
        if (a.GpuLayers is >= 999) a.GpuLayers = null; // all of them
        return a;
    }

    private bool AddFile(string path, string? role)
    {
        if (path.Contains('$')) return false;
        var full = AiService.ExpandHome(path);
        if (!Path.IsPathRooted(full) || !File.Exists(full)) return false;
        string real;
        try { real = WorkloadService.RealPath(full); } catch { real = full; }
        if (!Files.Contains(full)) Files.Add(full);
        if (role is not null) { Roles[real] = role; Roles[full] = role; }
        return true;
    }
}
