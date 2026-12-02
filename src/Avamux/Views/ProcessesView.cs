using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avamux.Core.SystemInfo;

namespace Avamux.Views;

/// <summary>
/// The System page's process list: every process with its CPU share, memory, threads and owner, sorted by any
/// column. It samples only when the System page asks it to, which it does only while the list is on screen.
/// </summary>
public sealed class ProcessesView : UserControl
{
    private const string Columns = "*,72,110,72,96,86";

    private readonly ProcessTable _table = new();
    private readonly ListBox _list = new() { Classes = { "plain" } };
    private readonly TextBox _filter = new() { PlaceholderText = "Filter by name, command, user or PID", Width = 280 };
    private readonly TextBlock _summary = new() { FontSize = 12, Foreground = Ui.Dim, VerticalAlignment = VerticalAlignment.Center };
    private readonly Dictionary<ProcessSort, Button> _headers = [];
    private IReadOnlyList<ProcessRow> _rows = [];
    private ProcessSort _sort = ProcessSort.Cpu;
    private bool _descending = true, _sampling;
    private int? _selectedPid;
    private DateTime _sampledAt;

    /// <summary>Back to the System page's cards.</summary>
    public Action? Back { get; set; }

    public ProcessesView()
    {
        _list.ItemTemplate = new FuncDataTemplate<ProcessRow>((r, _) => r is null ? new Panel() : RowView(r), false);
        _list.SelectionChanged += (_, _) => { if (_list.SelectedItem is ProcessRow r) _selectedPid = r.Pid; };
        _list.ContextRequested += (_, e) =>
        {
            if (_list.SelectedItem is not ProcessRow r) return;
            e.Handled = true;
            Menu(r).Open(_list);
        };
        _list.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Delete && _list.SelectedItem is ProcessRow r) { e.Handled = true; _ = EndAsync(r, e.KeyModifiers.HasFlag(KeyModifiers.Shift)); }
        };
        _filter.TextChanged += (_, _) => Show();

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions(Columns), Margin = new Thickness(12, 0, 20, 0) };
        void Column(ProcessSort sort, string label, int at, bool right)
        {
            var b = new Button
            {
                Classes = { "flat" }, Padding = new Thickness(4, 4), FontSize = 12, FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            };
            ToolTip.SetTip(b, $"Sort by {(sort is ProcessSort.Pid or ProcessSort.Cpu ? label : label.ToLowerInvariant())} (click again to reverse)");
            b.Click += (_, _) => SortBy(sort);
            _headers[sort] = b;
            header.Children.Add(b.At(0, at));
        }
        Column(ProcessSort.Name, "Name", 0, false);
        Column(ProcessSort.Pid, "PID", 1, true);
        Column(ProcessSort.User, "User", 2, false);
        Column(ProcessSort.Cpu, "CPU", 3, true);
        Column(ProcessSort.Memory, "Memory", 4, true);
        Column(ProcessSort.Threads, "Threads", 5, true);
        _headers[ProcessSort.User].Margin = new Thickness(14, 0, 0, 0);

        var top = new DockPanel
        {
            Margin = new Thickness(16, 12, 16, 8),
            Children =
            {
                Ui.Row(8, _filter, Ui.IconButton(Icons.Refresh, "Sample now", () => Sample())).Dock(Dock.Right),
                Ui.Row(10,
                    Ui.IconButton(Icons.ArrowLeft, "Back to the System page", () => Back?.Invoke(), "System"),
                    Ui.Text("Processes", "h1"),
                    _summary),
            },
        };
        Content = new DockPanel
        {
            Children =
            {
                top.Dock(Dock.Top),
                new Border { BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 0, 0, 1), Child = header }.Dock(Dock.Top),
                _list,
            },
        };
        UpdateHeaders();
    }

    /// <summary>Opens the list sorted by a column, biggest first for figures.</summary>
    public void Start(ProcessSort sort)
    {
        _sort = sort;
        _descending = ProcessTable.DescendingByDefault(sort);
        _selectedPid = null;
        UpdateHeaders();
        // Figures from long ago would give a CPU share averaged over all that time.
        if (DateTime.UtcNow - _sampledAt > TimeSpan.FromSeconds(10)) _table.Reset();
        Show();
        Sample();
        _list.ScrollIntoView(0);
    }

    /// <summary>Takes a sample in the background and shows it. The System page calls this on its timer while the list is on screen.</summary>
    public void Sample()
    {
        if (_sampling) return;
        _sampling = true;
        var first = _rows.Count == 0 || _rows.All(r => r.Cpu is null);
        Task.Run(() =>
        {
            var rows = _table.Sample();
            // The first sample has nothing to measure CPU against: take a second one shortly after.
            if (first) { Thread.Sleep(400); rows = _table.Sample(); }
            return rows;
        }).ContinueWith(t => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _sampling = false;
            if (!t.IsCompletedSuccessfully) return;
            _rows = t.Result;
            _sampledAt = DateTime.UtcNow;
            Show();
        }));
    }

    private void SortBy(ProcessSort sort)
    {
        if (_sort == sort) _descending = !_descending;
        else { _sort = sort; _descending = ProcessTable.DescendingByDefault(sort); }
        UpdateHeaders();
        Show();
    }

    private void UpdateHeaders()
    {
        foreach (var (sort, button) in _headers)
        {
            var label = Label(sort);
            button.Content = sort == _sort ? $"{label} {(_descending ? "▼" : "▲")}" : label;
            button.Foreground = sort == _sort ? Ui.Tk("accent") : Ui.Dim;
        }
    }

    private static string Label(ProcessSort sort) => sort switch { ProcessSort.Pid => "PID", ProcessSort.Cpu => "CPU", _ => sort.ToString() };

    private void Show()
    {
        var shown = ProcessTable.Sorted(ProcessTable.Filter(_rows, _filter.Text), _sort, _descending).ToList();
        var cpu = _rows.Sum(r => r.Cpu ?? 0);
        var memory = _rows.Sum(r => r.Memory);
        _summary.Text = _rows.Count == 0 ? "Reading…"
            : (shown.Count == _rows.Count ? $"{_rows.Count:N0} processes" : $"{shown.Count:N0} of {_rows.Count:N0} processes")
              + $" · {Fmt.Percent(cpu)} CPU · {Fmt.Bytes(memory)} resident";
        _list.ItemsSource = shown;
        if (_selectedPid is { } pid && shown.FirstOrDefault(r => r.Pid == pid) is { } again) _list.SelectedItem = again;
    }

    private static Control RowView(ProcessRow r)
    {
        static TextBlock Cell(string text, bool right, IBrush? brush = null) => new()
        {
            Text = text, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left, Foreground = brush ?? Ui.Tk("text"),
            FontFeatures = right ? FontFeatureCollection.Parse("tnum") : null,
        };
        var busy = r.Cpu is >= 0.25 ? Ui.Tk("warn") : null;
        var name = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, ClipToBounds = true,
            Children =
            {
                new TextBlock { Text = r.Name, FontSize = 12.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = r.CommandLine, FontSize = 11.5, Foreground = Ui.Dim, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
            },
        };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(Columns), Background = Brushes.Transparent,
            Children =
            {
                name,
                Cell(r.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture), true, Ui.Dim).At(0, 1),
                Ui.Apply(Cell(r.User, false, Ui.Dim), t => t.Margin = new Thickness(18, 0, 0, 0)).At(0, 2),
                Cell(r.Cpu is { } c ? Fmt.Percent(c) : "…", true, busy).At(0, 3),
                Cell(Fmt.Bytes(r.Memory), true).At(0, 4),
                Cell(r.Threads.ToString(System.Globalization.CultureInfo.InvariantCulture), true, Ui.Dim).At(0, 5),
            },
        };
        var started = r.Started is { } s ? $"\nStarted {s:yyyy-MM-dd HH:mm:ss}" : "";
        ToolTip.SetTip(grid, $"{r.CommandLine}\nPID {r.Pid}{(r.ParentPid > 0 ? $" · parent {r.ParentPid}" : "")}{(r.User.Length > 0 ? " · " + r.User : "")} · state {r.State}{started}");
        return grid;
    }

    private ContextMenu Menu(ProcessRow r)
    {
        var menu = new ContextMenu();
        menu.Items.Add(Ui.Item("End Process…", () => EndAsync(r, false), icon: Icons.Stop));
        menu.Items.Add(Ui.Item("Kill Process…", () => EndAsync(r, true), icon: Icons.Delete));
        menu.Items.Add(new Separator());
        menu.Items.Add(Ui.Item("Show Only This Program", () => _filter.Text = r.Name));
        menu.Items.Add(Ui.Item("Copy PID", () => { _ = App.Services.Host.SetClipboardAsync(r.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture)); }, icon: Icons.ContentCopy));
        menu.Items.Add(Ui.Item("Copy Command Line", () => { _ = App.Services.Host.SetClipboardAsync(r.CommandLine); }));
        return menu;
    }

    private async Task EndAsync(ProcessRow r, bool force)
    {
        var question = force
            ? $"Kill {r.Name} (PID {r.Pid}) at once? It gets no chance to save anything or clean up."
            : $"Ask {r.Name} (PID {r.Pid}) to end? It can save and clean up first; if it does not end, kill it from this menu.";
        if (!await Ui.ConfirmAsync(Ui.Owner(this), force ? "Kill process" : "End process", question, force ? "Kill" : "End")) return;
        if (ProcessTable.End(r.Pid, force, out var why)) Ui.Toast(this, force ? "Killed" : "Asked to end", $"{r.Name} (PID {r.Pid})");
        else Ui.Toast(this, $"Could not {(force ? "kill" : "end")} {r.Name}", why ?? "");
        Sample();
    }
}
