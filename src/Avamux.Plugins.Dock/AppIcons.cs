using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;
using Avamux.Plugins.Shared;
using SkiaSharp;
using Svg.Skia;

namespace Avamux.Plugins.Dock;

/// <summary>
/// A freedesktop icon theme with the themes it inherits from: finds the file for an icon name ("firefox",
/// "org.kde.dolphin") at about the size wanted, as the desktop itself would.
/// </summary>
internal sealed class IconTheme
{
    private sealed record Dir(string Path, int Size, int Min, int Max, int Threshold, int Scale, string Type);

    private readonly IReadOnlyList<string> _bases;
    private readonly IReadOnlyList<string> _pixmaps;
    private readonly ConcurrentDictionary<string, List<Dir>> _dirs = new();
    private readonly ConcurrentDictionary<(string, int), string?> _found = new();

    /// <summary>The theme and those it inherits from, ending with hicolor.</summary>
    public IReadOnlyList<string> Chain { get; }

    public IconTheme(string theme, IReadOnlyList<string> bases, IReadOnlyList<string> pixmaps)
    {
        _bases = bases;
        _pixmaps = pixmaps;
        var chain = new List<string>();
        void Add(string name)
        {
            if (name.Length == 0 || chain.Contains(name) || chain.Count > 12) return;
            chain.Add(name);
            foreach (var parent in Commas(IndexOf(name)?.Get("Inherits", "Icon Theme"))) Add(parent);
        }
        Add(theme);
        chain.Remove("hicolor");
        chain.Add("hicolor");
        Chain = chain;
    }

