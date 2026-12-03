using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avamux.Core.Logging;
using Avamux.Core.Workloads;
using Avamux.Plugins;

namespace Avamux.Core.Media;

/// <param name="Settings">The preset's settings with the chat's (or the caller's) on top.</param>
/// <param name="OutDir">Where the files it makes go.</param>
public sealed record MediaRequest(MediaPreset Preset, string Prompt, IReadOnlyList<AiAttachment> Files, IReadOnlyDictionary<string, string> Settings, string OutDir);

/// <param name="Text">How it is going ("Loading Chroma…", "Generating, 14 s").</param>
/// <param name="TextDelta">Text of the answer as it streams (vision, transcription).</param>
public sealed record MediaProgress(string Text, double? Fraction = null, string? TextDelta = null);

public sealed class MediaResult
{
    public string Text { get; set; } = "";
    public List<AiAttachment> Files { get; } = [];
    /// <summary>What it ran on (a profile's name, Kokoro …).</summary>
    public string? RanOn { get; set; }
}

/// <summary>
/// Media work: making pictures, videos and speech, transcribing audio, reading pictures and receipts. A job gets the
/// workload it needs running (swapping, as AI Workloads does), calls its API, reports how it is going, and saves what
/// it makes as files. Nothing runs until a job asks for it.
/// </summary>
public sealed partial class MediaService
{
    private readonly AppServices _app;
    private readonly string _file;
    private readonly object _gate = new();
    private Dictionary<string, MediaPreset> _own;
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Presets plugins add (the user's own cast, say). The user can change them; what they change is kept as their own.</summary>
    public HookList<Func<IReadOnlyList<MediaPreset>>> PresetSources { get; } = new();

    public event Action? Changed;

    /// <summary>Other machines that run media work (a plugin adds one): their offers are presets too, and placement decides.</summary>
    public HookList<IRemoteMediaRunner> Runners { get; } = new();

    private readonly Dictionary<string, (DateTime At, IReadOnlyList<RemoteMedia> List, string? Error)> _offers = [];
    private int _refreshing;
    private readonly SemaphoreSlim _card = new(1, 1);

    /// <summary>What the other machines offer, as last asked (asked again after a minute; a machine that does not answer offers nothing).</summary>
    public async Task<List<(IRemoteMediaRunner Runner, RemoteMedia Offer)>> OffersAsync(bool fresh = false, CancellationToken ct = default)
    {
        var all = new List<(IRemoteMediaRunner, RemoteMedia)>();
        foreach (var runner in Runners.Items)
        {
            (DateTime At, IReadOnlyList<RemoteMedia> List, string? Error) known;
            lock (_offers) _offers.TryGetValue(runner.Id, out known);
            if (fresh || known.List is null || DateTime.UtcNow - known.At > TimeSpan.FromMinutes(1))
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(8));
                try { known = (DateTime.UtcNow, await runner.ListAsync(cts.Token), null); }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { known = (DateTime.UtcNow, [], ex.Message); }
                lock (_offers) _offers[runner.Id] = known;
                Changed?.Invoke();
            }
            all.AddRange(known.List.Select(o => (runner, o)));
        }
        return all;
    }

    /// <summary>Why a machine offers nothing now (it did not answer), by its name; empty when all answered.</summary>
    public IReadOnlyDictionary<string, string> RunnerProblems
    {
        get { lock (_offers) return Runners.Items.Where(r => _offers.TryGetValue(r.Id, out var o) && o.Error is not null).ToDictionary(r => r.Name, r => _offers[r.Id].Error!); }
    }

    private IEnumerable<(IRemoteMediaRunner Runner, RemoteMedia Offer)> KnownOffers()
    {
        var stale = false;
        var list = new List<(IRemoteMediaRunner, RemoteMedia)>();
        foreach (var runner in Runners.Items)
            lock (_offers)
            {
                if (_offers.TryGetValue(runner.Id, out var o)) { list.AddRange(o.List.Select(x => (runner, x))); stale |= DateTime.UtcNow - o.At > TimeSpan.FromMinutes(1); }
                else stale = true;
            }
        if (stale && Interlocked.Exchange(ref _refreshing, 1) == 0)
            _ = Task.Run(async () => { try { await OffersAsync(); } finally { Volatile.Write(ref _refreshing, 0); } });
        return list;
    }

    public const string RemotePrefix = "remote:";

    public MediaService(AppServices app)
    {
        _app = app;
        _file = Path.Combine(app.Paths.DataDir, "ai", "media-presets.json");
        _own = File.Exists(_file) ? JsonUtil.LoadFile<Dictionary<string, MediaPreset>>(_file) ?? [] : [];
    }

    // ---- presets ----

    /// <summary>The plain modes, then what plugins add, then the user's own; a user's preset of the same id wins.</summary>
    public IReadOnlyList<MediaPreset> Presets
    {
        get
        {
            var all = new Dictionary<string, MediaPreset>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in MediaModes.All.Where(m => m.Plain)) all[m.Id] = new MediaPreset { Id = m.Id, Name = m.Name, Mode = m.Id, Description = m.Description, From = m.From ?? "avamux" };
            foreach (var source in PresetSources.Items)
            {
                IReadOnlyList<MediaPreset> list;
                try { list = source(); } catch (Exception ex) { Log.Warn("media", "A plugin's presets failed: " + ex.Message); continue; }
                foreach (var p in list)
                {
                    // The plain modes stay what they are: a plugin's preset of the same id would hide one.
                    if (MediaModes.All.Any(m => m.Id.Equals(p.Id, StringComparison.OrdinalIgnoreCase))) { Log.Warn("media", $"A plugin's preset '{p.Id}' has a mode's id; it is left out."); continue; }
                    var c = p.Clone(); c.From ??= "a plugin"; all[p.Id] = c;
                }
            }
            // What other machines offer, each as a preset of its own ("FLUX (Workstation)").
            foreach (var (runner, offer) in KnownOffers())
                all[$"{runner.Id}-{offer.Id}"] = new MediaPreset
                {
                    Id = $"{runner.Id}-{offer.Id}", Name = $"{offer.Name} ({runner.Name})", Mode = offer.Mode, Description = offer.Description,
                    Profile = $"{RemotePrefix}{runner.Id}:{offer.Id}", From = runner.Name,
                };
            lock (_gate) foreach (var (id, p) in _own) { var c = p.Clone(); c.Id = id; c.From = null; all[id] = c; }
            return [.. all.Values];
        }
    }

    public MediaPreset? Preset(string idOrName) =>
        Presets.FirstOrDefault(p => p.Id.Equals(idOrName, StringComparison.OrdinalIgnoreCase)) ?? Presets.FirstOrDefault(p => p.Name.Equals(idOrName, StringComparison.OrdinalIgnoreCase));

    public MediaPreset GetPreset(string idOrName) => Preset(idOrName) ?? throw new KeyNotFoundException($"There is no media preset '{idOrName}' (see `avamux media presets`).");

    /// <summary>A preset's settings with a chat's own on top (and "private" = "yes" for a private chat).</summary>
    public Dictionary<string, string> SettingsFor(MediaPreset preset, string? chatId)
    {
        var settings = new Dictionary<string, string>(preset.Settings);
        if (chatId is { } id && _app.Ai.Chats.Find(id) is { } chat)
        {
            lock (chat) foreach (var (k, v) in chat.MediaSettings) settings[k] = v;
            if (chat.Private) settings["private"] = "yes";
        }
        return settings;
    }

    public MediaPreset SavePreset(MediaPreset preset)
    {
        if (string.IsNullOrWhiteSpace(preset.Name)) throw new ArgumentException("A preset needs a name.");
        MediaModes.Get(preset.Mode);
        var p = preset.Clone();
        if (p.Id.Length == 0) p.Id = string.Concat(p.Name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-')).Trim('-');
        if (p.Profile.Length > 0 && p.Profile != Kokoro && !p.Profile.StartsWith(RemotePrefix, StringComparison.Ordinal)) p.Profile = _app.Workloads.GetProfile(p.Profile).Id;
        lock (_gate) { _own[p.Id] = p; Save(); }
        Changed?.Invoke();
        return GetPreset(p.Id);
    }

    /// <summary>Removes the user's own preset (one a plugin adds comes back as the plugin has it).</summary>
    public void RemovePreset(string idOrName)
    {
        var p = GetPreset(idOrName);
        lock (_gate) { if (!_own.Remove(p.Id)) throw new ArgumentException($"{p.Name} is not one of yours: it comes from {p.From}."); Save(); }
        Changed?.Invoke();
    }

    private void Save()
    {
        try { JsonUtil.SaveFile(_file, _own); }
        catch (Exception ex) { Log.Warn("media", "Could not save the media presets: " + ex.Message); }
    }

    // ---- which workload ----

    /// <summary>Kokoro, avamux's own voice, as a "profile" for speech.</summary>
    public const string Kokoro = "kokoro";

    /// <summary>
    /// The workloads a preset can run on, best first: the one it names; else those that serve its mode, the ones
    /// answering now first, then (for transcription) whisper before audio chat models, since whisper keeps off the card.
    /// </summary>
    public async Task<List<WorkloadProfile>> CandidatesAsync(MediaPreset preset, CancellationToken ct = default)
    {
        if (preset.Profile.StartsWith(RemotePrefix, StringComparison.Ordinal)) return [];
        if (preset.Profile is { Length: > 0 } named && named != Kokoro) return [_app.Workloads.GetProfile(named)];
        var mode = MediaModes.Get(preset.Mode);
        var list = _app.Workloads.ProfilesFor(mode.Capability).Where(p => p.BaseUrl is not null).ToList();
        if (preset.Mode == MediaModes.Transcription)
            list = [.. list.OrderBy(p => WorkloadCapabilities.ApiOf(p) == WorkloadCapabilities.Whisper ? 0 : 1)];
        var answering = new List<WorkloadProfile>();
        foreach (var p in list)
            if (await AnswersAsync(p.BaseUrl!, ct)) answering.Add(p);
        return [.. answering, .. list.Except(answering)];
    }

    private async Task<bool> AnswersAsync(string baseUrl, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(600));
        foreach (var path in new[] { "/health", "/v1/models" })
            try
            {
                using var r = await _http.GetAsync(baseUrl.TrimEnd('/') + path, cts.Token);
                // A web page is something else on the port (a web app that answers every path with its index.html), not a model server.
                if (r.IsSuccessStatusCode && !IsWebPage(r)) return true;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { if (cts.IsCancellationRequested) return false; }
        return false;
    }

    private static bool IsWebPage(HttpResponseMessage r) => r.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml";

    private bool UsesKokoro(MediaPreset preset, IReadOnlyList<WorkloadProfile> candidates) =>
        preset.Mode == MediaModes.Speech && (preset.Profile == Kokoro || preset.Profile.Length == 0 && candidates.Count == 0);

    // ---- a job ----

    public async Task<MediaResult> RunAsync(MediaRequest request, Action<MediaProgress> progress, CancellationToken ct = default)
    {
        Directory.CreateDirectory(request.OutDir);
        var preset = request.Preset;
        var mode = MediaModes.Get(preset.Mode);
        var placement = Placement.Parse(S(request.Settings, "placement") ?? _app.Config.Settings.Ai.Placement);

        // A preset of another machine's runs there (unless this machine only is wanted).
        if (preset.Profile.StartsWith(RemotePrefix, StringComparison.Ordinal))
        {
            if (placement == Placement.LocalOnly) throw new InvalidOperationException($"{preset.Name} runs on another machine, and this chat runs on this PC only.");
            var key = preset.Profile[RemotePrefix.Length..].Split(':', 2);
            var offer = (await OffersAsync(ct: ct)).FirstOrDefault(o => o.Runner.Id == key[0] && o.Offer.Id == key[^1]);
            if (offer.Runner is null) throw new InvalidOperationException($"{preset.Name} is not offered now: {RunnerProblems.Values.FirstOrDefault() ?? "the machine does not list it"}.");
            return await RemoteAsync(offer.Runner, offer.Offer, request, progress, ct);
        }

        var candidates = await CandidatesAsync(preset, ct);
        // An edit goes to the model best at it: an instruction model for an instruction, an inpainting one for a marked area.
        if (preset.Mode == MediaModes.Edit && preset.Profile.Length == 0)
            candidates = EditModels.Order(candidates, EditOperations.Intent(request.Settings, request.Prompt, false));
        // What to change, found by words first (the vision model may need the card before the picture model does).
        Mask? found = null;
        if (preset.Mode == MediaModes.Edit && S(request.Settings, "find") is { } words && request.Files.FirstOrDefault(f => f.IsImage) is { } picture)
            found = (await FindAsync(picture.Path, words, request.Settings, progress, ct)).Mask;
        var kokoro = UsesKokoro(preset, candidates);
        var remote = placement == Placement.LocalOnly ? [] : (await OffersAsync(ct: ct)).Where(o => o.Offer.Mode == preset.Mode && o.Offer.Ready).ToList();
        var local = kokoro || candidates.Count > 0;
        if (placement == Placement.RemoteOnly || placement == Placement.RemoteFirst && remote.Count > 0 || !local && remote.Count > 0)
        {
            if (remote.Count == 0) throw new InvalidOperationException($"No other machine offers {mode.Name.ToLowerInvariant()} now" + (RunnerProblems.Count > 0 ? $" ({string.Join("; ", RunnerProblems.Select(p => $"{p.Key}: {p.Value}"))})." : "."));
            return await RemoteAsync(remote[0].Runner, remote[0].Offer, request, progress, ct);
        }
        if (kokoro) return await SpeakKokoroAsync(request, progress, ct);
        var profile = candidates.FirstOrDefault()
            ?? throw new InvalidOperationException($"Nothing here serves {mode.Name.ToLowerInvariant()}: no AI Workloads profile does ({mode.Capability}). Add one, or let a plugin import some from another program.");

        // This PC's card: one job at a time, while a game is not on it. On the CPU, nothing waits.
        IAsyncDisposable? card = null;
        if (profile.Group.Length > 0)
        {
            if (await _app.Workloads.GameOnCardAsync(ct: ct) is { } game)
            {
                if (placement == Placement.LocalFirst && remote.Count > 0)
                {
                    progress(new MediaProgress($"{game} is using this PC's card: running on {remote[0].Runner.Name}"));
                    return await RemoteAsync(remote[0].Runner, remote[0].Offer, request, progress, ct);
                }
                while (await _app.Workloads.GameOnCardAsync(ct: ct) is { } still)
                {
                    progress(new MediaProgress($"Waiting: {still} is using the card"));
                    await Task.Delay(TimeSpan.FromSeconds(15), ct);
                }
            }
            card = await TakeCardAsync($"avamux: {preset.Name}", progress, ct);
        }
        try
        {
            try { await EnsureRunningAsync(profile, progress, ct); }
            catch (InvalidOperationException ex) when (placement == Placement.LocalFirst && remote.Count > 0)
            {
                // Busy here (someone is answered, something is in the way): the other machine instead.
                progress(new MediaProgress($"Not here ({ex.Message.Split('.')[0]}): running on {remote[0].Runner.Name}"));
                if (card is not null) { await card.DisposeAsync(); card = null; }
                return await RemoteAsync(remote[0].Runner, remote[0].Offer, request, progress, ct);
            }
            var result = WorkloadCapabilities.ApiOf(profile) switch
            {
                WorkloadCapabilities.SdServer => preset.Mode == MediaModes.Edit ? await EditAsync(profile, request, found, progress, ct) : await DiffuseAsync(profile, request, progress, ct),
                WorkloadCapabilities.Whisper => await WhisperAsync(profile, request, progress, ct),
                WorkloadCapabilities.OpenAiSpeech => await SpeakOpenAiAsync(profile, request, progress, ct),
                _ => preset.Mode switch
                {
                    MediaModes.Transcription => await TranscribeChatAsync(profile, request, progress, ct),
                    MediaModes.Vision or MediaModes.Receipts => await LookAsync(profile, request, progress, ct),
                    _ => throw new InvalidOperationException($"{profile.Name} speaks {WorkloadCapabilities.ApiOf(profile)}, which cannot do {mode.Name.ToLowerInvariant()}."),
                },
            };
            result.RanOn ??= profile.Name;
            return result;
        }
        finally { if (card is not null) await card.DisposeAsync(); }
    }

    private async Task<MediaResult> RemoteAsync(IRemoteMediaRunner runner, RemoteMedia offer, MediaRequest request, Action<MediaProgress> progress, CancellationToken ct)
    {
        progress(new MediaProgress($"Sending it to {runner.Name}…"));
        var result = await runner.RunAsync(offer, request, progress, ct);
        result.RanOn ??= $"{offer.Name} on {runner.Name}";
        return result;
    }

    /// <summary>The card, for one media job at a time; others that use it (another queue's worker) hold off meanwhile.</summary>
    private async Task<IAsyncDisposable> TakeCardAsync(string label, Action<MediaProgress> progress, CancellationToken ct)
    {
        if (!await _card.WaitAsync(0, ct))
        {
            progress(new MediaProgress("Waiting for the card: another media job is using it"));
            await _card.WaitAsync(ct);
        }
        try
        {
            var holds = await _app.Workloads.HoldCardAsync(label, d => progress(new MediaProgress(d)), ct);
            return new Card(this, holds);
        }
        catch { _card.Release(); throw; }
    }

    private sealed class Card(MediaService owner, IAsyncDisposable holds) : IAsyncDisposable
    {
        private int _done;
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            try { await holds.DisposeAsync(); } finally { owner._card.Release(); }
        }
    }

    private async Task EnsureRunningAsync(WorkloadProfile profile, Action<MediaProgress> progress, CancellationToken ct)
    {
        if (profile.Kind == WorkloadProfile.Api || await AnswersAsync(profile.BaseUrl!, ct)) return;
        progress(new MediaProgress($"Starting {profile.Name}…"));
        // Loading a big model takes minutes: say what the start is doing (its log's last line while it loads) as it goes.
        var start = _app.Workloads.StartAsync(profile.Id, new StartOptions(), ct);
        var watch = Stopwatch.StartNew();
        while (!start.IsCompleted)
        {
            await Task.WhenAny(start, Task.Delay(1000, ct));
            if (start.IsCompleted) break;
            var detail = _app.Workloads.OperationOf(profile.Id) is { Finished: null } op && op.Detail.Length > 0 && op.Detail != "Starting" ? op.Detail : null;
            progress(new MediaProgress($"Starting {profile.Name}{(detail is null ? "" : ": " + detail)}, {Elapsed(watch.Elapsed)}"));
        }
        await start;
    }

    private static string? S(IReadOnlyDictionary<string, string> settings, string key) => settings.TryGetValue(key, out var v) && v.Trim().Length > 0 ? v.Trim() : null;
    private static int? I(IReadOnlyDictionary<string, string> settings, string key) => S(settings, key) is { } v && int.TryParse(v, out var i) ? i : null;
    private static double? D(IReadOnlyDictionary<string, string> settings, string key) =>
        S(settings, key) is { } v && double.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;

    private static string NewFile(string dir, string stem, string ext) => Path.Combine(dir, $"{stem}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}.{ext}");

    private static string Mime(string ext) => ext.ToLowerInvariant() switch
    {
        "png" => "image/png", "jpg" or "jpeg" => "image/jpeg", "webp" => "image/webp", "webm" => "video/webm", "avi" => "video/x-msvideo", "mp4" => "video/mp4",
        "wav" => "audio/wav", "flac" => "audio/flac", "mp3" => "audio/mpeg", "ogg" => "audio/ogg", "txt" => "text/plain", "srt" => "application/x-subrip",
        "md" => "text/markdown", "json" => "application/json", _ => "application/octet-stream",
    };

    private static AiAttachment Saved(string path) => new(path, Mime(Path.GetExtension(path).TrimStart('.')), Path.GetFileName(path));

    // ---- pictures and video: sd-server ----

    private async Task<MediaResult> DiffuseAsync(WorkloadProfile profile, MediaRequest r, Action<MediaProgress> progress, CancellationToken ct)
    {
        var video = r.Preset.Mode == MediaModes.Video;
        var kind = video ? "vid_gen" : "img_gen";
        var url = profile.BaseUrl!.TrimEnd('/');
        var prompt = await HelpAsync(r, progress, ct);
        if (await SdCapabilitiesAsync(url, ct) is not { } caps) return await Txt2ImgAsync(url, prompt, r, progress, ct);
        if (video) return await VideoAsync(profile, url, caps, r, prompt, progress, ct);
        var body = SdBody(caps, kind, r.Settings, prompt, S(r.Settings, "negative"));
        if (r.Files.FirstOrDefault(f => f.IsImage) is { } picture)
        {
            body["init_image"] = Convert.ToBase64String(await File.ReadAllBytesAsync(picture.Path, ct));
            if (D(r.Settings, "strength") is { } strength) body["strength"] = strength;
        }
        var started = Stopwatch.StartNew();
        var res = await SdJobAsync(profile, url, kind, body, "Making the picture", progress, ct);
        var result = new MediaResult();
        foreach (var image in SdImages(res))
        {
            var file = NewFile(r.OutDir, "image", res["output_format"]?.ToString() ?? "png");
            await File.WriteAllBytesAsync(file, image, ct);
            result.Files.Add(Saved(file));
        }
        result.Text = $"In {started.Elapsed.TotalSeconds:0} s.";
        if (prompt != r.Prompt) result.Text = $"Prompt: {prompt}\n\n{result.Text}";
        return result;
    }

    /// <summary>One clip from sd-server: its file (as the server wrote it), whether it has sound, its frames and frame rate.</summary>
    private sealed record Clip(string File, bool Sound, int Frames, int Fps);

    /// <summary>
    /// A video: one clip, or (for a length longer than the model makes at once, see <see cref="VideoPlan"/>) clips that
    /// each start from the last frame of the one before, on the preset's image-to-video workload when it has one, joined.
    /// </summary>
    private async Task<MediaResult> VideoAsync(WorkloadProfile profile, string url, JsonObject caps, MediaRequest r, string prompt, Action<MediaProgress> progress, CancellationToken ct)
    {
        var plan = VideoPlan.Make(r.Settings);
        var started = Stopwatch.StartNew();
        var keepSound = S(r.Settings, "sound") != "no";
        var picture = r.Files.FirstOrDefault(f => f.IsImage)?.Path;
        var clips = new List<Clip>();
        var temp = Path.Combine(r.OutDir, ".clips-" + Guid.NewGuid().ToString("N")[..8]);
        var done = false;
        try
        {
            var count = plan?.Clips ?? 1;
            for (var i = 0; i < count; i++)
            {
                var frames = plan is null ? I(r.Settings, "frames") : i == count - 1 ? plan.LastClipFrames : plan.ClipFrames;
                var fps = plan?.Fps ?? I(r.Settings, "fps");
                var doing = count == 1 ? "Making the video" : $"Making clip {i + 1} of {count}";
                if (i > 0)
                {
                    // The next clip starts where the last one ended: on the image-to-video workload, when there is one.
                    Directory.CreateDirectory(temp);
                    picture = await LastFrameAsync(clips[^1].File, Path.Combine(temp, $"frame-{i}.png"), ct)
                        ?? throw new InvalidOperationException($"Could not take the last frame of clip {i} (is ffmpeg installed?); stopped after {i} clip{(i == 1 ? "" : "s")}.");
                    if (r.Preset.ImageProfile is { Length: > 0 } carry && carry != profile.Id)
                    {
                        profile = _app.Workloads.GetProfile(carry);
                        progress(new MediaProgress($"Clip {i + 1} of {count} carries on from the last frame, on {profile.Name}"));
                        await EnsureRunningAsync(profile, progress, ct);
                        url = profile.BaseUrl!.TrimEnd('/');
                        caps = await SdCapabilitiesAsync(url, ct) ?? throw new InvalidOperationException($"{profile.Name} has no job API (an older sd-server).");
                    }
                }
                var seed = I(r.Settings, "seed") is { } given and >= 0 ? given + i : -1;
                clips.Add(await ClipAsync(profile, url, caps, r, prompt, frames, fps, picture, seed, i == 0 ? r.OutDir : temp, doing, progress, ct));
            }
            var result = new MediaResult();
            string file;
            bool sound;
            if (clips.Count == 1)
            {
                (file, sound) = (clips[0].File, clips[0].Sound);
                if (sound)
                {
                    progress(new MediaProgress("Making it playable…"));
                    file = await PlayableAsync(file, keepSound, ct);
                }
            }
            else
            {
                progress(new MediaProgress($"Joining {clips.Count} clips…"));
                sound = keepSound && clips.All(c => c.Sound);
                file = await JoinAsync(clips, NewFile(r.OutDir, "video", "webm"), sound, ct);
            }
            result.Files.Add(Saved(file));
            var total = clips.Count == 1 ? clips[0].Frames : clips[0].Frames + clips.Skip(1).Sum(c => c.Frames - 1);
            var rate = clips[^1].Fps > 0 ? clips[^1].Fps : plan?.Fps ?? 16;
            result.Text = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{total} frames at {rate} a second ({(double)total / rate:0.#} s){(clips.Count > 1 ? $", {clips.Count} clips joined" : "")}{(sound && keepSound ? ", with sound" : "")}, in {started.Elapsed.TotalSeconds:0} s.");
            if (plan?.Note is { } note) result.Text += $"\nTo fit {S(r.Settings, "length")} s: {note}.";
            if (prompt != r.Prompt) result.Text = $"Prompt: {prompt}\n\n{result.Text}";
            done = true;
            return result;
        }
        finally
        {
            // Joined: the clips go. Stopped or failed part way: the clips made so far stay (in .clips-… beside the videos).
            if (done && clips.Count > 1) foreach (var c in clips) TryDelete(c.File);
            if (done) try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    private async Task<Clip> ClipAsync(WorkloadProfile profile, string url, JsonObject caps, MediaRequest r, string prompt, int? frames, int? fps, string? picture, int seed,
        string dir, string doing, Action<MediaProgress> progress, CancellationToken ct)
    {
        var body = SdBody(caps, "vid_gen", r.Settings, prompt, S(r.Settings, "negative"));
        body["seed"] = seed;
        if (picture is not null)
        {
            body["init_image"] = Convert.ToBase64String(await File.ReadAllBytesAsync(picture, ct));
            if (D(r.Settings, "strength") is { } strength) body["strength"] = strength;
        }
        if (frames is { } f) body["video_frames"] = f;
        if (fps is { } rate) body["fps"] = rate;
        var formats = caps["output_formats_by_mode"]?["vid_gen"] as JsonArray ?? [];
        // webm plays in avamux's player; avi only outside it. A model that makes sound (LTX-2's audio VAE) writes
        // its soundtrack only into avi (sd-server's webm is silent, and refuses audio): avi then, made webm after.
        body["output_format"] = Sounds(caps) && formats.Any(x => x?.ToString() == "avi") ? "avi"
            : formats.Any(x => x?.ToString() == "webm") ? "webm" : formats.FirstOrDefault()?.ToString() ?? "avi";
        var res = await SdJobAsync(profile, url, "vid_gen", body, doing, progress, ct);
        var ext = res["output_format"]?.ToString() ?? "avi";
        Directory.CreateDirectory(dir);
        var file = NewFile(dir, "video", ext);
        await File.WriteAllBytesAsync(file, Convert.FromBase64String(res["b64_json"]?.ToString() ?? ""), ct);
        // Whether it has sound: asked of the file (newer sd-servers write LTX's soundtrack into webm too, as PCM, which
        // players do not play; and their capabilities no longer name the audio VAE).
        var sound = await HasAudioAsync(file, ct) ?? (ext == "avi" && Sounds(caps));
        return new Clip(file, sound, (int?)res["frame_count"] ?? frames ?? 0, (int?)res["fps"] ?? fps ?? 0);
    }

    /// <summary>Whether a video file has a sound stream (ffprobe); null when ffprobe cannot tell.</summary>
    private static async Task<bool?> HasAudioAsync(string video, CancellationToken ct)
    {
        try
        {
            var r = await Shell.RunAsync("ffprobe", ["-v", "error", "-select_streams", "a", "-show_entries", "stream=codec_type", "-of", "csv=p=0", video], null, null, TimeSpan.FromMinutes(1), ct);
            return r.ExitCode == 0 ? r.Stdout.Contains("audio", StringComparison.Ordinal) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    /// <summary>A video's last frame as a picture (ffmpeg); null when it cannot be taken.</summary>
    private static async Task<string?> LastFrameAsync(string video, string png, CancellationToken ct)
    {
        try
        {
            var r = await Shell.RunAsync("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", "-sseof", "-1", "-i", video, "-update", "1", "-q:v", "1", png], null, null, TimeSpan.FromMinutes(2), ct);
            if (r.ExitCode == 0 && File.Exists(png) && new FileInfo(png).Length > 0) return png;
            Log.Warn("media", "ffmpeg could not take the last frame: " + r.Stderr.Trim());
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Log.Warn("media", "ffmpeg could not take the last frame: " + ex.Message); }
        return null;
    }

    /// <summary>
    /// Clips joined into one webm (VP9, Opus): each clip after the first loses its first frame, which is the last
    /// frame of the one before (and as much of its sound).
    /// </summary>
    private static async Task<string> JoinAsync(IReadOnlyList<Clip> clips, string webm, bool sound, CancellationToken ct)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
        foreach (var c in clips) args.AddRange(["-i", c.File]);
        var filter = new System.Text.StringBuilder();
        for (var i = 0; i < clips.Count; i++)
        {
            var fps = Math.Max(1, clips[i].Fps);
            filter.Append(i == 0 ? $"[{i}:v]setpts=PTS-STARTPTS[v{i}];" : $"[{i}:v]trim=start_frame=1,setpts=PTS-STARTPTS[v{i}];");
            if (sound) filter.Append(i == 0 ? $"[{i}:a]asetpts=PTS-STARTPTS[a{i}];"
                : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"[{i}:a]atrim=start={1.0 / fps:0.####},asetpts=PTS-STARTPTS[a{i}];"));
        }
        for (var i = 0; i < clips.Count; i++) filter.Append(sound ? $"[v{i}][a{i}]" : $"[v{i}]");
        filter.Append($"concat=n={clips.Count}:v=1:a={(sound ? 1 : 0)}[v]" + (sound ? "[a]" : ""));
        args.AddRange(["-filter_complex", filter.ToString(), "-map", "[v]"]);
        if (sound) args.AddRange(["-map", "[a]", "-c:a", "libopus", "-b:a", "128k"]);
        args.AddRange(["-c:v", "libvpx-vp9", "-deadline", "realtime", "-cpu-used", "8", "-row-mt", "1", "-b:v", "0", "-crf", "28", "-pix_fmt", "yuv420p", webm]);
        var r = await Shell.RunAsync("ffmpeg", args, null, null, TimeSpan.FromMinutes(20), ct);
        if (r.ExitCode != 0 || !File.Exists(webm)) throw new InvalidOperationException("ffmpeg could not join the clips: " + r.Stderr.Trim());
        return webm;
    }

    private static void TryDelete(string file) { try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    /// <summary>Whether the server's model makes sound with its video: an audio VAE is loaded (LTX-2).</summary>
    internal static bool Sounds(JsonObject caps) =>
        caps["runtime"]?["models"] is JsonObject models && models.TryGetPropertyValue("audio_vae", out var v) && v is not null && v.ToString().Length > 0;

    /// <summary>
    /// An avi (sd-server's only container with sound) as webm, VP9 and Opus, which avamux's player plays with its sound;
    /// the avi when ffmpeg is not there or fails.
    /// </summary>
    private static async Task<string> PlayableAsync(string avi, bool keepSound, CancellationToken ct)
    {
        // A webm with sound avamux's player cannot play (PCM): made again beside it, then put in its place.
        var inPlace = Path.GetExtension(avi).Equals(".webm", StringComparison.OrdinalIgnoreCase);
        var webm = inPlace ? Path.ChangeExtension(avi, ".playable.webm") : Path.ChangeExtension(avi, ".webm");
        List<string> args = ["-hide_banner", "-loglevel", "error", "-y", "-i", avi, "-c:v", "libvpx-vp9", "-deadline", "realtime", "-cpu-used", "8", "-row-mt", "1", "-b:v", "0", "-crf", "28", "-pix_fmt", "yuv420p"];
        args.AddRange(keepSound ? ["-c:a", "libopus", "-b:a", "128k"] : ["-an"]);
        args.Add(webm);
        try
        {
            var r = await Shell.RunAsync("ffmpeg", args, null, null, TimeSpan.FromMinutes(10), ct);
            if (r.ExitCode == 0 && File.Exists(webm) && new FileInfo(webm).Length > 0)
            {
                if (!inPlace) { File.Delete(avi); return webm; }
                File.Move(webm, avi, overwrite: true);
                return avi;
            }
            Log.Warn("media", "ffmpeg could not make the video webm: " + r.Stderr.Trim());
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Log.Warn("media", "ffmpeg could not make the video webm: " + ex.Message); }
        return avi;
    }

    /// <summary>What an sd-server with the job API says of itself; null for an older one (the WebUI API only).</summary>
    private async Task<JsonObject?> SdCapabilitiesAsync(string url, CancellationToken ct)
    {
        using var caps = await _http.GetAsync(url + "/sdcpp/v1/capabilities", ct);
        if (!caps.IsSuccessStatusCode) return null;
        var text = await caps.Content.ReadAsStringAsync(ct);
        if (IsWebPage(caps) || text.TrimStart() is not ['{', ..])
            throw new InvalidOperationException($"{url} is not an sd-server: it answers with {(IsWebPage(caps) ? "a web page" : "something else")}. Another program may have its port.");
        return JsonNode.Parse(text) as JsonObject ?? [];
    }

    /// <summary>
    /// A job's body: the server's own defaults for the kind (the size, steps and sampler it was started with), under
    /// what the job's settings say.
    /// </summary>
    private static JsonObject SdBody(JsonObject caps, string kind, IReadOnlyDictionary<string, string> s, string prompt, string? negative)
    {
        var body = (caps["defaults_by_mode"]?[kind] ?? caps["defaults"]) is JsonObject d ? (JsonObject)d.DeepClone() : [];
        if (S(s, "prefix") is { } prefix) prompt = prompt.Length > 0 ? $"{prefix.TrimEnd(',', ' ')}, {prompt}" : prefix;
        body["prompt"] = prompt;
        if (negative is not null) body["negative_prompt"] = negative;
        if (S(s, "size") is { } size && size.Split('x', '×') is [var w, var h] && int.TryParse(w, out var wi) && int.TryParse(h, out var hi)) { body["width"] = wi; body["height"] = hi; }
        body["seed"] = I(s, "seed") ?? -1;
        var sample = body["sample_params"] as JsonObject ?? (JsonObject)(body["sample_params"] = new JsonObject());
        if (I(s, "steps") is { } steps) sample["sample_steps"] = steps;
        if (S(s, "sampler") is { } sampler) sample["sample_method"] = sampler;
        if (D(s, "cfg") is { } cfg) (sample["guidance"] as JsonObject ?? (JsonObject)(sample["guidance"] = new JsonObject()))["txt_cfg"] = cfg;
        // A two-model video model (Wan 2.2 A14B): the high-noise model's steps, on top of steps (the low-noise model's).
        if (kind == "vid_gen" && I(s, "high-steps") is { } high)
            (body["high_noise_sample_params"] as JsonObject ?? (JsonObject)(body["high_noise_sample_params"] = new JsonObject()))["sample_steps"] = high;
        if (kind == "img_gen")
        {
            body["batch_count"] = Math.Clamp(I(s, "count") ?? 1, 1, 8);
            body["output_format"] = "png";
        }
        if (S(s, "loras") is { } loras) body["lora"] = Loras(caps, loras);
        return body;
    }

    /// <summary>"name:0.8, other" as the server's LoRA entries: by the names it lists, or by path.</summary>
    internal static JsonArray Loras(JsonObject caps, string text)
    {
        var known = (caps["loras"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(l => (Name: l["name"]?.ToString() ?? "", Path: l["path"]?.ToString() ?? "")).Where(l => l.Path.Length > 0).ToList();
        var list = new JsonArray();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var at = part.LastIndexOf(':');
            var name = part;
            var weight = 1.0;
            if (at > 0 && double.TryParse(part[(at + 1)..], System.Globalization.CultureInfo.InvariantCulture, out var w)) { name = part[..at].Trim(); weight = w; }
            // "high:name": for the high-noise model of a two-model video model (Wan 2.2 A14B); the rest go to its low-noise one.
            var high = name.StartsWith("high:", StringComparison.OrdinalIgnoreCase);
            if (high) name = name[5..].Trim();
            var match = known.FirstOrDefault(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                is { Path.Length: > 0 } k ? k.Path
                : known.FirstOrDefault(l => Path.GetFileNameWithoutExtension(l.Path).Equals(name, StringComparison.OrdinalIgnoreCase)) is { Path.Length: > 0 } f ? f.Path
                : File.Exists(Ai.AiService.ExpandHome(name)) ? Ai.AiService.ExpandHome(name)
                : throw new ArgumentException($"The server has no LoRA called '{name}'" + (known.Count > 0 ? $" (it has {string.Join(", ", known.Select(l => l.Name).Take(12))})." : " (it lists none: start it with --lora-model-dir)."));
            var entry = new JsonObject { ["path"] = match, ["multiplier"] = weight };
            if (high) entry["is_high_noise"] = true;
            list.Add((JsonNode)entry);
        }
        return list;
    }

    /// <summary>Submits a job to sd-server's job API, waits for it (saying how it goes), and returns its result.</summary>
    private async Task<JsonObject> SdJobAsync(WorkloadProfile profile, string url, string kind, JsonObject body, string doing, Action<MediaProgress> progress, CancellationToken ct)
    {
        using var submit = await _http.PostAsync(url + "/sdcpp/v1/" + kind, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), ct);
        var submitted = JsonNode.Parse(await submit.Content.ReadAsStringAsync(ct)) as JsonObject;
        if (!submit.IsSuccessStatusCode) throw new InvalidOperationException($"{profile.Name} would not take the job: {Error(submitted) ?? submit.ReasonPhrase}");
        var job = submitted?["id"]?.ToString() ?? throw new InvalidOperationException($"{profile.Name} gave no job id.");
        var started = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                await Task.Delay(1000, ct);
                using var poll = await _http.GetAsync($"{url}/sdcpp/v1/jobs/{job}", ct);
                var state = JsonNode.Parse(await poll.Content.ReadAsStringAsync(ct)) as JsonObject ?? [];
                switch (state["status"]?.ToString())
                {
                    case "queued": progress(new MediaProgress($"Waiting in {profile.Name}'s queue (place {state["queue_position"]})")); continue;
                    case "generating": progress(SdProgress(state["progress"] as JsonObject, doing, started.Elapsed)); continue;
                    case "completed": return state["result"] as JsonObject ?? [];
                    case "failed": throw new InvalidOperationException($"{profile.Name} failed: {Error(state) ?? "it did not say why"}");
                    case "cancelled": throw new OperationCanceledException();
                    default: if (!poll.IsSuccessStatusCode) throw new InvalidOperationException($"{profile.Name} lost the job ({(int)poll.StatusCode})."); continue;
                }
            }
        }
        catch (OperationCanceledException)
        {
            try { using var _ = await _http.PostAsync($"{url}/sdcpp/v1/jobs/{job}/cancel", null, CancellationToken.None); } catch (HttpRequestException) { }
            throw;
        }
    }

    /// <summary>
    /// What a job is doing, as sd-server says (its stage, and steps done of how many while sampling), with the time so
    /// far: "Making the video: step 3 of 8, 1 min 12 s". Servers that say no more: what it does and the time.
    /// </summary>
    internal static MediaProgress SdProgress(JsonObject? p, string doing, TimeSpan elapsed)
    {
        var time = Elapsed(elapsed);
        if (p is null) return new MediaProgress($"{doing}, {time}");
        var stage = p["stage"]?.ToString() ?? "";
        var detail = p["detail"]?.ToString() ?? "";
        long? done = ServerProbe.Long(p["completed"]), total = ServerProbe.Long(p["total"]);
        var pass = ServerProbe.Long(p["pass"]) ?? 0;
        var what = stage switch
        {
            "queued" or "waiting" => "waiting for the server",
            "preparing" => "getting ready",
            "conditioning" => detail switch { "negative_prompt" => "reading what to leave out", "image_condition" => "looking at the picture", _ => "reading the prompt" },
            "sampling" => detail switch { "high_noise" => "drawing (first stage)", "low_noise" => "drawing (second stage)", _ => pass > 1 ? $"drawing (pass {pass})" : "drawing" },
            "vae_encode" => "reading the picture in",
            "vae_decode" => doing.Contains("video", StringComparison.OrdinalIgnoreCase) ? "turning it into frames" : "turning it into a picture",
            "audio_decode" => "making the sound",
            "upscaling" => "making it bigger",
            "adetailer" => "fixing faces",
            "encoding" => "writing the file",
            "" => null,
            _ => stage.Replace('_', ' '),
        };
        var steps = done is { } d && total is > 0 and var t ? (p["unit"]?.ToString() == "steps" ? $", step {d} of {t}" : $", {d} of {t}") : "";
        double? fraction = done is { } dd && total is > 0 and var tt ? Math.Clamp((double)dd / tt, 0, 1) : null;
        return new MediaProgress($"{doing}{(what is null ? "" : ": " + what)}{steps}, {time}", fraction);
    }

    /// <summary>"45 s", "2 min 05 s".</summary>
    public static string Elapsed(TimeSpan t) => t.TotalSeconds < 60 ? $"{t.TotalSeconds:0} s" : $"{(int)t.TotalMinutes} min {t.Seconds:00} s";

    private static IEnumerable<byte[]> SdImages(JsonObject result) =>
        (result["images"] as JsonArray ?? []).OfType<JsonObject>().Select(i => Convert.FromBase64String(i["b64_json"]?.ToString() ?? ""));

    private static string? Error(JsonObject? o) => o?["error"] switch { JsonObject e => e["message"]?.ToString(), JsonValue v => v.ToString(), _ => null };

    /// <summary>sd-servers without the job API: the WebUI-style one, which answers when the picture is made.</summary>
    private async Task<MediaResult> Txt2ImgAsync(string url, string prompt, MediaRequest r, Action<MediaProgress> progress, CancellationToken ct)
    {
        var s = r.Settings;
        var body = new JsonObject { ["prompt"] = prompt, ["negative_prompt"] = S(s, "negative") ?? "", ["seed"] = I(s, "seed") ?? -1, ["batch_size"] = I(s, "count") ?? 1 };
        if (S(s, "size") is { } size && size.Split('x') is [var w, var h]) { body["width"] = int.Parse(w); body["height"] = int.Parse(h); }
        if (I(s, "steps") is { } steps) body["steps"] = steps;
        if (D(s, "cfg") is { } cfg) body["cfg_scale"] = cfg;
        if (S(s, "sampler") is { } sampler) body["sampler_name"] = sampler;
        progress(new MediaProgress("Making the picture…"));
        using var response = await _http.PostAsync(url + "/sdapi/v1/txt2img", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), ct);
        var o = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject;
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"The image server said: {Error(o) ?? response.ReasonPhrase}");
        var result = new MediaResult();
        foreach (var image in (o?["images"] as JsonArray ?? []))
        {
            var file = NewFile(r.OutDir, "image", "png");
            await File.WriteAllBytesAsync(file, Convert.FromBase64String(image?.ToString() ?? ""), ct);
            result.Files.Add(Saved(file));
        }
        return result;
    }

    /// <summary>
    /// The prompt helper: a chat model turns a description into the prompt the image model knows (tags for
    /// Illustrious or Pony), when the preset has one and its server is answering (it is not started for this).
    /// </summary>
    private async Task<string> HelpAsync(MediaRequest r, Action<MediaProgress> progress, CancellationToken ct)
    {
        if (r.Preset.PromptHelper is not { Length: > 0 } helper || r.Prompt.Trim().Length == 0) return r.Prompt;
        // Private work goes to no model but the user's own.
        if ((r.Preset.Private || S(r.Settings, "private") == "yes") && !_app.Ai.RunsOnOwnMachines(helper))
        {
            progress(new MediaProgress("The prompt helper is not used: this is private, and it runs elsewhere"));
            return r.Prompt;
        }
        progress(new MediaProgress("Writing the prompt…"));
        try
        {
            var run = await _app.Ai.RunAsync(new AiRunRequest
            {
                Prompt = r.Prompt, ProviderId = helper, Label = "Prompt for " + r.Preset.Name, Effort = "off",
                SystemPrompt = r.Preset.SystemPrompt is { Length: > 0 } sp ? sp
                    : "Rewrite the user's description as a prompt for an image model: comma-separated tags and short phrases, most important first. Reply with the prompt alone.",
            }, null, ct);
            return run.Ok && run.Text.Trim().Length > 0 ? run.Text.Trim().Trim('"') : r.Prompt;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn("media", "The prompt helper failed: " + ex.Message);
            return r.Prompt;
        }
    }

    // ---- speech ----

    private async Task<MediaResult> SpeakKokoroAsync(MediaRequest r, Action<MediaProgress> progress, CancellationToken ct)
    {
        if (r.Prompt.Trim().Length == 0) throw new ArgumentException("Write what to say.");
        progress(new MediaProgress("Speaking with Kokoro…"));
        var file = NewFile(r.OutDir, "speech", "wav");
        await _app.Speech.SynthesizeAsync(r.Prompt, file, new Ai.SpeechVoice(S(r.Settings, "voice"), D(r.Settings, "speed")) { Engine = Ai.SpeechEngine.KokoroId }, ct);
        var result = new MediaResult { RanOn = "Kokoro", Text = $"{Wav.Seconds(file):0.0} s." };
        result.Files.Add(Saved(file));
        return result;
    }

    private async Task<MediaResult> SpeakOpenAiAsync(WorkloadProfile profile, MediaRequest r, Action<MediaProgress> progress, CancellationToken ct)
    {
        if (r.Prompt.Trim().Length == 0) throw new ArgumentException("Write what to say.");
        progress(new MediaProgress($"Speaking with {profile.Name}…"));
        // A clip attached is the voice to copy.
        var voice = r.Files.FirstOrDefault(f => f.MimeType.StartsWith("audio/", StringComparison.Ordinal))?.Path ?? S(r.Settings, "voice");
        var body = new JsonObject { ["input"] = r.Prompt, ["response_format"] = "wav", ["language"] = S(r.Settings, "language") ?? "en", ["speed"] = D(r.Settings, "speed") ?? 1.0 };
        if (voice is not null) body["voice"] = Ai.AiService.ExpandHome(voice);
        using var response = await _http.PostAsync(profile.BaseUrl!.TrimEnd('/') + "/v1/audio/speech", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"{profile.Name} said: {(await response.Content.ReadAsStringAsync(ct)).Trim()}");
        var ext = response.Content.Headers.ContentType?.MediaType == "audio/flac" ? "flac" : "wav";
        var file = NewFile(r.OutDir, "speech", ext);
        await File.WriteAllBytesAsync(file, await response.Content.ReadAsByteArrayAsync(ct), ct);
        var result = new MediaResult();
        result.Files.Add(Saved(file));
        return result;
    }

    // ---- transcription ----

    private static AiAttachment Recording(MediaRequest r) =>
        r.Files.FirstOrDefault(f => f.MimeType.StartsWith("audio/", StringComparison.Ordinal) || f.MimeType.StartsWith("video/", StringComparison.Ordinal))
        ?? throw new ArgumentException("Attach the audio or video to transcribe.");

    /// <summary>16 kHz mono WAV, as whisper.cpp and the audio models want it, made with ffmpeg.</summary>
    private static async Task<string> Wav16kAsync(string source, string dir, CancellationToken ct)
    {
        var file = Path.Combine(dir, $"rec-{Guid.NewGuid():N}.wav");
        var r = await Shell.RunAsync("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", "-i", source, "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", file], null, null, TimeSpan.FromMinutes(10), ct);
        if (r.ExitCode != 0 || !File.Exists(file)) throw new InvalidOperationException("ffmpeg could not read the recording: " + r.Stderr.Trim());
        return file;
    }

    private async Task<MediaResult> WhisperAsync(WorkloadProfile profile, MediaRequest r, Action<MediaProgress> progress, CancellationToken ct)
    {
        var source = Recording(r);
        progress(new MediaProgress("Preparing the recording…"));
        var wav = await Wav16kAsync(source.Path, r.OutDir, ct);
        try
        {
            progress(new MediaProgress($"Transcribing {Wav.Seconds(wav):0} s with {profile.Name}…"));
            var times = S(r.Settings, "timestamps") == "yes";
            using var form = new MultipartFormDataContent();
            var audio = new ByteArrayContent(await File.ReadAllBytesAsync(wav, ct));
            audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(audio, "file", "audio.wav");
            form.Add(new StringContent(times ? "verbose_json" : "json"), "response_format");
            form.Add(new StringContent("0.0"), "temperature");
            if (S(r.Settings, "language") is { } lang && lang != "auto") form.Add(new StringContent(lang), "language");
            var path = InferencePath(profile);
            using var response = await _http.PostAsync(profile.BaseUrl!.TrimEnd('/') + path, form, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"{profile.Name} said: {text.Trim()}");
            var o = JsonNode.Parse(text) as JsonObject ?? [];
            var transcript = times ? Timed(o) : o["text"]?.ToString()?.Trim() ?? "";
            return Transcript(transcript, r, Path.GetFileNameWithoutExtension(source.Name));
        }
        finally { try { File.Delete(wav); } catch (IOException) { } }
    }

    private static string InferencePath(WorkloadProfile p)
    {
        var words = (p.Command + " " + string.Join(' ', p.Args)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var at = Array.IndexOf(words, "--inference-path");
        return at >= 0 && at + 1 < words.Length ? words[at + 1].Trim('\'', '"') : "/inference";
    }

    private static string Timed(JsonObject o)
    {
        var sb = new StringBuilder();
        foreach (var seg in (o["segments"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var start = TimeSpan.FromSeconds(seg["start"]?.GetValue<double>() ?? 0);
            sb.Append($"[{(int)start.TotalMinutes:00}:{start.Seconds:00}] ").Append(seg["text"]?.ToString()?.Trim()).Append('\n');
        }
        return sb.Length > 0 ? sb.ToString().TrimEnd() : o["text"]?.ToString()?.Trim() ?? "";
    }

    private static MediaResult Transcript(string text, MediaRequest r, string stem)
    {
        var result = new MediaResult { Text = text.Length > 0 ? text : "(No speech was heard.)" };
        if (text.Length > 0)
        {
            var file = NewFile(r.OutDir, stem + "-transcript", "txt");
            File.WriteAllText(file, text + "\n");
            result.Files.Add(Saved(file));
        }
        return result;
    }

    /// <summary>
    /// An audio chat model (Voxtral …) writes down what it hears. The recording goes before the words, and the words
    /// are not "Transcribe this audio": models trained on that refuse it.
    /// </summary>
    private async Task<MediaResult> TranscribeChatAsync(WorkloadProfile profile, MediaRequest r, Action<MediaProgress> progress, CancellationToken ct)
    {
        var source = Recording(r);
        var wav = await Wav16kAsync(source.Path, r.OutDir, ct);
        try
        {
            progress(new MediaProgress($"Listening to {Wav.Seconds(wav):0} s with {profile.Name}…"));
            var content = new JsonArray
            {
                new JsonObject { ["type"] = "input_audio", ["input_audio"] = new JsonObject { ["data"] = Convert.ToBase64String(await File.ReadAllBytesAsync(wav, ct)), ["format"] = "wav" } },
                new JsonObject { ["type"] = "text", ["text"] = r.Prompt.Trim().Length > 0 ? r.Prompt : "Write out what is said in this recording, word for word." },
            };
            var text = await ChatAsync(profile, null, content, progress, ct);
            return Transcript(text.Trim(), r, Path.GetFileNameWithoutExtension(source.Name));
        }
        finally { try { File.Delete(wav); } catch (IOException) { } }
    }

    // ---- pictures read: vision and receipts ----

    public const string ReceiptPrompt = """
        You read receipts. For each receipt in the pictures, write:
        the shop, the date (YYYY-MM-DD) and time if shown, then a Markdown table of every line item (item, quantity, price), then the subtotal, tax, total and how it was paid.
        Copy names and amounts exactly as printed; write "?" where you cannot read something. Then a JSON object with the same facts in a ```json block:
        {"shop": "", "date": "", "items": [{"name": "", "quantity": 1, "price": 0.0}], "subtotal": 0.0, "tax": 0.0, "total": 0.0, "currency": "", "payment": ""}
        """;

    private async Task<MediaResult> LookAsync(WorkloadProfile profile, MediaRequest r, Action<MediaProgress> progress, CancellationToken ct)
    {
        var pictures = r.Files.Where(f => f.IsImage).ToList();
        if (pictures.Count == 0) throw new ArgumentException(r.Preset.Mode == MediaModes.Receipts ? "Attach the receipt (a picture)." : "Attach a picture.");
        var content = new JsonArray();
        foreach (var p in pictures)
            content.Add((JsonNode)new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{p.MimeType};base64,{Convert.ToBase64String(await File.ReadAllBytesAsync(p.Path, ct))}" } });
        var detail = S(r.Settings, "detail") ?? "normal";
        var ask = r.Prompt.Trim().Length > 0 ? r.Prompt
            : r.Preset.Mode == MediaModes.Receipts ? "Read this receipt."
            : detail == "brief" ? "Describe this picture in a sentence or two." : detail == "thorough" ? "Describe this picture thoroughly: what is in it, where, the text in it, and anything notable." : "Describe this picture.";
        content.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = ask });
        var system = r.Preset.SystemPrompt is { Length: > 0 } sp ? sp : r.Preset.Mode == MediaModes.Receipts ? ReceiptPrompt : null;
        progress(new MediaProgress($"Looking with {profile.Name}…"));
        var text = await ChatAsync(profile, system, content, progress, ct);
        var result = new MediaResult { Text = text.Trim() };
        if (r.Preset.Mode == MediaModes.Receipts && System.Text.RegularExpressions.Regex.Match(text, "```json\\s*([\\s\\S]*?)```") is { Success: true } json)
        {
            var file = NewFile(r.OutDir, "receipt", "json");
            await File.WriteAllTextAsync(file, json.Groups[1].Value.Trim() + "\n", ct);
            result.Files.Add(Saved(file));
        }
        return result;
    }

    /// <summary>One streamed chat request (OpenAI's API), its text passed on as it comes.</summary>
    private async Task<string> ChatAsync(WorkloadProfile profile, string? system, JsonArray content, Action<MediaProgress> progress, CancellationToken ct)
    {
        var messages = new JsonArray();
        if (system is not null) messages.Add((JsonNode)new JsonObject { ["role"] = "system", ["content"] = system });
        messages.Add((JsonNode)new JsonObject { ["role"] = "user", ["content"] = content });
        var body = new JsonObject
        {
            ["model"] = Ai.HarnessProvider.ServedName(profile) ?? profile.Id, ["messages"] = messages, ["stream"] = true, ["temperature"] = 0.2,
            ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, profile.BaseUrl!.TrimEnd('/') + "/v1/chat/completions")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (profile.ApiKeyEnv.Length > 0 && Environment.GetEnvironmentVariable(profile.ApiKeyEnv) is { Length: > 0 } key) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"{profile.Name} said: {(await response.Content.ReadAsStringAsync(ct)).Trim()}");
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var text = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") break;
            JsonObject? chunk;
            try { chunk = JsonNode.Parse(data) as JsonObject; } catch (JsonException) { continue; }
            if (chunk?["choices"]?[0]?["delta"]?["content"]?.ToString() is { Length: > 0 } piece)
            {
                text.Append(piece);
                progress(new MediaProgress("", TextDelta: piece));
            }
        }
        return Ai.HarnessCompaction.Clean(text.ToString());
    }
}
