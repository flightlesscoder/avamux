using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using Avamux.Core.Config;

namespace Avamux.Core.Ai;

/// <summary>A voice an engine offers: <see cref="Id"/> is what the setting keeps and the engine is given.</summary>
public sealed record SpeechVoiceInfo(string Id, string Name, string Language = "", string Note = "");

/// <summary>
/// A way of speaking text: Kokoro (avamux's own, run by a Python helper), a program found on this computer (macOS's
/// <c>say</c>, Windows' speech (SAPI), speech-dispatcher, eSpeak NG, Piper, Flite, Pico or Festival), or a speech
/// server under AI Workloads (Chatterbox, XTTS, Kokoro-FastAPI …: anything that answers OpenAI's
/// <c>/v1/audio/speech</c>). Each but speech-dispatcher gives a WAV file per sentence, which avamux plays (at
/// <c>speech.volume</c>), so speaking a reply works the same whichever it is.
/// </summary>
public sealed partial class SpeechEngine
{
    public const string KokoroId = "kokoro";
    /// <summary>What a speech server's engine id starts with: the rest is its AI Workloads profile's id.</summary>
    public const string ServerPrefix = "workload:";

    public required string Id { get; init; }
    public required string Name { get; init; }
    /// <summary>The program it runs (looked for on the PATH); empty for Kokoro.</summary>
    public string Program { get; init; } = "";
    /// <summary>Other names the program goes by (espeak for espeak-ng, piper-tts for piper).</summary>
    public string[] OtherPrograms { get; init; } = [];
    /// <summary>A line for the settings: what it is, how it sounds.</summary>
    public string About { get; init; } = "";
    /// <summary>The voice used when none is set, or the one set is not the engine's.</summary>
    public string DefaultVoice { get; init; } = "";
    /// <summary>Speaks by itself instead of writing a file (speech-dispatcher): avamux cannot set the volume, and it cannot speak into a file.</summary>
    public bool SpeaksItself { get; init; }
    /// <summary>The systems it runs on (null: wherever its program is found).</summary>
    public Func<bool>? Os { get; init; }

    internal Func<string, CancellationToken, Task<List<SpeechVoiceInfo>>>? ListVoices { get; init; }
    /// <summary>The command that writes <c>wav</c> (or for one that speaks itself, says it); the text is given on stdin when <c>TextOnStdin</c>.</summary>
    internal Func<SpeechJob, ProcessStartInfo>? Command { get; init; }

    /// <summary>Has no voice of its own, so the first one found is used when none is set (Piper, XTTS).</summary>
    public bool NeedsVoice { get; init; }
    /// <summary>A speech server's AI Workloads profile id (null for the others).</summary>
    public string? Server { get; init; }
    /// <summary>Where a speech server answers.</summary>
    public string? Url { get; init; }
    /// <summary>A speech server whose profile is gone (or hidden), still set as the engine.</summary>
    public bool Missing { get; init; }
    /// <summary>A speech server that streams raw PCM as it speaks (its profile's SpeechStream): played as it arrives.</summary>
    public bool Streams { get; init; }

    public bool IsKokoro => Id == KokoroId;
    public bool IsServer => Server is not null;

    /// <summary>Where its program is, or null when it is not installed (Kokoro: its Python; a speech server: none).</summary>
    public string? Path => IsKokoro || IsServer ? null : SpeechEngines.Find(Program, OtherPrograms);

    /// <summary>Where it is: its program, or a speech server's address.</summary>
    public string? Where => IsServer ? Url : Path;

    public override string ToString() => Name;
}

/// <summary>What one run of an engine's program is asked for.</summary>
internal sealed record SpeechJob(string Program, string Text, string Voice, double Speed, double Volume, string Wav);

