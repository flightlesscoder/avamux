using System.Security;
using System.Text.RegularExpressions;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Dock;

/// <summary>A launcher as the user writes it: what it is called and what it runs.</summary>
internal sealed record LauncherSpec(string Name, string Command, string Icon = "", string Comment = "", string Cwd = "", bool Terminal = false, string Categories = "");

/// <summary>A launcher of the user's: a desktop file in ~/.local/share/applications, or an app in ~/Applications.</summary>
internal sealed record Launcher(string Id, string Path, LauncherSpec Spec, bool MadeHere, bool OverridesSystem);

/// <summary>Making, editing and removing launchers, which then show in menus and can be pinned.</summary>
internal interface ILaunchers
{
    string Folder { get; }
    List<Launcher> List();
    Launcher Save(LauncherSpec spec, Launcher? existing = null);
    void Remove(Launcher launcher);
    /// <summary>A copy of an installed app's launcher that the user can change (Linux: it then replaces the system's for them).</summary>
    Launcher Customize(AppInfo app);
}

/// <summary>Desktop files in ~/.local/share/applications: every desktop's menus and docks read them.</summary>
internal sealed partial class LinuxLaunchers(string folder) : ILaunchers
{
    public const string MarkKey = "X-Avamux-Launcher", CommandKey = "X-Avamux-Command";

