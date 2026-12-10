using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avamux.Core;
using Avamux.Core.Text;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;

namespace Avamux.UiTests;

/// <summary>
/// Pipe tables in the wiki editor: their own items on right-click (with the editing ones still there), Tab from
/// cell to cell, the Table button, and plain editing in and around a table working as it always did.
/// </summary>
public sealed class WikiTableTests
{
    private const string Page = "# Stock\n\n| Fruit | Qty |\n|---|--:|\n| pear | 10 |\n| fig | 9 |\n\nAfter the table.\n";

    private static WikiHarness Open(string text = Page) => new(h => File.WriteAllText(h.Full("Stock.md"), text), open: "Stock.md");

    private static Point PointAt(WikiHarness h, int offset)
    {
        var view = h.Editor.TextArea.TextView;
        var loc = h.Editor.Document.GetLocation(offset);
        var p = view.GetVisualPosition(new TextViewPosition(loc), VisualYPosition.LineMiddle) - view.ScrollOffset + new Vector(3, 0);
        return view.TranslatePoint(p, h.Window)!.Value;
    }

    private static ContextMenu RightClick(WikiHarness h, int offset)
    {
        var menu = h.Editor.TextArea.ContextMenu!;
        if (menu.IsOpen) { menu.Close(); h.Settle(); }
        var at = PointAt(h, offset);
        h.Window.MouseMove(at);
        h.Window.MouseDown(at, MouseButton.Right);
        h.Settle();
        h.Window.MouseUp(at, MouseButton.Right);
        h.Settle();
        Assert.True(menu.IsOpen);
        return menu;
    }

    private static List<string> Headers(ContextMenu menu) => menu.Items.OfType<MenuItem>().Select(m => (string)m.Header!).ToList();
    private static MenuItem Item(ContextMenu menu, string header) => menu.Items.OfType<MenuItem>().First(m => m.Header as string == header);

    private static void Click(WikiHarness h, ContextMenu menu, params string[] path)
    {
        var item = Item(menu, path[0]);
        foreach (var next in path.Skip(1)) item = item.Items.OfType<MenuItem>().First(m => m.Header as string == next);
        Assert.True(item.IsEnabled, $"{string.Join(" → ", path)} is disabled");
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Close();
        h.Settle();
    }

    private static void Undo(WikiHarness h) => h.Keys(PhysicalKey.Z, RawInputModifiers.Control);

    [AvaloniaFact]
    public void Right_click_in_a_table_adds_its_items_above_the_editing_ones()
    {
        using var h = Open();
        var menu = RightClick(h, Page.IndexOf("fig") + 1);
        var headers = Headers(menu);
        Assert.Equal(["Add Row Before", "Add Row After", "Duplicate Row", "Delete Row", "Add Column Before", "Add Column After", "Delete Column", "Align Column",
            "Sort by Column", "Move", "Reformat Table", "Select Table", "Copy Table As", "Delete Table"], headers.TakeWhile(x => x != "Undo"));
        foreach (var editing in new[] { "Undo", "Redo", "Cut", "Copy", "Paste", "Delete", "Select All" }) Assert.Contains(editing, headers);
        // The Qty column is aligned right (--:): that is the one ticked.
        menu = RightClick(h, Page.IndexOf("10"));
        var align = Item(menu, "Align Column").Items.OfType<MenuItem>().ToList();
        Assert.Equal(["Right"], align.Where(i => i.IsChecked).Select(i => (string)i.Header!));

        // The header row cannot be deleted, nor a row moved past the end.
        menu = RightClick(h, Page.IndexOf("Fruit") + 1);
        Assert.False(Item(menu, "Delete Row").IsEnabled);
        Assert.True(Item(menu, "Add Row After").IsEnabled);

        // Outside the table, only the editing items.
        menu = RightClick(h, Page.IndexOf("After") + 2);
        Assert.Equal("Undo", Headers(menu)[0]);
        Assert.DoesNotContain("Add Row After", Headers(menu));
        menu.Close();
    }

