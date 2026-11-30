using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avamux.Core.Commands;
using Avamux.Core.Config;
using Avamux.Core.Logging;
using Avamux.Core.Media;
using Avamux.Core.Plugins;
using Avamux.Core.Workloads;
using Avamux.Plugins;

namespace Avamux.Core.Ai;

/// <summary>One piece of what Help chats know: a section of a document, a group of commands, a plugin's help.</summary>
/// <param name="Source">Where it comes from, as the contents list names it ("Media", "CLI", "Plugin: Dock").</param>
public sealed record KnowledgeSection(string Source, string Title, string Text)
{
    public string Id => Source + " › " + Title;
    /// <summary>About how many tokens it takes (markdown runs at about 3.3 characters a token).</summary>
    public int Tokens => AvamuxKnowledge.TokensOf(Text) + 8;
}

/// <summary>
/// What Help chats know of avamux: its documentation (built in), every command the CLI has, every setting, the help
/// files of installed plugins, how to write for each model family in use, and this user's setup as it is now (paths,
/// plugins, providers, models, workloads, presets, the machines it can reach, the settings changed). Searched by the
/// words of a question when it is too much for a model's context.
/// </summary>
public sealed partial class AvamuxKnowledge
{
    public AvamuxKnowledge(string setup, IReadOnlyList<KnowledgeSection> sections)
    {
        Setup = setup;
        Sections = sections;
        _index = new Index(sections);
    }

    /// <summary>This user's avamux, read now: always given whole.</summary>
    public string Setup { get; }
    public IReadOnlyList<KnowledgeSection> Sections { get; }
    private readonly Index _index;

    public int SetupTokens => TokensOf(Setup);
    public int SectionTokens => Sections.Sum(s => s.Tokens);

    public static int TokensOf(string text) => (int)(text.Length * 0.3);

    // ---- building ----

    /// <summary>
    /// Everything, read now. <paramref name="ownMachines"/>: the model that is to read it runs on the user's own
    /// machines; when it does not, what private presets add to prompts is left out.
    /// </summary>
    public static async Task<AvamuxKnowledge> BuildAsync(AppServices app, bool ownMachines, CancellationToken ct = default)
    {
        var sections = new List<KnowledgeSection>();
        sections.AddRange(Docs());
        sections.AddRange(PluginHelp(app));
        sections.AddRange(Cli(app.Commands));
        sections.AddRange(SettingsReference());
        sections.AddRange(MediaSettingsReference());
        var (setup, writing) = await SetupAsync(app, ownMachines, ct);
        sections.AddRange(writing);
        return new AvamuxKnowledge(setup, sections);
    }

    private static IReadOnlyList<KnowledgeSection>? _docs;

    /// <summary>avamux's documentation (docs/*.md and the README), in sections of a heading each.</summary>
    public static IReadOnlyList<KnowledgeSection> Docs()
    {
        if (_docs is { } known) return known;
        var asm = typeof(AvamuxKnowledge).Assembly;
        var list = new List<KnowledgeSection>();
        var names = asm.GetManifestResourceNames().Where(n => n.StartsWith("Avamux.Docs.", StringComparison.Ordinal) && n.EndsWith(".md", StringComparison.Ordinal))
            .OrderBy(n => n.EndsWith(".README.md", StringComparison.Ordinal) ? 0 : 1).ThenBy(n => n, StringComparer.Ordinal);
        foreach (var name in names)
        {
            using var s = asm.GetManifestResourceStream(name)!;
            using var r = new StreamReader(s);
            var text = r.ReadToEnd();
            var file = name["Avamux.Docs.".Length..^3];
            list.AddRange(Split(DocTitle(text) ?? file, text, file + ".md"));
        }
        return _docs = list;
    }

    private static string? DocTitle(string markdown) =>
        markdown.Split('\n').FirstOrDefault(l => l.StartsWith("# ", StringComparison.Ordinal)) is { } h ? h[2..].Trim() : null;