    /// <summary>The theme the desktop uses: KDE's from kdeglobals, GNOME's from gsettings, else hicolor.</summary>
    public static async Task<IconTheme> ForThisDesktopAsync()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } c ? c : Path.Combine(home, ".config");
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } h ? h : Path.Combine(home, ".local", "share");
        var dataDirs = (Environment.GetEnvironmentVariable("XDG_DATA_DIRS") is { Length: > 0 } d ? d : "/usr/local/share:/usr/share").Split(':', StringSplitOptions.RemoveEmptyEntries);
        var data = new[] { dataHome }.Concat(dataDirs).Concat([Path.Combine(dataHome, "flatpak", "exports", "share"), "/var/lib/flatpak/exports/share"]).Distinct().ToList();
        var bases = new[] { Path.Combine(home, ".icons") }.Concat(data.Select(x => Path.Combine(x, "icons"))).Distinct().ToList();
        var pixmaps = data.Select(x => Path.Combine(x, "pixmaps")).Append("/usr/share/pixmaps").Distinct().ToList();

        string? theme = null;
        var desktops = DesktopEntry.CurrentDesktops();
        if (desktops.Any(x => x.Equals("KDE", StringComparison.OrdinalIgnoreCase)))
        {
            var globals = Path.Combine(configHome, "kdeglobals");
            try { if (File.Exists(globals)) theme = new DesktopEntry(await File.ReadAllTextAsync(globals)).Get("Theme", "Icons"); } catch { }
            theme ??= "breeze";
        }
        else if (Proc.Exists("gsettings"))
        {
            var r = await Proc.RunAsync("gsettings", ["get", "org.gnome.desktop.interface", "icon-theme"], TimeSpan.FromSeconds(5));
            if (r.Ok) theme = r.Stdout.Trim().Trim('\'');
        }
        return new IconTheme(theme ?? "hicolor", bases, pixmaps);
    }

    /// <summary>index.theme lists are separated by commas (desktop files use semicolons).</summary>
    private static IEnumerable<string> Commas(string? value) => (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private DesktopEntry? IndexOf(string theme)
    {
        foreach (var b in _bases)
        {
            var index = Path.Combine(b, theme, "index.theme");
            try { if (File.Exists(index)) return DesktopEntry.Load(index); } catch { }
        }
        return null;
    }

    /// <summary>A theme's size folders in one base folder, from its index.theme.</summary>
    private List<Dir> DirsOf(string themeDir) => _dirs.GetOrAdd(themeDir, folder =>
    {
        var list = new List<Dir>();
        var file = Path.Combine(folder, "index.theme");
        if (!File.Exists(file))
        {
            // No index (some flatpak exports): every folder, its size taken from a name like 48x48.
            if (!Directory.Exists(folder)) return list;
            foreach (var sizeDir in Directory.EnumerateDirectories(folder))
            {
                var name = Path.GetFileName(sizeDir);
                var size = name == "scalable" ? 48 : int.TryParse(name.Split('x', '@')[0], out var n) ? n : 0;
                if (size == 0) continue;
                foreach (var context in Directory.EnumerateDirectories(sizeDir))
                    list.Add(new Dir(context, size, name == "scalable" ? 1 : size, name == "scalable" ? 512 : size, 2, 1, name == "scalable" ? "Scalable" : "Fixed"));
            }
            return list;
        }
        try
        {
            var e = DesktopEntry.Load(file);
            foreach (var d in Commas(e.Get("Directories", "Icon Theme")).Concat(Commas(e.Get("ScaledDirectories", "Icon Theme"))).Distinct())
            {
                int Int(string key, int otherwise) => int.TryParse(e.Get(key, d), out var v) ? v : otherwise;
                var size = Int("Size", 0);
                if (size == 0) continue;
                list.Add(new Dir(Path.Combine(folder, d), size, Int("MinSize", size), Int("MaxSize", size), Int("Threshold", 2), Int("Scale", 1), e.Get("Type", d) ?? "Threshold"));
            }
        }
        catch { }
        return list;
    });

    private static int Distance(Dir d, int size) => d.Type switch
    {
        "Fixed" => Math.Abs(d.Size * d.Scale - size),
        "Scalable" => size < d.Min * d.Scale ? d.Min * d.Scale - size : size > d.Max * d.Scale ? size - d.Max * d.Scale : 0,
        _ => size < (d.Size - d.Threshold) * d.Scale ? (d.Size - d.Threshold) * d.Scale - size : size > (d.Size + d.Threshold) * d.Scale ? size - (d.Size + d.Threshold) * d.Scale : 0,
    };

    private static readonly string[] Extensions = [".png", ".svg", ".svgz"];

    /// <summary>The icon's file: a path as it is, else the closest size in the theme (or those it inherits from), else pixmaps.</summary>
    public string? Find(string name, int size = 48)
    {
        if (name.Length == 0) return null;
        if (Path.IsPathRooted(name)) return File.Exists(name) ? name : null;
        return _found.GetOrAdd((name, size), _ =>
        {
            foreach (var theme in Chain)
            {
                string? best = null;
                var bestDistance = int.MaxValue;
                foreach (var b in _bases)
                {
                    var themeDir = Path.Combine(b, theme);
                    if (!Directory.Exists(themeDir)) continue;
                    foreach (var d in DirsOf(themeDir))
                    {
                        var distance = Distance(d, size);
                        if (distance >= bestDistance) continue;
                        foreach (var ext in Extensions)
                        {
                            var file = Path.Combine(d.Path, name + ext);
                            if (!File.Exists(file)) continue;
                            best = file;
                            bestDistance = distance;
                            break;
                        }
                    }
                }
                if (best is not null) return best;
            }
            foreach (var p in _pixmaps)
                foreach (var ext in Extensions)
                    if (Path.Combine(p, name + ext) is var file && File.Exists(file)) return file;
            return null;
        });
    }
}

/// <summary>The pictures of pinned things and apps: from the icon theme on Linux, from the app bundle on macOS.</summary>
internal static class AppIcons
{
    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> Loaded = new();
    private static Task<IconTheme>? _theme;

    /// <summary>Lets tests use a theme of their own.</summary>
    public static Task<IconTheme> Theme
    {
        get => _theme ??= IconTheme.ForThisDesktopAsync();
        set => _theme = value;
    }

    /// <summary>Where macOS icons converted to PNG are kept.</summary>
    public static string CacheFolder { get; set; } = Path.Combine(Path.GetTempPath(), "avamux-icons");

    /// <summary>The icon file for something pinned: the first of <see cref="FilesForAsync"/>.</summary>
    public static async Task<string?> FileForAsync(DockItem item, IReadOnlyList<AppInfo>? apps, int size = 48) =>
        (await FilesForAsync(item, apps, size)).FirstOrDefault();

    /// <summary>The picture for something pinned: the first of its icon files that draws (some SVGs draw nothing here).</summary>
    public static async Task<Bitmap?> PictureForAsync(DockItem item, IReadOnlyList<AppInfo>? apps, int px)
    {
        foreach (var file in await FilesForAsync(item, apps, px))
            if (await LoadAsync(file, px) is { } bitmap) return bitmap;
        return null;
    }