    [AvaloniaFact]
    public void Each_table_item_changes_the_table_in_one_step_of_undo()
    {
        using var h = Open();
        void Check(int offset, string[] path, string expected)
        {
            var menu = RightClick(h, offset);
            Click(h, menu, path);
            Assert.Equal(expected, h.Text);
            Undo(h);
            Assert.Equal(Page, h.Text);
        }
        const string head = "# Stock\n\n| Fruit | Qty |\n| ----- | --: |\n";
        const string tail = "\nAfter the table.\n";
        var fig = Page.IndexOf("fig") + 1;
        var qty = Page.IndexOf("10");
        Check(fig, ["Add Row After"], head + "| pear  |  10 |\n| fig   |   9 |\n|       |     |\n" + tail);
        Check(fig, ["Add Row Before"], head + "| pear  |  10 |\n|       |     |\n| fig   |   9 |\n" + tail);
        Check(fig, ["Delete Row"], head + "| pear  |  10 |\n" + tail);
        Check(qty, ["Add Column After"], "# Stock\n\n| Fruit | Qty |     |\n| ----- | --: | --- |\n| pear  |  10 |     |\n| fig   |   9 |     |\n" + tail);
        Check(qty, ["Add Column Before"], "# Stock\n\n| Fruit |     | Qty |\n| ----- | --- | --: |\n| pear  |     |  10 |\n| fig   |     |   9 |\n" + tail);
        Check(qty, ["Delete Column"], "# Stock\n\n| Fruit |\n| ----- |\n| pear  |\n| fig   |\n" + tail);
        Check(fig, ["Reformat Table"], head + "| pear  |  10 |\n| fig   |   9 |\n" + tail);
        Check(fig, ["Duplicate Row"], head + "| pear  |  10 |\n| fig   |   9 |\n| fig   |   9 |\n" + tail);
        Check(qty, ["Align Column", "Center"], "# Stock\n\n| Fruit | Qty |\n| ----- | :-: |\n| pear  | 10  |\n| fig   |  9  |\n" + tail);
        Check(fig, ["Sort by Column", "Ascending (A → Z, 1 → 9)"], head + "| fig   |   9 |\n| pear  |  10 |\n" + tail);
        Check(fig, ["Move", "Row Up"], head + "| fig   |   9 |\n| pear  |  10 |\n" + tail);
        Check(qty, ["Move", "Column Left"], "# Stock\n\n| Qty | Fruit |\n| --: | ----- |\n|  10 | pear  |\n|   9 | fig   |\n" + tail);
        Check(fig, ["Delete Table"], "# Stock\n\nAfter the table.\n");

        // The caret is left in the new row's first cell, ready to type in.
        var menu = RightClick(h, fig);
        Click(h, menu, "Add Row After");
        h.Type("plum");
        Assert.Contains("| fig   |   9 |\n| plum ", h.Text);
    }

    [AvaloniaFact]
    public void Select_and_copy_the_table()
    {
        using var h = Open();
        var menu = RightClick(h, Page.IndexOf("pear"));
        Click(h, menu, "Select Table");
        Assert.Equal("| Fruit | Qty |\n|---|--:|\n| pear | 10 |\n| fig | 9 |", h.Editor.SelectedText);
        menu = RightClick(h, Page.IndexOf("pear"));
        Click(h, menu, "Copy Table As", "CSV");
        Assert.Equal("Fruit,Qty\npear,10\nfig,9\n", ((NullAppHost)h.Services.Host).Clipboard);
        menu = RightClick(h, Page.IndexOf("pear"));
        Click(h, menu, "Copy Table As", "Tab-Separated (for spreadsheets)");
        Assert.Equal("Fruit\tQty\npear\t10\nfig\t9\n", ((NullAppHost)h.Services.Host).Clipboard);
        Assert.Equal(Page, h.Text);
    }

