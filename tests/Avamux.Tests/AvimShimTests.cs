extern alias avim;

using Avamux.Neovim;
using Avamux.Neovim.Rpc;
using Shims = avim::Avamux.Plugins.Avim.Shims;

namespace Avamux.Tests;

public sealed class AvimShimTests
{
    [Fact]
    public void TheHologramShimIsWrittenOutOnlyWhenChanged()
    {
        var dir = Directory.CreateTempSubdirectory("avim-shim-");
        try
        {
            var root = Shims.Extract(dir.FullName);
            foreach (var m in Shims.HologramModules)
            {
                var file = Path.Combine(root, "hologram", "lua", Path.Combine(m.Split('.')) + (m == "hologram" ? "/init.lua" : ".lua"));
                Assert.True(File.Exists(file), file);
            }
            Assert.True(File.Exists(Path.Combine(root, "hologram", "LICENSE")));
            var image = Path.Combine(root, "hologram", "lua", "hologram", "image.lua");
            var stamp = File.GetLastWriteTimeUtc(image) - TimeSpan.FromHours(1);
            File.SetLastWriteTimeUtc(image, stamp);
            Shims.Extract(dir.FullName);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(image));
        }
        finally { dir.Delete(true); }
    }

    [NvimFact]
    public async Task ThePreloadWinsOverAnotherHologramOnTheRuntimePath()
    {
        var dir = Directory.CreateTempSubdirectory("avim-shim-");
        try
        {
            var other = Path.Combine(dir.FullName, "other", "lua", "hologram");
            Directory.CreateDirectory(other);
            File.WriteAllText(Path.Combine(other, "init.lua"), "return { which = 'installed' }");
            var root = Shims.Extract(dir.FullName);
            var preload = Shims.HologramPreload(root);
            await using var n = await TestNvim.StartAsync(options: new NvimStartOptions
            {
                Clean = true,
                Args = ["--cmd", "lua " + preload, "--cmd", $"set rtp^={Path.Combine(dir.FullName, "other")}", "-n", "-i", "NONE"],
            });
            var src = (string?)await n.Session.Api!.ExecLuaAsync("return debug.getinfo(require('hologram.image').new, 'S').source");
            Assert.StartsWith("@" + root.Replace('\\', '/'), src);
            Assert.Equal(true, await n.Session.Api!.ExecLuaAsync("return require('hologram').which == nil"));
        }
        finally { dir.Delete(true); }
    }
}