/// <summary>The engines avamux knows, which are on this computer, and their voices.</summary>
public static partial class SpeechEngines
{
    /// <summary>Folders searched for programs instead of the PATH (tests).</summary>
    internal static string? SearchPath { get; set; }

    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static readonly IReadOnlyList<SpeechEngine> All =
    [
        new()
        {
            Id = SpeechEngine.KokoroId, Name = "Kokoro", DefaultVoice = "af_nova",
            About = "Natural voices from a small local model (kokoro-onnx), run by avamux. Needs its Python and model files (below).",
        },
        new()
        {
            Id = "say", Name = "macOS speech (say)", Program = "say", Os = OperatingSystem.IsMacOS,
            About = "The Mac's own voices, including Enhanced and Premium ones you download in System Settings → Accessibility → Spoken Content.",
            ListVoices = (exe, ct) => VoicesFromAsync(exe, ["-v", "?"], ParseSay, ct),
            Command = j => Psi(j.Program, j.Voice.Length > 0 ? ["-v", j.Voice] : [], ["-r", Num(Math.Round(175 * j.Speed)), "-o", j.Wav, "--file-format=WAVE", "--data-format=LEI16@22050", "-f", "-"]),
        },
        new()
        {
            Id = "sapi", Name = "Windows speech (SAPI)", Program = "powershell", OtherPrograms = ["powershell.exe", "pwsh"], Os = OperatingSystem.IsWindows,
            About = "Windows' installed voices (Settings → Time & language → Speech adds more).",
            ListVoices = (exe, ct) => VoicesFromAsync(exe, ["-NoProfile", "-NonInteractive", "-Command", SapiVoicesScript], ParseSapi, ct),
            Command = j => Psi(j.Program, ["-NoProfile", "-NonInteractive", "-Command", SapiSpeakScript], [],
                ("AVAMUX_VOICE", j.Voice), ("AVAMUX_RATE", Num(Math.Clamp(Math.Round((j.Speed - 1) * 10), -10, 10))), ("AVAMUX_OUT", j.Wav)),
        },
        new()
        {
            Id = "speech-dispatcher", Name = "speech-dispatcher", Program = "spd-say", SpeaksItself = true, Os = () => !OperatingSystem.IsWindows(),
            About = "The desktop's speech service (what screen readers use), with whichever synthesizer it is set up with. It speaks by itself, so avamux's volume does not apply and it cannot speak into a file.",
            ListVoices = (exe, ct) => VoicesFromAsync(exe, ["-L"], ParseSpd, ct),
            Command = j => Psi(j.Program, j.Voice.Length > 0 ? ["-y", j.Voice] : [],
                ["-w", "-r", Num(Math.Clamp(Math.Round((j.Speed - 1) * 100), -100, 100)), "-i", Num(Math.Clamp(Math.Round(j.Volume * 200 - 100), -100, 100)), "--", j.Text]),
        },
        new()
        {
            Id = "espeak-ng", Name = "eSpeak NG", Program = "espeak-ng", OtherPrograms = ["espeak"],
            About = "Small and quick, in a great many languages; robotic.",
            ListVoices = (exe, ct) => VoicesFromAsync(exe, ["--voices"], ParseEspeak, ct),
            Command = j => Psi(j.Program, j.Voice.Length > 0 ? ["-v", j.Voice] : [], ["-s", Num(Math.Round(175 * j.Speed)), "-w", j.Wav, "--stdin"]),
        },
        new()
        {
            Id = "piper", Name = "Piper", Program = "piper", OtherPrograms = ["piper-tts"], NeedsVoice = true,
            About = "Natural neural voices, fast on a CPU. Each voice is an .onnx file with its .onnx.json, kept in ~/.local/share/piper (or a model folder of AI Workloads).",
            ListVoices = (_, ct) => Task.Run(PiperVoices, ct),
            Command = j => Psi(j.Program, ["-m", j.Voice], ["--length_scale", Num(1 / Math.Max(0.1, j.Speed)), "-f", j.Wav]),
        },
        new()
        {
            Id = "flite", Name = "Flite", Program = "flite",
            About = "A small synthesizer with a few English voices.",
            ListVoices = (exe, ct) => VoicesFromAsync(exe, ["-lv"], ParseFlite, ct),
            Command = j => Psi(j.Program, j.Voice.Length > 0 ? ["-voice", j.Voice] : [], ["--setf", "duration_stretch=" + Num(1 / Math.Max(0.1, j.Speed)), "-o", j.Wav, "-t", j.Text]),
        },
        new()
        {
            Id = "pico", Name = "Pico (SVOX)", Program = "pico2wave", DefaultVoice = "en-US",
            About = "Clear, older voices in six languages; its speed cannot be changed.",
            ListVoices = (_, _) => Task.FromResult(new[] { "en-US", "en-GB", "de-DE", "es-ES", "fr-FR", "it-IT" }.Select(l => new SpeechVoiceInfo(l, l, l)).ToList()),
            Command = j => Psi(j.Program, ["-l", j.Voice.Length > 0 ? j.Voice : "en-US"], ["-w", j.Wav, "--", j.Text]),
        },
        new()
        {
            Id = "festival", Name = "Festival", Program = "text2wave",
            About = "The Festival speech system, with the voices installed for it.",
            ListVoices = (_, ct) => Task.Run(FestivalVoices, ct),
            Command = j => Psi(j.Program, FestivalName().IsMatch(j.Voice) ? ["-eval", $"(voice_{j.Voice})"] : [], ["-eval", $"(Parameter.set 'Duration_Stretch {Num(1 / Math.Max(0.1, j.Speed))})", "-o", j.Wav]),
        },
    ];

