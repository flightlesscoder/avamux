using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avamux.Core.Config;
using Avamux.Core.Logging;
using Avamux.Core.Workloads;

namespace Avamux.Core.Ai;

public enum SpeechState { Off, Starting, Ready, Speaking }

/// <summary>
/// A voice to speak with other than the settings' (a plugin's character, say): each part left null is the setting's.
/// A voice the engine does not have is not used: the setting's voice is, or the engine's own. Kokoro also takes a blend of
/// its voices by weight, "af_nova*0.75+af_bella*0.25" (their styles mixed, the first one's accent).
/// </summary>
public sealed record SpeechVoice(string? Voice = null, double? Speed = null, double? Volume = null)
{
    /// <summary>The engine to speak with, when not the one set: "kokoro" for Media's Kokoro preset (into a file,
    /// <see cref="SpeechService.SynthesizeAsync"/>), or a speech server under AI Workloads ("workload:…"), which then also
    /// speaks aloud (a plugin's character with a voice of its own). A server that isn't ready yet is started, and the
    /// sentences meanwhile are said with <see cref="Fallback"/> by the engine set, as are any the server fails.</summary>
    public string? Engine { get; init; }
    /// <summary>The voice the engine set says a sentence in when <see cref="Engine"/> (a speech server) can't: not running
    /// yet, stopped, or failing. Null: the setting's voice. Angle-bracket sound tags (&lt;laugh&gt;) are left out then.</summary>
    public SpeechVoice? Fallback { get; init; }
    /// <summary>The PipeWire/PulseAudio output (a sink's node name) to play on, when not the default one: a plugin that routes
    /// its character's voice apart (into a voice-chat mic, say, or kept off a stream). Players get it as <c>pw-play --target</c>,
    /// <c>paplay --device</c>, and any player as AVAMUX_SPEECH_TARGET. An output that isn't there plays on the default.</summary>
    public string? Target { get; init; }
}

/// <summary>
/// Speaks text aloud with the engine set (<c>speech.engine</c>): Kokoro, where a Python helper keeps the model loaded,
/// or a program found on this computer (<see cref="SpeechEngines"/>). Either way a WAV file is made per sentence while
/// the one before plays, so speech starts after one sentence's work (speech-dispatcher, which speaks by itself, says
/// them one after another). It is off until <c>speech.enabled</c> is switched on; switching it off (or quitting) ends
/// the helper and anything playing. Text after a line that is only "---" is not spoken, and code blocks are skipped.
/// </summary>
public sealed partial class SpeechService : IAsyncDisposable
{
    private readonly AppServices _app;
    private readonly object _gate = new();
    private readonly Queue<Clip> _ready = new();
    private readonly System.Threading.Channels.Channel<Line> _lines = System.Threading.Channels.Channel.CreateUnbounded<Line>(new() { SingleReader = true });
    private readonly Dictionary<string, List<SpeechVoiceInfo>> _voiceLists = new(StringComparer.OrdinalIgnoreCase);
    private Task? _writing;
    private Process? _synth;
    private bool _engineReady;
    private readonly Dictionary<long, double> _expected = []; // sentence id → the volume to play it at
    private readonly Dictionary<long, string> _targets = [];   // sentence id → the output to play it on (SpeechVoice.Target)
    private readonly Dictionary<long, TaskCompletionSource<string>> _files = []; // sentence id → its wav, for SynthesizeAsync
    private JsonLinesProcess? _helper;
    private TaskCompletionSource<string?>? _starting;
    private Process? _player;
    private Task? _playing;
    private Timer? _idle;
    private long _next, _generation;
    private string _settingsKey = "";
    private List<string> _voices = [];

    /// <summary>A sentence to play: a WAV file, (an engine that speaks by itself) the command that says it, or (a speech
    /// server that streams) its raw 16-bit mono PCM as it arrives, at <see cref="Rate"/>.</summary>
    private sealed record Clip(long Id, string? Wav, double Volume, ProcessStartInfo? Direct = null)
    {
        public Stream? Pcm { get; init; }
        public int Rate { get; init; } = 24000;
        public IDisposable? Response { get; init; }
    }
    /// <summary>A sentence for a program engine or speech server to say, in turn. <see cref="Fallback"/> is set for a
    /// sentence whose voice named its own speech server (<see cref="SpeechVoice.Engine"/>): what the engine set says it in if that can't.</summary>
    private sealed record Line(long Id, long Generation, SpeechEngine Engine, string Text, string Voice, double Speed, double Volume, SpeechVoice? Fallback = null);
    /// <summary>Speech servers a voice named (not the engine set) that are ready, and those being started.</summary>
    private readonly HashSet<string> _serversReady = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<string?>> _serverStarts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<long> _fellBack = []; // sentences given to the fallback voice, until their files are made

    public SpeechService(AppServices app)
    {
        _app = app;
        HelperPath = Path.Combine(app.Paths.DataDir, "ai", "kokoro_helper.py");
        WriteHelper();
        app.Config.Changed += OnConfigChanged;
        SpeechEngines.ExtraPiperFolders = () => _app.Config.Settings.Ai.WorkloadModels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _settingsKey = Key(Settings);
    }

    private SpeechSettings Settings => _app.Config.Settings.Speech;
    private static string Key(SpeechSettings s) => $"{s.Engine}|{s.Kokoro.Python}|{s.Kokoro.Model}|{s.Kokoro.Voices}";

    /// <summary>The engine set (<c>speech.engine</c>); Kokoro when it names none avamux knows.</summary>
    public SpeechEngine Engine => EngineOf(Settings.Engine) ?? SpeechEngines.All[0];

    /// <summary>An engine by id: one avamux knows, or a speech server under AI Workloads (one whose profile is gone, too).</summary>
    public SpeechEngine? EngineOf(string id)
    {
        if (SpeechEngines.Get(id) is { } known) return known;
        if (!id.StartsWith(SpeechEngine.ServerPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        return Servers().FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)) ?? SpeechEngines.MissingServer(id);
    }

    /// <summary>The speech servers under AI Workloads (profiles that serve speech over OpenAI's <c>/v1/audio/speech</c>), as engines.</summary>
    /// <remarks>Remembered for a few seconds (the profiles are read from disk, and the engine set is asked for often); <paramref name="again"/> reads them anew.</remarks>
    public List<SpeechEngine> Servers(bool again = false)
    {
        if (_app.Workloads is not { } workloads) return [];
        lock (_gate) if (!again && _servers is { } known && DateTime.UtcNow - known.At < TimeSpan.FromSeconds(5)) return [.. known.List];
        List<SpeechEngine> list;
        try
        {
            list = workloads.ProfilesFor(WorkloadCapabilities.Speech)
                .Where(p => p.BaseUrl is not null && WorkloadCapabilities.ApiOf(p) is WorkloadCapabilities.OpenAiSpeech or WorkloadCapabilities.Kokoro)
                .Select(SpeechEngines.ForServer).ToList();
        }
        catch (Exception ex) { Log.Warn("speech", "Could not list the speech servers: " + ex.Message); return []; }
        lock (_gate) _servers = (DateTime.UtcNow, list);
        return [.. list];
    }

    private (DateTime At, List<SpeechEngine> List)? _servers;

    /// <summary>The engines to choose from: Kokoro, those found on this computer, the speech servers under AI Workloads, and the one set (even when it is not there, so it can be seen).</summary>
    public List<SpeechEngine> Engines(string? chosen = null, bool again = false)
    {
        var list = SpeechEngines.Found(chosen);
        list.AddRange(Servers(again));
        if (chosen is not null && !list.Any(e => string.Equals(e.Id, chosen, StringComparison.OrdinalIgnoreCase)) && EngineOf(chosen) is { } set) list.Add(set);
        return list;
    }