    /// <summary>
    /// A markdown document as sections: what comes before the first "## " heading, then one per "## " heading (and
    /// one per "### " in a long one), each with its headings, so it reads on its own.
    /// </summary>
    public static List<KnowledgeSection> Split(string source, string markdown, string? file = null)
    {
        const int Long = 7000;
        var sections = new List<KnowledgeSection>();
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var title = "Overview";
        var sb = new StringBuilder();
        var fence = false;
        void Flush()
        {
            var text = sb.ToString().Trim();
            sb.Clear();
            if (text.Length == 0 || text.StartsWith("# ", StringComparison.Ordinal) && !text.Contains('\n')) return;
            if (text.Length <= Long) { sections.Add(new KnowledgeSection(source, title, text)); return; }
            // Long: a section per ### heading under it.
            var sub = new StringBuilder();
            var subTitle = title;
            var inFence = false;
            foreach (var line in text.Split('\n'))
            {
                if (line.StartsWith("```", StringComparison.Ordinal)) inFence = !inFence;
                if (!inFence && line.StartsWith("### ", StringComparison.Ordinal) && sub.Length > 0)
                {
                    sections.Add(new KnowledgeSection(source, subTitle, sub.ToString().Trim()));
                    sub.Clear();
                    subTitle = title + " › " + line[4..].Trim();
                    sub.Append("## ").Append(title).Append('\n');
                }
                sub.Append(line).Append('\n');
            }
            if (sub.ToString().Trim().Length > 0) sections.Add(new KnowledgeSection(source, subTitle, sub.ToString().Trim()));
        }
        foreach (var line in lines)
        {
            if (line.StartsWith("```", StringComparison.Ordinal)) fence = !fence;
            if (!fence && line.StartsWith("## ", StringComparison.Ordinal))
            {
                Flush();
                title = line[3..].Trim();
            }
            // Pictures are of no use to a model that reads the text.
            if (!fence && line.TrimStart().StartsWith("![", StringComparison.Ordinal)) continue;
            sb.Append(line).Append('\n');
        }
        Flush();
        // Each section says which document it is from (the first carries its title already).
        for (var i = 0; i < sections.Count; i++)
            if (!sections[i].Text.StartsWith("# ", StringComparison.Ordinal))
                sections[i] = sections[i] with { Text = $"[{source}{(file is null ? "" : $", {file}")}]\n" + sections[i].Text };
        return sections;
    }

    /// <summary>
    /// The help installed plugins come with: help.md (or HELP.md) and docs/*.md in a plugin's folder, so plugins
    /// that are not part of avamux can say how they are used.
    /// </summary>
    public static List<KnowledgeSection> PluginHelp(AppServices app) =>
        PluginHelp(app.Plugins.Entries.Where(e => e.Source == PluginSource.Folder && e.Location.Length > 0)
            .Select(e => (e.Name, Directory.Exists(e.Location) ? e.Location : Path.GetDirectoryName(e.Location) ?? "")));

