using System.Diagnostics;

namespace Avamux.Neovim.Rpc;

/// <summary>How to start nvim (FVim's states.fs and getopt.fs, per session instead of global).</summary>
public sealed class NvimStartOptions
{
    /// <summary>The nvim program; empty: found as <see cref="NvimLocator"/> does.</summary>
    public string Path { get; init; } = "";
    /// <summary>Extra arguments, before the files.</summary>
    public IReadOnlyList<string> Args { get; init; } = [];
    /// <summary>--clean: no config and no plugins.</summary>
    public bool Clean { get; init; }
    /// <summary>NVIM_APPNAME: a name or relative path under ~/.config.</summary>
    public string ConfigName { get; init; } = "";
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();
    /// <summary>The working folder; empty: the home folder.</summary>
    public string StartFolder { get; init; } = "";
    /// <summary>Files (or a folder) to open, after the arguments.</summary>
    public IReadOnlyList<string> Files { get; init; } = [];
    /// <summary>Starts the process (a plugin's <c>Processes.Start</c>, so it ends with the plugin); null: <see cref="Process.Start(ProcessStartInfo)"/>.</summary>
    public Func<ProcessStartInfo, Process>? Starter { get; init; }
    /// <summary>
    /// Attach with stdout_tty, so nvim and plugins send "terminal" output (ui_send): avim then answers terminal
    /// queries and shows kitty graphics protocol images.
    /// </summary>
    public bool TerminalImages { get; init; }
    /// <summary>The terminal name avim gives when asked (XTVERSION).</summary>
    public string TerminalName { get; init; } = "avim";
}

/// <summary>A running nvim --embed: its process, its stdin and stdout for RPC, and the last lines of its stderr.</summary>
public sealed class NvimProcess : IDisposable
{
    private readonly Queue<string> _stderr = new();
    private readonly Process _process;

    public NvimInstall Install { get; }
    public int Pid { get; }
    public Stream FromNvim => _process.StandardOutput.BaseStream;
    public Stream ToNvim => _process.StandardInput.BaseStream;

    private NvimProcess(Process process, NvimInstall install)
    {
        _process = process;
        Install = install;
        Pid = process.Id;
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (_stderr)
            {
                _stderr.Enqueue(e.Data);
                while (_stderr.Count > 60) _stderr.Dequeue();
            }
        };
        process.BeginErrorReadLine();
    }

    /// <summary>The last lines nvim wrote to stderr.</summary>
    public IReadOnlyList<string> StderrTail()
    {
        lock (_stderr) return _stderr.ToArray();
    }

    public bool HasExited
    {
        get { try { return _process.HasExited; } catch { return true; } }
    }

    /// <summary>The exit code once it has ended (waits up to a second, as FVim does: on Unix it comes a little later).</summary>
    public int? ExitCode()
    {
        try
        {
            if (!_process.HasExited) _process.WaitForExit(1000);
            return _process.HasExited ? _process.ExitCode : null;
        }
        catch { return null; }
    }

    public Task WaitForExitAsync(CancellationToken ct) => _process.WaitForExitAsync(ct);

    public void Kill()
    {
        try { if (!_process.HasExited) _process.Kill(true); } catch { }
    }

    public void Dispose()
    {
        Kill();
        _process.Dispose();
    }

    /// <summary>The arguments for nvim: --embed, --clean, the user's, the avim marker, then the files.</summary>
    public static List<string> Arguments(NvimStartOptions o)
    {
        var args = new List<string> { "--embed" };
        if (o.Clean) args.Add("--clean");
        args.AddRange(o.Args);
        // Lets configs tell they run in avim, as they test vim.g.neovide.
        args.Add("--cmd");
        args.Add("let g:avim = 1");
        if (o.Files.Count > 0)
        {
            args.Add("--");
            args.AddRange(o.Files);
        }
        return args;
    }

    public static NvimProcess Start(NvimInstall install, NvimStartOptions o)
    {
        var psi = new ProcessStartInfo(install.Path)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = WorkingFolder(o.StartFolder),
        };
        foreach (var a in Arguments(o)) psi.ArgumentList.Add(a);
        if (!string.IsNullOrWhiteSpace(o.ConfigName)) psi.Environment["NVIM_APPNAME"] = o.ConfigName.Trim();
        // An app started from the desktop has no TERM; nvim's :checkhealth, and programs nvim runs without a terminal
        // of its own, expect one. avim draws 24-bit colour.
        string? Get(string name) => psi.Environment.TryGetValue(name, out var v) ? v : null;
        if (LoginShell.Path is { } login) psi.Environment["PATH"] = LoginShell.Merge(login, Get("PATH"));
        foreach (var (k, v) in o.Env) psi.Environment[k] = v;
        if (string.IsNullOrEmpty(Get("TERM"))) psi.Environment["TERM"] = "xterm-256color";
        if (string.IsNullOrEmpty(Get("COLORTERM"))) psi.Environment["COLORTERM"] = "truecolor";
        // nvim's TUI-only variables would mislead a GUI's nvim.
        psi.Environment.Remove("NVIM");
        psi.Environment.Remove("NVIM_LISTEN_ADDRESS");
        var p = o.Starter?.Invoke(psi) ?? Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {install.Path}.");
        return new NvimProcess(p, install);
    }

    public static string WorkingFolder(string startFolder)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(startFolder)) return home;
        var f = NvimLocator.ExpandHome(startFolder.Trim());
        return Directory.Exists(f) ? f : home;
    }
}