    /// <summary>Where voice clips for speech servers are kept, besides a voices folder beside the server's model.</summary>
    public string VoicesDir => Path.Combine(_app.Paths.DataDir, "voices");
    public string HelperPath { get; }

    public SpeechState State { get; private set; }
    /// <summary>What is being spoken now: the tag given to <see cref="Speak"/> (a chat message's id, say).</summary>
    public string? SpeakingTag { get; private set; }
    public event Action? Changed;
    /// <summary>Raised after each sentence's file was played (tests).</summary>
    public event Action<string>? Played;
    /// <summary>Runs between the play loop taking a file and playing it (tests put a Stop() there).</summary>
    internal Action? BeforePlay;
    /// <summary>The voices of the engine set, as far as they are known (Kokoro's once it has loaded, or from its voices file).</summary>
    public IReadOnlyList<string> Voices
    {
        get
        {
            lock (_gate)
            {
                if (Engine.IsKokoro && _voices.Count > 0) return [.. _voices];
                if (_voiceLists.TryGetValue(Engine.Id, out var list)) return list.Select(v => v.Id).ToList();
            }
            _ = VoicesAsync();
            return Engine.IsKokoro ? SpeechEngines.KokoroVoices(Settings.Kokoro.Voices).Select(v => v.Id).ToList() : [];
        }
    }

    /// <summary>An engine's voices (the one set, when none is named), listed once and then remembered; <paramref name="again"/> lists them anew.</summary>
    public async Task<List<SpeechVoiceInfo>> VoicesAsync(string? engineId = null, bool again = false, CancellationToken ct = default)
    {
        var engine = engineId is null ? Engine : EngineOf(engineId) ?? throw new ArgumentException($"There is no speech engine '{engineId}'. See `avamux speech engines`.");
        Task<List<SpeechVoiceInfo>> listing;
        lock (_gate)
        {
            if (!again && _voiceLists.TryGetValue(engine.Id, out var known)) return known;
            // Asked again while they are being listed (speaking starts the engine twice at once): the same listing.
            if (again || !_listing.TryGetValue(engine.Id, out listing!)) _listing[engine.Id] = listing = ListVoicesAsync(engine, ct);
        }
        try { return await listing; }
        finally { lock (_gate) if (_listing.GetValueOrDefault(engine.Id) == listing) _listing.Remove(engine.Id); }
    }

    private readonly Dictionary<string, Task<List<SpeechVoiceInfo>>> _listing = new(StringComparer.OrdinalIgnoreCase);

    private async Task<List<SpeechVoiceInfo>> ListVoicesAsync(SpeechEngine engine, CancellationToken ct)
    {
        await Task.Yield();
        List<SpeechVoiceInfo> voices;
        if (engine.IsKokoro) voices = SpeechEngines.KokoroVoices(Settings.Kokoro.Voices);
        else if (engine.IsServer) voices = await ServerVoicesAsync(engine, ct);
        else if (engine.Path is not { } exe || engine.ListVoices is null) voices = [];
        else
        {
            try { voices = await engine.ListVoices(exe, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log.Warn("speech", $"{engine.Name} did not list its voices: {ex.Message}"); voices = []; }
        }
        lock (_gate) _voiceLists[engine.Id] = voices;
        Changed?.Invoke();
        return voices;
    }

    /// <summary>The voice to give the engine: the one asked for, else the setting's, else the engine's own; one the engine does not have is passed over.</summary>
    internal string VoiceFor(SpeechEngine engine, string? asked)
    {
        List<SpeechVoiceInfo>? known;
        lock (_gate) known = _voiceLists.GetValueOrDefault(engine.Id);
        foreach (var v in new[] { asked, Settings.Voice })
        {
            if (string.IsNullOrWhiteSpace(v)) continue;
            if (engine.IsKokoro) { if (SpeechEngines.KokoroBlend().IsMatch(v)) return v; continue; }
            if (known is null || known.Count == 0) return v; // cannot tell: the engine says if it does not know it
            if (engine.IsServer && File.Exists(AiService.ExpandHome(v))) return v; // a clip of the voice to copy
            if (known.FirstOrDefault(k => string.Equals(k.Id, v, StringComparison.OrdinalIgnoreCase) || string.Equals(k.Name, v, StringComparison.OrdinalIgnoreCase)) is { } match) return match.Id;
        }
        // Piper and XTTS have no voice of their own: the first one found.
        return engine.DefaultVoice.Length > 0 || !engine.NeedsVoice ? engine.DefaultVoice : known?.FirstOrDefault()?.Id ?? "";
    }
    public string? LastError { get; private set; }

    private void SetState(SpeechState state, string? tag = null)
    {
        State = state;
        SpeakingTag = state == SpeechState.Speaking ? tag ?? SpeakingTag : null;
        Changed?.Invoke();
    }

    public bool Enabled => Settings.Enabled;

    /// <summary>What is missing before the engine set can speak (empty when it is set up).</summary>
    public List<string> Problems() => ProblemsOf(Engine.Id);

    /// <summary>What is missing before an engine can speak.</summary>
    public List<string> ProblemsOf(string engineId)
    {
        var problems = new List<string>();
        if (EngineOf(engineId) is not { } engine) { problems.Add($"speech.engine: there is no speech engine '{engineId}' (see `avamux speech engines`)."); return problems; }
        if (engine.IsKokoro)
        {
            var s = Settings.Kokoro;
            if (string.IsNullOrWhiteSpace(s.Python)) problems.Add("speech.kokoro.python: the Python that has kokoro_onnx installed is not set.");
            else if (!File.Exists(AiService.ExpandHome(s.Python))) problems.Add($"speech.kokoro.python: {s.Python} does not exist.");
            if (string.IsNullOrWhiteSpace(s.Model)) problems.Add("speech.kokoro.model: the Kokoro model file (kokoro-v1.0.onnx) is not set.");
            else if (!File.Exists(AiService.ExpandHome(s.Model))) problems.Add($"speech.kokoro.model: {s.Model} does not exist.");
            if (string.IsNullOrWhiteSpace(s.Voices)) problems.Add("speech.kokoro.voices: the voices file (voices-v1.0.bin) is not set.");
            else if (!File.Exists(AiService.ExpandHome(s.Voices))) problems.Add($"speech.kokoro.voices: {s.Voices} does not exist.");
            return problems;
        }
        if (engine.IsServer)
        {
            if (engine.Missing) problems.Add($"speech.engine: the AI Workloads profile '{engine.Server}' is not there any more (or is hidden).");
            else if (engine.NeedsVoice && string.IsNullOrWhiteSpace(Settings.Voice))
            {
                List<SpeechVoiceInfo>? known;
                lock (_gate) known = _voiceLists.GetValueOrDefault(engine.Id);
                if (known is { Count: 0 })
                    problems.Add($"speech.voice: {engine.Name} needs a clip of the voice to copy. Put a .wav (a few seconds of someone speaking) in {VoicesDir}, or set speech.voice to one.");
            }
            return problems;
        }
        if (engine.Os is { } os && !os()) problems.Add($"speech.engine: {engine.Name} is not on this system.");
        else if (engine.Path is null) problems.Add($"speech.engine: {engine.Name} ({engine.Program}) was not found on this computer.");
        else if (engine.Id == "piper")
        {
            List<SpeechVoiceInfo>? known;
            lock (_gate) known = _voiceLists.GetValueOrDefault(engine.Id);
            if (known is null) { known = SpeechEngines.PiperVoices(); lock (_gate) _voiceLists[engine.Id] = known; }
            if (known.Count == 0 && string.IsNullOrWhiteSpace(Settings.Voice))
                problems.Add("speech.voice: no Piper voices were found. Put one (an .onnx with its .onnx.json) in ~/.local/share/piper, or set speech.voice to its .onnx file.");
        }
        return problems;
    }

    public bool Configured => Problems().Count == 0;

    private void OnConfigChanged()
    {
        var key = Key(Settings);
        var changed = key != _settingsKey;
        _settingsKey = key;
        if (changed) lock (_gate) _voiceLists.Remove(SpeechEngine.KokoroId); // its voices file may be another
        if (!Settings.Enabled || changed) _ = ShutdownAsync();
    }

    private void WriteHelper()
    {
        try
        {
            using var stream = typeof(SpeechService).Assembly.GetManifestResourceStream("Avamux.Core.Ai.kokoro_helper.py");
            if (stream is null) return;
            Directory.CreateDirectory(Path.GetDirectoryName(HelperPath)!);
            var text = new StreamReader(stream).ReadToEnd();
            if (!File.Exists(HelperPath) || File.ReadAllText(HelperPath) != text) File.WriteAllText(HelperPath, text);
        }
        catch (Exception ex) { Log.Warn("speech", "Could not write the Kokoro helper: " + ex.Message); }
    }

    /// <summary>Where the helper writes its WAV files: one folder per service, deleted when it shuts down.</summary>
    private string OutDir { get; } = Path.Combine(Path.GetTempPath(), $"avamux-speech-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}");

    /// <summary>Gets the engine set ready: Kokoro's helper started (loading the model) if it is not running, another's voices listed. Returns an error, or null.</summary>
    public async Task<string?> StartAsync()
    {
        if (Engine.IsKokoro) return await StartKokoroAsync();
        if (!Settings.Enabled) return "Speech is switched off (speech.enabled).";
        Task<string?> start;
        // Sentences given meanwhile wait for it (see the write loop): a speech server can take a minute to start.
        lock (_gate) start = _engineStart ??= StartEngineAsync(Engine);
        return await start;
    }

    private Task<string?>? _engineStart;

    private async Task<string?> StartEngineAsync(SpeechEngine engine)
    {
        await Task.Yield();
        string? error;
        try
        {
            if (engine.Path is not null || engine.IsServer) await VoicesAsync(engine.Id); // to tell which voices it has
            error = ProblemsOf(engine.Id) is { Count: > 0 } problems ? string.Join("\n", problems)
                : engine.IsServer ? await EnsureServerAsync(engine, CancellationToken.None) : null;
        }
        catch (Exception ex) { error = ex.Message; }
        lock (_gate) { _engineStart = null; _engineReady = error is null; }
        if (error is not null)
        {
            LastError = error;
            if (State == SpeechState.Starting) SetState(SpeechState.Off);
            return error;
        }
        if (State is SpeechState.Off or SpeechState.Starting) SetState(SpeechState.Ready);
        return null;
    }

    /// <summary>Whether the engine set can take sentences now (Kokoro: its helper runs).</summary>
    private bool Running => Engine.IsKokoro ? _helper is { HasExited: false } : _engineReady;

    /// <summary>Starts Kokoro's helper (loading the model) if it is not running. Returns an error, or null.</summary>
    private async Task<string?> StartKokoroAsync()
    {
        if (!Settings.Enabled) return "Speech is switched off (speech.enabled).";
        if (ProblemsOf(SpeechEngine.KokoroId) is { Count: > 0 } problems) return string.Join("\n", problems);
        TaskCompletionSource<string?> starting;
        lock (_gate)
        {
            if (_helper is { HasExited: false } && _starting is { Task.IsCompleted: true } done) return done.Task.Result;
            if (_starting is { Task.IsCompleted: false } pending) starting = pending;
            else
            {
                starting = _starting = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                var s = Settings.Kokoro;
                SetState(SpeechState.Starting);
                try
                {
                    _helper = new JsonLinesProcess("kokoro", AiService.ExpandHome(s.Python),
                        [HelperPath, "--model", AiService.ExpandHome(s.Model), "--voices", AiService.ExpandHome(s.Voices), "--out", OutDir],
                        Path.GetTempPath(), null, OnHelperLine, code => OnHelperExit(code));
                }
                catch (Exception ex) { starting.TrySetResult(ex.Message); SetState(SpeechState.Off); }
            }
        }
        var error = await starting.Task.WaitAsync(TimeSpan.FromSeconds(90)).ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : "Kokoro took too long to load.");
        if (error is not null) { LastError = error; await ShutdownAsync(); }
        else _ = _helper!.SendAsync(new JsonObject { ["voices"] = true });
        return error;
    }