    public static List<KnowledgeSection> PluginHelp(IEnumerable<(string Name, string Dir)> plugins)
    {
        var list = new List<KnowledgeSection>();
        foreach (var (name, dir) in plugins)
        {
            if (dir.Length == 0 || !Directory.Exists(dir)) continue;
            var files = new List<string>();
            foreach (var file in new[] { "help.md", "HELP.md", "Help.md" })
                if (File.Exists(Path.Combine(dir, file))) { files.Add(Path.Combine(dir, file)); break; }
            if (Directory.Exists(Path.Combine(dir, "docs"))) files.AddRange(Directory.EnumerateFiles(Path.Combine(dir, "docs"), "*.md").Order(StringComparer.Ordinal));
            foreach (var f in files)
            {
                try
                {
                    if (new FileInfo(f).Length > 512 * 1024) continue;
                    list.AddRange(Split("Plugin: " + name, File.ReadAllText(f)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn("ai", $"Could not read {f}: {ex.Message}"); }
            }
        }
        return list;
    }

    /// <summary>Every command, by group, as `avamux /?` explains them (plugin commands included).</summary>
    public static List<KnowledgeSection> Cli(CommandRegistry commands)
    {
        var list = new List<KnowledgeSection>();
        foreach (var group in commands.All.GroupBy(c => c.Group).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var sb = new StringBuilder();
            sb.Append($"## CLI: avamux {group.Key} …\n");
            sb.Append("Run as `avamux <command> [arguments]` while avamux runs; `avamux ").Append(group.Key).Append(" /?` lists them. Options are `--name value`; flags take no value.\n\n");
            foreach (var c in group.OrderBy(c => c.Name, StringComparer.Ordinal))
            {
                sb.Append("- `avamux ").Append(c.Name);
                foreach (var p in c.Params.Where(p => p.Positional)) sb.Append(p.Required ? $" <{p.Name}>" : $" [{p.Name}]");
                sb.Append("`: ").Append(c.Help.Trim()).Append('\n');
                foreach (var p in c.Params)
                {
                    sb.Append("  - ").Append(p.Positional ? $"<{p.Name}>" : "--" + Kebab(p.Name));
                    if (p.Short is { } sh) sb.Append($" (-{sh})");
                    if (p.Flag) sb.Append(" (flag)");
                    if (p.Multi) sb.Append(" (repeatable)");
                    if (p.Required && !p.Positional) sb.Append(" (required)");
                    if (p.Help.Length > 0) sb.Append(": ").Append(p.Help.Trim());
                    sb.Append('\n');
                }
            }
            list.Add(new KnowledgeSection("CLI", "avamux " + group.Key, sb.ToString().TrimEnd()));
        }
        return list;
    }

    private static string Kebab(string name) => KebabRegex().Replace(name, "$1-$2").ToLowerInvariant();

    [GeneratedRegex("([a-z0-9])([A-Z])")]
    private static partial Regex KebabRegex();

    private static IReadOnlyList<KnowledgeSection>? _settings;

    /// <summary>
    /// Every setting in avamux.json with its default and what it does (from the comments in AppSettings.cs, which is
    /// built in for this).
    /// </summary>
    public static IReadOnlyList<KnowledgeSection> SettingsReference()
    {
        if (_settings is { } known) return known;
        var notes = SettingNotes();
        var list = new List<KnowledgeSection>();
        var defaults = ConfigService.Defaults();
        foreach (var group in typeof(AppSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var key = Camel(group.Name);
            var sb = new StringBuilder();
            sb.Append($"## Settings: {key}.*\n");
            sb.Append("Set in avamux.json (in the home folder; avamux.local.json beside it for this machine only, and the same two files in the folder avamux starts in), on the Settings page, or with `avamux settings set <key> <value>`.\n\n");
            Walk(group.PropertyType, key, defaults[key], sb, notes);
            list.Add(new KnowledgeSection("Settings", key, sb.ToString().TrimEnd()));
        }
        return _settings = list;
    }

    private static void Walk(Type type, string prefix, JsonNode? defaults, StringBuilder sb, Dictionary<(string, string), string> notes)
    {
        foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite))
        {
            var key = prefix + "." + Camel(p.Name);
            var value = defaults?[Camel(p.Name)];
            if (value is JsonObject && p.PropertyType.IsClass && p.PropertyType != typeof(string) && !p.PropertyType.IsGenericType)
            {
                Walk(p.PropertyType, key, value, sb, notes);
                continue;
            }
            var shown = value?.ToJsonString() ?? "null";
            if (shown.Length > 120) shown = shown[..117] + "…";
            sb.Append("- `").Append(key).Append("` = ").Append(shown);
            if (notes.TryGetValue((type.Name, p.Name), out var note)) sb.Append(": ").Append(note);
            sb.Append('\n');
        }
    }

    private static string Camel(string name) => name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];

    /// <summary>The summary comment above each setting in AppSettings.cs, by class and property.</summary>
    private static Dictionary<(string, string), string> SettingNotes()
    {
        var notes = new Dictionary<(string, string), string>();
        using var s = typeof(AvamuxKnowledge).Assembly.GetManifestResourceStream("Avamux.Core.Config.AppSettings.cs");
        if (s is null) return notes;
        using var r = new StreamReader(s);
        var cls = "";
        var summary = new StringBuilder();
        var inSummary = false;
        foreach (var raw in r.ReadToEnd().Split('\n'))
        {
            var line = raw.Trim();
            if (ClassLine().Match(line) is { Success: true } c) { cls = c.Groups[1].Value; summary.Clear(); continue; }
            if (line.StartsWith("///", StringComparison.Ordinal))
            {
                var t = line[3..].Trim();
                if (t.StartsWith("<summary>", StringComparison.Ordinal)) { inSummary = true; summary.Clear(); t = t[9..]; }
                if (t.EndsWith("</summary>", StringComparison.Ordinal)) { t = t[..^10]; summary.Append(' ').Append(t); inSummary = false; continue; }
                if (inSummary) summary.Append(' ').Append(t);
                continue;
            }
            if (PropertyLine().Match(line) is { Success: true } p && summary.Length > 0)
                notes[(cls, p.Groups[1].Value)] = Tags().Replace(summary.ToString(), m => m.Groups[1].Success ? m.Groups[1].Value : "").Trim();
            if (line.Length > 0) summary.Clear();
        }
        return notes;
    }

