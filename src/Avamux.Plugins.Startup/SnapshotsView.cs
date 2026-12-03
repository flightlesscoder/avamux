using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Startup;

/// <summary>
/// The Startup page's Snapshots tab: take a snapshot of everything set to start at login, then compare any one with
/// another or with now, to see what was added, removed or changed since.
/// </summary>
internal sealed class SnapshotsView : UserControl
{
    private const string Now = "now";
    private readonly Look _look;
    private readonly StartupCatalog _catalog;
    private readonly SnapshotStore _store;
    private readonly DailyCheck? _daily;
    private readonly TextBlock _dailyStatus;
    private readonly ComboBox _from = new() { MinWidth = 260 }, _to = new() { MinWidth = 260 };
    private readonly StackPanel _changes = new() { Spacing = 4 };
    private readonly StackPanel _list = new() { Spacing = 4 };
    private readonly TextBlock _summary;
    private bool _filling;
    private int _comparing;

    public SnapshotsView(Look look, StartupCatalog catalog, SnapshotStore store, DailyCheck? daily = null)
    {
        _look = look;
        _catalog = catalog;
        _store = store;
        _daily = daily;
        _summary = look.Text("", 13, bold: true);
        _dailyStatus = look.Text("", 11.5, "dim");
        _from.SelectionChanged += (_, _) => { if (!_filling) _ = CompareAsync(); };
        _to.SelectionChanged += (_, _) => { if (!_filling) _ = CompareAsync(); };
        var take = look.Icon(PathIcons.Save, "Record everything set to start at login now (on or off, the system's too)", () => _ = TakeAsync(), "Take Snapshot…");
        var refresh = look.Icon(PathIcons.Refresh, "Compare again", () => _ = CompareAsync());
        var compare = look.Row(8,
            look.Text("Compare", 13, wrap: false).With(t => t.VerticalAlignment = VerticalAlignment.Center), _from,
            look.Text("with", 13, wrap: false).With(t => t.VerticalAlignment = VerticalAlignment.Center), _to, refresh);
        Control dailyRow = new Panel();
        if (daily is not null)
        {
            var toggle = look.Toggle(daily.State.Daily, "Once a day, take a snapshot and compare it with the latest; keep it only if something changed, and say what", on => daily.SetDaily(on));
            var checkNow = look.Button("Check Now", () => _ = CheckNowAsync(), flat: true, tip: "Do the daily check now");
            dailyRow = look.Row(10, toggle, look.Column(1, look.Text("Check every day", 13, bold: true, wrap: false), _dailyStatus).With(c => c.VerticalAlignment = VerticalAlignment.Center), checkNow);
            void Changed() => look.Context.Post(() => { toggle.IsChecked = daily.State.Daily; ShowDaily(); Fill(); });
            AttachedToVisualTree += (_, _) => { daily.Changed += Changed; ShowDaily(); };
            DetachedFromVisualTree += (_, _) => daily.Changed -= Changed;
        }
        Content = new ScrollViewer
        {
            Content = look.Column(12,
                look.Row(8, take), dailyRow,
                look.Text("A snapshot records every startup entry, whether it is on or off. Compare one with a later one, or with now, to see " +
                          "what was added, removed, switched on or off, or changed to run something else.", 12, "dim"),
                compare, _summary, _changes,
                look.Text("Snapshots", 15, bold: true).With(t => t.Margin = new Thickness(0, 12, 0, 0)), _list)
                .With(c => c.Margin = new Thickness(20, 8, 20, 24)),
        };
        Fill();
    }