    private void OnHelperLine(JsonObject o)
    {
        if (o["ready"] is not null) { _starting?.TrySetResult(null); SetState(SpeechState.Ready); return; }
        if (o["voices"] is JsonArray voices) { lock (_gate) _voices = voices.Select(v => v?.GetValue<string>() ?? "").Where(v => v.Length > 0).ToList(); Changed?.Invoke(); return; }
        if (o["error"]?.GetValue<string>() is { } error)
        {
            LastError = error;
            Log.Warn("speech", "Kokoro: " + error);
            if (_starting is { Task.IsCompleted: false } s) s.TrySetResult(error);
            if (o["id"] is JsonValue idv && idv.TryGetValue<long>(out var failed))
                lock (_gate) { _expected.Remove(failed); if (_files.Remove(failed, out var f)) f.TrySetException(new InvalidOperationException("Kokoro: " + error)); }
            return;
        }
        if (o["wav"]?.GetValue<string>() is { } wav && o["id"] is JsonValue v && v.TryGetValue<long>(out var id))
        {
            lock (_gate)
            {
                if (_files.Remove(id, out var file)) { file.TrySetResult(wav); return; }
                if (!_expected.Remove(id, out var volume)) { TryDelete(wav); return; } // stopped since
                _ready.Enqueue(new Clip(id, wav, volume));
                _playing ??= Task.Run(PlayLoopAsync);
            }
        }
    }

    private void OnHelperExit(int code)
    {
        var error = _helper?.Errors is { Length: > 0 } e ? JsonLinesProcess.LastLines(e) : $"The Kokoro helper stopped (exit code {code}).";
        _starting?.TrySetResult(error);
        lock (_gate) { _helper = null; _expected.Clear(); _targets.Clear(); }
        if (State != SpeechState.Off && Engine.IsKokoro) SetState(SpeechState.Off);
    }

    /// <summary>AVAMUX_SPEECH_PLAYER replaces the players, tried in turn (tests set it to programs that play nothing; separate several with the path separator).</summary>
    private static string[] Players => Environment.GetEnvironmentVariable("AVAMUX_SPEECH_PLAYER") is { Length: > 0 } custom ? custom.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        : OperatingSystem.IsMacOS() ? ["afplay"] : OperatingSystem.IsWindows() ? ["powershell"] : ["pw-play", "paplay", "aplay"];

    private async Task PlayLoopAsync()
    {
        while (true)
        {
            Clip next;
            string? target;
            long generation;
            lock (_gate)
            {
                if (_ready.Count == 0)
                {
                    _playing = null;
                    if (_expected.Count == 0 && State == SpeechState.Speaking) SetState(SpeechState.Ready);
                    ResetIdle();
                    return;
                }
                next = _ready.Dequeue();
                _targets.Remove(next.Id, out target);
                // Read with the file, under the lock Stop() moves the generation in: a Stop() after this is seen as one.
                generation = Interlocked.Read(ref _generation);
            }
            BeforePlay?.Invoke();
            if (next.Direct is { } direct) await SayDirectAsync(direct, generation);
            else if (next.Pcm is { } pcm)
            {
                try { await PlayStreamAsync(next.Id, pcm, next.Rate, next.Volume, generation, target); }
                finally { next.Response?.Dispose(); }
            }
            else
            {
                await PlayAsync(next.Wav!, next.Volume, generation, target);
                TryDelete(next.Wav!);
            }
        }
    }

