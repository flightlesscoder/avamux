using System.Reflection;

namespace Avamux.Plugins.Avim;

/// <summary>The Lua shims embedded in the plugin (Shims/README.md): written to the data folder and loaded before nvim's config.</summary>
internal static class Shims
{
    public static readonly string[] HologramModules = ["hologram", "hologram.base64", "hologram.fs", "hologram.image", "hologram.state", "hologram.terminal", "hologram.utils"];

    /// <summary>Writes the embedded shim files under <paramref name="dataDir"/>/shims (only those that changed) and returns that folder.</summary>
    public static string Extract(string dataDir) => Extract(dataDir, "Shims", "shims");

    /// <summary>Writes avamux's Lua module (the embedded Runtime folder) under <paramref name="dataDir"/>/runtime and returns that folder.</summary>
    public static string ExtractRuntime(string dataDir) => Extract(dataDir, "Runtime", "runtime");

    private static string Extract(string dataDir, string prefix, string folder)
    {
        var root = Path.Combine(dataDir, folder);
        var asm = typeof(Shims).Assembly;
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith(prefix + "/")))
        {
            using var s = asm.GetManifestResourceStream(name)!;
            using var m = new MemoryStream();
            s.CopyTo(m);
            var bytes = m.ToArray();
            var file = Path.Combine(root, name[(prefix.Length + 1)..].Replace('/', Path.DirectorySeparatorChar));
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

    /// <summary>
    /// Lua run before nvim reads its config: <c>vim.g.avamux</c>, <c>require("avamux")</c> from avim's copy (through
    /// package.preload, which survives lazy.nvim resetting 'runtimepath') and the :Avamux command.
    /// </summary>
    public static string Bootstrap(string runtimeRoot, string version, string place)
    {
        var root = runtimeRoot.Replace('\\', '/');
        return $"vim.g.avamux = {{ version = '{LuaString(version)}', place = '{LuaString(place)}' }}; " +
               $"package.preload['avamux'] = function() return dofile('{LuaString(root)}/lua/avamux/init.lua') end; " +
               $"dofile('{LuaString(root)}/plugin/avamux.lua')";
    }

    internal static string LuaString(string s) => s.Replace("\\", "\\\\").Replace("'", "\\'");
}
