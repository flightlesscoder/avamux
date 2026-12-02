using Avamux.Core;
using Avamux.Core.Ai;
using Avamux.Core.Media;
using Avamux.Core.Workloads;
using Avamux.TestSupport;

namespace Avamux.Tests;

/// <summary>What the model picker says of each choice: tags, context, how much of the card, hints.</summary>
public class ModelCatalogTests
{
    private sealed class Box : IDisposable
    {
        public Sandbox Sandbox { get; } = new();
        public AppServices App { get; }
        public string Model { get; }
        public string Projector { get; }
        public Box()
        {
            App = new AppServices(Sandbox.Paths);
            Model = Path.Combine(Sandbox.Root, "moe-8x1b-Q4_K_M.gguf");
            TestModels.MoeGguf(Model);
            Projector = Path.Combine(Sandbox.Root, "mmproj-moe.gguf");
            File.WriteAllBytes(Projector, new byte[2_000_000]);
        }
        public void Dispose() { App.DisposeAsync().AsTask().GetAwaiter().GetResult(); Sandbox.Dispose(); }

        public ModelInfo Describe(params string[] args)
        {
            var p = App.Workloads.PutProfile(new WorkloadProfile { Id = "moe", Name = "MoE", Kind = WorkloadProfile.LlamaCpp, Binary = "/bin/true", Model = Model, Port = 1, Args = [.. args], Group = "" });
            var info = new ModelInfo { Id = "profile:moe" };
            ModelCatalog.DescribeProfile(App, p, info, null, chat: true);
            return info;
        }
    }

    [Fact]
    public void A_servers_arguments_say_what_it_loads_and_what_goes_on_the_card()
    {
        using var box = new Box();
        var a = ServerArgs.Parse(["-ngl", "20", "--ctx-size=8192", "--n-cpu-moe", "16", "-ctk", "q8_0", "--mmproj", box.Projector, "-m", "not-a-file", "--device", "CUDA0"]);
        Assert.Equal(20, a.GpuLayers);
        Assert.Equal(8192, a.Context);
        Assert.True(a.ExpertsOnCpu);
        Assert.Equal(16, a.CpuMoeLayers);
        Assert.Equal("q8_0", a.CacheK);
        Assert.Null(a.Model); // not a file
        Assert.Equal("Projector", a.Roles[box.Projector]);
        Assert.Equal(0, ServerArgs.Parse(["--device", "none"]).GpuLayers);
        Assert.Null(ServerArgs.Parse(["-ngl", "999"]).GpuLayers); // all of them
        Assert.Equal(6, ServerArgs.Parse(["--max-vram", "6"]).MaxVramGb);
    }

    [Fact]
    public void A_profile_is_tagged_from_its_file_and_the_card_it_takes_is_reckoned_with_its_context()
    {
        using var box = new Box();
        var info = box.Describe("-c", "8192", "--mmproj", box.Projector);
        foreach (var tag in new[] { "Not running", "8x1B", "MoE", "Thinking", "Tools", "Vision" }) Assert.Contains(info.Tags, t => t.Text == tag);
        Assert.Equal(8192, info.Context);
        Assert.Equal(131072, info.ContextMax);
        Assert.Equal("moe", info.StartProfile);
        Assert.Equal(ModelRunState.Stopped, info.State);
        // 32 layers × 8192 tokens × 8 heads × (128 + 128) × 2 bytes = 1.07 GB, the files 3 MB, and llama.cpp's working room.
        Assert.Equal("≈ 1.5 GB", info.Vram);
        Assert.Contains("the context (8k tokens) 1.1 GB", info.VramDetail);
        Assert.Contains(info.Facts, f => f.Key == "Projector");

        // Its experts in RAM: about nine tenths of the weights stay off the card; a q8_0 cache is about half the size.
        var moe = box.Describe("-c", "8192", "--cpu-moe", "-ctk", "q8_0", "-ctv", "q8_0");
        Assert.Contains(moe.Tags, t => t.Text == "Experts in RAM");
        Assert.Contains("stay in RAM", moe.VramDetail);
        Assert.Equal("≈ 990 MB", moe.Vram); // 570 MB of context and the working room
    }

    [Fact]
    public void Image_families_get_their_own_hints_and_a_presets_prefix_is_said()
    {
        Assert.Contains("score_9", PromptHints.For(MediaModes.Image, "sdxl (pony)"));
        Assert.Contains("Danbooru", PromptHints.For(MediaModes.Image, "sdxl (illustrious)"));
        Assert.Contains("sentences", PromptHints.For(MediaModes.Image, "chroma"));
        Assert.Contains("512×512", PromptHints.For(MediaModes.Image, "sd1"));
        var preset = new MediaPreset { Mode = MediaModes.Image, Settings = { ["prefix"] = "masterpiece, best quality" } };
        Assert.Contains("starts with “masterpiece, best quality”", PromptHints.For(MediaModes.Image, "sdxl (illustrious)", preset));
        Assert.Contains("lyrics", PromptHints.For(MediaModes.Music, null), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("sdxl (illustrious)", ModelCatalog.FamilyOf("WAI Illustrious"));
        Assert.Equal("sd1", ModelCatalog.FamilyOf("SD 1.5"));
        Assert.Equal("chroma", ModelCatalog.FamilyOf("Chroma Fine"));
    }

    [Fact]
    public void A_media_preset_says_what_it_runs_on()
    {
        using var box = new Box();
        var sdxl = Path.Combine(box.Sandbox.Root, "ponyDiffusionV6XL.safetensors");
        File.WriteAllBytes(sdxl, new byte[3_000_000]);
        box.App.Workloads.PutProfile(new WorkloadProfile
        {
            Id = "pony", Name = "Pony", Kind = WorkloadProfile.CommandKind, Command = $"sd-server -m {sdxl} --max-vram 6 --listen-port 8022", Model = sdxl, Url = "http://127.0.0.1:8022",
            Capabilities = ["image"], Group = "",
        });
        var info = ModelCatalog.DescribePreset(box.App, box.App.Media.GetPreset(MediaModes.Image), null, []);
        Assert.Equal("Runs on the best for the mode: Pony", info.Subtitle);
        Assert.Contains(info.Tags, t => t.Text == "SDXL · Pony");
        Assert.Equal("at most 6 GB", info.Vram);
        Assert.Contains("score_9", info.Hints);
    }
}