    /// <summary>The engines that take their text on stdin (the others get it as an argument).</summary>
    internal static bool TextOnStdin(SpeechEngine e) => e.Id is "say" or "sapi" or "espeak-ng" or "piper" or "festival";

    public static SpeechEngine? Get(string id) => All.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Kokoro, then the engines found on this computer (and the one set, even when it is not found, so it can be seen).</summary>
    public static List<SpeechEngine> Found(string? chosen = null) =>
        All.Where(e => e.IsKokoro || (e.Os?.Invoke() ?? true) && e.Path is not null || string.Equals(e.Id, chosen, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>A program on the PATH (and the usual places for user programs), or null.</summary>
    internal static string? Find(string program, IEnumerable<string>? others = null)
    {
        if (program.Length == 0) return null;
        var dirs = (SearchPath ?? Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (SearchPath is null) dirs.AddRange([System.IO.Path.Combine(Home, ".local", "bin"), "/usr/local/bin", "/opt/homebrew/bin"]);
        var exts = OperatingSystem.IsWindows() ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE").Split(';').Prepend("") : [""];
        foreach (var name in new[] { program }.Concat(others ?? []))
            foreach (var dir in dirs)
                foreach (var ext in exts)
                {
                    var file = System.IO.Path.Combine(dir, name + ext);
                    if (File.Exists(file) && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(file) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0))
                        return file;
                }
        return null;
    }

    // ---- voices ----

    /// <summary>Kokoro's voices: the names in its voices file (a zip of af_heart.npy, bm_george.npy …), read without loading the model.</summary>
    internal static List<SpeechVoiceInfo> KokoroVoices(string voicesFile)
    {
        try
        {
            using var zip = ZipFile.OpenRead(AiService.ExpandHome(voicesFile));
            return zip.Entries.Select(e => System.IO.Path.GetFileNameWithoutExtension(e.Name)).Where(n => KokoroVoice().IsMatch(n))
                .Order().Select(n => new SpeechVoiceInfo(n, n, KokoroLanguage(n))).ToList();
        }
        catch { return []; }
    }

    /// <summary>A Festival voice name (it goes into a Scheme expression, so nothing else).</summary>
    [GeneratedRegex("^[A-Za-z0-9_]+$")]
    private static partial Regex FestivalName();

    [GeneratedRegex("^[a-z]{2}_[a-z0-9]+$")]
    internal static partial Regex KokoroVoice();

    /// <summary>A Kokoro voice, or a blend of them by weight ("af_nova*0.75+af_bella*0.25": their styles mixed).</summary>
    [GeneratedRegex(@"^[a-z]{2}_[a-z0-9]+(\*[0-9]*\.?[0-9]+)?(\+[a-z]{2}_[a-z0-9]+(\*[0-9]*\.?[0-9]+)?)*$")]
    internal static partial Regex KokoroBlend();

    private static string KokoroLanguage(string voice) => voice[0] switch
    {
        'a' => "en-US", 'b' => "en-GB", 'e' => "es", 'f' => "fr", 'h' => "hi", 'i' => "it", 'j' => "ja", 'p' => "pt-BR", 'z' => "zh", _ => "",
    } + (voice[1] == 'f' ? ", female" : voice[1] == 'm' ? ", male" : "");

    private static async Task<List<SpeechVoiceInfo>> VoicesFromAsync(string exe, string[] args, Func<string, List<SpeechVoiceInfo>> parse, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"{exe} did not start.");
        var output = p.StandardOutput.ReadToEndAsync(ct);
        _ = p.StandardError.ReadToEndAsync(ct);
        try { await p.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(20), ct); }
        catch (TimeoutException) { try { p.Kill(true); } catch { } throw new TimeoutException($"{System.IO.Path.GetFileName(exe)} took too long to list its voices."); }
        return Sorted(parse(await output));
    }

