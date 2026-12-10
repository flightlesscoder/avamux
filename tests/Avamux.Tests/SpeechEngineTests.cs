using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Avamux.Core;
using Avamux.Core.Ai;
using Avamux.Core.Config;
using Avamux.Core.Workloads;

namespace Avamux.Tests;

/// <summary>Speech engines other than Kokoro (stand-in programs), finding them and their voices, and the settings' move from ai.tts.</summary>
[Collection("speech")] // the player and the engines' search path are process-wide
public class SpeechEngineTests
{
    static SpeechEngineTests() => Environment.SetEnvironmentVariable("AVAMUX_SPEECH_PLAYER", "true");

    private static async Task WaitFor(Func<bool> condition, int ms = 15000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (!condition()) { if (DateTime.UtcNow > until) throw new TimeoutException(); await Task.Delay(25); }
    }

    private static string Script(string dir, string name, string body)
    {
        var file = Path.Combine(dir, name);
        File.WriteAllText(file, "#!/bin/sh\n" + body);
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return file;
    }

    /// <summary>A stand-in espeak-ng: lists two voices, and for speech logs its arguments and the text it was given, and writes the -w file.</summary>
    private static string FakeEspeak(string dir, string log) => Script(dir, "espeak-ng", $$"""
        if [ "$1" = "--voices" ]; then
          printf 'Pty Language       Age/Gender VoiceName          File                 Other Languages\n 5  en-gb           --/M      English_(Great_Britain) gmw/en\n 2  en-us           --/M      English_(America)  gmw/en-US\n'
          exit 0
        fi
        out=""; prev=""
        for a in "$@"; do [ "$prev" = "-w" ] && out="$a"; prev="$a"; done
        text=$(cat)
        echo "args $* | $text" >> '{{log}}'
        printf 'RIFF' > "$out"
        """);

    [Fact]
    public void Old_ai_tts_settings_are_read_under_their_new_names_and_moved_when_the_file_is_saved()
    {
        using var box = new Sandbox();
        var file = Path.Combine(box.Paths.HomeDir, AppPaths.ConfigFileName);
        File.WriteAllText(file, """{ "ai": { "chatProvider": "x", "tts": { "enabled": true, "python": "/py", "voice": "bf_emma", "idleMinutes": 3 } } }""");
        using var config = new ConfigService(box.Paths);
        var s = config.Settings.Speech;
        Assert.True(s.Enabled);
        Assert.Equal("/py", s.Kokoro.Python);
        Assert.Equal("bf_emma", s.Voice);
        Assert.Equal(3, s.Kokoro.IdleMinutes);
        Assert.Equal("kokoro", s.Engine);
        Assert.Equal(ConfigScope.Home, config.Describe().Single(v => v.Path == "speech.kokoro.python").Source);

        // An old name still names the setting (as a plugin that switches speech on writes it), and saving moves the rest.
        config.Set("ai.tts.speed", JsonValue.Create(1.3));
        var saved = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        Assert.Null(saved["ai"]?["tts"]);
        Assert.Equal("x", (string?)saved["ai"]?["chatProvider"]);
        Assert.Equal(1.3, (double)saved["speech"]!["speed"]!);
        Assert.Equal("/py", (string?)saved["speech"]!["kokoro"]!["python"]);
        Assert.True((bool)saved["speech"]!["enabled"]!);
        Assert.Equal(1.3, config.Settings.Speech.Speed);
        Assert.Equal("speech.enabled", ConfigService.Canonical("AI.TTS.Enabled"));
    }

    [Fact]
    public void A_new_name_wins_over_an_old_one_in_the_same_file()
    {
        var o = JsonNode.Parse("""{ "ai": { "tts": { "voice": "old" } }, "speech": { "voice": "new" } }""")!.AsObject();
        Assert.True(ConfigService.Migrate(o));
        Assert.Equal("new", (string?)o["speech"]!["voice"]);
        Assert.Null(o["ai"]); // emptied, so gone
    }