    /// <summary>Plays a file with the first player that works. Stopped meanwhile (<paramref name="generation"/> moved on): no other player is tried.</summary>
    private async Task PlayAsync(string wav, double volume, long generation, string? target = null)
    {
        bool Stopped() => Interlocked.Read(ref _generation) != generation;
        volume = Math.Clamp(volume, 0, 1);
        var v = volume.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        foreach (var exe in Players)
        {
            var args = exe switch
            {
                "pw-play" when target is not null => new[] { "--volume=" + v, "--target=" + target, wav },
                "paplay" when target is not null => ["--volume=" + (int)(65536 * volume), "--device=" + target, wav],
                "pw-play" => ["--volume=" + v, wav], "paplay" => ["--volume=" + (int)(65536 * volume), wav], "afplay" => ["-v", v, wav], "aplay" => ["-q", wav],
                "powershell" => ["-NoProfile", "-NonInteractive", "-Command", "(New-Object Media.SoundPlayer $env:AVAMUX_WAV).PlaySync()"], _ => [wav],
            };
            try
            {
                var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
                foreach (var a in args) psi.ArgumentList.Add(a);
                psi.Environment["AVAMUX_WAV"] = wav;
                if (target is not null) psi.Environment["AVAMUX_SPEECH_TARGET"] = target;
                if (Stopped()) return;
                var p = Process.Start(psi);
                if (p is null) continue;
                lock (_gate) _player = p;
                // Stop() kills the player it finds; one started just as it ran is stopped here.
                if (Stopped()) try { p.Kill(); } catch { }
                await p.WaitForExitAsync();
                lock (_gate) _player = null;
                Played?.Invoke(wav);
                var ok = p.ExitCode == 0;
                p.Dispose();
                // A player that was killed by Stop() did not fail: trying the next one would say the sentence again.
                if (ok || Stopped()) return;
            }
            catch (System.ComponentModel.Win32Exception) { /* not installed: try the next */ }
        }
    }