    [GeneratedRegex(@"^public sealed class (\w+)")]
    private static partial Regex ClassLine();
    [GeneratedRegex(@"^public [\w<>?,\s\[\]]+ (\w+) \{ get; set; \}")]
    private static partial Regex PropertyLine();
    [GeneratedRegex("<(?:see|paramref) (?:cref|name)=\"([^\"]*)\"\\s*/>|<[^>]+>")]
    private static partial Regex Tags();

    /// <summary>What each media mode takes, setting by setting (as a preset's or a chat's settings, or --setting on the CLI).</summary>
    public static List<KnowledgeSection> MediaSettingsReference()
    {
        var list = new List<KnowledgeSection>();
        foreach (var mode in MediaModes.All)
        {
            var sb = new StringBuilder();
            sb.Append($"## Media mode {mode.Name} (`{mode.Id}`): its settings\n{mode.Description} A workload must serve `{mode.Capability}`.\n");
            sb.Append("Set them in a media chat's Settings (the cog in its header), in a preset, or on the CLI: `avamux media run ").Append(mode.Id).Append(" \"…\" --setting key=value`.\n\n");
            foreach (var s in mode.Settings)
            {
                sb.Append("- `").Append(s.Key).Append("` (").Append(s.Name).Append(')');
                if (s.Help.Length > 0) sb.Append(": ").Append(s.Help);
                if (s.Default.Length > 0) sb.Append($" Default {s.Default}.");
                if (s.Choices is { Count: > 0 } ch) sb.Append(" Choices: ").Append(string.Join(", ", ch)).Append('.');
                sb.Append('\n');
            }
            if (PromptHints.For(mode.Id, null) is { } hint) sb.Append("\nWriting for it:\n").Append(hint).Append('\n');
            list.Add(new KnowledgeSection("Media", $"{mode.Name} settings", sb.ToString().TrimEnd()));
        }
        return list;
    }

    // ---- this user's avamux ----