    [Fact]
    public void Voice_lists_are_read_from_each_engine()
    {
        var say = SpeechEngines.ParseSay("""
            Alex                en_US    # Most people recognize me by my voice.
            Ava (Premium)       en_US    # Hello! My name is Ava.
            Eddy (English (UK)) en_GB    # Hello! My name is Eddy.
            Zoe (Enhanced)      en_US    # Hello! My name is Zoe.
            """);
        Assert.Equal(["Alex", "Ava (Premium)", "Eddy (English (UK))", "Zoe (Enhanced)"], say.Select(v => v.Id));
        Assert.Equal("Premium", say[1].Note);
        Assert.Equal("Enhanced", say[3].Note);
        Assert.Equal("en-GB", say[2].Language);

        var espeak = SpeechEngines.ParseEspeak("Pty Language       Age/Gender VoiceName          File                 Other Languages\n 5  af              --/M      Afrikaans          gmw/af\n 2  en-gb           --/M      English_(Great_Britain) gmw/en\n");
        Assert.Equal(["af", "en-gb"], espeak.Select(v => v.Id));
        Assert.Equal("English (Great Britain) (en-gb)", espeak[1].Name);

        var spd = "NAME LANGUAGE VARIANT\n" + string.Concat(Enumerable.Range(0, 300).Select(i => $"   Voice{i}    en    none\n   Voice{i}+Max    en    Max\n"));
        Assert.Equal(300, SpeechEngines.ParseSpd(spd).Count); // thousands of variants: the plain voices only
        Assert.Equal(2, SpeechEngines.ParseSpd("NAME LANGUAGE VARIANT\n   Lessac    en-US    none\n   Amy+Joy    en-US    Joy\n").Count);

        Assert.Equal(["kal", "awb", "slt"], SpeechEngines.ParseFlite("Voices available: kal awb slt \n").Select(v => v.Id));
        Assert.Equal("Microsoft Zira Desktop", Assert.Single(SpeechEngines.ParseSapi("Microsoft Zira Desktop\ten-US\tFemale\r\n")).Id);
    }

    [Fact]
    public void Kokoros_voices_are_read_from_its_voices_file_without_loading_the_model()
    {
        using var box = new Sandbox();
        var file = Path.Combine(box.Root, "voices.bin");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
            foreach (var n in new[] { "bm_george.npy", "af_nova.npy", "not-a-voice.npy" }) zip.CreateEntry(n);
        Assert.Equal(["af_nova", "bm_george"], SpeechEngines.KokoroVoices(file).Select(v => v.Id));
        Assert.Empty(SpeechEngines.KokoroVoices(Path.Combine(box.Root, "missing.bin")));
    }

    [Fact]
    public void A_kokoro_voice_can_be_a_blend_of_voices_by_weight()
    {
        foreach (var ok in new[] { "af_nova", "af_nova*0.75+af_bella*0.25", "af_nova+af_bella", "bf_emma*.6+af_nicole*0.4" })
            Assert.Matches(SpeechEngines.KokoroBlend(), ok);
        foreach (var bad in new[] { "af_nova*", "af_nova+", "af nova", "af_nova*-1", "../x", "af_nova;rm" })
            Assert.DoesNotMatch(SpeechEngines.KokoroBlend(), bad);
    }

