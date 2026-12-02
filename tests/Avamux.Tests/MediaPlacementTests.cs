using System.Text.Json.Nodes;
using Avamux.Core;
using Avamux.Core.Media;
using Avamux.Core.Workloads;
using Avamux.Plugins;
using Avamux.TestSupport;

namespace Avamux.Tests;

/// <summary>Where media work runs (this PC, another machine), and this PC's card: one job at a time, others holding off.</summary>
public class MediaPlacementTests
{
    /// <summary>Another machine that offers what it is given, and records what it ran.</summary>
    private sealed class FakeRunner(params RemoteMedia[] offers) : IRemoteMediaRunner
    {
        public string Id => "ws";
        public string Name => "Workstation";
        public List<string> Ran { get; } = [];
        public bool Down { get; set; }
        public Task<IReadOnlyList<RemoteMedia>> ListAsync(CancellationToken ct = default) =>
            Down ? throw new HttpRequestException("no route to host") : Task.FromResult<IReadOnlyList<RemoteMedia>>(offers);
        public Task<MediaResult> RunAsync(RemoteMedia offer, MediaRequest request, Action<MediaProgress> progress, CancellationToken ct = default)
        {
            lock (Ran) Ran.Add($"{offer.Id}: {request.Prompt}");
            progress(new MediaProgress("Waiting in the Workstation's queue"));
            var file = Path.Combine(request.OutDir, "song.mp3");
            File.WriteAllBytes(file, [1, 2, 3]);
            var r = new MediaResult { Text = "made" };
            r.Files.Add(new AiAttachment(file, "audio/mpeg", "song.mp3"));
            return Task.FromResult(r);
        }
    }

    private static MediaRequest Request(MediaPreset p, string prompt, string dir, params (string, string)[] settings) =>
        new(p, prompt, [], settings.ToDictionary(x => x.Item1, x => x.Item2), dir);

    private static (int, string, byte[]) Png() => (200, "application/json", System.Text.Encoding.UTF8.GetBytes(new JsonObject
    {
        ["images"] = new JsonArray(Convert.ToBase64String(Convert.FromHexString("89504E470D0A1A0A"))),
    }.ToJsonString()));

    [Fact]
    public async Task Another_machines_offers_are_presets_and_placement_decides_where_a_mode_runs()
    {
        await using var sd = new Http();
        sd.Handle = (_, path, _) => path switch
        {
            "/health" => Http.Json(new JsonObject()),
            "/sdapi/v1/txt2img" => Png(),
            _ => (404, "text/plain", "no"u8.ToArray()),
        };
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        var runner = new FakeRunner(
            new RemoteMedia("music", "Music", "music", "Songs", true, null, true),
            new RemoteMedia("sdxl", "SDXL", "image", "Pictures", true, null, true),
            new RemoteMedia("broken", "Broken", "image", "", false, "not downloaded", true));
        app.Media.Runners.Add(runner);
        app.Workloads.PutProfile(new WorkloadProfile { Name = "Local SD", Kind = WorkloadProfile.CommandKind, Command = "true", Url = sd.Url, Capabilities = ["image"], Group = "" });
        await app.Media.OffersAsync(fresh: true);
        Assert.Equal("Music (Workstation)", app.Media.GetPreset("ws-music").Name);
        var dir = Path.Combine(box.Root, "out");

        // Music is only there: it goes there, whatever is first.
        var song = await app.Media.RunAsync(Request(app.Media.GetPreset("music"), "a sea shanty", dir), _ => { });
        Assert.Equal("Music on Workstation", song.RanOn);
        // Pictures are here and there: here first, there when asked.
        Assert.Equal("Local SD", (await app.Media.RunAsync(Request(app.Media.GetPreset("image"), "a cat", dir), _ => { })).RanOn);
        Assert.Equal("SDXL on Workstation", (await app.Media.RunAsync(Request(app.Media.GetPreset("image"), "a dog", dir, ("placement", "remote-first")), _ => { })).RanOn);
        app.Config.Settings.Ai.Placement = "remote-only";
        Assert.Equal("SDXL on Workstation", (await app.Media.RunAsync(Request(app.Media.GetPreset("image"), "a bird", dir), _ => { })).RanOn);
        // This PC only: a preset of the other machine's is refused, and music has nowhere to go.
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.Media.RunAsync(Request(app.Media.GetPreset("ws-sdxl"), "x", dir, ("placement", "local-only")), _ => { }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.Media.RunAsync(Request(app.Media.GetPreset("music"), "x", dir, ("placement", "local-only")), _ => { }));
        Assert.Equal(["music: a sea shanty", "sdxl: a dog", "sdxl: a bird"], runner.Ran);

        // A machine that does not answer offers nothing, and says why.
        runner.Down = true;
        await app.Media.OffersAsync(fresh: true);
        Assert.Contains("no route to host", app.Media.RunnerProblems["Workstation"]);
        var none = await Assert.ThrowsAsync<InvalidOperationException>(() => app.Media.RunAsync(Request(app.Media.GetPreset("music"), "x", dir), _ => { }));
        Assert.Contains("no route to host", none.Message);
    }

    [Fact]
    public async Task On_this_pcs_card_media_jobs_take_turns_and_other_queues_hold_off_meanwhile()
    {
        var inside = 0;
        var most = 0;
        await using var sd = new Http();
        sd.Handle = (_, path, _) =>
        {
            if (path == "/health") return Http.Json(new JsonObject());
            if (path != "/sdapi/v1/txt2img") return (404, "text/plain", "no"u8.ToArray());
            var now = Interlocked.Increment(ref inside);
            lock (sd) most = Math.Max(most, now);
            Thread.Sleep(300);
            Interlocked.Decrement(ref inside);
            return Png();
        };
        using var box = new Sandbox();
        await using var app = new AppServices(box.Paths);
        // Not the real card: a game played on it meanwhile would hold the jobs up until it ends.
        app.Workloads.GameCheck = _ => Task.FromResult<string?>(null);
        app.Workloads.PutProfile(new WorkloadProfile { Name = "Card SD", Kind = WorkloadProfile.CommandKind, Command = "true", Url = sd.Url, Capabilities = ["image"], Group = "gpu" });
        var holds = new List<string>();
        app.Workloads.CardHolds.Add((label, progress, ct) =>
        {
            lock (holds) holds.Add("hold " + label);
            progress("Waiting for the worker: a long job");
            return Task.FromResult<IAsyncDisposable?>(new Release(() => { lock (holds) holds.Add("release"); }));
        });
        var said = new List<string>();
        var dir = Path.Combine(box.Root, "out");
        await Task.WhenAll(Enumerable.Range(0, 3).Select(i => app.Media.RunAsync(Request(app.Media.GetPreset("image"), $"picture {i}", dir), p => { lock (said) said.Add(p.Text); })));
        Assert.Equal(1, most); // never two on the card at once
        Assert.Equal(6, holds.Count);
        Assert.Equal(["hold avamux: Image", "release", "hold avamux: Image", "release", "hold avamux: Image", "release"], holds);
        Assert.Contains("Waiting for the card: another media job is using it", said);
        Assert.Contains("Waiting for the worker: a long job", said);
    }

    private sealed class Release(Action release) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { release(); return ValueTask.CompletedTask; }
    }
}
