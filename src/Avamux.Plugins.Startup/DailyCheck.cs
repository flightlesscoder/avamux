using System.Text.Json;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Startup;

/// <summary>The plugin's own choices and what the daily check last found, kept in its data folder.</summary>
internal sealed class StartupState
{
    /// <summary>Whether to take a snapshot once a day and say when something changed (off until switched on).</summary>
    public bool Daily { get; set; }
    public DateTime? LastCheck { get; set; }
    /// <summary>What the last check found, in a line.</summary>
    public string LastResult { get; set; } = "";
}

/// <summary>What one check found: the snapshot it compared with, the new one kept (none when nothing changed), and the differences.</summary>
internal sealed record CheckResult(Snapshot? Against, Snapshot? Kept, List<SnapshotChange> Changes, List<string> Skipped)
{
    /// <summary>The differences in a sentence: "added Miner and Foo; removed Bar; Sync changed".</summary>
    public string Describe()
    {
        static string Names(IEnumerable<SnapshotChange> list)
        {
            var names = list.Select(c => c.Item.Name).Distinct().ToList();
            var shown = names.Take(3).ToList();
            var text = shown.Count switch { 1 => shown[0], 2 => $"{shown[0]} and {shown[1]}", _ => string.Join(", ", shown) };
            return names.Count > shown.Count ? $"{text} and {names.Count - shown.Count} more" : text;
        }
        var parts = new List<string>();
        var added = Changes.Where(c => c.Kind == ChangeKind.Added).ToList();
        var removed = Changes.Where(c => c.Kind == ChangeKind.Removed).ToList();
        var changed = Changes.Where(c => c.Kind == ChangeKind.Changed).ToList();
        if (added.Count > 0) parts.Add("added " + Names(added));
        if (removed.Count > 0) parts.Add("removed " + Names(removed));
        if (changed.Count > 0) parts.Add(Names(changed) + " changed");
        return string.Join("; ", parts);
    }
}

/// <summary>
/// Once a day (while avamux runs), a snapshot of everything set to start at login, compared with the latest one. Only
/// a snapshot that differs is kept, so the list holds one per change rather than one per day; when something was
/// added, removed or changed, a notification says what.
/// </summary>
internal sealed class DailyCheck : IDisposable
{
    public static readonly TimeSpan Every = TimeSpan.FromDays(1);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly string _stateFile;
    private readonly Func<StartupCatalog> _catalog;
    private readonly SnapshotStore _store;
    private readonly Action<string, string> _notify;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Timer? _timer;

    public StartupState State { get; }

    /// <summary>Raised (on any thread) after a check, or when it was switched on or off.</summary>
    public event Action? Changed;

    /// <param name="notify">Says what changed (title, message); called on the check's thread.</param>
    public DailyCheck(string stateFile, Func<StartupCatalog> catalog, SnapshotStore store, Action<string, string> notify)
    {
        _stateFile = stateFile;
        _catalog = catalog;
        _store = store;
        _notify = notify;
        try { State = File.Exists(stateFile) ? JsonSerializer.Deserialize<StartupState>(File.ReadAllText(stateFile), Json) ?? new() : new(); }
        catch { State = new(); }
    }

    /// <summary>Looks every hour whether a day has passed since the last check (the first look a little after avamux starts).</summary>
    public void Start(TimeSpan firstLook) => _timer = new Timer(_ => _ = LookAsync(), null, firstLook, TimeSpan.FromHours(1));

    public void Dispose() => _timer?.Dispose();

    /// <summary>Whether a check is due: it is on and the last was a day ago (or never, or the clock went back).</summary>
    public bool Due(DateTime now) =>
        State.Daily && (State.LastCheck is not { } last || now - last >= Every - TimeSpan.FromMinutes(5) || last > now.AddMinutes(5));

    public void SetDaily(bool on)
    {
        if (State.Daily == on) return;
        State.Daily = on;
        Save();
        Changed?.Invoke();
    }

    private async Task LookAsync()
    {
        try { if (Due(DateTime.Now)) await CheckAsync(); }
        catch { /* told in LastResult; tried again in an hour */ }
    }

    /// <summary>Checks now: a snapshot compared with the latest one, kept only when it differs, and a notification if something changed.</summary>
    public async Task<CheckResult> CheckAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var against = _store.List().FirstOrDefault();
            CheckResult result;
            try
            {
                var (snapshot, same) = await _store.TakeAsync(_catalog(), against is null ? "First daily check" : "Daily check", auto: true);
                var skipped = new List<string>();
                var changes = same is null && against is not null ? SnapshotStore.Compare(against, snapshot, out skipped) : [];
                result = new CheckResult(against, same is null ? snapshot : null, changes, skipped);
            }
            catch (Exception ex)
            {
                State.LastCheck = DateTime.Now;
                State.LastResult = "Could not check: " + ex.GetBaseException().Message;
                Save();
                Changed?.Invoke();
                throw;
            }
            State.LastCheck = DateTime.Now;
            State.LastResult = result switch
            {
                { Against: null } => "Took the first snapshot, to compare the next days with.",
                { Changes.Count: > 0 } => Capitalized(result.Describe()) + ".",
                { Kept: not null } => "Read more than before; nothing was added or removed.",
                _ => "Nothing changed.",
            };
            Save();
            if (result.Changes.Count > 0)
                _notify("What starts at login changed", $"Since {result.Against!.Taken:ddd d MMM}: {result.Describe()}. See Startup → Snapshots.");
            Changed?.Invoke();
            return result;
        }
        finally { _gate.Release(); }
    }

    private static string Capitalized(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_stateFile)!);
            File.WriteAllText(_stateFile, JsonSerializer.Serialize(State, Json));
        }
        catch { /* kept in memory until the next save */ }
    }
}

internal static class DesktopNotification
{
    /// <summary>A notification from the system (notify-send, or Notification Center on macOS), for when avamux is not in front.</summary>
    public static Task SendAsync(string title, string body) => OperatingSystem.IsMacOS()
        ? Proc.RunAsync("osascript", ["-e", $"display notification {Quote(body)} with title {Quote(title)}"], TimeSpan.FromSeconds(10))
        : Proc.RunAsync("notify-send", ["-a", "avamux", "--", title, body], TimeSpan.FromSeconds(10));

    private static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