    [AvaloniaFact]
    public void Tab_goes_from_cell_to_cell_in_a_table_and_indents_elsewhere()
    {
        using var h = Open();
        h.Editor.CaretOffset = Page.IndexOf("Fruit") + 2;
        h.Keys(PhysicalKey.Tab);
        Assert.Equal("Qty", h.Editor.SelectedText);
        Assert.StartsWith("# Stock\n\n| Fruit | Qty |\n| ----- | --: |\n| pear  |  10 |", h.Text); // lined up on the way
        h.Keys(PhysicalKey.Tab);
        Assert.Equal("pear", h.Editor.SelectedText);
        h.Type("apple"); // typing replaces the selected cell
        h.Keys(PhysicalKey.Tab, RawInputModifiers.Shift);
        Assert.Equal("Qty", h.Editor.SelectedText);
        // Past the last cell, a new row.
        h.Editor.CaretOffset = h.Text.IndexOf("9 |");
        h.Keys(PhysicalKey.Tab);
        Assert.Contains("| apple |  10 |\n| fig   |   9 |\n|       |     |\n\nAfter", h.Text);
        h.Type("kiwi");
        Assert.Contains("| fig   |   9 |\n| kiwi", h.Text);

        // Outside a table Tab indents as it always has.
        var before = h.Text;
        h.Editor.CaretOffset = before.IndexOf("After");
        h.Keys(PhysicalKey.Tab);
        Assert.Equal(before.Replace("After", "    After"), h.Text);

        // So does a selection over several lines, even in a table.
        h.Editor.Text = Page;
        h.Settle();
        h.Editor.Select(Page.IndexOf("| pear"), Page.IndexOf("| fig") + 3 - Page.IndexOf("| pear"));
        h.Keys(PhysicalKey.Tab);
        Assert.Contains("    | pear | 10 |\n    | fig | 9 |", h.Text);
    }

    [AvaloniaFact]
    public void Plain_editing_in_and_around_a_table_works_as_before()
    {
        using var h = Open();
        // Typing and deleting inside a cell.
        h.Editor.CaretOffset = Page.IndexOf("pear") + 4;
        h.Type("s");
        Assert.Contains("| pears | 10 |", h.Text);
        h.Keys(PhysicalKey.Backspace);
        Assert.Equal(Page, h.Text);
        h.Editor.CaretOffset = Page.IndexOf("10");
        h.Keys(PhysicalKey.Delete);
        Assert.Contains("| pear | 0 |", h.Text);
        Undo(h);
        Assert.Equal(Page, h.Text);

        // Selecting part of a table with Shift+arrows, and with the mouse, then typing over it.
        h.Editor.CaretOffset = Page.IndexOf("pear");
        h.Keys(PhysicalKey.ArrowRight, RawInputModifiers.Shift);
        h.Keys(PhysicalKey.ArrowRight, RawInputModifiers.Shift);
        Assert.Equal("pe", h.Editor.SelectedText);
        h.Keys(PhysicalKey.ArrowDown, RawInputModifiers.Shift);
        Assert.Equal("pear | 10 |\n| fi", h.Editor.SelectedText);
        h.Type("X");
        Assert.Contains("| Xg | 9 |", h.Text);
        Undo(h);
        Assert.Equal(Page, h.Text);

        var from = PointAt(h, Page.IndexOf("Qty"));
        var to = PointAt(h, Page.IndexOf("fig"));
        h.Window.MouseMove(from);
        h.Window.MouseDown(from, MouseButton.Left);
        h.Window.MouseMove(new Point((from.X + to.X) / 2, (from.Y + to.Y) / 2), RawInputModifiers.LeftMouseButton);
        h.Window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        h.Window.MouseUp(to, MouseButton.Left);
        h.Settle();
        var selected = h.Editor.SelectedText;
        Assert.StartsWith("Qty |\n|---|--:|\n| pear | 10 |\n| ", selected);

        // Cut a row, paste it back elsewhere; copy; undo walks it back.
        h.Editor.Select(Page.IndexOf("| fig"), "| fig | 9 |\n".Length);
        h.Keys(PhysicalKey.X, RawInputModifiers.Control);
        Assert.DoesNotContain("fig", h.Text);
        h.Editor.CaretOffset = h.Text.IndexOf("| pear");
        h.Keys(PhysicalKey.V, RawInputModifiers.Control, settleMs: 50);
        Assert.Contains("|---|--:|\n| fig | 9 |\n| pear | 10 |\n\n", h.Text);
        Undo(h);
        Undo(h);
        Assert.Equal(Page, h.Text);

        // The whole table selected and typed over; Ctrl+A and Delete; undo.
        h.Editor.Select(Page.IndexOf("| Fruit"), Page.IndexOf("\n\nAfter") - Page.IndexOf("| Fruit"));
        h.Type("gone");
        Assert.Equal("# Stock\n\ngone\n\nAfter the table.\n", h.Text);
        Assert.Empty(MarkdownTables.Find(h.Text));
        Undo(h);
        Assert.Equal(Page, h.Text);
        h.Keys(PhysicalKey.A, RawInputModifiers.Control);
        h.Keys(PhysicalKey.Delete);
        Assert.Equal("", h.Text);
        Undo(h);
        Assert.Equal(Page, h.Text);

        // Breaking the delimiter by hand makes it plain text (no table items); typing one back makes a table again.
        var dash = Page.IndexOf("|---");
        h.Editor.Select(dash, "|---|--:|".Length);
        h.Keys(PhysicalKey.Delete);
        h.Window.CaptureRenderedFrame(); // drawn without a table
        var menu = RightClick(h, h.Text.IndexOf("pear"));
        Assert.DoesNotContain("Add Row After", Headers(menu));
        menu.Close();
        h.Settle();
        h.Editor.CaretOffset = dash;
        h.Type("|-|-|");
        h.Window.CaptureRenderedFrame();
        menu = RightClick(h, h.Text.IndexOf("pear"));
        Assert.Contains("Add Row After", Headers(menu));
        menu.Close();

        // Enter in a table makes a new line, as anywhere.
        h.Editor.Text = Page;
        h.Settle();
        h.Editor.CaretOffset = Page.IndexOf("| fig") - 1;
        h.Keys(PhysicalKey.Enter);
        Assert.Equal(Page.Replace("| 10 |\n", "| 10 |\n\n"), h.Text);
    }

