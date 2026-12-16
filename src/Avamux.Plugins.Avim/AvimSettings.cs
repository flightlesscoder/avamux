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
    /// <summary>Keys that stay with avamux (the palette and boss keys always do).</summary>
    public List<string> HostKeys { get; set; } = ["Ctrl+PageUp", "Ctrl+PageDown"];

    [JsonIgnore] public bool MouseOn => !string.Equals(Mouse.Trim(), "off", StringComparison.OrdinalIgnoreCase);

    public NvimStartOptions StartOptions(Func<System.Diagnostics.ProcessStartInfo, System.Diagnostics.Process>? starter, IReadOnlyList<string>? files = null) => new()
    {
        Path = Path, Args = Args.Where(a => a.Length > 0).ToList(), Clean = Clean, ConfigName = ConfigName,
        Env = Env, StartFolder = StartFolder, Files = files ?? [], Starter = starter,
    };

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