    public static LinuxLaunchers ForUser()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } h ? h : System.IO.Path.Combine(home, ".local", "share");
        return new LinuxLaunchers(System.IO.Path.Combine(data, "applications"));
    }

    public string Folder => folder;

    /// <summary>Lets tests say which app ids the system has (normally the other XDG folders).</summary>
    public Func<IReadOnlyCollection<string>> SystemIds { get; init; } = () =>
        LinuxApps.List(LinuxApps.Folders().Where(f => System.IO.Path.GetFullPath(f) != System.IO.Path.GetFullPath(folder))).Select(a => a.Id).ToHashSet();

    public List<Launcher> List()
    {
        if (!Directory.Exists(folder)) return [];
        var system = SystemIds();
        var list = new List<Launcher>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.desktop").Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var e = DesktopEntry.Load(file);
                if (e.Get("Type") is { } t && t != "Application") continue;
                var spec = SpecOf(e, file);
                list.Add(new Launcher(System.IO.Path.GetFileName(file), file, spec, e.Get(MarkKey) is not null, system.Contains(System.IO.Path.GetFileName(file))));
            }
            catch { /* unreadable: leave it out */ }
        }
        return list;
    }

    /// <summary>What a desktop file says, as the launcher form shows it.</summary>
    public static LauncherSpec SpecOf(DesktopEntry e, string file) => new(
        e.Get("Name") ?? System.IO.Path.GetFileNameWithoutExtension(file),
        e.Get(CommandKey) ?? DesktopEntry.Display(e.Get("Exec") ?? ""), e.Get("Icon") ?? "", e.Get("Comment") ?? "", e.Get("Path") ?? "",
        e.GetBool("Terminal", false), string.Join(';', e.GetList("Categories")));

    /// <summary>The user's own launcher with this desktop file id, if there is one.</summary>
    public Launcher? Find(string id) => List().FirstOrDefault(l => l.Id == id);

    /// <summary>A command line as Exec= arguments: as they are when it is plain words, else through sh.</summary>
    public static string ExecFor(string command)
    {
        var c = command.Trim();
        return Special().IsMatch(c) ? DesktopEntry.ExecOfShell(c) : DesktopEntry.ExecOf(c.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    [GeneratedRegex("[\"'\\\\$|&;<>()*?~`#=]")]
    private static partial Regex Special();

    public Launcher Save(LauncherSpec spec, Launcher? existing = null)
    {
        if (spec.Name.Trim().Length == 0) throw new ArgumentException("Give the launcher a name.");
        if (spec.Command.Trim().Length == 0) throw new ArgumentException("Give a command to run.");
        Directory.CreateDirectory(folder);
        var file = existing?.Path;
        if (file is null)
        {
            var slug = Regex.Replace(spec.Name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
            if (slug.Length == 0) slug = "launcher";
            file = System.IO.Path.Combine(folder, $"avamux-{slug}.desktop");
            for (var i = 2; File.Exists(file); i++) file = System.IO.Path.Combine(folder, $"avamux-{slug}-{i}.desktop");
        }
        var e = File.Exists(file) ? DesktopEntry.Load(file) : DesktopEntry.NewApplication(spec.Name.Trim());
        // What was not changed in the form is left as the file has it: an app's Exec keeps its %U, its names their translations.
        var was = File.Exists(file) ? SpecOf(e, file) : null;
        e.Set("Type", "Application");
        if (spec.Name.Trim() != was?.Name) e.SetUntranslated("Name", spec.Name.Trim());
        if (spec.Command.Trim() != was?.Command.Trim())
        {
            e.Set("Exec", ExecFor(spec.Command));
            e.Set(CommandKey, spec.Command.Trim());
            e.Set("TryExec", null); // it named the old program
        }
        if (spec.Icon.Trim() != was?.Icon) e.Set("Icon", spec.Icon.Trim().Length > 0 ? spec.Icon.Trim() : null);
        if (spec.Comment.Trim() != was?.Comment) e.SetUntranslated("Comment", spec.Comment.Trim().Length > 0 ? spec.Comment.Trim() : null);
        if (spec.Cwd.Trim() != was?.Cwd) e.Set("Path", spec.Cwd.Trim().Length > 0 ? spec.Cwd.Trim() : null);
        if (spec.Terminal != was?.Terminal) e.Set("Terminal", spec.Terminal ? "true" : "false");
        var categories = spec.Categories.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (string.Join(';', categories) != was?.Categories) e.Set("Categories", categories.Length > 0 ? string.Join(';', categories) + ";" : null);
        if (existing is null) e.Set(MarkKey, "true");
        e.Save(file);
        Refresh();
        return List().First(l => l.Path == file);
    }

    public void Remove(Launcher launcher)
    {
        File.Delete(launcher.Path);
        Refresh();
    }

    public Launcher Customize(AppInfo app)
    {
        var target = System.IO.Path.Combine(folder, app.Id);
        if (!File.Exists(target))
        {
            Directory.CreateDirectory(folder);
            File.Copy(app.Path, target);
        }
        Refresh();
        return List().First(l => l.Path == target);
    }

    /// <summary>Tells menus the launchers changed (each desktop notices sooner or later; these make it sooner).</summary>
    private void Refresh()
    {
        if (Proc.Fake is not null) return;
        _ = Task.Run(async () =>
        {
            if (Proc.Exists("update-desktop-database")) await Proc.RunAsync("update-desktop-database", [folder]);
            if (Proc.Exists("kbuildsycoca6")) await Proc.RunAsync("kbuildsycoca6", [], TimeSpan.FromSeconds(60));
        });
    }
}

/// <summary>
/// Small apps in ~/Applications that run a command line (a script in Contents/MacOS), so a command can sit in the
/// Dock like any app. Only the ones avamux made are listed.
/// </summary>
internal sealed partial class MacLaunchers(string folder) : ILaunchers
{
    public const string MarkKey = "AvamuxLauncher";

    public static MacLaunchers ForUser() => new(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications"));

    public string Folder => folder;

    public List<Launcher> List()
    {
        if (!Directory.Exists(folder)) return [];
        var list = new List<Launcher>();
        foreach (var app in Directory.EnumerateDirectories(folder, "*.app"))
        {
            var info = System.IO.Path.Combine(app, "Contents", "Info.plist");
            if (!File.Exists(info)) continue;
            try
            {
                if (Plist.Parse(File.ReadAllText(info)) is not System.Text.Json.Nodes.JsonObject o || o[MarkKey] is null) continue;
                var script = System.IO.Path.Combine(app, "Contents", "MacOS", "launcher");
                var lines = File.Exists(script) ? File.ReadAllLines(script) : [];
                var cwd = lines.FirstOrDefault(l => l.StartsWith("cd ", StringComparison.Ordinal)) is { } cd ? Unquote(cd[3..]) : "";
                var command = lines.LastOrDefault(l => l.StartsWith("exec ", StringComparison.Ordinal)) is { } ex ? ex[5..] : "";
                list.Add(new Launcher(System.IO.Path.GetFileName(app), app,
                    new LauncherSpec(o["CFBundleName"]?.ToString() ?? System.IO.Path.GetFileNameWithoutExtension(app), command, o["AvamuxIcon"]?.ToString() ?? "", o["AvamuxComment"]?.ToString() ?? "", cwd),
                    true, false));
            }
            catch { /* not readable: leave it out */ }
        }
        return list.OrderBy(l => l.Spec.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";
    private static string Unquote(string s) => s.Trim() is var t && t.Length >= 2 && t[0] == '\'' && t[^1] == '\'' ? t[1..^1].Replace("'\\''", "'") : s.Trim();

    public Launcher Save(LauncherSpec spec, Launcher? existing = null)
    {
        if (spec.Name.Trim().Length == 0) throw new ArgumentException("Give the launcher a name.");
        if (spec.Command.Trim().Length == 0) throw new ArgumentException("Give a command to run.");
        var app = existing?.Path ?? System.IO.Path.Combine(folder, Regex.Replace(spec.Name.Trim(), "[/:]", "-") + ".app");
        if (existing is null && Directory.Exists(app)) throw new InvalidOperationException($"{System.IO.Path.GetFileName(app)} is already in {folder}.");
        var macos = System.IO.Path.Combine(app, "Contents", "MacOS");
        Directory.CreateDirectory(macos);
        var resources = System.IO.Path.Combine(app, "Contents", "Resources");
        string? iconFile = null;
        if (spec.Icon.Trim() is { Length: > 0 } icon && File.Exists(icon) && icon.EndsWith(".icns", StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(resources);
            File.Copy(icon, System.IO.Path.Combine(resources, "icon.icns"), true);
            iconFile = "icon";
        }
        var slug = Regex.Replace(spec.Name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        var info = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
            	<key>CFBundleName</key><string>{SecurityElement.Escape(spec.Name.Trim())}</string>
            	<key>CFBundleIdentifier</key><string>local.avamux.launcher.{slug}</string>
            	<key>CFBundleExecutable</key><string>launcher</string>
            	<key>CFBundlePackageType</key><string>APPL</string>
            	<key>CFBundleVersion</key><string>1</string>
            {(iconFile is null ? "" : $"\t<key>CFBundleIconFile</key><string>{iconFile}</string>\n")}	<key>{MarkKey}</key><true/>
            	<key>AvamuxIcon</key><string>{SecurityElement.Escape(spec.Icon.Trim())}</string>
            	<key>AvamuxComment</key><string>{SecurityElement.Escape(spec.Comment.Trim())}</string>
            </dict>
            </plist>
            """;
        File.WriteAllText(System.IO.Path.Combine(app, "Contents", "Info.plist"), info);
        var script = System.IO.Path.Combine(macos, "launcher");
        File.WriteAllText(script, "#!/bin/sh\n# Made by avamux (Dock → Launchers).\n" + (spec.Cwd.Trim().Length > 0 ? $"cd {Quote(spec.Cwd.Trim())}\n" : "") + "exec " + spec.Command.Trim() + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return List().First(l => l.Path == app);
    }

    public void Remove(Launcher launcher) => Directory.Delete(launcher.Path, true);

    public Launcher Customize(AppInfo app) => throw new InvalidOperationException("On macOS, make a launcher of your own instead.");
}