    [AvaloniaFact]
    public void The_table_button_makes_a_new_table_or_turns_spreadsheet_lines_into_one()
    {
        using var h = Open("# Notes\n\nSome text.\n");
        h.Editor.CaretOffset = "# Notes\n\nSome".Length;
        var button = h.Page.GetLogicalDescendantsOf<Button>().First(b => b.Content is PathIcon { Data: var d } && d == Avamux.Icons.Table);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        h.Settle();
        Assert.Equal("# Notes\n\nSome text.\n\n" + MarkdownTables.NewTable() + "\n", h.Text);
        Assert.Equal("Column 1", h.Editor.SelectedText);
        h.Type("Name");
        Assert.StartsWith("# Notes\n\nSome text.\n\n| Name | Column 2 |", h.Text);
        Undo(h);
        Undo(h);
        Assert.Equal("# Notes\n\nSome text.\n", h.Text);

        h.Editor.Text = "Before\nName\tQty\npear\t10\nAfter\n";
        h.Settle();
        h.Editor.Select("Before\n".Length, "Name\tQty\npear\t10\n".Length);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        h.Settle();
        Assert.Equal("Before\n\n| Name | Qty |\n| ---- | --- |\n| pear | 10  |\n\nAfter\n", h.Text);
        Assert.Single(MarkdownTables.Find(h.Text));
    }

    [AvaloniaFact]
    public void Clicking_a_formatting_button_leaves_the_keyboard_in_the_editor()
    {
        using var h = Open("# Notes\n\nSome text.\n");
        h.Editor.CaretOffset = h.Text.IndexOf("text");
        h.Page.Focus(); // the keyboard elsewhere on the page
        var table = h.Page.GetLogicalDescendantsOf<Button>().First(b => b.Content is PathIcon { Data: var d } && d == Avamux.Icons.Table);
        var at = table.TranslatePoint(new Point(table.Bounds.Width / 2, table.Bounds.Height / 2), h.Window)!.Value;
        h.Window.MouseMove(at);
        h.Window.MouseDown(at, MouseButton.Left);
        h.Window.MouseUp(at, MouseButton.Left);
        h.Settle();
        Assert.Equal("Column 1", h.Editor.SelectedText);
        Assert.True(h.Editor.TextArea.IsKeyboardFocusWithin, $"focus is on {TopLevel.GetTopLevel(h.Editor)!.FocusManager!.GetFocusedElement()}");
        h.Type("Name");
        Assert.StartsWith("# Notes\n\nSome text.\n\n| Name | Column 2 |", h.Text);

        // Bold too, from the keyboard focus somewhere else.
        h.Editor.Select(h.Text.IndexOf("Some"), 4);
        var bold = h.Page.GetLogicalDescendantsOf<Button>().First(b => b.Content is TextBlock { Text: "B" });
        at = bold.TranslatePoint(new Point(bold.Bounds.Width / 2, bold.Bounds.Height / 2), h.Window)!.Value;
        h.Window.MouseMove(at);
        h.Window.MouseDown(at, MouseButton.Left);
        h.Window.MouseUp(at, MouseButton.Left);
        h.Settle();
        Assert.True(h.Editor.TextArea.IsKeyboardFocusWithin);
    }

