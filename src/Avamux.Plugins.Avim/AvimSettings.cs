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
    /// <summary>Files nvim reads go on avamux's recent list, to open in avim again (JSON "noteRecent").</summary>
    public bool NoteRecent { get; set; } = true;
    /// <summary>
    /// Neovim's colours (JSON "colors"): "own" (your config's), "avamux" (avamux's theme, following it as it changes) or
    /// "clean" (avamux's theme in nvims started with --clean, your config's in the rest).
    /// </summary>
    public string Colors { get; set; } = "own";

    /// <summary>Whether an nvim of <paramref name="profile"/> (null: the settings above) is coloured by avamux's theme.</summary>
    public bool AvamuxColors(AvimProfile? profile) => Colors.Trim().ToLowerInvariant() switch
    {
        "avamux" => true,
        "clean" => profile?.Clean ?? Clean,
        _ => false,
    };

    /// <summary>
    /// Other ways to start nvim, for avamux's places (<see cref="Places"/>): another nvim, config or arguments, such
    /// as a lean one for small boxes. What is set above is the profile called "default".
    /// </summary>
    public List<AvimProfile> Profiles { get; set; } = [];
    /// <summary>Which profile each place's editors start (place → profile name); a place not listed uses "default".</summary>
    public Dictionary<string, string> Places { get; set; } = [];
    /// <summary>Keep one nvim started ahead for each profile in use, so the next editor opens at once. Spares idle for 10 minutes are stopped.</summary>
    public bool Spare { get; set; }

    public const string DefaultProfile = "default";

    /// <summary>The profile <paramref name="place"/> uses: its name, and its settings (null for "default").</summary>
    public AvimProfile? ProfileFor(string? place) =>
        place is not null && Places.TryGetValue(place, out var name) ? Profile(name) : null;

    /// <summary>A profile by name (null for "default" or a name that is not there).</summary>
    public AvimProfile? Profile(string? name) =>
        string.IsNullOrWhiteSpace(name) || name.Trim().Equals(DefaultProfile, StringComparison.OrdinalIgnoreCase) ? null
            : Profiles.FirstOrDefault(p => p.Name.Trim().Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    [JsonIgnore] public bool MouseOn => !string.Equals(Mouse.Trim(), "off", StringComparison.OrdinalIgnoreCase);

    /// <param name="shimLua">Lua run before nvim reads its config (avim's shims, avamux's module), or null.</param>
    /// <param name="profile">The profile to start (null: "default", the settings above).</param>
    public NvimStartOptions StartOptions(Func<System.Diagnostics.ProcessStartInfo, System.Diagnostics.Process>? starter, IReadOnlyList<string>? files = null, string? shimLua = null, AvimProfile? profile = null) => new()
    {
        Path = profile is { Path.Length: > 0 } ? profile.Path : Path,
        Args = (shimLua is null ? [] : new[] { "--cmd", "lua " + shimLua }).Concat((profile?.Args ?? Args).Where(a => a.Length > 0)).ToList(),
        Clean = profile?.Clean ?? Clean, ConfigName = profile?.ConfigName ?? ConfigName,
        Env = NvimEnv(profile), StartFolder = profile?.StartFolder ?? StartFolder, Files = files ?? [], Starter = starter,
        TerminalImages = Images, TerminalName = TerminalName,
    };

    /// <summary>The Env setting (the profile's), plus SNACKS_KITTY=1 when images are on and snacks should treat avim as kitty.</summary>
    public Dictionary<string, string> NvimEnv(AvimProfile? profile = null)
    {
        var env = new Dictionary<string, string>(profile?.Env ?? Env);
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

/// <summary>A way to start nvim for some of avamux's places (Settings → avim → Profiles).</summary>
internal sealed class AvimProfile
{
    public string Name { get; set; } = "";
    /// <summary>The nvim program. Empty: the default profile's.</summary>
    public string Path { get; set; } = "";
    public List<string> Args { get; set; } = [];
    public bool Clean { get; set; }
    public string ConfigName { get; set; } = "";
    public Dictionary<string, string> Env { get; set; } = [];
    public string StartFolder { get; set; } = "";
}