    /// <summary>
    /// This user's avamux as it is now, and how to write for each model family their presets run on (a section each,
    /// searched like the documentation).
    /// </summary>
    internal static async Task<(string Setup, List<KnowledgeSection> Writing)> SetupAsync(AppServices app, bool ownMachines, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var writing = new List<KnowledgeSection>();
        var paths = app.Paths;
        string Home(string p) => p.StartsWith(paths.HomeDir, StringComparison.Ordinal) ? "~" + p[paths.HomeDir.TrimEnd('/').Length..] : p;

        sb.Append("# This avamux (the user's own setup, read when this chat started)\n\n");
        sb.Append($"- avamux {typeof(AvamuxKnowledge).Assembly.GetName().Version?.ToString(3)} on {Os()}, .NET {Environment.Version}.\n");
        sb.Append($"- Started in: {Home(paths.WorkingDir)}\n");
        sb.Append("\n## Where things are\n");
        foreach (var (what, path) in new[]
        {
            ("Data folder (everything below is in it)", paths.DataDir), ("App log (avamux-YYYYMMDD.log)", paths.AppLogsDir), ("Crash reports (crash-YYYYMMDD-HHMMSS-PID.log)", paths.CrashDir),
            ("Scrollback of ended terminals", paths.TerminalLogsDir), ("Event script output", paths.EventLogsDir), ("Wiki pages", paths.WikiDir),
            ("Dashboard files", paths.DashboardDir), ("Plugins", paths.PluginsDir), ("Plugins' own data and settings (config.json each)", Path.Combine(paths.DataDir, "plugin-data")),
            ("Theme files", paths.ThemesDir), ("AI Chat conversations (a folder each: chat.json, media it made)", Path.Combine(app.Ai.Dir, "chats")),
            ("Model servers' logs and pid files (AI Workloads)", app.Workloads.RunDir), ("AI providers (Settings → AI Chat)", paths.StateFile("ai-providers")),
            ("AI Workloads profiles", paths.StateFile("ai-workloads")), ("Settings", Path.Combine(paths.HomeDir, AppPaths.ConfigFileName)), ("Settings for this machine only", Path.Combine(paths.HomeDir, AppPaths.LocalConfigFileName)),
            ("Control socket (the CLI talks to the app through it)", paths.SocketPath),
        })
            sb.Append($"- {what}: {Home(path)}\n");

        sb.Append("\n## Plugins\n");
        foreach (var p in app.Plugins.Entries.OrderBy(e => e.Source).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            var state = !p.Enabled ? "off" : p.Error is { Length: > 0 } err ? "failed to load: " + err : p.Loaded ? "on" : "on (not loaded)";
            sb.Append($"- {p.Name} (`{p.Id}`, {(p.Source == PluginSource.BuiltIn ? "built in" : "installed")}, {state}): {p.Description}\n");
        }
        try
        {
            foreach (var a in app.Plugins.Available().Where(a => app.Plugins.Find(a.Id) is null))
                sb.Append($"- {a.Name} (`{a.Id}`, not installed: `avamux plugin install {a.Id}`): {a.Description}\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        sb.Append("\n## AI Chat providers (agents)\n");
        foreach (var c in app.Ai.Configs)
            sb.Append($"- {c.Name} (`{c.Id}`, {c.Kind}{(c.Enabled ? "" : ", switched off")}{(c.Model.Length > 0 ? ", model " + c.Model : "")}{(c.FullAccess ? ", full access" : "")})\n");
        sb.Append($"- New chats start with: {(app.Config.Settings.Ai.ChatProvider is { Length: > 0 } cp ? cp : "the first provider")}. Media work placement: {app.Config.Settings.Ai.Placement}.\n");

        WorkloadOverview? overview = null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            overview = await app.Workloads.RecentAsync(TimeSpan.FromSeconds(30), cts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { Log.Warn("ai", "Help could not list workloads: " + ex.Message); }

        sb.Append("\n## Chat models (for agent chats on the avamux harness, and for Help chats)\n");
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            var harness = app.Ai.Configs.FirstOrDefault(c => c.Kind == HarnessProvider.KindId) ?? new AiProviderConfig { Id = "avamux", Kind = HarnessProvider.KindId };
            foreach (var m in await app.Ai.Harness.ListModelsAsync(harness, cts.Token))
            {
                var info = ModelCatalog.Describe(app, harness, m, overview);
                sb.Append("- ").Append(info.Name).Append(" (`").Append(info.Id).Append("`)");
                var facts = new List<string>();
                if (Tags(info) is { Length: > 0 } tags) facts.Add(tags);
                if (info.Context is > 0) facts.Add(ModelCatalog.Tokens(info.Context.Value) + " context");
                if (info.Vram is { Length: > 0 } v) facts.Add(v + " on the card");
                if (info.Where.Length > 0) facts.Add(info.Where);
                if (m.Note is { Length: > 0 } note) facts.Add(note);
                if (facts.Count > 0) sb.Append(": ").Append(string.Join("; ", facts));
                sb.Append('\n');
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { sb.Append("- (could not list them: ").Append(ex.Message).Append(")\n"); }

        sb.Append("\n## AI Workloads profiles (model servers avamux can start)\n");
        foreach (var p in app.Workloads.Profiles.Where(p => !p.Hidden).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            var running = overview?.Items.Any(e => e.Info.ProfileId == p.Id && e.Info.State is WorkloadState.Running or WorkloadState.Busy) == true;
            var facts = new List<string> { p.Kind, string.Join("+", WorkloadCapabilities.Of(p)) };
            if (p.Model.Length > 0) facts.Add("model " + Path.GetFileName(p.Model));
            if (p.BaseUrl is { } url) facts.Add(url);
            if (p.Context > 0) facts.Add(ModelCatalog.Tokens(p.Context) + " context");
            if (p.Group.Length > 0) facts.Add("group " + p.Group);
            if (running) facts.Add("running now");
            sb.Append($"- {p.Name} (`{p.Id}`): {string.Join("; ", facts)}{(p.Notes.Length > 0 ? " — " + OneLine(p.Notes, 200) : "")}\n");
        }

        foreach (var server in app.Ai.RemoteChats.Items)
            sb.Append($"- Chat models on {server.Name} (another machine): listed among the chat models above as `remote:{server.Id}|…`.\n");

        List<(IRemoteMediaRunner Runner, RemoteMedia Offer)> offers = [];
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            offers = await app.Media.OffersAsync(ct: cts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { Log.Warn("ai", "Help could not list other machines' media: " + ex.Message); }
        if (offers.Count > 0)
        {
            sb.Append("\n## Media work other machines run (chosen by placement, or by their presets)\n");
            foreach (var (runner, offer) in offers.OrderBy(o => o.Runner.Name).ThenBy(o => o.Offer.Mode))
                sb.Append($"- {runner.Name}: {offer.Name} ({offer.Mode}{(offer.Heavy ? ", takes the whole machine" : "")}{(offer.Ready ? "" : ", not ready")}){(offer.Description.Length > 0 ? ": " + OneLine(offer.Description, 200) : "")}\n");
        }

        sb.Append("\n## Media presets (chosen in a chat's model picker, Media tab; `avamux media presets`)\n");
        sb.Append("A preset may have options, lightest first (Fast, Balanced, High quality …): each its own workload (a bigger quant, a bigger model) and settings, "
            + "with about how much memory (RAM and card together) it needs. Choose one in the model picker's Option row (under the list) or in the chat's Settings; "
            + "the chat keeps it as its effort. Auto picks the best that fits in what is free when the job starts (idle model servers avamux would stop count as free). "
            + "On the CLI: `avamux media run <preset> \"…\" --option balanced`. Video presets can be given a length in seconds (the length setting): avamux fits it to "
            + "the model's frame count, a lower frame rate when the model allows (min-fps), or clips that each carry on from the last frame of the one before (joined; "
            + "on the image-to-video workload when the preset has one), up to max-length.\n");
        var hints = new Dictionary<string, List<string>>();
        foreach (var group in app.Media.Presets.GroupBy(p => p.Mode))
        {
            sb.Append($"### {MediaModes.Get(group.Key).Name}\n");
            foreach (var preset in group)
            {
                ModelInfo? info = null;
                try { info = ModelCatalog.DescribePreset(app, preset, overview, offers); }
                catch (Exception ex) { Log.Warn("ai", $"Help could not describe the preset {preset.Name}: {ex.Message}"); }
                var hidden = preset.Private && !ownMachines;
                var facts = new List<string>();
                if (preset.Private) facts.Add("private");
                if (info is not null && Tags(info) is { Length: > 0 } tags) facts.Add(tags);
                facts.Add("runs on " + (preset.Profile.Length > 0 ? app.Workloads.Profile(preset.Profile)?.Name ?? preset.Profile : info?.Where is { Length: > 0 } w ? w : "the best workload for the mode"));
                if (info?.Vram is { Length: > 0 } v) facts.Add(v + " on the card");
                var settings = preset.Settings.Where(kv => !hidden || kv.Key is not ("prefix" or "negative" or "fill" or "find")).Select(kv => $"{kv.Key}={OneLine(kv.Value, 160)}").ToList();
                if (settings.Count > 0) facts.Add("settings " + string.Join(", ", settings));
                if (preset.PromptHelper is { Length: > 0 } helper) facts.Add("prompt helper " + (app.Ai.Config(helper)?.Name ?? helper));
                if (preset.Options.Count > 0)
                    facts.Add("options " + string.Join(", ", preset.Options.Select(o => $"{o.Name} (`{o.Id}`" + (o.MemoryGb is { } gb ? $", about {gb:0} GB" : "")
                        + (o.Profile.Length > 0 ? ", on " + (app.Workloads.Profile(o.Profile)?.Name ?? o.Profile) : "") + ")")) + (preset.Options.Count(o => o.MemoryGb is not null) >= 2 ? ", and Auto" : ""));
                sb.Append($"- {preset.Name} (`{preset.Id}`): {string.Join("; ", facts)}{(preset.Description.Length > 0 ? " — " + OneLine(preset.Description, 200) : "")}\n");
                if (!hidden && info?.Hints is { Length: > 0 } hint)
                {
                    if (!hints.TryGetValue(hint, out var names)) hints[hint] = names = [];
                    names.Add(preset.Name);
                }
            }
        }
        foreach (var (hint, names) in hints)
            writing.Add(new KnowledgeSection("Writing prompts", string.Join(", ", names.Take(4)) + (names.Count > 4 ? $" and {names.Count - 4} more" : ""),
                $"## How to write prompts for {string.Join(", ", names)}\n{hint}"));

        var changed = ChangedSettings(app);
        if (changed.Count > 0)
        {
            sb.Append("\n## Settings changed from the defaults\n");
            foreach (var (k, v) in changed) sb.Append($"- `{k}` = {v}\n");
        }
        return (sb.ToString().TrimEnd(), writing);
    }

    /// <summary>What a model can do and is, and whether it runs (where it runs is said apart).</summary>
    private static string Tags(ModelInfo info) => string.Join(", ", info.Tags.Where(t => t.Kind != TagKind.Where).Select(t => t.Text));

    private static string Os()
    {
        try
        {
            if (OperatingSystem.IsLinux() && File.Exists("/etc/os-release"))
                foreach (var line in File.ReadLines("/etc/os-release"))
                    if (line.StartsWith("PRETTY_NAME=", StringComparison.Ordinal)) return line[12..].Trim('"') + $" (Linux {Environment.OSVersion.Version})";
        }
        catch (IOException) { }
        return System.Runtime.InteropServices.RuntimeInformation.OSDescription;
    }

    private static string OneLine(string text, int max)
    {
        var t = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return t.Length <= max ? t : t[..(max - 1)] + "…";
    }

    /// <summary>Settings whose value is not the default, secrets left out.</summary>
    internal static List<(string Key, string Value)> ChangedSettings(AppServices app)
    {
        var list = new List<(string, string)>();
        var now = JsonUtil.ToNode(app.Config.Settings);
        void Diff(JsonNode? a, JsonNode? b, string prefix)
        {
            if (a is JsonObject oa)
            {
                foreach (var (k, v) in oa) Diff(v, (b as JsonObject)?[k], prefix.Length == 0 ? k : prefix + "." + k);
                return;
            }
            var sa = a?.ToJsonString() ?? "null";
            if (sa == (b?.ToJsonString() ?? "null")) return;
            list.Add((prefix, Secret().IsMatch(prefix) ? "(set)" : sa.Length > 160 ? sa[..157] + "…" : sa));
        }
        Diff(now, ConfigService.Defaults(), "");
        return list;
    }

    [GeneratedRegex("token|secret|password|apikey|api_key|key$", RegexOptions.IgnoreCase)]
    private static partial Regex Secret();

    // ---- what is given ----

    /// <summary>The sections, a line each per source: what there is to ask about.</summary>
    public string Contents()
    {
        var sb = new StringBuilder("## Contents of the reference\n");
        foreach (var g in Sections.GroupBy(s => s.Source))
            sb.Append("- ").Append(g.Key).Append(": ").Append(string.Join(" · ", g.Select(s => s.Title).Distinct())).Append('\n');
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// The sections that best answer <paramref name="question"/> (and, less, <paramref name="earlier"/>: the question
    /// before it, for a follow-up), within <paramref name="budget"/> tokens, leaving out those in <paramref name="given"/>.
    /// </summary>
    public List<KnowledgeSection> Search(string question, int budget, IReadOnlySet<string>? given = null, string? earlier = null)
    {
        var picked = new List<KnowledgeSection>();
        var scores = _index.Score(question, earlier);
        if (scores.Count == 0) return picked;
        var best = scores.Max(s => s.Score);
        var used = 0;
        var order = new List<int>();
        foreach (var (i, score) in scores.OrderByDescending(s => s.Score))
        {
            if (score < best * 0.12) break;
            var s = Sections[i];
            if (given?.Contains(s.Id) == true) continue;
            if (used + s.Tokens > budget) continue;
            order.Add(i);
            used += s.Tokens;
            if (used >= budget * 0.97) break;
        }
        // In the order of the reference, so a document's sections read in turn.
        picked.AddRange(order.Order().Select(i => Sections[i]));
        return picked;
    }

    /// <summary>A small BM25 index over the sections: titles count three times, words are folded to a stem.</summary>
    private sealed class Index
    {
        private readonly List<Dictionary<string, double>> _docs = [];
        private readonly Dictionary<string, int> _df = [];
        private readonly double _avg;

        public Index(IReadOnlyList<KnowledgeSection> sections)
        {
            foreach (var s in sections)
            {
                var tf = new Dictionary<string, double>();
                foreach (var w in Words(s.Source + " " + s.Title)) tf[w] = tf.GetValueOrDefault(w) + 3;
                foreach (var w in Words(s.Text)) tf[w] = tf.GetValueOrDefault(w) + 1;
                _docs.Add(tf);
                foreach (var w in tf.Keys) _df[w] = _df.GetValueOrDefault(w) + 1;
            }
            _avg = _docs.Count == 0 ? 1 : _docs.Average(d => d.Values.Sum());
        }

        public List<(int Index, double Score)> Score(string question, string? earlier)
        {
            var query = new Dictionary<string, double>();
            foreach (var w in Expand(Words(question))) query[w] = Math.Max(query.GetValueOrDefault(w), 1);
            if (earlier is { Length: > 0 })
                foreach (var w in Expand(Words(earlier))) query[w] = Math.Max(query.GetValueOrDefault(w), 0.4);
            var results = new List<(int, double)>();
            const double k1 = 1.2, b = 0.75;
            for (var i = 0; i < _docs.Count; i++)
            {
                var d = _docs[i];
                var len = d.Values.Sum();
                double score = 0;
                foreach (var (w, weight) in query)
                {
                    if (!d.TryGetValue(w, out var tf)) continue;
                    var idf = Math.Log(1 + (_docs.Count - _df[w] + 0.5) / (_df[w] + 0.5));
                    score += weight * idf * tf * (k1 + 1) / (tf + k1 * (1 - b + b * len / _avg));
                }
                if (score > 0) results.Add((i, score));
            }
            return results;
        }

        private static readonly Dictionary<string, string[]> Synonyms = new()
        {
            ["picture"] = ["image"], ["image"] = ["picture"], ["photo"] = ["picture", "image"], ["pic"] = ["picture"], ["img"] = ["image"],
            ["crash"] = ["crashe", "report"], ["crashe"] = ["crash"], ["log"] = ["logs"], ["voice"] = ["speech"], ["tt"] = ["speech"], ["speak"] = ["speech"],
            ["stt"] = ["transcription"], ["transcribe"] = ["transcription"], ["dictate"] = ["transcription"], ["llm"] = ["model", "chat"],
            ["gpu"] = ["vram", "card"], ["vram"] = ["card", "gpu"], ["inpaint"] = ["mask", "repaint"], ["outpaint"] = ["expand", "larger"],
            ["bigger"] = ["larger", "expand"], ["extend"] = ["expand", "larger"], ["widen"] = ["expand", "larger"], ["erase"] = ["remove"], ["delete"] = ["remove"],
            ["reference"] = ["picture", "attach"], ["combine"] = ["reference", "picture"], ["merge"] = ["combine"], ["hotkey"] = ["keyboard", "shortcut"],
            ["shortcut"] = ["keyboard"], ["key"] = ["keyboard"], ["config"] = ["setting"], ["option"] = ["setting"], ["preference"] = ["setting"],
            ["prompt"] = ["write", "describe"], ["video"] = ["video"], ["song"] = ["music"], ["agent"] = ["provider"], ["mcp"] = ["tool"],
            ["store"] = ["folder"], ["stored"] = ["folder"], ["where"] = ["folder"], ["file"] = ["folder"], ["slow"] = ["speed", "vram"],
            ["remote"] = ["machine"], ["ocr"] = ["vision", "read"], ["receipt"] = ["receipts"],
        };

        private static IEnumerable<string> Expand(IEnumerable<string> words)
        {
            foreach (var w in words)
            {
                yield return w;
                if (Synonyms.TryGetValue(w, out var more)) foreach (var m in more) yield return Stem(m);
            }
        }

        private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
        {
            "a", "an", "the", "and", "or", "of", "to", "in", "on", "for", "with", "by", "at", "is", "it", "its", "be", "are", "was", "as", "this",
            "that", "do", "doe", "can", "could", "would", "should", "how", "what", "which", "who", "i", "me", "my", "you", "your", "we", "if",
            "from", "into", "then", "than", "so", "use", "using", "want", "like", "there", "here", "not", "no", "yes", "get", "any", "some",
            "one", "them", "they", "their", "has", "have", "had", "will", "about", "when", "up", "out", "all", "also", "only", "just", "make",
        };

        internal static IEnumerable<string> Words(string text)
        {
            foreach (Match m in WordRegex().Matches(text.ToLowerInvariant()))
            {
                var w = Stem(m.Value);
                if (w.Length > 1 && !Stop.Contains(w)) yield return w;
            }
        }

        internal static string Stem(string w)
        {
            if (w.EndsWith("'s", StringComparison.Ordinal)) w = w[..^2];
            if (w.Length > 5 && w.EndsWith("ies", StringComparison.Ordinal)) return w[..^3] + "y";
            if (w.Length > 5 && w.EndsWith("ing", StringComparison.Ordinal)) return w[..^3];
            if (w.Length > 4 && w.EndsWith("ed", StringComparison.Ordinal)) return w[..^2];
            if (w.Length > 3 && w.EndsWith('s') && !w.EndsWith("ss", StringComparison.Ordinal)) return w[..^1];
            return w;
        }
    }

    [GeneratedRegex(@"[a-z0-9][a-z0-9_.+]*[a-z0-9]|[a-z0-9]")]
    private static partial Regex WordRegex();
}