    /// <summary>Lists the snapshots and fills the two choices: the latest against now, unless the user picked others that still exist.</summary>
    private void Fill(string? from = null, string? to = null)
    {
        var all = _store.List();
        from ??= (_from.SelectedItem as ComboBoxItem)?.Tag as string;
        to ??= (_to.SelectedItem as ComboBoxItem)?.Tag as string;
        _filling = true;
        _from.Items.Clear();
        _to.Items.Clear();
        _to.Items.Add(new ComboBoxItem { Content = "Now (what is set up now)", Tag = Now });
        foreach (var s in all)
        {
            _from.Items.Add(new ComboBoxItem { Content = Label(s), Tag = s.Id });
            _to.Items.Add(new ComboBoxItem { Content = Label(s), Tag = s.Id });
        }
        _from.SelectedItem = _from.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == from) ?? _from.Items.OfType<ComboBoxItem>().FirstOrDefault();
        _to.SelectedItem = _to.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == to) ?? _to.Items[0];
        _filling = false;
        BuildList(all);
        _ = CompareAsync();
    }

    private static string Label(Snapshot s) => $"{s.Taken:ddd d MMM yyyy, HH:mm}" + (s.Note.Length > 0 ? $" · {s.Note}" : "");

    private void ShowDaily()
    {
        if (_daily is null) return;
        var st = _daily.State;
        _dailyStatus.Text = !st.Daily ? "Off. Snapshots are only taken when you take them."
            : st.LastCheck is not { } last ? "Kept only when something changed, with a notification saying what. Not checked yet."
            : $"Last checked {When(last)}: {st.LastResult}";
    }

    private static string When(DateTime t) => t.Date == DateTime.Today ? $"today at {t:HH:mm}" : t.Date == DateTime.Today.AddDays(-1) ? $"yesterday at {t:HH:mm}" : $"{t:ddd d MMM, HH:mm}";

    private async Task CheckNowAsync()
    {
        if (_daily is null) return;
        _dailyStatus.Text = "Checking…";
        await _look.TryAsync("Could not check", async () =>
        {
            var r = await Task.Run(_daily.CheckAsync);
            if (r.Changes.Count == 0) _look.Context.Toast("Startup check", _daily.State.LastResult);
            // A kept one against the one before it shows what changed.
            if (r.Kept is not null && r.Against is not null) Fill(r.Against.Id, r.Kept.Id);
        });
        ShowDaily();
    }

    private void BuildList(List<Snapshot> all)
    {
        _list.Children.Clear();
        if (all.Count == 0) _list.Children.Add(_look.Text("None yet. Take one now, and again after installing something, or now and then.", 12.5, "dim"));
        foreach (var s in all)
        {
            var text = _look.Column(1,
                _look.Text(Label(s), 13.5, bold: true, wrap: false),
                _look.Text($"{s.Items.Count} entries, {s.Items.Count(i => i.Enabled)} on" + (s.Failed.Count > 0 ? $" · not read: {string.Join(", ", s.Failed.Select(Title))}" : ""), 11.5, "dim", wrap: false));
            var buttons = _look.Row(0,
                _look.Icon(PathIcons.Copy, "Read it as a report (to copy or keep)", () => ShowReport(s), "Report"),
                _look.Icon(PathIcons.Delete, "Delete this snapshot", () => _ = DeleteAsync(s)));
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { text } };
            Grid.SetColumn(buttons, 1);
            grid.Children.Add(buttons);
            _list.Children.Add(_look.Box(grid));
        }
    }

    private string Title(string kind) => _catalog.Sources.FirstOrDefault(x => x.Kind == kind)?.Title ?? kind;

    private async Task TakeAsync()
    {
        var note = await _look.Context.PromptAsync("Take a snapshot", "A note to remember it by (optional)", "");
        if (note is null) return;
        await _look.TryAsync("Could not take a snapshot", async () =>
        {
            var (s, same) = await Task.Run(() => _store.TakeAsync(_catalog, note));
            if (same is not null) _look.Context.Toast("Nothing changed", $"It is the same as the snapshot of {Label(same)}, so no new one was kept.");
            else _look.Context.Toast("Snapshot taken", $"{s.Items.Count} entries");
            // The new one against now: nothing should differ, which is the point of a baseline.
            Fill(s.Id, Now);
        });
    }

    private async Task DeleteAsync(Snapshot s)
    {
        if (!await _look.Context.ConfirmAsync("Delete snapshot", $"Delete the snapshot of {Label(s)}?", "Delete")) return;
        _look.Try("Could not delete it", () => _store.Delete(s.Id));
        Fill();
    }

    private void ShowReport(Snapshot s)
    {
        var box = new TextBox
        {
            Text = s.Report(Title), IsReadOnly = true, AcceptsReturn = true, FontFamily = Look.Mono, FontSize = 12.5,
            TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(14),
        };
        _look.Context.ShowWindow("Startup snapshot, " + Label(s), box, 900, 640);
    }

    private async Task CompareAsync()
    {
        var run = ++_comparing;
        _changes.Children.Clear();
        if ((_from.SelectedItem as ComboBoxItem)?.Tag is not string fromId)
        {
            _summary.Text = "Take a snapshot first; then there is something to compare with.";
            return;
        }
        var toId = (_to.SelectedItem as ComboBoxItem)?.Tag as string ?? Now;
        _summary.Text = "Comparing…";
        try
        {
            var from = _store.Get(fromId);
            var to = toId == Now ? await Task.Run(() => Snapshot.NowAsync(_catalog)) : _store.Get(toId);
            if (run != _comparing) return;
            var older = from.Taken <= to.Taken;
            var changes = SnapshotStore.Compare(older ? from : to, older ? to : from, out var skipped);
            var counts = new[] { ChangeKind.Added, ChangeKind.Removed, ChangeKind.Changed }.Select(k => (k, n: changes.Count(c => c.Kind == k))).Where(x => x.n > 0)
                .Select(x => $"{x.n} {x.k.ToString().ToLowerInvariant()}").ToList();
            _summary.Text = (counts.Count == 0 ? "No differences." : string.Join(", ", counts) + ".") + (older ? "" : " (The two were swapped, so the older one comes first.)");
            foreach (var k in skipped)
                _changes.Children.Add(_look.Text($"{Title(k)} could not be read on one side, so it was not compared.", 12, "warn"));
            foreach (var c in changes) _changes.Children.Add(Row(c));
        }
        catch (Exception ex) { _summary.Text = "Could not compare: " + ex.GetBaseException().Message; }
    }

    private Control Row(SnapshotChange c)
    {
        var (label, token) = c.Kind switch { ChangeKind.Added => ("added", "warn"), ChangeKind.Removed => ("removed", "error"), _ => ("changed", "accent") };
        var title = _look.Row(8, _look.Chip(label, token), _look.Text(c.Item.Name, 13.5, bold: true, wrap: false), _look.Text(Title(c.Item.Source), 11.5, "faint", wrap: false));
        if (c.Item.Scope == "system") title.Children.Add(_look.Chip("system", "faint"));
        var detail = c.Kind == ChangeKind.Changed ? string.Join("; ", c.What) : (c.Item.Enabled ? "on" : "off") + (c.Item.Command.Length > 0 ? " · " + c.Item.Command : "");
        var column = _look.Column(2, title, _look.Text(detail, 11.5, "dim", mono: c.Kind != ChangeKind.Changed));
        if (c.Item.Location is { } file) ToolTip.SetTip(column, file);
        return _look.Box(column);
    }
}

internal static class ControlExtensions
{
    public static T With<T>(this T control, Action<T> configure) { configure(control); return control; }
}
