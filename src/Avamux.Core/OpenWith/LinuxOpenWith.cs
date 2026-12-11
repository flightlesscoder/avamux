namespace Avamux.Core.OpenWith;

/// <summary>
/// "Open with" on Linux desktops (the freedesktop way, which KDE, GNOME and the others share): the MIME types of the
/// chosen kinds go in the MimeType line of avamux's desktop file (~/.local/share/applications/avamux.desktop, made
/// if there is none), and its Exec line hands files over with %F. A desktop file in the user's folder can win over
/// the system's apps for a type nobody chose a default for (folders, or .patch files that otherwise open in the
/// text editor because they are text), so before a type is added, the app that opens it now is written down as
/// its default in ~/.config/mimeapps.list. Removing takes out those lines (where they still say what avamux wrote),
/// the MIME types avamux added (or the whole file, when avamux made it) and the Exec change, and nothing else.
/// </summary>
public sealed class LinuxOpenWith(LinuxOpenWith.Env env) : IOpenWithPlatform
{
    /// <summary>The folders and tools it works with (all replaceable, for tests).</summary>
    /// <param name="DataHome">$XDG_DATA_HOME (~/.local/share): desktop files go in its applications folder.</param>
    /// <param name="ConfigHome">$XDG_CONFIG_HOME (~/.config): mimeapps.list is there.</param>
    /// <param name="Program">The avamux program a desktop file made by avamux runs.</param>
    /// <param name="Run">Runs a tool: exit code and output, or null when it is not installed.</param>
    public sealed record Env(string DataHome, string ConfigHome, string Program, Func<string, string[], Task<(int Code, string Out, string Err)?>> Run, string DesktopId = "avamux.desktop")
    {
        public static Env FromSystem(string program)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            static string? Var(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v && Path.IsPathRooted(v) ? v : null;
            return new Env(Var("XDG_DATA_HOME") ?? Path.Combine(home, ".local", "share"), Var("XDG_CONFIG_HOME") ?? Path.Combine(home, ".config"),
                program, OpenWithService.RunAsync);
        }
    }

    private const string Entry = "Desktop Entry";
    private const string Defaults = "Default Applications";
    private const string Added = "Added Associations";

    public string Name => "linux";
    public string DesktopFile => Path.Combine(env.DataHome, "applications", env.DesktopId);
    public string MimeAppsFile => Path.Combine(env.ConfigHome, "mimeapps.list");

    public OpenWithStatus Status(OpenWithManifest m)
    {
        var listed = File.Exists(DesktopFile) ? IniLines.Items(IniLines.Load(DesktopFile).Get(Entry, "MimeType")).ToHashSet() : [];
        var kinds = m.Kinds.Where(k => FileKinds.Find(k) is { } kind && kind.MimeTypes.All(listed.Contains)).ToList();
        var missing = m.Kinds.Except(kinds).ToList();
        var program = File.Exists(DesktopFile) ? FirstWord(IniLines.Load(DesktopFile).Get(Entry, "Exec")) : env.Program;
        var about =
            $"Adds the kinds you tick to avamux's entry in the application list ({Tilde(DesktopFile)}), so file managers offer avamux under Open with. " +
            $"avamux does not become the default for anything: for each type it adds, the app that opens that type now is first written down as its default in {Tilde(MimeAppsFile)}. " +
            "Remove takes out exactly what avamux added (the types, those default lines, and the desktop file if avamux made it). " +
            "Anything else, such as avamux made the default for a type in your file manager or System Settings, is yours: Remove leaves it and says so.";
        return new OpenWithStatus(true, true, kinds, missing, DesktopFile, program, about);
    }

