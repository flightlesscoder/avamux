using Avamux.Neovim;

namespace Avamux.Plugins.Avim;

/// <summary>
/// Where editors get their nvim: a new one, or with the <c>spare</c> setting on, the one started ahead for the place's
/// profile (and another is started for next time). A spare nobody took for 10 minutes is stopped. Used on the UI thread.
/// </summary>
internal sealed class NvimPool : IDisposable
{
    public static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(10);
    private const int SpareCols = 100, SpareRows = 30;

    private readonly AvimHost _host;
    private readonly Dictionary<string, (NeovimSession Session, DateTime Started)> _spares = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _idle;

    public NvimPool(AvimHost host)
    {
        _host = host;
        _idle = new Timer(_ => host.Context.Post(StopIdle), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>The spares there are now: profile, process id, state.</summary>
    public IEnumerable<(string Profile, int? Pid, SessionState State)> Spares => _spares.Select(p => (p.Key, p.Value.Session.Pid, p.Value.Session.State));

    /// <summary>The profile a place uses, by name.</summary>
    public string ProfileName(string place) => _host.Settings.ProfileFor(place)?.Name ?? AvimSettings.DefaultProfile;

    /// <summary>An nvim for an editor in <paramref name="place"/>: a spare already started (true), or a new one the editor's view starts (false).</summary>
    public (NeovimSession Session, bool Started) Take(string place)
    {
        var profile = ProfileName(place);
        (NeovimSession, bool) result;
        if (_spares.Remove(profile, out var spare) && spare.Session.State is SessionState.Starting or SessionState.Running)
            result = (spare.Session, true);
        else
        {
            if (spare.Session is { } dead) _ = dead.DisposeAsync().AsTask();
            result = (_host.NewSession(profile, place), false);
        }
        if (_host.Settings.Spare) _host.Context.Post(() => StartSpare(profile));
        return result;
    }

    private void StartSpare(string profile)
    {
        if (!_host.Settings.Spare || _spares.ContainsKey(profile)) return;
        // Started for no place yet: the editor that takes it says which (vim.g.avamux.place).
        var session = _host.NewSession(profile, "");
        _spares[profile] = (session, DateTime.UtcNow);
        _ = session.StartAsync(SpareCols, SpareRows);
    }

    private void StopIdle()
    {
        foreach (var (profile, (session, started)) in _spares.ToList())
            if (DateTime.UtcNow - started > IdleLimit || session.State is SessionState.Exited or SessionState.Failed)
            {
                _spares.Remove(profile);
                _ = session.DisposeAsync().AsTask();
            }
    }

    /// <summary>Stops the spares (the settings changed, or avim is switched off).</summary>
    public void Clear()
    {
        foreach (var (_, (session, _)) in _spares) _ = session.DisposeAsync().AsTask();
        _spares.Clear();
    }

    public void Dispose()
    {
        _idle.Dispose();
        Clear();
    }
}