    [Fact]
    public async Task A_program_engine_says_each_sentence_in_its_voice_and_passes_over_a_voice_it_does_not_have()
    {
        using var box = new Sandbox();
        var bin = Directory.CreateDirectory(Path.Combine(box.Root, "bin")).FullName;
        var log = Path.Combine(box.Root, "espeak.log");
        FakeEspeak(bin, log);
        SpeechEngines.SearchPath = bin;
        try
        {
            await using var app = new AppServices(box.Paths);
            Assert.Equal(["kokoro", "espeak-ng"], SpeechEngines.Found().Select(e => e.Id));
            app.Config.Set("speech.engine", JsonValue.Create("espeak-ng"));
            app.Config.Set("speech.voice", JsonValue.Create("en-gb"));
            app.Config.Set("speech.speed", JsonValue.Create(2));
            Assert.Empty(app.Speech.Problems());
            Assert.Contains("switched off", await app.Speech.SpeakAsync("Hello."));
            app.Config.Set("speech.enabled", JsonValue.Create(true));

            var played = 0;
            app.Speech.Played += _ => Interlocked.Increment(ref played);
            Assert.Null(await app.Speech.SpeakAsync("Hello there. The second one.", "m1"));
            await WaitFor(() => played == 2);
            await WaitFor(() => app.Speech.State == SpeechState.Ready);
            var lines = File.ReadAllLines(log);
            Assert.Equal(2, lines.Length);
            Assert.Contains("-v en-gb -s 350 -w ", lines[0]);
            Assert.EndsWith("| Hello there.", lines[0]); // the text on stdin, not as an argument
            Assert.EndsWith("| The second one.", lines[1]);
            Assert.Equal(["en-gb", "en-us"], app.Speech.Voices.Order());

            // A plugin's Kokoro voice is not eSpeak's: the voice set is used instead.
            File.WriteAllText(log, "");
            Assert.Null(await app.Speech.SpeakAsync("Again.", "m2", new SpeechVoice("bf_emma")));
            await WaitFor(() => File.ReadAllText(log).Length > 0);
            Assert.Contains("-v en-gb ", File.ReadAllText(log));

            // Into a file: the whole text at once.
            var wav = Path.Combine(box.Root, "out", "said.wav");
            await app.Speech.SynthesizeAsync("One. Two.", wav);
            Assert.True(File.Exists(wav));
            Assert.EndsWith("| One. Two.", File.ReadAllLines(log)[^1]);
        }
        finally { SpeechEngines.SearchPath = null; }
    }

    [Fact]
    public async Task Speech_dispatcher_speaks_by_itself_and_cannot_speak_into_a_file()
    {
        using var box = new Sandbox();
        var bin = Directory.CreateDirectory(Path.Combine(box.Root, "bin")).FullName;
        var log = Path.Combine(box.Root, "spd.log");
        Script(bin, "spd-say", $"echo \"$*\" >> '{log}'\n");
        SpeechEngines.SearchPath = bin;
        try
        {
            await using var app = new AppServices(box.Paths);
            app.Config.Set("speech.engine", JsonValue.Create("speech-dispatcher"));
            app.Config.Set("speech.enabled", JsonValue.Create(true));
            app.Config.Set("speech.speed", JsonValue.Create(1.5));
            Assert.Null(await app.Speech.SpeakAsync("-not an option. Second.", "m1"));
            await WaitFor(() => File.Exists(log) && File.ReadAllLines(log).Length >= 3);
            // Its voices are listed first; then each sentence after "--", so one that starts with a dash is not taken for an option.
            Assert.Equal(["-L", "-w -r 50 -i 70 -- -not an option.", "-w -r 50 -i 70 -- Second."], File.ReadAllLines(log));
            var e = await Assert.ThrowsAsync<InvalidOperationException>(() => app.Speech.SynthesizeAsync("Hi.", Path.Combine(box.Root, "x.wav")));
            Assert.Contains("speaks by itself", e.Message);
        }
        finally { SpeechEngines.SearchPath = null; }
    }

    [Fact]
    public async Task An_engine_that_is_not_here_says_so()
    {
        using var box = new Sandbox();
        SpeechEngines.SearchPath = box.Root;
        try
        {
            await using var app = new AppServices(box.Paths);
            app.Config.Set("speech.engine", JsonValue.Create("flite"));
            Assert.Contains("was not found", Assert.Single(app.Speech.Problems()));
            Assert.Contains(SpeechEngines.Found("flite"), e => e.Id == "flite"); // the one set is listed, to be seen
            Assert.DoesNotContain(SpeechEngines.Found(), e => e.Id == "flite");
        }
        finally { SpeechEngines.SearchPath = null; }
    }