    public async Task<OpenWithResult> ApplyAsync(OpenWithManifest m, IReadOnlyList<FileKind> kinds)
    {
        var done = new List<string>();
        var left = new List<string>();
        var created = !File.Exists(DesktopFile);
        var desk = created ? new IniLines(NewDesktopFile()) : IniLines.Load(DesktopFile);

        // The types: avamux's own (added before, and still wanted) plus the new ones; types that were in the line
        // before avamux touched it are left as they are, whatever is ticked.
        var listed = IniLines.Items(desk.Get(Entry, "MimeType"));
        var before = listed.Except(m.MimeTypes).ToList();
        var wanted = kinds.SelectMany(k => k.MimeTypes).Distinct().ToList();
        var ours = wanted.Except(before).ToList();
        var dropped = m.MimeTypes.Except(wanted).ToList();
        var line = before.Concat(ours).Distinct().ToList();
        if (line.Count > 0) desk.Set(Entry, "MimeType", IniLines.Join(line)); else desk.Remove(Entry, "MimeType");

        // Files are handed over as arguments: the Exec line needs a field code.
        var exec = desk.Get(Entry, "Exec");
        if (exec is null || !HasFieldCode(exec))
        {
            if (!created && m.WrittenExec is null) m.OriginalExec = exec;
            var program = exec is null ? env.Program : FirstWord(exec) ?? env.Program;
            var written = Quote(program) + " --open %F";
            desk.Set(Entry, "Exec", written);
            if (!created) m.WrittenExec = written;
        }

        // Before the new types count: who opens each of them now, written down as its default.
        var mimeapps = IniLines.Load(MimeAppsFile);
        var mimeappsChanged = false;
        var nothingOpens = new List<string>();
        var unknown = new List<string>();
        foreach (var type in ours.Where(t => !m.MimeTypes.Contains(t) && !m.Pinned.ContainsKey(t)))
        {
            if (mimeapps.Get(Defaults, type) is not null) continue; // the user already chose
            var (ok, current) = await DefaultForAsync(type);
            if (!ok) { unknown.Add(type); continue; }
            if (current is null) { nothingOpens.Add(type); continue; }
            if (current == env.DesktopId) continue;
            mimeapps.Set(Defaults, type, current + ";");
            m.Pinned[type] = current;
            mimeappsChanged = true;
        }
        foreach (var type in dropped)
            if (Unpin(mimeapps, m, type)) mimeappsChanged = true;

        Directory.CreateDirectory(Path.GetDirectoryName(DesktopFile)!);
        File.WriteAllText(DesktopFile, desk.ToString());
        if (mimeappsChanged)
        {
            Directory.CreateDirectory(env.ConfigHome);
            if (!File.Exists(MimeAppsFile)) m.CreatedMimeApps = true;
            File.WriteAllText(MimeAppsFile, mimeapps.ToString());
        }
        m.CreatedFile |= created;
        m.DesktopFile = DesktopFile;
        m.MimeTypes = ours;
        m.Kinds = kinds.Select(k => k.Id).ToList();
        await RefreshAsync();

        done.Add(created ? $"Made {Tilde(DesktopFile)} and listed avamux for {Names(kinds)}." : kinds.Count > 0 ? $"Listed avamux for {Names(kinds)} in {Tilde(DesktopFile)}." : $"Took avamux's file types out of {Tilde(DesktopFile)}.");
        var pinned = m.Pinned.Where(p => ours.Contains(p.Key)).ToList();
        if (pinned.Count > 0) done.Add($"Kept today's defaults for {pinned.Count} type{(pinned.Count == 1 ? "" : "s")} ({string.Join(", ", pinned.Select(p => p.Value).Distinct())}) in {Tilde(MimeAppsFile)}.");
        if (nothingOpens.Count > 0) left.Add($"Nothing else opens {string.Join(", ", nothingOpens)}, so double-clicking one now opens avamux.");
        if (unknown.Count > 0) left.Add($"Could not ask the desktop (gio or xdg-mime) which app opens {string.Join(", ", unknown)}, so its default was not written down; check it opens in the app you expect.");
        if (before.Count > 0) left.Add($"{Tilde(DesktopFile)} already listed {string.Join(", ", before)} before avamux touched it; those stay.");
        return new OpenWithResult(m.Kinds, done, left);
    }

    public async Task<OpenWithResult> RemoveAsync(OpenWithManifest m)
    {
        var done = new List<string>();
        var left = new List<string>();
        var file = m.DesktopFile ?? DesktopFile;
        if (File.Exists(file))
        {
            if (m.CreatedFile)
            {
                File.Delete(file);
                done.Add($"Deleted {Tilde(file)}, which avamux had made.");
            }
            else
            {
                var desk = IniLines.Load(file);
                var listed = IniLines.Items(desk.Get(Entry, "MimeType"));
                var keep = listed.Except(m.MimeTypes).ToList();
                if (keep.Count > 0) desk.Set(Entry, "MimeType", IniLines.Join(keep)); else desk.Remove(Entry, "MimeType");
                if (keep.Count > 0) left.Add($"{Tilde(file)} still lists {string.Join(", ", keep)}: avamux did not add those.");
                if (m.WrittenExec is not null)
                {
                    if (desk.Get(Entry, "Exec") == m.WrittenExec)
                    {
                        if (m.OriginalExec is { } original) desk.Set(Entry, "Exec", original); else desk.Remove(Entry, "Exec");
                    }
                    else left.Add($"The Exec line of {Tilde(file)} was changed since avamux wrote it, so it was left as it is.");
                }
                File.WriteAllText(file, desk.ToString());
                done.Add($"Took the {listed.Count - keep.Count} file type{(listed.Count - keep.Count == 1 ? "" : "s")} avamux had added out of {Tilde(file)}.");
            }
        }
        else if (m.MimeTypes.Count > 0) left.Add($"{Tilde(file)} is gone already.");

        var mimeapps = IniLines.Load(MimeAppsFile);
        var unpinned = 0;
        foreach (var type in m.Pinned.Keys.ToList())
        {
            var was = m.Pinned[type];
            if (Unpin(mimeapps, m, type)) unpinned++;
            else left.Add($"The default for {type} in {Tilde(MimeAppsFile)} is no longer the {was} avamux wrote there, so it was left.");
        }
        // What the user set themselves: avamux as a default, or added to a type's list by hand.
        foreach (var group in new[] { Defaults, Added })
            foreach (var (type, value) in mimeapps.All(group))
                if (IniLines.Items(value).Contains(env.DesktopId))
                    left.Add(group == Defaults
                        ? $"avamux is the default app for {type} in {Tilde(MimeAppsFile)}. avamux did not write that, so it was left; change it in System Settings (or your file manager's Open with)."
                        : $"{Tilde(MimeAppsFile)} adds avamux to the apps for {type}. avamux did not write that, so it was left.");
        if (unpinned > 0)
        {
            // A mimeapps.list avamux made, with nothing else in it now, goes too.
            if (m.CreatedMimeApps && mimeapps.IsEmpty) File.Delete(MimeAppsFile);
            else File.WriteAllText(MimeAppsFile, mimeapps.ToString());
            done.Add($"Took out the {unpinned} default{(unpinned == 1 ? "" : "s")} avamux had written down in {Tilde(MimeAppsFile)}.");
        }
        await RefreshAsync();
        if (done.Count == 0) done.Add("There was nothing of avamux's to take out.");
        return new OpenWithResult([], done, left);
    }

