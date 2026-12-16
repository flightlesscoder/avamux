using System.Text.Json;
using System.Text.Json.Serialization;
using Avamux.Neovim.Rpc;

namespace Avamux.Plugins.Avim;

/// <summary>avim's settings, kept in plugin-data/avim/settings.json.</summary>
internal sealed class AvimSettings
{
    /// <summary>The nvim program. Empty: found on PATH or in the usual places.</summary>
    public string Path { get; set; } = "";
    /// <summary>Extra arguments.</summary>
    public List<string> Args { get; set; } = [];
    /// <summary>--clean: no config, no plugins.</summary>
    public bool Clean { get; set; }
    /// <summary>NVIM_APPNAME: a name or relative path under ~/.config.</summary>
    public string ConfigName { get; set; } = "";
    public Dictionary<string, string> Env { get; set; } = [];
    /// <summary>Empty: the home folder.</summary>
    public string StartFolder { get; set; } = "";
    /// <summary>"on" or "off".</summary>
    public string Mouse { get; set; } = "on";
    /// <summary>Empty: 'guifont' when nvim sets it, else avamux's terminal font.</summary>
    public string Font { get; set; } = "";
    /// <summary>0: as the font above.</summary>
    public double FontSize { get; set; }
    /// <summary>Whether nvim's 'guifont' is honoured.</summary>
    public bool UseGuifont { get; set; } = true;
    /// <summary>macOS: Option + a key is Alt/Meta (&lt;M-a&gt;) instead of typing the character the Mac gives it (å).</summary>
    public bool MacOptionIsMeta { get; set; }
    /// <summary>Ctrl+Shift+V and Shift+Insert paste the clipboard into nvim, in any mode (not on macOS: Cmd+V does).</summary>
    public bool PasteKeys { get; set; } = true;
    /// <summary>Keys that stay with avamux (the palette and boss keys always do).</summary>
    public List<string> HostKeys { get; set; } = ["Ctrl+PageUp", "Ctrl+PageDown"];
    /// <summary>
    /// Pictures sent as terminal output (the kitty graphics protocol, used by snacks.nvim, hologram.nvim and nvim's
    /// own vim.ui.img on released nvims): avim attaches as a terminal UI and answers terminal queries. nvim's
    /// ext_images events (an nvim that has them) work either way.
    /// </summary>
    public bool Images { get; set; } = true;
    /// <summary>The terminal name avim answers with (XTVERSION). "kitty" makes plugins that check names treat avim as kitty.</summary>
    public string TerminalName { get; set; } = "avim";
    /// <summary>Sets SNACKS_KITTY=1 for nvim (unless Env sets it), so snacks.nvim's images treat avim as kitty.</summary>
    public bool SnacksAsKitty { get; set; } = true;
    /// <summary>Use avim's copy of hologram.nvim (pets.nvim draws with it) in place of an installed one: it works without a terminal (Shims/README.md).</summary>
    public bool HologramShim { get; set; }

    [JsonIgnore] public bool MouseOn => !string.Equals(Mouse.Trim(), "off", StringComparison.OrdinalIgnoreCase);

    /// <param name="shimLua">Lua run before nvim reads its config (avim's shims), or null.</param>
    public NvimStartOptions StartOptions(Func<System.Diagnostics.ProcessStartInfo, System.Diagnostics.Process>? starter, IReadOnlyList<string>? files = null, string? shimLua = null) => new()
    {
        Path = Path, Args = (shimLua is null ? [] : new[] { "--cmd", "lua " + shimLua }).Concat(Args.Where(a => a.Length > 0)).ToList(), Clean = Clean, ConfigName = ConfigName,
        Env = NvimEnv(), StartFolder = StartFolder, Files = files ?? [], Starter = starter,
        TerminalImages = Images, TerminalName = TerminalName,
    };

    /// <summary>The Env setting, plus SNACKS_KITTY=1 when images are on and snacks should treat avim as kitty.</summary>
    public Dictionary<string, string> NvimEnv()
    {
        var env = new Dictionary<string, string>(Env);
        if (Images && SnacksAsKitty && !env.ContainsKey("SNACKS_KITTY")) env["SNACKS_KITTY"] = "1";
        return env;
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static AvimSettings Load(string file)
    {
        try { return File.Exists(file) ? JsonSerializer.Deserialize<AvimSettings>(File.ReadAllText(file), Json) ?? new() : new(); }
        catch { return new(); }
    }

    public void Save(string file)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(this, Json));
    }

    public AvimSettings Copy() => JsonSerializer.Deserialize<AvimSettings>(JsonSerializer.Serialize(this, Json), Json)!;
}