    // ---- speech servers under AI Workloads ----

    /// <summary>A PCM WAV file of some silence (what a speech server answers with).</summary>
    internal static byte[] Silence(int samples = 800)
    {
        using var m = new MemoryStream();
        using var w = new BinaryWriter(m);
        w.Write("RIFF"u8); w.Write(36 + samples * 2); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(24000); w.Write(48000); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(samples * 2); w.Write(new byte[samples * 2]);
        w.Flush();
        return m.ToArray();
    }

    /// <summary>A stand-in speech server: /health, and OpenAI's /v1/audio/speech answered with a WAV (or <see cref="Error"/>).</summary>
    private sealed class SpeechServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        public string Url { get; }
        public List<JsonObject> Requests { get; } = [];
        public string? Error { get; set; }
        public string? Voices { get; set; }

        public SpeechServer()
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(_stop.Token); } catch { return; }
                    _ = Task.Run(() => HandleAsync(client));
                }
            });
        }

        private async Task HandleAsync(TcpClient client)
        {
            using var _ = client;
            var stream = client.GetStream();
            var reader = new StreamReader(stream, Encoding.UTF8, false, 1, leaveOpen: true);
            var first = (await reader.ReadLineAsync() ?? "").Split(' ');
            var length = 0;
            while (await reader.ReadLineAsync() is { Length: > 0 } header)
                if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(header[15..].Trim());
            var body = new char[length];
            for (var read = 0; read < length;) { var n = await reader.ReadAsync(body, read, length - read); if (n == 0) break; read += n; }
            async Task Answer(int status, string type, byte[] content)
            {
                var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} X\r\nContent-Type: {type}\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(head);
                await stream.WriteAsync(content);
            }
            switch (first is [var method, var path, ..] ? (method, path) : ("", ""))
            {
                case ("GET", "/health"): await Answer(200, "application/json", "{\"status\":\"ok\"}"u8.ToArray()); break;
                case ("GET", "/v1/audio/voices") when Voices is not null: await Answer(200, "application/json", Encoding.UTF8.GetBytes(Voices)); break;
                case ("POST", "/v1/audio/speech"):
                    lock (Requests) Requests.Add((JsonObject)JsonNode.Parse(new string(body))!);
                    if (Error is { } e) await Answer(400, "application/json", Encoding.UTF8.GetBytes(new JsonObject { ["detail"] = e }.ToJsonString()));
                    else await Answer(200, "audio/wav", Silence());
                    break;
                default: await Answer(404, "application/json", "{\"detail\":\"Not Found\"}"u8.ToArray()); break;
            }
        }

        public ValueTask DisposeAsync() { _stop.Cancel(); _listener.Stop(); return ValueTask.CompletedTask; }
    }

    private static WorkloadProfile SpeechProfile(string id, string name, string url, string model) => new()
    {
        Id = id, Name = name, Kind = WorkloadProfile.CommandKind, Command = "exec python speech-server.py", Url = url, Model = model,
        Capabilities = [WorkloadCapabilities.Speech], ServerApi = WorkloadCapabilities.OpenAiSpeech, Group = "",
    };

    [Fact]
    public async Task A_speech_server_under_AI_Workloads_is_an_engine_that_speaks_each_sentence_in_a_voice_clip()
    {
        using var box = new Sandbox();
        SpeechEngines.SearchPath = box.Root; // no programs
        await using var server = new SpeechServer();
        try
        {
            await using var app = new AppServices(box.Paths);
            var clips = Directory.CreateDirectory(Path.Combine(box.Root, "models", "tts", "voices")).FullName;
            File.WriteAllBytes(Path.Combine(clips, "alice.wav"), Silence());
            File.WriteAllText(Path.Combine(clips, "notes.txt"), "not a clip");
            Directory.CreateDirectory(app.Speech.VoicesDir);
            File.WriteAllBytes(Path.Combine(app.Speech.VoicesDir, "bob.flac"), [1]);
            app.Workloads.PutProfile(SpeechProfile("chatter", "Chatterbox", server.Url, Path.Combine(box.Root, "models", "tts", "chatterbox")));
            app.Workloads.PutProfile(new WorkloadProfile { Id = "chat", Name = "A chat model", Kind = WorkloadProfile.LlamaCpp, Binary = "/bin/true", Port = 1, Group = "" });

            Assert.Equal(["kokoro", "workload:chatter"], app.Speech.Engines().Select(e => e.Id));
            var engine = Assert.Single(app.Speech.Servers());
            Assert.Equal(("Chatterbox", server.Url, false), (engine.Name, engine.Url, engine.NeedsVoice));
            Assert.Equal(["alice", "bob"], (await app.Speech.VoicesAsync("workload:chatter")).Select(v => v.Name));

            app.Config.Set("speech.engine", JsonValue.Create("workload:chatter"));
            app.Config.Set("speech.enabled", JsonValue.Create(true));
            app.Config.Set("speech.voice", JsonValue.Create(Path.Combine(clips, "alice.wav")));
            Assert.Equal(engine.Id, app.Speech.Engine.Id);
            Assert.Empty(app.Speech.Problems());

            var played = 0;
            app.Speech.Played += _ => Interlocked.Increment(ref played);
            Assert.Null(await app.Speech.SpeakAsync("Hello there. The second one.", "m1"));
            await WaitFor(() => played == 2);
            Assert.Equal(["Hello there.", "The second one."], server.Requests.Select(r => r["input"]!.ToString()));
            Assert.All(server.Requests, r => Assert.Equal((Path.Combine(clips, "alice.wav"), "wav", 1.05), (r["voice"]!.ToString(), r["response_format"]!.ToString(), r["speed"]!.GetValue<double>())));

            // A plugin's Kokoro voice is not one of its clips: the voice set is used.
            server.Requests.Clear();
            await app.Speech.SpeakAsync("Again.", "m2", new SpeechVoice("bf_emma"));
            await WaitFor(() => server.Requests.Count == 1);
            Assert.EndsWith("alice.wav", server.Requests[0]["voice"]!.ToString());

            // Into a file: a sentence at a time, joined.
            server.Requests.Clear();
            var wav = Path.Combine(box.Root, "out", "said.wav");
            await app.Speech.SynthesizeAsync("One. Two. Three.", wav);
            Assert.Equal(3, server.Requests.Count);
            Assert.Equal(3 * Wav.Seconds(Path.Combine(clips, "alice.wav")), Wav.Seconds(wav), 3);

            // What the server says is wrong comes back.
            server.Error = "XTTS needs a reference clip";
            var e = await Assert.ThrowsAsync<InvalidOperationException>(() => app.Speech.SynthesizeAsync("Hi.", wav));
            Assert.Equal("Chatterbox said: XTTS needs a reference clip", e.Message);
        }
        finally { SpeechEngines.SearchPath = null; }
    }

    [Fact]
    public async Task A_speech_server_that_is_not_running_is_not_started_over_a_game_and_one_without_a_voice_of_its_own_takes_the_first_clip()
    {
        using var box = new Sandbox();
        SpeechEngines.SearchPath = box.Root;
        try
        {
            await using var app = new AppServices(box.Paths);
            app.Workloads.GameCheck = _ => Task.FromResult<string?>("SomeGame");
            var xtts = SpeechProfile("xtts", "XTTS-v2", "http://127.0.0.1:1", Path.Combine(box.Root, "tts", "xtts-v2"));
            xtts.Group = "gpu";
            app.Workloads.PutProfile(xtts);
            app.Config.Set("speech.engine", JsonValue.Create("workload:xtts"));
            app.Config.Set("speech.enabled", JsonValue.Create(true));

            // XTTS copies a voice and has none of its own: with no clip anywhere, that is what it needs.
            Assert.True(app.Speech.Engine.NeedsVoice);
            await app.Speech.VoicesAsync();
            Assert.Contains(app.Speech.VoicesDir, Assert.Single(app.Speech.Problems()));
            Directory.CreateDirectory(app.Speech.VoicesDir);
            File.WriteAllBytes(Path.Combine(app.Speech.VoicesDir, "reference.wav"), Silence());
            await app.Speech.VoicesAsync(again: true);
            Assert.Empty(app.Speech.Problems());
            Assert.Equal(Path.Combine(app.Speech.VoicesDir, "reference.wav"), app.Speech.VoiceFor(app.Speech.Engine, null));

            // Not answering, and a game holds the card: not started.
            var error = await app.Speech.SpeakAsync("Hello.");
            Assert.Contains("SomeGame is using the card", error);
            Assert.Equal(SpeechState.Off, app.Speech.State);

            // Its profile gone: said so.
            app.Config.Set("speech.engine", JsonValue.Create("workload:gone"));
            Assert.True(app.Speech.Engine.Missing);
            Assert.Contains("is not there any more", Assert.Single(app.Speech.Problems()));
            Assert.Contains(app.Speech.Engines("workload:gone"), x => x.Id == "workload:gone");
        }
        finally { SpeechEngines.SearchPath = null; }
    }

    [Fact]
    public void A_speech_servers_own_voices_and_errors_are_read()
    {
        Assert.Equal(["af_bella", "bm_lewis"], SpeechEngines.ParseServerVoices("""{"voices":["af_bella","bm_lewis"]}""").Select(v => v.Id));
        Assert.Equal("en-US, female", SpeechEngines.ParseServerVoices("""{"voices":["af_bella"]}""")[0].Language);
        Assert.Equal(("v1", "Narrator"), SpeechEngines.ParseServerVoices("""[{"id":"v1","name":"Narrator"}]""").Select(v => (v.Id, v.Name)).Single());
        Assert.Empty(SpeechEngines.ParseServerVoices("<html>"));
        Assert.Equal("model still loading", SpeechService.ServerError("""{"detail":"model still loading"}""", HttpStatusCode.ServiceUnavailable));
        Assert.Equal("bad voice", SpeechService.ServerError("""{"error":{"message":"bad voice"}}""", HttpStatusCode.BadRequest));
        Assert.Equal("500 InternalServerError", SpeechService.ServerError("", HttpStatusCode.InternalServerError));
    }
}

