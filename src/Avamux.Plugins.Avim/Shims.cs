using System.Reflection;

namespace Avamux.Plugins.Avim;

/// <summary>The Lua shims embedded in the plugin (Shims/README.md): written to the data folder and loaded before nvim's config.</summary>
internal static class Shims
{
    public static readonly string[] HologramModules = ["hologram", "hologram.base64", "hologram.fs", "hologram.image", "hologram.state", "hologram.terminal", "hologram.utils"];

    /// <summary>Writes the embedded shim files under <paramref name="dataDir"/>/shims (only those that changed) and returns that folder.</summary>
    public static string Extract(string dataDir)
    {
        var root = Path.Combine(dataDir, "shims");
        var asm = typeof(Shims).Assembly;
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith("Shims/")))
        {
            using var s = asm.GetManifestResourceStream(name)!;
            using var m = new MemoryStream();
            s.CopyTo(m);
            var bytes = m.ToArray();
            var file = Path.Combine(root, name["Shims/".Length..].Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(file) && File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, bytes);
        }
        return root;
    }

    /// <summary>
    /// Lua that makes <c>require('hologram…')</c> load avim's copy: package.preload is searched before the runtime
    /// path and lazy.nvim's loader, so it wins over an installed hologram.nvim.
    /// </summary>
    public static string HologramPreload(string shimRoot)
    {
        var lua = Path.Combine(shimRoot, "hologram", "lua").Replace('\\', '/');
        var mods = string.Join(", ", HologramModules.Select(m => $"'{m}'"));
        return $"for _, m in ipairs({{ {mods} }}) do local f = '{LuaString(lua)}/' .. m:gsub('%.', '/') .. (m == 'hologram' and '/init.lua' or '.lua'); " +
               "package.preload[m] = function() return dofile(f) end end";
    }

    private static string LuaString(string s) => s.Replace("\\", "\\\\").Replace("'", "\\'");
}