    /// <summary>The icon files for something pinned, best first: from the icon theme on Linux, the bundle's .icns on macOS.</summary>
    public static async Task<List<string>> FilesForAsync(DockItem item, IReadOnlyList<AppInfo>? apps, int size = 48)
    {
        if (OperatingSystem.IsMacOS()) return await MacFileForAsync(item) is { } icns ? [icns] : [];
        var theme = await Theme;
        var names = item.Kind switch
        {
            DockItemKind.App => AppIconNames(item.Target, apps),
            DockItemKind.Folder => [FolderIcon(item.Target), "folder"],
            DockItemKind.File => item.Target.EndsWith(".desktop", StringComparison.Ordinal) ? AppIconNames(item.Target, apps) : ["text-x-generic", "unknown"],
            DockItemKind.Url => ["internet-web-browser", "applications-internet", "text-html"],
            _ => [],
        };
        return names.Select(n => theme.Find(n, size)).OfType<string>().Distinct().ToList();
    }

    public static async Task<string?> FileForNameAsync(string iconNameOrPath, int size = 48) =>
        iconNameOrPath.Trim() is { Length: > 0 } n ? (await Theme).Find(n, size) : null;

    /// <summary>The icon names to try for an app: its desktop file's Icon=, then its id (flatpaks are named after it).</summary>
    public static List<string> AppIconNames(string target, IReadOnlyList<AppInfo>? apps)
    {
        var names = new List<string>();
        if (target.StartsWith("preferred://", StringComparison.Ordinal))
        {
            names.AddRange(target["preferred://".Length..] switch
            {
                "browser" => ["internet-web-browser"], "filemanager" => ["system-file-manager", "folder"], "mail" => ["internet-mail"],
                "terminal" => ["utilities-terminal"], _ => ["application-x-executable"],
            });
            return names;
        }
        string? icon = null;
        // The desktop file as menus find it now (the user's own copy first), else the app list's.
        var file = target.StartsWith('/') ? target : DesktopFileOf(target);
        try { if (file is not null && File.Exists(file)) icon = DesktopEntry.Load(file).Get("Icon"); } catch { }
        icon ??= apps?.FirstOrDefault(a => a.Id == target)?.Icon;
        if (icon is { Length: > 0 }) names.Add(icon);
        var id = Path.GetFileName(target);
        if (id.EndsWith(".desktop", StringComparison.Ordinal)) id = id[..^8];
        names.Add(id);
        names.Add(id.ToLowerInvariant());
        names.AddRange(["application-x-executable", "applications-other", "system-run"]);
        return names.Distinct().ToList();
    }

    /// <summary>Lets tests say where desktop files are (normally the XDG applications folders).</summary>
    public static Func<IEnumerable<string>> AppFolders { get; set; } = LinuxApps.Folders;

    /// <summary>The desktop file for an id, from the first applications folder that has it.</summary>
    public static string? DesktopFileOf(string id)
    {
        if (!id.EndsWith(".desktop", StringComparison.Ordinal)) return null;
        foreach (var folder in AppFolders())
        {
            var file = Path.Combine(folder, id);
            if (File.Exists(file)) return file;
            // kde-foo.desktop may be kde/foo.desktop.
            var dash = id.IndexOf('-');
            if (dash > 0 && Path.Combine(folder, id[..dash], id[(dash + 1)..]) is var nested && File.Exists(nested)) return nested;
        }
        return null;
    }

    /// <summary>Forgets the pictures loaded, so changed icons are read again.</summary>
    public static void Forget()
    {
        Loaded.Clear();
        _theme = null;
    }

    private static string FolderIcon(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var p = path.TrimEnd('/');
        if (p == home) return "user-home";
        return Path.GetFileName(p).ToLowerInvariant() switch
        {
            "downloads" => "folder-download", "documents" => "folder-documents", "pictures" => "folder-pictures", "music" => "folder-music",
            "videos" => "folder-videos", "desktop" => "user-desktop", "projects" or "src" or "code" => "folder-development", _ => "folder",
        };
    }

    // ---- macOS ----