/// <summary>The engines really installed here (AVAMUX_SPEECH_ENGINE_TESTS=1): each lists its voices, and each that writes files says a sentence into one.</summary>
public class LiveSpeechEngineTests
{
    [Fact]
    public async Task Every_engine_found_here_lists_voices_and_speaks_into_a_file()
    {
        if (Environment.GetEnvironmentVariable("AVAMUX_SPEECH_ENGINE_TESTS") is not ("1" or "true")) return;
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        app.Config.Set("speech.enabled", JsonValue.Create(true));
        var found = SpeechEngines.Found().Where(e => !e.IsKokoro).ToList();
        Assert.NotEmpty(found);
        foreach (var engine in found)
        {
            var voices = await app.Speech.VoicesAsync(engine.Id);
            if (engine.Id != "festival") Assert.True(voices.Count > 0, $"{engine.Name} listed no voices");
            if (engine.SpeaksItself) continue;
            var wav = Path.Combine(box.Root, engine.Id + ".wav");
            await app.Speech.SynthesizeAsync("Hello from avamux. This is a test.", wav, new SpeechVoice(voices.FirstOrDefault()?.Id) { Engine = engine.Id });
            Assert.True(Wav.Seconds(wav) > 0.5, $"{engine.Name} wrote {new FileInfo(wav).Length} bytes");
        }
    }
}
