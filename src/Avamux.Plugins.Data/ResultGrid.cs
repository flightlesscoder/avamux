using System.Data;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Data;

/// <summary>
/// A read-only table of results: click a column's name to sort by it, select rows (Shift and Ctrl) and copy them
/// (Ctrl+C, as tab-separated text with the names), or copy and export them as CSV or JSON. Rows are drawn as they
/// scroll into view, so big results stay quick.
/// </summary>
internal sealed class ResultGrid : UserControl
{
    private const double NumberWidth = 52, RowHeight = 24;
    private readonly Look _look;
    private readonly DataTable _table;
    private readonly double[] _widths;
    private readonly ListBox _rows;
    private readonly Grid _header = new();
    private List<DataRow> _order;
    private Dictionary<DataRow, int> _numbers = new();
    private int _sortColumn = -1;
    private bool _descending;
    private double _menuX;

    public DataTable Table => _table;

    public ResultGrid(Look look, DataTable table, bool truncated)
    {
        _look = look;
        _table = table;
        _order = table.Rows.Cast<DataRow>().ToList();
        Number();
        _widths = table.Columns.Cast<DataColumn>().Select(c => ColumnWidth(c)).ToArray();
        var total = NumberWidth + _widths.Sum() + 20;

        _header.ColumnDefinitions.Add(new ColumnDefinition(NumberWidth, GridUnitType.Pixel));
        foreach (var w in _widths) _header.ColumnDefinitions.Add(new ColumnDefinition(w, GridUnitType.Pixel));
        BuildHeader();

        _rows = new ListBox
        {
            SelectionMode = SelectionMode.Multiple,
            ItemsSource = _order,
            ItemTemplate = new FuncDataTemplate<DataRow>((_, _) => new RowView(this), supportsRecycling: true),
            Background = Brushes.Transparent,
        };
        _rows.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters = { new Setter(ListBoxItem.PaddingProperty, new Thickness(0)), new Setter(MinHeightProperty, RowHeight), new Setter(HeightProperty, RowHeight) },
        });
        _rows.KeyDown += (_, e) =>
        {
            if (e.Key == Key.C && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))) { e.Handled = true; _ = CopyAsync(Tables.Csv(_table, Selected(), '\t')); }
            if (e.Key == Key.A && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))) { e.Handled = true; _rows.SelectAll(); }
        };
        _rows.ContextMenu = Menu();
        _rows.AddHandler(PointerPressedEvent, (_, e) => { if (e.GetCurrentPoint(_rows).Properties.IsRightButtonPressed) _menuX = e.GetPosition(_header).X; }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        var count = table.Rows.Count == 1 ? "1 row" : $"{table.Rows.Count:N0} rows";
        var tools = look.Row(4,
            look.Text(count + (truncated ? " (more were left out: see the row limit)" : ""), 12, truncated ? "warn" : "dim", wrap: false),
            look.Icon(PathIcons.Copy, "Copy every row as tab-separated text, with the column names", () => _ = CopyAsync(Tables.Csv(_table, null, '\t')), "Copy"),
            look.Icon(PathIcons.Download, "Save every row as a CSV file", () => _ = ExportAsync("csv"), "CSV…"),
            look.Icon(PathIcons.Download, "Save every row as a JSON file", () => _ = ExportAsync("json"), "JSON…"));
        foreach (var t in tools.Children.OfType<TextBlock>()) { t.VerticalAlignment = VerticalAlignment.Center; t.Margin = new Thickness(4, 0, 10, 0); }
        DockPanel.SetDock(tools, Avalonia.Controls.Dock.Top);
        DockPanel.SetDock(_header, Avalonia.Controls.Dock.Top);
        var body = new DockPanel { Width = total, HorizontalAlignment = HorizontalAlignment.Left, Children = { _header, _rows } };
        Content = new DockPanel
        {
            Children =
            {
                tools,
                new ScrollViewer { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Content = body },
            },
        };
    }

    /// <summary>Wide enough for the name and most values (from the first rows), within limits.</summary>
    private double ColumnWidth(DataColumn c)
    {
        var longest = c.ColumnName.Length + 2;
        var i = 0;
        foreach (DataRow r in _table.Rows)
        {
            if (++i > 200) break;
            longest = Math.Max(longest, Math.Min(60, Tables.Text(r[c]).Length));
        }
        return Math.Clamp(longest * 7.4 + 18, 56, 440);
    }

    private void BuildHeader()
    {
        _header.Children.Clear();
        var number = _look.Text("#", 11.5, "faint", wrap: false);
        number.Margin = new Thickness(8, 4);
        _header.Children.Add(number);
        for (var i = 0; i < _table.Columns.Count; i++)
        {
            var column = i;
            var name = _table.Columns[i].ColumnName + (i == _sortColumn ? (_descending ? "  ↓" : "  ↑") : "");
            var button = new Button
            {
                Classes = { "flat" }, Content = _look.Text(name, 12, bold: true, wrap: false), Padding = new Thickness(6, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            ToolTip.SetTip(button, "Sort by " + _table.Columns[i].ColumnName);
            button.Click += (_, _) => Sort(column);
            Grid.SetColumn(button, i + 1);
            _header.Children.Add(button);
        }
    }

    private void Sort(int column)
    {
        _descending = _sortColumn == column && !_descending;
        _sortColumn = column;
        var rows = _table.Rows.Cast<DataRow>().ToList();
        // A stable sort: rows that compare equal keep their order.
        _order = (_descending ? rows.OrderByDescending(r => r[column], Comparer<object?>.Create(Tables.Compare)) : rows.OrderBy(r => r[column], Comparer<object?>.Create(Tables.Compare))).ToList();
        Number();
        _rows.ItemsSource = _order;
        BuildHeader();
    }

    private void Number()
    {
        _numbers = new Dictionary<DataRow, int>(_order.Count);
        for (var i = 0; i < _order.Count; i++) _numbers[_order[i]] = i + 1;
    }

    private List<DataRow> Selected()
    {
        var picked = _rows.SelectedItems?.OfType<DataRow>().ToHashSet() ?? [];
        return picked.Count == 0 ? _order : _order.Where(picked.Contains).ToList();
    }

    /// <summary>The column at a distance across the header (for Copy Value).</summary>
    private int ColumnAt(double x)
    {
        var left = NumberWidth;
        for (var i = 0; i < _widths.Length; i++)
        {
            if (x < left + _widths[i]) return x < left ? -1 : i;
            left += _widths[i];
        }
        return -1;
    }

    private ContextMenu Menu()
    {
        var menu = new ContextMenu();
        var value = new MenuItem { Header = "Copy Value" };
        value.Click += (_, _) =>
        {
            var col = ColumnAt(_menuX);
            if (col >= 0 && _rows.SelectedItem is DataRow r) _ = CopyAsync(Tables.Text(r[col]));
        };
        MenuItem Item(string header, Func<string> text)
        {
            var m = new MenuItem { Header = header };
            m.Click += (_, _) => _ = CopyAsync(text());
            return m;
        }
        menu.Items.Add(value);
        menu.Items.Add(Item("Copy Rows", () => Tables.Csv(_table, Selected(), '\t')) .With(m => m.InputGesture = new KeyGesture(Key.C, KeyModifiers.Control)));
        menu.Items.Add(Item("Copy Rows as CSV", () => Tables.Csv(_table, Selected())));
        menu.Items.Add(Item("Copy Rows as JSON", () => Tables.JsonText(_table, Selected())));
        menu.Items.Add(new Separator());
        var all = new MenuItem { Header = "Select All", InputGesture = new KeyGesture(Key.A, KeyModifiers.Control) };
        all.Click += (_, _) => _rows.SelectAll();
        menu.Items.Add(all);
        menu.Opening += (_, _) => value.IsEnabled = _rows.SelectedItem is DataRow && ColumnAt(_menuX) >= 0;
        return menu;
    }

    private async Task CopyAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
    }

    private async Task ExportAsync(string kind)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = kind == "csv" ? "Save as CSV" : "Save as JSON", SuggestedFileName = (_table.TableName is { Length: > 0 } n ? n : "results") + "." + kind, DefaultExtension = kind,
            FileTypeChoices = [new FilePickerFileType(kind.ToUpperInvariant()) { Patterns = ["*." + kind] }],
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        await _look.TryAsync("Could not save it", () => File.WriteAllTextAsync(path, kind == "csv" ? Tables.Csv(_table) : Tables.JsonText(_table)));
        _look.Context.Toast("Saved", path);
    }

    /// <summary>One row's cells, filled again when the row is reused for another while scrolling.</summary>
    private sealed class RowView : Grid
    {
        private readonly ResultGrid _owner;
        private readonly TextBlock[] _cells;
        private readonly TextBlock _number;

        public RowView(ResultGrid owner)
        {
            _owner = owner;
            ColumnDefinitions.Add(new ColumnDefinition(NumberWidth, GridUnitType.Pixel));
            foreach (var w in owner._widths) ColumnDefinitions.Add(new ColumnDefinition(w, GridUnitType.Pixel));
            _number = new TextBlock { FontSize = 11.5, Foreground = owner._look.Brush("faint"), Margin = new Thickness(8, 0), VerticalAlignment = VerticalAlignment.Center };
            Children.Add(_number);
            _cells = new TextBlock[owner._widths.Length];
            for (var i = 0; i < _cells.Length; i++)
            {
                _cells[i] = new TextBlock { FontSize = 12.5, FontFamily = Look.Mono, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center };
                SetColumn(_cells[i], i + 1);
                Children.Add(_cells[i]);
            }
        }

        protected override void OnDataContextChanged(EventArgs e)
        {
            base.OnDataContextChanged(e);
            if (DataContext is not DataRow row) return;
            _number.Text = _owner._numbers.GetValueOrDefault(row).ToString();
            for (var i = 0; i < _cells.Length; i++)
            {
                var v = row[i];
                var text = Tables.Text(v);
                _cells[i].Text = v is DBNull ? "NULL" : text.Replace('\n', '⏎');
                // A null brush would draw nothing: clearing the value lets the theme's text colour through.
                if (v is DBNull) _cells[i].Foreground = _owner._look.Brush("faint"); else _cells[i].ClearValue(TextBlock.ForegroundProperty);
                _cells[i].FontStyle = v is DBNull ? FontStyle.Italic : FontStyle.Normal;
                _cells[i].TextAlignment = v is byte or short or int or long or float or double or decimal ? TextAlignment.Right : TextAlignment.Left;
                ToolTip.SetTip(_cells[i], text.Length > 40 ? text : null);
            }
        }
    }
}

internal static class ControlExtensions
{
    public static T With<T>(this T control, Action<T> configure) { configure(control); return control; }
}
