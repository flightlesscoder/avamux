using Avamux.Core.Keys;

namespace Avamux.Tests;

public sealed class KeyMapTests
{
    private static readonly Dictionary<string, string> Groups = new() { ["w"] = "Wiki", ["g"] = "Go to page", ["w g"] = "Wiki git" };

    private static List<KeyRequest> Commands() =>
    [
        new("wiki.split.right", "Split Right", "w v"),
        new("wiki.split.down", "Split Down", "w s"),
        new("wiki.git.commit", "Commit All Changes…", "w g c"),
        new("page.data", "Data", "g d"),
        new("page.dashboard", "Dashboard", "g b"),
        new("page.custom.1", "Deploys", AutoUnder: "g"),
        new("page.custom.2", "Docs", AutoUnder: "g"),
        new("plugin.x.hello", "Hello", Suggested: "x h"),
        new("plugin.y.clash", "Clash", Suggested: "w v", AutoUnder: "w"),
    ];

    [Fact]
    public void Key_paths_are_keys_with_spaces_between_and_case_matters()
    {
        Assert.Equal(["w", "g", "c"], KeyPath.Parse("w g c"));
        Assert.Equal("w g c", KeyPath.Normalize("  w   g c "));
        Assert.Equal("space", KeyPath.Normalize("SPC"));
        Assert.Equal("t ]", KeyPath.Normalize("t ]"));
        Assert.Equal("g <", KeyPath.Normalize("g <"));
        Assert.Equal("tab", KeyPath.Normalize("<tab>"));
        Assert.NotEqual(KeyPath.Normalize("r p"), KeyPath.Normalize("r P"));
        Assert.Null(KeyPath.Parse("wv")); // two letters are two keys: "w v"
        Assert.Null(KeyPath.Parse(""));
        // The panel lists letters in order, lower case before upper case, then digits and the rest.
        Assert.Equal(["a", "A", "b", "z", "1", "#"], new[] { "#", "z", "1", "b", "A", "a" }.Order(KeyOrder.Instance));
    }

    [Fact]
    public void Defaults_build_groups_and_plugins_and_new_pages_take_what_is_free()
    {
        var auto = new Dictionary<string, string>();
        var map = KeyMap.Build(Commands(), null, Groups, auto);
        Assert.Equal("w v", map.PathOf("wiki.split.right"));
        Assert.Equal("Wiki", map.Root.Find("w")!.Name);
        Assert.Equal("Wiki git", map.Root.Walk(["w", "g"])!.Name);
        Assert.True(map.Root.Find("w")!.IsGroup);
        // Custom pages: the first free letter of their name under g ("d" is Data's, so Deploys gets "e"; Docs "o").
        Assert.Equal("g e", map.PathOf("page.custom.1"));
        Assert.Equal("g o", map.PathOf("page.custom.2"));
        Assert.Equal(KeySource.Auto, map.Root.Walk(["g", "e"])!.Source);
        // A plugin's wish, when free; when taken, a free letter beside it.
        Assert.Equal("x h", map.PathOf("plugin.x.hello"));
        Assert.Equal(KeySource.Plugin, map.Root.Walk(["x", "h"])!.Source);
        Assert.Equal("w c", map.PathOf("plugin.y.clash"));
        // The letters given are remembered, and kept next time even when a new page would like them.
        Assert.Equal("g e", auto["page.custom.1"]);
        var more = Commands();
        more.Insert(5, new KeyRequest("page.custom.0", "Earlier", AutoUnder: "g"));
        var again = KeyMap.Build(more, null, Groups, auto);
        Assert.Equal("g e", again.PathOf("page.custom.1"));
        Assert.Equal("g a", again.PathOf("page.custom.0")); // "e" is kept by Deploys: Earlier gets its next letter
    }

    [Fact]
    public void The_key_file_wins_takes_paths_away_and_names_groups()
    {
        var file = KeyFile.Parse("""
        {
          // comments are fine
          "sequences": {
            "w V": "wiki.split.right",
            "w v": null,
            "g d": "page.dashboard",
            "q q": "no.such.command",
            "g d x": "wiki.split.down",
          },
          "groups": { "w g": "Git for the wiki", "x": "Extras" },
        }
        """);
        var map = KeyMap.Build(Commands(), file, Groups, new Dictionary<string, string>());
        Assert.Equal("w V", map.PathOf("wiki.split.right"));
        // "w v" was taken away: nothing is there, not even the plugin that wanted it.
        Assert.Null(map.Root.Walk(["w", "v"]));
        Assert.Equal("w c", map.PathOf("plugin.y.clash"));
        // The file's "g d" wins over Data's default: Data has no path then.
        Assert.Equal("page.dashboard", map.Root.Walk(["g", "d"])!.CommandId);
        Assert.Null(map.PathOf("page.data"));
        Assert.Equal("Git for the wiki", map.Root.Walk(["w", "g"])!.Name);
        Assert.Equal("Extras", map.Root.Find("x")!.Name);
        // What could not be placed is reported, not thrown.
        Assert.Contains(map.Conflicts, c => c.Contains("no.such.command"));
        Assert.Contains(map.Conflicts, c => c.Contains("g d x"));
        Assert.Equal("w s", map.PathOf("wiki.split.down"));
    }

    [Fact]
    public void The_local_file_lays_over_the_shared_one_and_the_store_edits_the_shared_one()
    {
        var dir = Path.Combine(Path.GetTempPath(), "avamux-keys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new KeyFileStore(dir);
            Assert.Empty(store.Current.Sequences);
            File.WriteAllText(store.MainFile, """{ "sequences": { "w v": "a", "w s": "b" }, "shortcuts": { "x": ["Ctrl+T"] } }""");
            File.WriteAllText(store.LocalFile, """{ "sequences": { "w v": "c" } }""");
            store.Reload();
            Assert.Equal("c", store.Current.Sequences["w v"]);
            Assert.Equal("b", store.Current.Sequences["w s"]);
            Assert.NotNull(store.Current.Shortcuts?["x"]);

            store.SetSequence("w   g p", "wiki.git.push");
            store.SetSequence("t x", null);
            Assert.Equal("wiki.git.push", store.Current.Sequences["w g p"]);
            Assert.True(store.Current.Sequences.ContainsKey("t x"));
            Assert.Null(store.Current.Sequences["t x"]);
            store.SetSequence("t x", null, remove: true);
            Assert.False(store.Current.Sequences.ContainsKey("t x"));
            Assert.Throws<ArgumentException>(() => store.SetSequence("not a path!!", "x"));
            // The rest of the file is kept.
            Assert.Contains("shortcuts", File.ReadAllText(store.MainFile));
            store.ResetSequences();
            Assert.Equal("c", store.Current.Sequences["w v"]); // the local file is not touched
            Assert.False(store.Current.Sequences.ContainsKey("w s"));

            File.WriteAllText(store.MainFile, "{ not json");
            store.Reload();
            Assert.NotNull(store.Error);
        }
        finally { Directory.Delete(dir, true); }
    }
}