    /// <summary>Takes out a default avamux wrote, if the line still says just that; true when it did.</summary>
    private static bool Unpin(IniLines mimeapps, OpenWithManifest m, string type)
    {
        if (!m.Pinned.TryGetValue(type, out var app)) return false;
        m.Pinned.Remove(type);
        if (IniLines.Items(mimeapps.Get(Defaults, type)) is not [var only] || only != app) return false;
        return mimeapps.Remove(Defaults, type);
    }

    /// <summary>
    /// The app that opens a type now (its desktop file id), as the desktop itself works it out: gio follows the
    /// freedesktop rules, parent types included (a .patch file is text, so the text editor opens it); xdg-mime
    /// only knows types with a default of their own. ok is false when neither tool could be run.
    /// </summary>
    private async Task<(bool Ok, string? App)> DefaultForAsync(string type)
    {
        if (await env.Run("gio", ["mime", type]) is { Code: 0 } gio)
        {
            // "Default application for “text/plain”: org.kde.kate.desktop" (or "No default applications for …").
            var first = gio.Out.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
            var colon = first.LastIndexOf(": ", StringComparison.Ordinal);
            return (true, first.StartsWith("Default application", StringComparison.Ordinal) && colon > 0 && first[(colon + 2)..].Trim() is { Length: > 0 } app && app.EndsWith(".desktop", StringComparison.Ordinal) ? app : null);
        }
        if (await env.Run("xdg-mime", ["query", "default", type]) is { Code: 0 } xdg)
            return (true, xdg.Out.Trim() is { Length: > 0 } app && app.EndsWith(".desktop", StringComparison.Ordinal) ? app : null);
        return (false, null);
    }

    /// <summary>Has the desktop read the application folder again (menus, file managers' Open with).</summary>
    private async Task RefreshAsync()
    {
        await env.Run("update-desktop-database", [Path.Combine(env.DataHome, "applications")]);
        await env.Run("kbuildsycoca6", []);
    }

    private string NewDesktopFile() =>
        $"""
        [{Entry}]
        Type=Application
        Name=avamux
        GenericName=Terminal Multiplexer
        Comment=Terminals, watches, events, a dashboard, logs, a wiki and repositories in one window
        Exec={Quote(env.Program)} --open %F
        Icon=avamux
        Terminal=false
        Categories=System;TerminalEmulator;
        StartupNotify=true
        StartupWMClass=avamux

        """;

    private static bool HasFieldCode(string exec) => exec.Contains("%f") || exec.Contains("%F") || exec.Contains("%u") || exec.Contains("%U");

    /// <summary>The program of an Exec line (its first word, quotes taken off).</summary>
    public static string? FirstWord(string? exec)
    {
        if (string.IsNullOrWhiteSpace(exec)) return null;
        exec = exec.TrimStart();
        if (exec[0] == '"')
        {
            var end = exec.IndexOf('"', 1);
            return end > 0 ? exec[1..end].Replace("\\\\", "\\") : exec[1..];
        }
        var space = exec.IndexOf(' ');
        return space > 0 ? exec[..space] : exec;
    }

    /// <summary>An Exec argument, quoted when it needs to be (desktop entry spec: double quotes, with \" \` \$ \\ escaped).</summary>
    private static string Quote(string arg) =>
        arg.Length > 0 && arg.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '-' or '_' or '+') ? arg
            : "\"" + arg.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("`", "\\`").Replace("$", "\\$") + "\"";

    private static string Names(IReadOnlyList<FileKind> kinds) => kinds.Count == 0 ? "nothing" : string.Join(", ", kinds.Select(k => k.InText));

    private static string Tilde(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length > 1 && path.StartsWith(home + "/", StringComparison.Ordinal) ? "~" + path[home.Length..] : path;
    }
}