    private static async Task<string?> MacFileForAsync(DockItem item)
    {
        const string types = "/System/Library/CoreServices/CoreTypes.bundle/Contents/Resources/";
        string? icns = item.Kind switch
        {
            DockItemKind.App => await BundleIconAsync(item.Target),
            DockItemKind.Folder => types + "GenericFolderIcon.icns",
            DockItemKind.Url => types + "GenericURLIcon.icns",
            DockItemKind.File => types + "GenericDocumentIcon.icns",
            _ => null,
        };
        return icns is not null && File.Exists(icns) ? icns : null;
    }

    /// <summary>An app bundle's .icns, from CFBundleIconFile (read with defaults, which reads binary plists too).</summary>
    public static async Task<string?> BundleIconAsync(string app)
    {
        var resources = Path.Combine(app, "Contents", "Resources");
        var r = await Proc.RunAsync("defaults", ["read", Path.Combine(app, "Contents", "Info"), "CFBundleIconFile"], TimeSpan.FromSeconds(5));
        if (r.Ok && r.Stdout.Trim() is { Length: > 0 } name)
        {
            var file = Path.Combine(resources, name.EndsWith(".icns", StringComparison.OrdinalIgnoreCase) ? name : name + ".icns");
            if (File.Exists(file)) return file;
        }
        // Without one (icons in Assets.car only): the first .icns, else none.
        return Directory.Exists(resources) ? Directory.EnumerateFiles(resources, "*.icns").FirstOrDefault() : null;
    }

    // ---- pictures ----

    /// <summary>The picture of an icon file at a size (SVG drawn, PNG scaled, macOS .icns converted), once per file and size.</summary>
    public static Task<Bitmap?> LoadAsync(string? file, int px) =>
        file is null ? Task.FromResult<Bitmap?>(null) : Loaded.GetOrAdd($"{px}:{file}", _ => Task.Run(() => Load(file, px)));

    private static async Task<Bitmap?> Load(string file, int px)
    {
        try
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext is ".svg" or ".svgz") return Svg(file, px);
            if (ext == ".icns") return await IcnsAsync(file, px);
            if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".ico" or ".webp")
            {
                await using var s = File.OpenRead(file);
                return Bitmap.DecodeToWidth(s, px, BitmapInterpolationMode.HighQuality);
            }
        }
        catch { /* not a picture we can read: no icon */ }
        return null;
    }

    private static Bitmap? Svg(string file, int px)
    {
        using var raw = File.OpenRead(file);
        var gz = raw.ReadByte() == 0x1f && raw.ReadByte() == 0x8b;
        raw.Position = 0;
        using Stream stream = gz ? new GZipStream(raw, CompressionMode.Decompress) : raw;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        buffer.Position = 0;
        using var svg = new SKSvg();
        if (svg.Load(buffer) is not { } picture) return null;
        var bounds = picture.CullRect;
        if (bounds.Width <= 0 || bounds.Height <= 0) return null;
        using var bitmap = new SKBitmap(new SKImageInfo(px, px, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            var scale = Math.Min(px / bounds.Width, px / bounds.Height);
            canvas.Translate((px - bounds.Width * scale) / 2, (px - bounds.Height * scale) / 2);
            canvas.Scale(scale);
            canvas.Translate(-bounds.Left, -bounds.Top);
            canvas.DrawPicture(picture);
        }
        // Nothing drawn (an SVG this library reads wrongly): no picture, so the next icon is tried.
        var pixels = bitmap.GetPixelSpan();
        var drawn = false;
        for (var i = 3; i < pixels.Length && !drawn; i += 4) drawn = pixels[i] != 0;
        if (!drawn) return null;
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        using var ms = new MemoryStream(png.ToArray());
        return new Bitmap(ms);
    }

    /// <summary>A macOS .icns as PNG, converted by sips and kept in the cache folder.</summary>
    private static async Task<Bitmap?> IcnsAsync(string file, int px)
    {
        Directory.CreateDirectory(CacheFolder);
        var key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes($"{file}|{File.GetLastWriteTimeUtc(file):O}|{px}")))[..16];
        var png = Path.Combine(CacheFolder, key + ".png");
        if (!File.Exists(png))
        {
            var r = await Proc.RunAsync("sips", ["-s", "format", "png", "-Z", px.ToString(), file, "--out", png], TimeSpan.FromSeconds(15));
            if (!r.Ok || !File.Exists(png)) return null;
        }
        await using var s = File.OpenRead(png);
        return Bitmap.DecodeToWidth(s, px, BitmapInterpolationMode.HighQuality);
    }
}