    /// <summary>The user's own language first, then the better voices (Premium, Enhanced), then by name.</summary>
    private static List<SpeechVoiceInfo> Sorted(List<SpeechVoiceInfo> voices)
    {
        var mine = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        static int Quality(SpeechVoiceInfo v) => v.Note.Contains("Premium", StringComparison.OrdinalIgnoreCase) ? 0 : v.Note.Contains("Enhanced", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
        return voices.DistinctBy(v => v.Id)
            .OrderBy(v => v.Language.StartsWith(mine, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(Quality).ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary><c>say -v '?'</c>: "Ava (Premium)       en_US    # Hello! My name is Ava."</summary>
    internal static List<SpeechVoiceInfo> ParseSay(string text) =>
        text.Split('\n').Select(l => SayLine().Match(l.TrimEnd())).Where(m => m.Success).Select(m =>
        {
            var name = m.Groups["name"].Value.Trim();
            var note = name.Contains("(Premium)", StringComparison.OrdinalIgnoreCase) ? "Premium" : name.Contains("(Enhanced)", StringComparison.OrdinalIgnoreCase) ? "Enhanced" : "";
            return new SpeechVoiceInfo(name, name, m.Groups["lang"].Value.Replace('_', '-'), note);
        }).ToList();

    [GeneratedRegex(@"^(?<name>\S.*?)\s+(?<lang>[a-z]{2,3}[_-][A-Za-z0-9]+)\s+#")]
    private static partial Regex SayLine();

    /// <summary><c>espeak-ng --voices</c>: "Pty Language Age/Gender VoiceName File Other Languages".</summary>
    internal static List<SpeechVoiceInfo> ParseEspeak(string text) =>
        text.Split('\n').Skip(1).Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(c => c.Length >= 4)
            .Select(c => new SpeechVoiceInfo(c[1], $"{c[3].Replace('_', ' ')} ({c[1]})", c[1])).ToList();

    /// <summary><c>spd-say -L</c>: "NAME LANGUAGE VARIANT". eSpeak lists every voice with every variant (thousands): only the plain ones then.</summary>
    internal static List<SpeechVoiceInfo> ParseSpd(string text)
    {
        var rows = text.Split('\n').Skip(1).Select(l => SpdLine().Match(l.TrimEnd())).Where(m => m.Success)
            .Select(m => (Name: m.Groups["name"].Value.Trim(), Lang: m.Groups["lang"].Value, Variant: m.Groups["variant"].Value)).ToList();
        if (rows.Count > 500) rows = rows.Where(r => r.Variant == "none").ToList();
        return rows.Select(r => new SpeechVoiceInfo(r.Name, $"{r.Name} ({r.Lang})", r.Lang)).ToList();
    }

    [GeneratedRegex(@"^\s*(?<name>\S.*?)\s{2,}(?<lang>\S+)\s+(?<variant>\S+)$")]
    private static partial Regex SpdLine();

    /// <summary><c>flite -lv</c>: "Voices available: kal awb_time kal16 awb rms slt".</summary>
    internal static List<SpeechVoiceInfo> ParseFlite(string text) =>
        text.Split(':', 2) is [_, var names] ? names.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(n => new SpeechVoiceInfo(n, n, "en")).ToList() : [];

    /// <summary>The SAPI script's "name\tculture\tgender" lines.</summary>
    internal static List<SpeechVoiceInfo> ParseSapi(string text) =>
        text.Split('\n').Select(l => l.TrimEnd('\r').Split('\t')).Where(c => c.Length >= 2 && c[0].Length > 0)
            .Select(c => new SpeechVoiceInfo(c[0], c[0], c[1], c.Length > 2 ? c[2] : "")).ToList();

    private const string SapiVoicesScript =
        "Add-Type -AssemblyName System.Speech; $s = New-Object System.Speech.Synthesis.SpeechSynthesizer; " +
        "foreach ($v in $s.GetInstalledVoices()) { if ($v.Enabled) { $i = $v.VoiceInfo; Write-Output ($i.Name + \"`t\" + $i.Culture.Name + \"`t\" + $i.Gender) } }";

    // The values come in environment variables and the text on stdin, so nothing in them is read as PowerShell.
    private const string SapiSpeakScript =
        "[Console]::InputEncoding = [Text.Encoding]::UTF8; Add-Type -AssemblyName System.Speech; $s = New-Object System.Speech.Synthesis.SpeechSynthesizer; " +
        "if ($env:AVAMUX_VOICE) { $s.SelectVoice($env:AVAMUX_VOICE) }; $s.Rate = [int]$env:AVAMUX_RATE; $s.SetOutputToWaveFile($env:AVAMUX_OUT); " +
        "$s.Speak([Console]::In.ReadToEnd()); $s.Dispose()";

    // ---- speech servers (AI Workloads) ----

    /// <summary>The audio files taken as voice clips (what a cloning server copies).</summary>
    private static readonly string[] ClipExtensions = [".wav", ".flac", ".mp3", ".ogg"];

    /// <summary>A speech server under AI Workloads as an engine.</summary>
    internal static SpeechEngine ForServer(Workloads.WorkloadProfile p)
    {
        var text = (p.Name + " " + p.ServerType + " " + p.Command + " " + p.Model).ToLowerInvariant();
        return new SpeechEngine
        {
            Id = SpeechEngine.ServerPrefix + p.Id, Name = p.Name, Server = p.Id, Url = p.BaseUrl, Streams = p.SpeechStream,
            About = "A speech server under AI Workloads" + (p.ServerType.Length > 0 ? $" ({p.ServerType})" : "") +
                    ". avamux starts it when something is to be spoken, unless that would stop another workload. Its voices are clips of the voice to copy (or the server's own).",
            // XTTS copies a voice and has none of its own.
            NeedsVoice = text.Contains("xtts"),
        };
    }

    /// <summary>A speech server set as the engine whose profile is not there any more.</summary>
    internal static SpeechEngine MissingServer(string id) => new()
    {
        Id = id, Name = id[SpeechEngine.ServerPrefix.Length..], Server = id[SpeechEngine.ServerPrefix.Length..], Missing = true,
        About = "A speech server under AI Workloads whose profile is not there any more.",
    };

    /// <summary>
    /// Voice clips for a speech server: the audio files in a <c>voices</c> folder beside its model (or in it), and in
    /// the folders given (avamux's own voices folder). The id is the file's path, which the server is given.
    /// </summary>
    internal static List<SpeechVoiceInfo> VoiceClips(string model, IEnumerable<string> more)
    {
        var dirs = new List<string>();
        if (model.Length > 0)
        {
            var m = AiService.ExpandHome(model);
            var dir = Directory.Exists(m) ? m : System.IO.Path.GetDirectoryName(m);
            if (dir is not null)
            {
                dirs.Add(System.IO.Path.Combine(dir, "voices"));
                if (System.IO.Path.GetDirectoryName(dir.TrimEnd(System.IO.Path.DirectorySeparatorChar)) is { } parent) dirs.Add(System.IO.Path.Combine(parent, "voices"));
            }
        }
        dirs.AddRange(more);
        var list = new List<SpeechVoiceInfo>();
        foreach (var dir in dirs.Distinct())
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir).Where(f => ClipExtensions.Contains(System.IO.Path.GetExtension(f).ToLowerInvariant())).Order(StringComparer.OrdinalIgnoreCase))
                if (!list.Any(v => v.Id == file)) list.Add(new SpeechVoiceInfo(file, System.IO.Path.GetFileNameWithoutExtension(file), "", "voice clip"));
        }
        return list;
    }

    /// <summary>A server's own voices from <c>GET /v1/audio/voices</c> (Kokoro-FastAPI's): <c>{"voices": ["af_bella", …]}</c> or objects with an id and name.</summary>
    internal static List<SpeechVoiceInfo> ParseServerVoices(string json)
    {
        var list = new List<SpeechVoiceInfo>();
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(json);
            var items = node switch
            {
                System.Text.Json.Nodes.JsonArray a => a,
                System.Text.Json.Nodes.JsonObject o => o["voices"] as System.Text.Json.Nodes.JsonArray ?? o["data"] as System.Text.Json.Nodes.JsonArray,
                _ => null,
            };
            foreach (var item in items ?? [])
            {
                if (item is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var name) && name.Length > 0) list.Add(new SpeechVoiceInfo(name, name, KokoroVoice().IsMatch(name) ? KokoroLanguage(name) : ""));
                else if (item is System.Text.Json.Nodes.JsonObject o && (o["id"] ?? o["voice_id"] ?? o["name"])?.ToString() is { Length: > 0 } id)
                    list.Add(new SpeechVoiceInfo(id, o["name"]?.ToString() ?? id, o["language"]?.ToString() ?? ""));
            }
        }
        catch (System.Text.Json.JsonException) { }
        return list;
    }

    /// <summary>Folders Piper voices are looked for in (with the AI Workloads model folders, given by the caller).</summary>
    internal static List<string> PiperFolders { get; } =
    [
        System.IO.Path.Combine(Home, ".local", "share", "piper"), System.IO.Path.Combine(Home, ".local", "share", "piper-voices"),
        System.IO.Path.Combine(Home, ".local", "share", "piper-tts"), System.IO.Path.Combine(Home, "piper-voices"),
        "/usr/share/piper-voices", "/usr/local/share/piper-voices", "/usr/share/piper", "/opt/homebrew/share/piper-voices",
    ];

    /// <summary>More folders to look for Piper voices in (AI Workloads' model folders); set by the speech service.</summary>
    internal static Func<IEnumerable<string>> ExtraPiperFolders { get; set; } = () => [];

    /// <summary>Piper voices: .onnx files with their .onnx.json, a few folders deep.</summary>
    internal static List<SpeechVoiceInfo> PiperVoices()
    {
        var found = new List<SpeechVoiceInfo>();
        foreach (var dir in PiperFolders.Concat(ExtraPiperFolders()).Select(AiService.ExpandHome).Distinct().Where(Directory.Exists))
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*.onnx", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true }))
                    if (File.Exists(f + ".json"))
                    {
                        var name = System.IO.Path.GetFileNameWithoutExtension(f);
                        found.Add(new SpeechVoiceInfo(f, name, name.Split('-')[0].Replace('_', '-')));
                    }
            }
            catch { /* unreadable folder */ }
        }
        return Sorted(found);
    }

    private static List<SpeechVoiceInfo> FestivalVoices()
    {
        var found = new List<SpeechVoiceInfo>();
        foreach (var root in new[] { "/usr/share/festival/voices", "/usr/local/share/festival/voices", "/usr/lib/festival/voices" }.Where(Directory.Exists))
            foreach (var lang in Directory.EnumerateDirectories(root))
                foreach (var voice in Directory.EnumerateDirectories(lang))
                    found.Add(new SpeechVoiceInfo(System.IO.Path.GetFileName(voice), System.IO.Path.GetFileName(voice), System.IO.Path.GetFileName(lang)));
        return found;
    }

    // ---- commands ----

    private static string Num(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private static ProcessStartInfo Psi(string exe, IEnumerable<string> first, IEnumerable<string> rest, params (string Key, string Value)[] env)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in first.Concat(rest)) psi.ArgumentList.Add(a);
        foreach (var (k, v) in env) psi.Environment[k] = v;
        return psi;
    }
}