    [AvaloniaFact]
    public void The_table_button_reads_json_and_yaml_and_does_not_make_a_table_of_a_table()
    {
        using var h = Open("# Data\n\n[{\"name\": \"pear\", \"qty\": 10}, {\"name\": \"fig\", \"qty\": 9}]\n");
        var button = h.Page.GetLogicalDescendantsOf<Button>().First(b => b.Content is PathIcon { Data: var d } && d == Avamux.Icons.Table);
        h.Editor.Select(h.Text.IndexOf('['), h.Text.LastIndexOf(']') + 1 - h.Text.IndexOf('['));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        h.Settle();
        const string made = "# Data\n\n| name | qty |\n| ---- | --- |\n| pear | 10  |\n| fig  | 9   |\n";
        Assert.Equal(made, h.Text);

        // Pressed again with a row of it selected: a new table after it, the first left as it is.
        h.Editor.Select(made.IndexOf("| pear"), "| pear | 10  |".Length);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        h.Settle();
        Assert.Equal(made + "\n" + MarkdownTables.NewTable() + "\n", h.Text);
        Assert.Equal("Column 1", h.Editor.SelectedText);
        Assert.Equal(2, MarkdownTables.Find(h.Text).Count);

        h.Editor.Text = "- name: pear\n  qty: 10\n";
        h.Settle();
        h.Editor.SelectAll();
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        h.Settle();
        Assert.Equal("| name | qty |\n| ---- | --- |\n| pear | 10  |\n", h.Text);
    }

    [AvaloniaFact]
    public void Table_styling_can_be_switched_off_and_the_table_items_stay()
    {
        using var h = Open();
        var colorizer = h.Editor.TextArea.TextView.LineTransformers.OfType<Avamux.Views.MarkdownColorizer>().Single();
        Assert.True(colorizer.TableStyling);
        Assert.True(h.Services.Config.Settings.Wiki.TableStyling);
        h.Services.Config.Set("wiki.tableStyling", System.Text.Json.Nodes.JsonValue.Create(false));
        h.Settle(minMs: 300);
        Assert.False(colorizer.TableStyling);
        h.Editor.CaretOffset = Page.IndexOf("pear");
        h.Window.CaptureRenderedFrame(); // drawn as plain text
        var menu = RightClick(h, Page.IndexOf("pear"));
        Assert.Contains("Add Row After", Headers(menu));
        menu.Close();
        h.Services.Config.Set("wiki.tableStyling", System.Text.Json.Nodes.JsonValue.Create(true));
        h.Settle(minMs: 300);
        Assert.True(colorizer.TableStyling);
    }

    [AvaloniaFact]
    public void Tables_are_drawn_with_the_caret_cell_marked()
    {
        var text = "# Shaded\n\nSome words before it.\n\n" + Page[9..] + "\n| a | b |\n|:-|:-:|\n| 日本 | wide characters in a long cell that wraps around the editor when it is narrow enough to need it |\n";
        using var h = Open(text);
        h.Editor.CaretOffset = text.IndexOf("10");
        h.Settle();
        var frame = h.Window.CaptureRenderedFrame();
        if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { Length: > 0 } dir) frame?.Save(Path.Combine(dir, "wiki-table.png"));
        Assert.NotNull(frame);
        Assert.Equal(2, MarkdownTables.Find(h.Text).Count);
    }
}

file static class LogicalExtensions
{
    public static IEnumerable<T> GetLogicalDescendantsOf<T>(this Avalonia.LogicalTree.ILogical root) =>
        Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(root).OfType<T>();
}
