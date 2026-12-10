using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Avamux.Core;
using Avamux.Core.Ai;
using Avamux.Core.Workloads;

namespace Avamux.Tests;

/// <summary>
/// A plugin's voice with a speech server of its own while Kokoro is the engine set: the server streams raw
/// PCM to a player as it speaks, and until it is ready (or when it fails) Kokoro says the sentence in the fallback voice.
/// </summary>
[Collection("speech")] // the stand-in Kokoro's log and the player come from the environment
public class SpeechStreamTests
{
    private static readonly string KokoroLog = Path.Combine(Path.GetTempPath(), $"avamux-fake-kokoro-{Environment.ProcessId}.log");

    /// <summary>Answers /health, lists "narrator", and streams <see cref="Pcm"/> (as two writes) for /v1/audio/speech, or <see cref="Error"/>.</summary>
    private sealed class PcmServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        public string Url { get; }
        public List<JsonObject> Requests { get; } = [];
        public byte[] Pcm { get; } = Enumerable.Range(0, 4800).Select(i => (byte)(i * 7)).ToArray();
        public string? Error { get; set; }

        public PcmServer()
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
            async Task Answer(int status, string type, byte[] content, string extra = "")
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} X\r\nContent-Type: {type}\r\nContent-Length: {content.Length}\r\n{extra}Connection: close\r\n\r\n"));
                await stream.WriteAsync(content.AsMemory(0, content.Length / 2));
                await stream.FlushAsync();
                await Task.Delay(50);
                await stream.WriteAsync(content.AsMemory(content.Length / 2));
            }
            switch (first is [var method, var path, ..] ? (method, path) : ("", ""))
            {
                case ("GET", "/health"): await Answer(200, "application/json", "{\"status\":\"ok\"}"u8.ToArray()); break;
                case ("GET", "/v1/audio/voices"): await Answer(200, "application/json", "{\"voices\":[\"narrator\",\"guide\"]}"u8.ToArray()); break;
                case ("POST", "/v1/audio/speech"):
                    lock (Requests) Requests.Add((JsonObject)JsonNode.Parse(new string(body))!);
                    if (Error is { } e) await Answer(500, "application/json", Encoding.UTF8.GetBytes(new JsonObject { ["detail"] = e }.ToJsonString()));
                    else await Answer(200, "audio/pcm", Pcm, "X-Sample-Rate: 22050\r\n");
                    break;
                default: await Answer(404, "application/json", "{}"u8.ToArray()); break;
            }
        }

        public ValueTask DisposeAsync() { _stop.Cancel(); _listener.Stop(); return ValueTask.CompletedTask; }
    }

    private static async Task WaitFor(Func<bool> condition, int ms = 20000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (!condition()) { if (DateTime.UtcNow > until) throw new TimeoutException(); await Task.Delay(25); }
    }

    [Fact]
    public async Task A_voices_own_speech_server_streams_to_the_player_and_kokoro_says_what_it_cannot_yet()
    {
        Environment.SetEnvironmentVariable("FAKE_KOKORO_LOG", KokoroLog);
        File.WriteAllText(KokoroLog, "");
        using var box = new Sandbox();
        // A stand-in pw-play: logs its arguments and keeps what it was given on stdin (one file per sentence).
        var player = Path.Combine(box.Root, "pw-play");
        var got = Path.Combine(box.Root, "got");
        Directory.CreateDirectory(got);
        File.WriteAllText(player, $"#!/bin/sh\necho \"$*\" >> '{got}/args.log'\nif [ \"$1\" = --raw ]; then cat > '{got}/'$$.pcm; fi\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(player, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Environment.SetEnvironmentVariable("AVAMUX_SPEECH_PLAYER", player);
        await using var server = new PcmServer();
        try
        {
            await using var app = new AppServices(box.Paths);
            var model = Path.Combine(box.Root, "kokoro.onnx");
            var voicesBin = Path.Combine(box.Root, "voices.bin");
            File.WriteAllText(model, "");
            File.WriteAllText(voicesBin, "");
            app.Config.Set("speech.kokoro.python", JsonValue.Create(AiTests.Fake("fake-python.sh")));
            app.Config.Set("speech.kokoro.model", JsonValue.Create(model));
            app.Config.Set("speech.kokoro.voices", JsonValue.Create(voicesBin));
            app.Config.Set("speech.enabled", JsonValue.Create(true));
            app.Workloads.PutProfile(new WorkloadProfile
            {
                Id = "voice-server", Name = "Voice server", Kind = WorkloadProfile.CommandKind, Command = "exec python speech_server.py", Url = server.Url,
                Capabilities = [WorkloadCapabilities.Speech], ServerApi = WorkloadCapabilities.OpenAiSpeech, Group = "", SpeechStream = true,
            });
            Assert.True(app.Speech.EngineOf("workload:voice-server")!.Streams);
            var played = 0;
            app.Speech.Played += _ => Interlocked.Increment(ref played);
            var voice = new SpeechVoice("narrator", Volume: 0.5) { Engine = "workload:voice-server", Fallback = new SpeechVoice("af_bella"), Target = "game_sink" };

            // Not known to be ready yet: Kokoro says it in the fallback voice, its sound tag left out, and the server is warmed.
            Assert.Null(await app.Speech.SpeakAsync("<laugh> Hello there.", "m1", voice));
            await WaitFor(() => played == 1);
            Assert.Equal(["say af_bella 1.05 Hello there."], File.ReadAllLines(KokoroLog).Where(l => l.StartsWith("say ")));
            await WaitFor(() => app.Speech.ServerReady("workload:voice-server"));
            Assert.Empty(server.Requests);

            // Ready: the server says it, streamed as raw PCM at its rate, at the voice's volume and on its output.
            Assert.Null(await app.Speech.SpeakAsync("<sigh> Two minutes left. Go now!", "m2", voice));
            await WaitFor(() => played == 3);
            Assert.Equal(["<sigh> Two minutes left.", "Go now!"], server.Requests.Select(r => r["input"]!.ToString()));
            Assert.All(server.Requests, r => Assert.Equal(("narrator", "pcm"), (r["voice"]!.ToString(), r["response_format"]!.ToString())));
            var args = File.ReadAllLines(Path.Combine(got, "args.log"));
            Assert.Equal("--raw --rate=22050 --channels=1 --format=s16 --volume=0.5 --target=game_sink -", args[^1]);
            var clips = Directory.GetFiles(got, "*.pcm");
            Assert.Equal(2, clips.Length);
            Assert.All(clips, c => Assert.Equal(server.Pcm, File.ReadAllBytes(c)));

            // The server fails: Kokoro says it instead, and the server is warmed again before it is asked next.
            server.Error = "CUDA out of memory";
            server.Requests.Clear();
            Assert.Null(await app.Speech.SpeakAsync("Oops.", "m3", voice));
            await WaitFor(() => played == 4);
            Assert.Single(server.Requests);
            Assert.Contains("say af_bella 1.05 Oops.", File.ReadAllLines(KokoroLog));
            Assert.Contains("CUDA out of memory", app.Speech.LastError);

            // Warming names the server; one that isn't one says so.
            server.Error = null;
            Assert.Null(await app.Speech.WarmAsync("workload:voice-server"));
            Assert.True(app.Speech.ServerReady("workload:voice-server"));
            Assert.Contains("not a speech server", await app.Speech.WarmAsync("piper"));
        }
        finally { Environment.SetEnvironmentVariable("AVAMUX_SPEECH_PLAYER", "true"); }
    }
}