    /// <summary>
    /// Plays a speech server's raw 16-bit mono PCM while it arrives, through the first player that reads it from stdin
    /// (pw-play/pw-cat, paplay, aplay; any player by those names, so tests can stand in for one). With none of those
    /// (macOS, Windows), it is read whole into a WAV file and played as one. Stop() kills the player and ends the read.
    /// </summary>
    private async Task PlayStreamAsync(long id, Stream pcm, int rate, double volume, long generation, string? target)
    {
        bool Stopped() => Interlocked.Read(ref _generation) != generation;
        CancellationToken stop;
        lock (_gate) stop = _posting.Token;
        volume = Math.Clamp(volume, 0, 1);
        var v = volume.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        var r = rate.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var exe in Players)
        {
            if (Stopped()) return;
            string[]? args = Path.GetFileName(exe) switch
            {
                "pw-play" or "pw-cat" => ["--raw", "--rate=" + r, "--channels=1", "--format=s16", "--volume=" + v, .. target is null ? Array.Empty<string>() : ["--target=" + target], "-"],
                "paplay" => ["--raw", "--rate=" + r, "--channels=1", "--format=s16le", "--volume=" + (int)(65536 * volume), .. target is null ? Array.Empty<string>() : ["--device=" + target]],
                "aplay" => ["-q", "-t", "raw", "-f", "S16_LE", "-r", r, "-c", "1", "-"],
                _ => null,
            };
            if (args is null) break; // not one that streams: the whole sentence as a file, below
            Process? p = null;
            try
            {
                var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
                foreach (var a in args) psi.ArgumentList.Add(a);
                if (target is not null) psi.Environment["AVAMUX_SPEECH_TARGET"] = target;
                p = Process.Start(psi);
                if (p is null) continue;
                _ = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
                _ = p.StandardError.ReadToEndAsync(CancellationToken.None);
                lock (_gate) _player = p;
                if (Stopped()) try { p.Kill(); } catch { }
                try { await pcm.CopyToAsync(p.StandardInput.BaseStream, 8192, stop); }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException) { /* stopped, the player ended, or the server did */ }
                try { p.StandardInput.Close(); } catch (IOException) { }
                await p.WaitForExitAsync();
                lock (_gate) if (_player == p) _player = null;
                Played?.Invoke($"pcm:{id}");
                return;
            }
            catch (System.ComponentModel.Win32Exception) { /* not installed: try the next */ }
            finally { p?.Dispose(); }
        }
        if (Stopped()) return;
        var wav = Path.Combine(OutDir, $"{id}.wav");
        try
        {
            using var buffer = new MemoryStream();
            await pcm.CopyToAsync(buffer, stop);
            Directory.CreateDirectory(OutDir);
            Wav.WritePcm16(wav, buffer.ToArray(), rate);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException) { TryDelete(wav); return; }
        await PlayAsync(wav, volume, generation, target);
        TryDelete(wav);
    }

    /// <summary>An engine that speaks by itself saying a sentence (as a player plays one: Stop() kills it).</summary>
    private async Task SayDirectAsync(ProcessStartInfo psi, long generation)
    {
        bool Stopped() => Interlocked.Read(ref _generation) != generation;
        if (Stopped()) return;
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return;
            p.StandardInput.Close();
            lock (_gate) _player = p;
            if (Stopped()) try { p.Kill(); } catch { }
            await p.WaitForExitAsync();
            lock (_gate) _player = null;
            if (Stopped())
                // Killing spd-say does not stop speech-dispatcher saying what it was given.
                try { using var cancel = Process.Start(new ProcessStartInfo(psi.FileName, "-C") { UseShellExecute = false, CreateNoWindow = true }); } catch { }
            else if (p.ExitCode != 0) Log.Warn("speech", $"{Path.GetFileName(psi.FileName)} failed (exit code {p.ExitCode}): {JsonLinesProcess.LastLines(await p.StandardError.ReadToEndAsync())}");
        }
        catch (Exception ex) { LastError = ex.Message; Log.Warn("speech", "Could not speak: " + ex.Message); }
    }

    /// <summary>Says the sentences given to a program engine, one at a time and in order, each into a WAV file for the play loop.</summary>
    private async Task WriteLoopAsync()
    {
        await foreach (var line in _lines.Reader.ReadAllAsync())
        {
            if (line.Generation != Interlocked.Read(ref _generation)) continue; // stopped since
            if (line.Fallback is not null) { await OwnServerLineAsync(line); continue; }
            // The engine may still be starting (a speech server loading its model): the sentence waits for it.
            Task<string?>? starting;
            lock (_gate) starting = _engineStart;
            if (starting is not null) await starting;
            var exe = line.Engine.Path;
            if (!_engineReady || exe is null && !line.Engine.IsServer)
            {
                lock (_gate)
                {
                    _expected.Remove(line.Id);
                    if (_expected.Count == 0 && _ready.Count == 0 && _playing is null && State == SpeechState.Speaking) SetState(SpeechState.Ready);
                }
                continue;
            }
            var wav = Path.Combine(OutDir, $"{line.Id}.wav");
            if (line.Engine.IsServer)
            {
                CancellationToken stop;
                lock (_gate) stop = _posting.Token;
                if (line.Engine.Streams)
                {
                    if (line.Generation == Interlocked.Read(ref _generation) && await StreamAsync(line, stop) is { } error) Arrived(line, wav, error);
                    continue;
                }
                var failed = line.Generation != Interlocked.Read(ref _generation) ? null : await PostAsync(line.Engine, line.Text, line.Voice, line.Speed, wav, stop);
                Arrived(line, wav, failed);
                continue;
            }
            var psi = line.Engine.Command!(new SpeechJob(exe!, line.Text, line.Voice, line.Speed, line.Volume, wav));
            if (line.Engine.SpeaksItself)
            {
                lock (_gate)
                {
                    if (!_expected.Remove(line.Id)) continue;
                    _ready.Enqueue(new Clip(line.Id, null, line.Volume, psi));
                    _playing ??= Task.Run(PlayLoopAsync);
                }
                continue;
            }
            Arrived(line, wav, await RunAsync(line.Engine, psi, line.Text, line.Generation));
        }
    }

    /// <summary>
    /// A sentence whose voice named its own speech server: said by it when it is ready (streamed when it streams), else by
    /// the engine set in the voice's Fallback while the server is started for the next one; one it fails is said that way too.
    /// </summary>
    private async Task OwnServerLineAsync(Line line)
    {
        bool ready;
        // While a sentence before it is still being made in the fallback voice, this one is too: the server's would come first.
        lock (_gate)
        {
            _fellBack.RemoveWhere(id => !_expected.ContainsKey(id));
            ready = _serversReady.Contains(line.Engine.Id) && _fellBack.Count == 0;
        }
        if (!ready)
        {
            _ = StartServerAsync(line.Engine);
            await FallbackAsync(line);
            return;
        }
        CancellationToken stop;
        lock (_gate) stop = _posting.Token;
        string? error;
        if (line.Engine.Streams) error = await StreamAsync(line, stop);
        else
        {
            var wav = Path.Combine(OutDir, $"{line.Id}.wav");
            error = await PostAsync(line.Engine, line.Text, line.Voice, line.Speed, wav, stop);
            if (error is null) { Arrived(line, wav, null); return; }
            TryDelete(wav);
        }
        if (error is null || line.Generation != Interlocked.Read(ref _generation)) return;
        lock (_gate) _serversReady.Remove(line.Engine.Id);
        LastError = error;
        Log.Warn("speech", $"{error} Said with {Engine.Name} instead.");
        await FallbackAsync(line);
    }

    [GeneratedRegex(@"<[a-z_]+>", RegexOptions.IgnoreCase)]
    private static partial Regex SoundTag();

    /// <summary>A sentence its own speech server can't say, said by the engine set (Kokoro) in the voice's Fallback, its sound tags left out.</summary>
    private async Task FallbackAsync(Line line)
    {
        lock (_gate) _fellBack.Add(line.Id);
        var text = Regex.Replace(SoundTag().Replace(line.Text, " "), @"\s{2,}", " ").Trim();
        if (Engine.IsKokoro && text.Any(char.IsLetterOrDigit) && (_helper is { HasExited: false } || await StartKokoroAsync() is null)
            && _helper is { } helper && line.Generation == Interlocked.Read(ref _generation))
        {
            var fallback = line.Fallback ?? new SpeechVoice();
            await helper.SendAsync(new JsonObject { ["say"] = text, ["id"] = line.Id, ["voice"] = VoiceFor(Engine, fallback.Voice), ["speed"] = fallback.Speed ?? Settings.Speed });
            return;
        }
        lock (_gate)
        {
            _expected.Remove(line.Id);
            if (_expected.Count == 0 && _ready.Count == 0 && _playing is null && State == SpeechState.Speaking) SetState(SpeechState.Ready);
        }
    }

    /// <summary>Gets a speech server a voice named ready (started under AI Workloads if it isn't running), once at a time. Returns an error, or null.</summary>
    private Task<string?> StartServerAsync(SpeechEngine engine)
    {
        lock (_gate)
        {
            if (_serverStarts.TryGetValue(engine.Id, out var running)) return running;
            var start = Run();
            if (!start.IsCompleted) _serverStarts[engine.Id] = start;
            return start;
        }

        async Task<string?> Run()
        {
            await Task.Yield();
            bool wasReady;
            lock (_gate) wasReady = _serversReady.Contains(engine.Id);
            string? error;
            try
            {
                await VoicesAsync(engine.Id);
                error = ProblemsOf(engine.Id) is { Count: > 0 } problems ? string.Join("\n", problems) : await EnsureServerAsync(engine, CancellationToken.None, quiet: true);
            }
            catch (Exception ex) { error = ex.Message; }
            lock (_gate)
            {
                _serverStarts.Remove(engine.Id);
                if (error is null) _serversReady.Add(engine.Id); else _serversReady.Remove(engine.Id);
            }
            if (error is null && engine.Server is { } profile) _app.Workloads.Touch(profile); // wanted: not stopped as idle
            if (error is not null) { LastError = error; Log.Warn("speech", $"{engine.Name}: {error}"); }
            else if (!wasReady) Log.Info("speech", $"{engine.Name} is ready to speak.");
            Changed?.Invoke();
            return error;
        }
    }

    /// <summary>
    /// Gets an engine ready ahead of what it will say: a speech server a plugin's voice names (started under AI Workloads
    /// if it isn't running, and kept from being stopped as idle: a plugin warms it now and then while it is wanted), or
    /// the engine set. Returns an error, or null.
    /// </summary>
    public Task<string?> WarmAsync(string? engineId = null)
    {
        if (!Settings.Enabled) return Task.FromResult<string?>("Speech is switched off (speech.enabled).");
        if (engineId is { Length: > 0 } && !string.Equals(engineId, Engine.Id, StringComparison.OrdinalIgnoreCase))
            return EngineOf(engineId) is { IsServer: true } server ? StartServerAsync(server)
                : Task.FromResult<string?>($"'{engineId}' is not a speech server under AI Workloads.");
        return StartAsync();
    }

    /// <summary>Whether a speech server a voice named is ready to speak (<see cref="WarmAsync"/>).</summary>
    public bool ServerReady(string engineId) { lock (_gate) return _serversReady.Contains(engineId); }

    /// <summary>Asks a speech server that streams for a sentence as raw PCM and puts it in the play queue as soon as it
    /// starts arriving. Returns an error, or null (also when stopped meanwhile).</summary>
    private async Task<string?> StreamAsync(Line line, CancellationToken ct)
    {
        var engine = line.Engine;
        var body = new JsonObject { ["model"] = "tts-1", ["input"] = line.Text, ["speed"] = line.Speed, ["response_format"] = "pcm" };
        if (line.Voice.Length > 0) body["voice"] = AiService.ExpandHome(line.Voice);
        HttpResponseMessage? response = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, engine.Url!.TrimEnd('/') + "/v1/audio/speech")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                var said = ServerError(await response.Content.ReadAsStringAsync(ct), response.StatusCode);
                response.Dispose();
                return $"{engine.Name} said: {said}";
            }
            if (engine.Server is { } id) _app.Workloads.Touch(id); // in use: not stopped as idle
            var rate = response.Headers.TryGetValues("X-Sample-Rate", out var rates) && int.TryParse(rates.FirstOrDefault(), out var r) && r > 0 ? r : 24000;
            var pcm = await response.Content.ReadAsStreamAsync(ct);
            lock (_gate)
            {
                if (!_expected.Remove(line.Id, out var volume)) { response.Dispose(); return null; } // stopped since
                _ready.Enqueue(new Clip(line.Id, null, volume) { Pcm = pcm, Rate = rate, Response = response });
                _playing ??= Task.Run(PlayLoopAsync);
            }
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { response?.Dispose(); return null; }
        catch (TaskCanceledException) { response?.Dispose(); return $"{engine.Name} took too long."; }
        catch (HttpRequestException ex)
        {
            response?.Dispose();
            NotReady(engine);
            return $"{engine.Name} did not answer at {engine.Url}: {ex.Message}";
        }
    }

    /// <summary>A speech server stopped answering: started again the next time.</summary>
    private void NotReady(SpeechEngine engine)
    {
        lock (_gate)
        {
            if (string.Equals(engine.Id, Engine.Id, StringComparison.OrdinalIgnoreCase)) _engineReady = false;
            else _serversReady.Remove(engine.Id);
        }
    }

    /// <summary>A sentence's file is written (or failed): into the play queue, unless stopped since.</summary>
    private void Arrived(Line line, string wav, string? error)
    {
        lock (_gate)
        {
            if (error is not null || !File.Exists(wav))
            {
                _expected.Remove(line.Id);
                if (error is not null) { LastError = error; Log.Warn("speech", $"{line.Engine.Name}: {error}"); }
                if (_expected.Count == 0 && _ready.Count == 0 && _playing is null && State == SpeechState.Speaking) SetState(SpeechState.Ready);
                TryDelete(wav);
                return;
            }
            if (!_expected.Remove(line.Id, out var volume)) { TryDelete(wav); return; } // stopped since
            _ready.Enqueue(new Clip(line.Id, wav, volume));
            _playing ??= Task.Run(PlayLoopAsync);
        }
    }

    // ---- speech servers ----

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };
    /// <summary>Cancelled by Stop: what is being asked of a speech server.</summary>
    private CancellationTokenSource _posting = new();

    /// <summary>Whether a speech server answers and is ready: its /health (which says 503 while the model loads), else its /v1/models.</summary>
    private static async Task<bool> AnswersAsync(string url, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using (var health = await Http.GetAsync(url.TrimEnd('/') + "/health", cts.Token))
            {
                if (health.StatusCode != System.Net.HttpStatusCode.NotFound) return health.IsSuccessStatusCode && !IsWebPage(health);
            }
            using var models = await Http.GetAsync(url.TrimEnd('/') + "/v1/models", cts.Token);
            return models.IsSuccessStatusCode && !IsWebPage(models);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { ct.ThrowIfCancellationRequested(); return false; }
    }

    private static bool IsWebPage(HttpResponseMessage r) => r.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml";

    /// <summary>
    /// Gets a speech server going: nothing to do when it answers; else it is started under AI Workloads, but only when
    /// that stops nothing else (a chat model on the card) and no game is using the card. Returns an error, or null.
    /// </summary>
    private async Task<string?> EnsureServerAsync(SpeechEngine engine, CancellationToken ct, bool quiet = false)
    {
        if (engine.Url is not { } url) return $"{engine.Name} has no address to speak to.";
        if (await AnswersAsync(url, ct)) return null;
        var workloads = _app.Workloads;
        if (workloads.Profile(engine.Server!) is not { } profile) return $"speech.engine: the AI Workloads profile '{engine.Server}' is not there any more.";
        if (profile.Kind == WorkloadProfile.Api) return $"{engine.Name} does not answer at {url}.";
        const string Else = "Start it under AI Workloads, or choose another engine under Settings → Speech.";
        if (profile.Group.Length > 0 && await workloads.GameOnCardAsync(ct: ct) is { } game) return $"{engine.Name} is not running, and {game} is using the card. {Else}";
        var check = await workloads.CheckStartAsync(profile.Id, ct);
        if (check.Conflicts.Count > 0)
            return $"{engine.Name} is not running, and starting it would stop {string.Join(", ", check.Conflicts.Select(c => c.Info.Name))}. {Else}";
        Log.Info("speech", $"Starting {engine.Name} to speak.");
        if (!quiet) SetState(SpeechState.Starting); // a voice's own server starts while the engine set speaks
        try { await workloads.StartAsync(profile.Id, new StartOptions { StopOthers = false }, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return $"{engine.Name} could not be started: {ex.Message}"; }
        // Running, but perhaps still loading its model.
        var watch = Stopwatch.StartNew();
        while (!await AnswersAsync(url, ct))
        {
            if (watch.Elapsed > TimeSpan.FromMinutes(Math.Max(1, profile.StartMinutes))) return $"{engine.Name} started but does not answer.";
            await Task.Delay(1000, ct);
        }
        await VoicesAsync(engine.Id, again: true, ct: ct); // its own voices, now that it can say
        return null;
    }

    /// <summary>A speech server's voices: its own (when it answers and lists them), then the voice clips found for it.</summary>
    private async Task<List<SpeechVoiceInfo>> ServerVoicesAsync(SpeechEngine engine, CancellationToken ct)
    {
        var voices = new List<SpeechVoiceInfo>();
        if (engine.Url is { } url)
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3));
                using var r = await Http.GetAsync(url.TrimEnd('/') + "/v1/audio/voices", cts.Token);
                if (r.IsSuccessStatusCode && !IsWebPage(r)) voices.AddRange(SpeechEngines.ParseServerVoices(await r.Content.ReadAsStringAsync(cts.Token)));
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { ct.ThrowIfCancellationRequested(); }
        var model = engine.Server is { } id ? _app.Workloads?.Profile(id)?.Model ?? "" : "";
        voices.AddRange(SpeechEngines.VoiceClips(model, [VoicesDir]));
        return voices;
    }

    /// <summary>Asks a speech server to say text into a WAV file (OpenAI's <c>/v1/audio/speech</c>). Returns an error, or null (also when stopped meanwhile).</summary>
    private async Task<string?> PostAsync(SpeechEngine engine, string text, string voice, double speed, string wav, CancellationToken ct)
    {
        var body = new JsonObject { ["model"] = "tts-1", ["input"] = text, ["speed"] = speed, ["response_format"] = "wav" };
        if (voice.Length > 0) body["voice"] = AiService.ExpandHome(voice);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(wav)!);
            using var response = await Http.PostAsync(engine.Url!.TrimEnd('/') + "/v1/audio/speech", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), ct);
            if (!response.IsSuccessStatusCode) return $"{engine.Name} said: {ServerError(await response.Content.ReadAsStringAsync(ct), response.StatusCode)}";
            await using (var file = File.Create(wav)) await response.Content.CopyToAsync(file, ct);
            if (engine.Server is { } id) _app.Workloads.Touch(id); // in use: not stopped as idle
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { TryDelete(wav); return null; }
        catch (TaskCanceledException) { TryDelete(wav); return $"{engine.Name} took too long."; }
        catch (HttpRequestException ex)
        {
            NotReady(engine); // stopped since: started again the next time
            return $"{engine.Name} did not answer at {engine.Url}: {ex.Message}";
        }
    }

    /// <summary>What a server's error says: FastAPI's <c>{"detail": …}</c>, OpenAI's <c>{"error": {"message": …}}</c>, or the text.</summary>
    internal static string ServerError(string body, System.Net.HttpStatusCode status)
    {
        try
        {
            if (JsonNode.Parse(body) is JsonObject o && (o["detail"] ?? (o["error"] as JsonObject)?["message"] ?? o["error"] ?? o["message"]) is { } m)
                return m is JsonValue ? m.ToString() : m.ToJsonString();
        }
        catch (System.Text.Json.JsonException) { }
        var text = body.Trim();
        return text.Length == 0 ? $"{(int)status} {status}" : text.Length > 300 ? text[..300] + "…" : text;
    }

    /// <summary>Runs an engine's program (the text on its stdin, for those that read it there). Returns an error, or null.</summary>
    private async Task<string?> RunAsync(SpeechEngine engine, ProcessStartInfo psi, string text, long? generation = null, CancellationToken ct = default)
    {
        try
        {
            Directory.CreateDirectory(OutDir);
            using var p = Process.Start(psi) ?? throw new InvalidOperationException($"{engine.Program} did not start.");
            lock (_gate) _synth = p;
            var errors = p.StandardError.ReadToEndAsync(CancellationToken.None);
            _ = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
            try
            {
                if (SpeechEngines.TextOnStdin(engine)) await p.StandardInput.WriteAsync(text);
                p.StandardInput.Close();
            }
            catch (IOException) { /* it ended early: its exit code says why */ }
            try { await p.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromMinutes(2), ct); }
            catch { try { p.Kill(true); } catch { } throw; }
            lock (_gate) if (_synth == p) _synth = null;
            if (generation is { } g && g != Interlocked.Read(ref _generation)) return null;
            return p.ExitCode == 0 ? null : $"{Path.GetFileName(psi.FileName)} failed (exit code {p.ExitCode}): {JsonLinesProcess.LastLines(await errors)}";
        }
        catch (TimeoutException) { return $"{engine.Name} took too long."; }
        catch (System.ComponentModel.Win32Exception ex) { return $"{engine.Name} could not be started: {ex.Message}"; }
    }

    private static void TryDelete(string file) { try { File.Delete(file); } catch { } }

    private void ResetIdle()
    {
        var minutes = Settings.Kokoro.IdleMinutes;
        if (minutes <= 0 || Volatile.Read(ref _holds) > 0) { _idle?.Dispose(); _idle = null; return; }
        (_idle ??= new Timer(_ => { if (State == SpeechState.Ready && Volatile.Read(ref _holds) == 0) { Log.Info("speech", "Kokoro idle: unloading the model."); _ = ShutdownAsync(); } }))
            .Change(TimeSpan.FromMinutes(minutes), Timeout.InfiniteTimeSpan);
    }

    private int _holds;

    /// <summary>
    /// Keeps the model loaded, not unloaded when idle, until the result is disposed: for something that will speak
    /// again soon and should not wait for the model to load (a voice companion while a game runs). It does not start
    /// Kokoro; <see cref="StartAsync"/> does.
    /// </summary>
    public IDisposable KeepLoaded()
    {
        Interlocked.Increment(ref _holds);
        _idle?.Dispose(); _idle = null;
        return new Hold(this);
    }

    private sealed class Hold(SpeechService owner) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 1) return;
            if (Interlocked.Decrement(ref owner._holds) == 0 && owner.State is SpeechState.Ready) owner.ResetIdle();
        }
    }

    /// <summary>Whether something holds the model loaded (<see cref="KeepLoaded"/>).</summary>
    public bool HeldLoaded => Volatile.Read(ref _holds) > 0;

    /// <summary>Speaks text (stopping whatever is being spoken). Needs speech switched on; returns an error, or null.</summary>
    public async Task<string?> SpeakAsync(string text, string? tag = null, SpeechVoice? voice = null)
    {
        Stop();
        var stream = Stream(tag, voice);
        var error = await StartAsync();
        if (error is not null) return error;
        stream.Feed(text);
        stream.Finish();
        return null;
    }

    /// <summary>
    /// Speaks text as it arrives (a reply being written): sentence by sentence, up to a "---" line. The engine is
    /// started if speech is switched on but it is not running (Kokoro unloaded when idle, say): the sentences wait for it.
    /// </summary>
    public Spoken Stream(string? tag = null, SpeechVoice? voice = null)
    {
        var spoken = new Spoken(this, Interlocked.Read(ref _generation), tag, voice);
        if (Settings.Enabled && !Running) _ = StartAsync();
        return spoken;
    }

    internal void Say(long generation, string sentence, string? tag, SpeechVoice? voice = null)
    {
        if (generation != Interlocked.Read(ref _generation)) return;
        var engine = Engine;
        var helper = _helper;
        // A voice that names its own speech server speaks with it (or, until it is ready, its fallback with the engine set).
        var own = voice?.Engine is { Length: > 0 } named && !string.Equals(named, engine.Id, StringComparison.OrdinalIgnoreCase)
            && EngineOf(named) is { IsServer: true, Missing: false } server ? server : null;
        if (own is null && (engine.IsKokoro ? helper is null || helper.HasExited : !_engineReady && _engineStart is null)) return;
        var id = Interlocked.Increment(ref _next);
        var s = Settings;
        var volume = voice?.Volume ?? s.Volume;
        lock (_gate)
        {
            _expected[id] = volume;
            if (voice?.Target is { Length: > 0 } target) _targets[id] = target;
        }
        if (State != SpeechState.Speaking) SetState(SpeechState.Speaking, tag);
        _idle?.Change(Timeout.Infinite, Timeout.Infinite);
        if (own is not null)
        {
            _lines.Writer.TryWrite(new Line(id, generation, own, sentence, VoiceFor(own, voice!.Voice), voice.Speed ?? s.Speed, volume, voice.Fallback ?? new SpeechVoice()));
            lock (_gate) _writing ??= Task.Run(WriteLoopAsync);
            return;
        }
        var name = VoiceFor(engine, voice?.Voice);
        var speed = voice?.Speed ?? s.Speed;
        if (engine.IsKokoro) { _ = helper!.SendAsync(new JsonObject { ["say"] = sentence, ["id"] = id, ["voice"] = name, ["speed"] = speed }); return; }
        _lines.Writer.TryWrite(new Line(id, generation, engine, sentence, name, speed, volume));
        lock (_gate) _writing ??= Task.Run(WriteLoopAsync);
    }

    /// <summary>
    /// Speaks text into a WAV file rather than aloud, with the engine set or the one <paramref name="voice"/> names
    /// (Kokoro a sentence at a time, joined, starting it if it is not running). What is being said aloud meanwhile is
    /// not disturbed. An engine that speaks by itself (speech-dispatcher) cannot.
    /// </summary>
    public async Task SynthesizeAsync(string text, string outFile, SpeechVoice? voice = null, CancellationToken ct = default)
    {
        var engine = voice?.Engine is { Length: > 0 } named ? EngineOf(named) ?? throw new ArgumentException($"There is no speech engine '{named}'.") : Engine;
        if (engine.IsServer)
        {
            if (!Settings.Enabled) throw new InvalidOperationException("Speech is switched off (speech.enabled).");
            await VoicesAsync(engine.Id, ct: ct);
            if (ProblemsOf(engine.Id) is { Count: > 0 } problems) throw new InvalidOperationException(string.Join("\n", problems));
            if (await EnsureServerAsync(engine, ct) is { } notReady) throw new InvalidOperationException(notReady);
            var serverVoice = VoiceFor(engine, voice?.Voice);
            var pieces = new List<string>();
            try
            {
                // A sentence at a time, as they say them best (XTTS cuts off long ones), joined.
                foreach (var sentence in Sentences(Speakable(text)))
                {
                    var piece = Path.Combine(OutDir, $"file-{Interlocked.Increment(ref _next)}.wav");
                    pieces.Add(piece);
                    if (await PostAsync(engine, sentence, serverVoice, voice?.Speed ?? Settings.Speed, piece, ct) is { } error) throw new InvalidOperationException(error);
                    ct.ThrowIfCancellationRequested();
                }
                if (pieces.Count == 0) throw new ArgumentException("There is nothing to say.");
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outFile))!);
                Wav.Join(pieces, outFile);
            }
            finally { foreach (var piece in pieces) TryDelete(piece); }
            return;
        }
        if (!engine.IsKokoro)
        {
            if (engine.SpeaksItself) throw new InvalidOperationException($"{engine.Name} speaks by itself and cannot speak into a file; choose another engine under Settings → Speech.");
            if (!Settings.Enabled) throw new InvalidOperationException("Speech is switched off (speech.enabled).");
            await VoicesAsync(engine.Id, ct: ct);
            if (ProblemsOf(engine.Id) is { Count: > 0 } problems) throw new InvalidOperationException(string.Join("\n", problems));
            var said = Speakable(text).Trim();
            if (!said.Any(char.IsLetterOrDigit)) throw new ArgumentException("There is nothing to say.");
            var full = Path.GetFullPath(outFile);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var psi = engine.Command!(new SpeechJob(engine.Path!, said, VoiceFor(engine, voice?.Voice), voice?.Speed ?? Settings.Speed, voice?.Volume ?? Settings.Volume, full));
            if (await RunAsync(engine, psi, said, ct: ct) is { } error) throw new InvalidOperationException(error);
            if (!File.Exists(full)) throw new InvalidOperationException($"{engine.Name} wrote no file.");
            return;
        }
        if (_helper is not { HasExited: false } && await StartKokoroAsync() is { } problem) throw new InvalidOperationException(problem);
        var helper = _helper ?? throw new InvalidOperationException("Kokoro is not running.");
        var s = Settings;
        var kokoroVoice = VoiceFor(engine, voice?.Voice);
        var parts = new List<string>();
        foreach (var sentence in Sentences(Speakable(text)))
        {
            var id = Interlocked.Increment(ref _next);
            var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate) _files[id] = done;
            await helper.SendAsync(new JsonObject { ["say"] = sentence, ["id"] = id, ["voice"] = kokoroVoice, ["speed"] = voice?.Speed ?? s.Speed });
            try { parts.Add(await done.Task.WaitAsync(TimeSpan.FromMinutes(2), ct)); }
            finally { lock (_gate) _files.Remove(id); }
        }
        if (parts.Count == 0) throw new ArgumentException("There is nothing to say.");
        Wav.Join(parts, outFile);
        foreach (var p in parts) TryDelete(p);
    }

    /// <summary>Text cut into sentences (a long one is cut at commas), as Kokoro says them best.</summary>
    internal static IEnumerable<string> Sentences(string text)
    {
        foreach (var raw in System.Text.RegularExpressions.Regex.Split(text, @"(?<=[.!?…])\s+|\n+"))
        {
            var sentence = raw.Trim();
            if (sentence.Length == 0) continue;
            if (sentence.Length <= 400) { yield return sentence; continue; }
            var current = new System.Text.StringBuilder();
            foreach (var piece in sentence.Split(", "))
            {
                if (current.Length + piece.Length > 380 && current.Length > 0) { yield return current.ToString(); current.Clear(); }
                if (current.Length > 0) current.Append(", ");
                current.Append(piece);
            }
            if (current.Length > 0) yield return current.ToString();
        }
    }

    /// <summary>Stops speaking: what is playing, and what was waiting to be.</summary>
    public void Stop()
    {
        List<string> files;
        lock (_gate)
        {
            // Moved under the lock the play loop takes a file in, so the loop either takes a file before this (and
            // sees the new generation, so it does not play it) or after (and finds the queue empty).
            Interlocked.Increment(ref _generation);
            _expected.Clear();
            _targets.Clear();
            files = _ready.Where(r => r.Wav is not null).Select(r => r.Wav!).ToList();
            foreach (var r in _ready) r.Response?.Dispose();
            _ready.Clear();
            try { _player?.Kill(); } catch { }
            try { _synth?.Kill(); } catch { }
            _posting.Cancel();
            _posting = new CancellationTokenSource();
        }
        foreach (var f in files) TryDelete(f);
        if (_helper is { HasExited: false } h) _ = h.SendAsync(new JsonObject { ["cancel"] = true });
        if (State == SpeechState.Speaking) SetState(SpeechState.Ready);
        ResetIdle();
    }

    /// <summary>Ends the helper and anything playing (speech switched off, its engine or files changed, idle, or avamux quitting).</summary>
    public async Task ShutdownAsync()
    {
        Stop();
        JsonLinesProcess? helper;
        lock (_gate) { helper = _helper; _helper = null; _starting = null; _engineReady = false; }
        _idle?.Dispose(); _idle = null;
        if (helper is not null) { await helper.DisposeAsync(); Log.Info("speech", "Kokoro stopped."); }
        try { if (Directory.Exists(OutDir)) Directory.Delete(OutDir, true); } catch { }
        if (State != SpeechState.Off) SetState(SpeechState.Off);
    }

    /// <summary>The helper's process id while it runs (tests check nothing is left).</summary>
    public int? HelperPid => _helper is { HasExited: false } h ? h.Pid : null;

    public async ValueTask DisposeAsync()
    {
        _app.Config.Changed -= OnConfigChanged;
        await ShutdownAsync();
    }

    // ---- sentences ----

    [GeneratedRegex(@"(?<=[.!?…])[""')\]]*\s+|\n{2,}")]
    private static partial Regex SentenceEnd();

    /// <summary>Markdown made speakable: code blocks out, links as their text, marks gone.</summary>
    public static string Speakable(string text)
    {
        var sb = new StringBuilder();
        var inCode = false;
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("```") || line.StartsWith("~~~")) { inCode = !inCode; continue; }
            if (inCode) continue;
            if (line.StartsWith('|')) continue; // tables do not read well
            line = Regex.Replace(line, @"!\[[^\]]*\]\([^)]*\)", "");
            line = Regex.Replace(line, @"\[([^\]]+)\]\([^)]*\)", "$1");
            line = Regex.Replace(line, @"`([^`]*)`", "$1");
            line = Regex.Replace(line, @"^(#+|>|[-*+]|\d+[.)])\s+", "");
            line = line.Replace("**", "").Replace("__", "").Replace("*", "").Replace("~~", "");
            line = Regex.Replace(line, @"https?://\S+", "a link");
            sb.Append(line).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>Text spoken as it streams in, a sentence at a time.</summary>
    public sealed class Spoken(SpeechService owner, long generation, string? tag, SpeechVoice? voice = null)
    {
        private readonly StringBuilder _buffer = new();
        private int _fed;
        private bool _done;

        /// <summary>The whole text so far (not just what is new): code blocks are only known to be code once they close.</summary>
        public void Update(string fullText)
        {
            if (_done) return;
            var cut = Regex.Match(fullText, @"(^|\n)\s*---+\s*(\n|$)");
            var text = cut.Success ? fullText[..cut.Index] : fullText;
            _buffer.Clear().Append(text);
            Pump(final: cut.Success);
            if (cut.Success) _done = true;
        }

        public void Feed(string fullText) => Update(fullText);

        public void Finish() { if (_done) return; Pump(final: true); _done = true; }

        private void Pump(bool final)
        {
            var speakable = Speakable(_buffer.ToString());
            // Hold back the last, unfinished sentence (and anything inside a code block still open).
            var end = speakable.Length;
            if (!final)
            {
                var last = SentenceEnd().Matches(speakable).LastOrDefault();
                end = last is null ? 0 : last.Index + last.Length;
            }
            if (end <= _fed) return;
            var piece = speakable[_fed..end];
            _fed = end;
            foreach (var sentence in SentenceEnd().Split(piece).Select(x => x.Trim()).Where(x => x.Any(char.IsLetterOrDigit)))
                owner.Say(generation, sentence, tag, voice);
        }
    }
}
