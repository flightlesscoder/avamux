using System.Xml.Linq;

namespace Avamux.Core.OpenWith;

/// <summary>
/// "Open with" on macOS. The list comes from what each app's Info.plist says it can open (CFBundleDocumentTypes),
/// so avamux has to run from an app bundle (scripts/install-mac.sh builds avamux.app). Adding a kind writes an
/// entry for it there, ranked Alternate (offered, never made the default), signs the bundle again for this Mac only
/// (an edited Info.plist no longer matches the old signature), and has Launch Services read the bundle again.
/// It is not offered the other way: macOS keeps its own record of which apps open what, and the choices people make
/// in Finder live there too, so taking a kind back out is not something avamux can do reliably.
/// </summary>
public sealed class MacOpenWith(MacOpenWith.Env env) : IOpenWithPlatform
{
    /// <param name="Bundle">The avamux.app avamux runs from, or null when it does not run from one.</param>
    /// <param name="Run">Runs a tool: exit code and output, or null when it is not there.</param>
    public sealed record Env(string? Bundle, Func<string, string[], Task<(int Code, string Out, string Err)?>> Run)
    {
        public static Env FromSystem(string program) => new(BundleOf(program), OpenWithService.RunAsync);
    }

    /// <summary>The .app folder a program runs from (…/avamux.app/Contents/MacOS/avamux), or null.</summary>
    public static string? BundleOf(string program)
    {
        var macOs = Path.GetDirectoryName(Path.GetFullPath(program));
        var contents = macOs is null ? null : Path.GetDirectoryName(macOs);
        var bundle = contents is null ? null : Path.GetDirectoryName(contents);
        return bundle is not null && Path.GetFileName(macOs) == "MacOS" && Path.GetFileName(contents) == "Contents" && bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? bundle : null;
    }

    public const string LsRegister = "/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister";
    /// <summary>The key avamux marks its own document types with (Launch Services ignores keys it does not know).</summary>
    public const string KindKey = "AvamuxKind";

    public string Name => "macos";
    private string? PlistFile => env.Bundle is null ? null : Path.Combine(env.Bundle, "Contents", "Info.plist");

    private const string About =
        "Adds the kinds you tick to the list of files avamux.app says it can open (its Info.plist), signs the app again for this Mac only, " +
        "and has macOS read it again, so Finder offers avamux under Open With. avamux is listed as an alternative, never made the default. " +
        "This cannot be undone from avamux: macOS keeps its own record of which apps open what (and of choices made in Finder, such as Change All…), " +
        "so avamux cannot reliably take itself back out, and a kind once added stays ticked. To take avamux out of Open With, delete avamux.app " +
        "and build it again with scripts/install-mac.sh --no-open-with; macOS forgets it as it notices.";

    public OpenWithStatus Status(OpenWithManifest m)
    {
        if (PlistFile is not { } file || !File.Exists(file))
            return new(false, false, [], [], env.Bundle, null,
                "avamux is not running from avamux.app, and Finder's Open With only lists apps. Build and install the app with scripts/install-mac.sh, start avamux from it, and come back here.");
        var kinds = DeclaredKinds(Load(file)).ToList();
        return new(true, false, kinds, m.Kinds.Except(kinds).ToList(), env.Bundle, Path.Combine(env.Bundle!, "Contents", "MacOS", "avamux"), About);
    }

    public async Task<OpenWithResult> ApplyAsync(OpenWithManifest m, IReadOnlyList<FileKind> kinds)
    {
        var file = PlistFile ?? throw new InvalidOperationException("avamux is not running from avamux.app.");
        // Info.plist may be binary; plutil turns it into XML (on macOS it is always there).
        if (!File.ReadAllText(file).TrimStart().StartsWith('<')) await env.Run("plutil", ["-convert", "xml1", file]);
        var doc = Load(file);
        var before = DeclaredKinds(doc).ToList();
        var added = kinds.Where(k => !before.Contains(k.Id)).ToList();
        foreach (var kind in added) AddKind(doc, kind);
        if (added.Count > 0) doc.Save(file);

        var done = new List<string>();
        var left = new List<string>();
        if (added.Count > 0)
        {
            done.Add($"avamux.app now says it can open {string.Join(", ", added.Select(k => k.InText))}.");
            var sign = await env.Run("codesign", ["--force", "--deep", "--sign", "-", env.Bundle!]);
            if (sign is { Code: 0 }) done.Add("Signed it again for this Mac.");
            else left.Add("Could not sign avamux.app again (" + (sign?.Err.Trim() is { Length: > 0 } e ? e : "codesign is missing") + "); macOS may refuse to open it until it is: codesign --force --deep --sign - " + env.Bundle);
        }
        var register = await env.Run(LsRegister, ["-f", env.Bundle!]);
        if (register is { Code: 0 }) done.Add("Asked macOS to read the app again; Finder may take a moment (or a restart of Finder) to show the change.");
        else left.Add("Could not run lsregister; macOS will see the change the next time it looks at avamux.app.");
        var kept = before.Except(kinds.Select(k => k.Id)).ToList();
        if (kept.Count > 0) left.Add($"{string.Join(", ", kept.Select(k => FileKinds.Find(k)?.Name ?? k))} stay: on macOS avamux cannot take a kind back out.");
        m.Bundle = env.Bundle;
        m.Kinds = before.Union(added.Select(k => k.Id)).ToList();
        return new OpenWithResult(m.Kinds, done, left);
    }

    public Task<OpenWithResult> RemoveAsync(OpenWithManifest m) => throw new NotSupportedException(About);

    private static XDocument Load(string file) => XDocument.Load(file, LoadOptions.PreserveWhitespace);

    /// <summary>The top-level dict of a plist.</summary>
    private static XElement Root(XDocument doc) => doc.Root?.Element("dict") ?? throw new InvalidDataException("Info.plist has no dict.");

    /// <summary>The value element after a key in a dict, or null.</summary>
    private static XElement? Value(XElement dict, string key) =>
        dict.Elements("key").FirstOrDefault(k => k.Value == key)?.ElementsAfterSelf().FirstOrDefault();

    public static IEnumerable<string> DeclaredKinds(XDocument doc) =>
        (Value(Root(doc), "CFBundleDocumentTypes")?.Elements("dict") ?? []).Select(d => Value(d, KindKey)?.Value).OfType<string>().Distinct();

    /// <summary>
    /// The document type entries for a kind: one by type identifier and, for files that have none macOS knows
    /// (.cs, .sql, .patch), one by extension (an entry that names types ignores its extensions).
    /// </summary>
    public static void AddKind(XDocument doc, FileKind kind)
    {
        var root = Root(doc);
        if (Value(root, "CFBundleDocumentTypes") is not { } types)
        {
            types = new XElement("array");
            root.Add(new XElement("key", "CFBundleDocumentTypes"), types);
        }
        XElement Entry(string listKey, IEnumerable<string> items) => new("dict",
            new XElement("key", "CFBundleTypeName"), new XElement("string", kind.Name),
            new XElement("key", "CFBundleTypeRole"), new XElement("string", kind.MacRole),
            new XElement("key", "LSHandlerRank"), new XElement("string", "Alternate"),
            new XElement("key", listKey), new XElement("array", items.Select(i => new XElement("string", i))),
            new XElement("key", KindKey), new XElement("string", kind.Id));
        if (kind.MacTypes.Length > 0) types.Add(Entry("LSItemContentTypes", kind.MacTypes));
        if (kind.MacExtensions.Length > 0) types.Add(Entry("CFBundleTypeExtensions", kind.MacExtensions));
    }
}
