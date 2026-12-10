using Avamux.Core.Text;
using Markdig;

namespace Avamux.Tests;

/// <summary>Pipe tables in the wiki editor: found as the preview finds them, and changed a row, a column or a whole table at a time.</summary>
public sealed class MarkdownTableTests
{
    private static readonly MarkdownPipeline Preview = new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();

    private static string Run(string text, int offset, TableAction action)
    {
        var edit = MarkdownTables.Apply(text, offset, action) ?? throw new Xunit.Sdk.XunitException($"no edit for {action}");
        return text[..edit.Start] + edit.Text + text[(edit.Start + edit.Length)..];
    }

    private const string Plain = "# Notes\n\n| Name | Qty |\n|---|--:|\n| pear | 10 |\n| fig | 9 |\n\nAfter.\n";

    [Theory]
    [InlineData("| a | b |\n|---|---|\n| 1 | 2 |\n", true)]
    [InlineData("a | b\n-|-\n1 | 2\n", true)]
    [InlineData("| a |\n|---|\n| 1 |\n", true)]
    [InlineData("text above\n| a | b |\n|---|---|\n| 1 | 2 |\n", true)]
    [InlineData("| a | b |\n|---|---|\n| 1 | 2 |\n\ntext\n", true)]
    [InlineData("| a | b |\n|---|---|\n| 1 | 2 |\n# Heading\n", true)]
    [InlineData("| a | b |\n|---|---|\n| 1 | 2 |\n- item\n", true)]
    [InlineData("| a | b |\n|---|---|\n| 1 | 2 |\n***\n", true)]
    [InlineData("   | a | b |\n   |---|---|\n| 1 | 2 |\n", true)]
    [InlineData("| a | b |\n|---|---|\n| 1 | 2 |\ntext\n", false)]   // the paragraph swallows it
    [InlineData("| a | b |\n|---|---|\n| 1 | 2 |\n---\n", false)]    // a setext heading
    [InlineData("    | a | b |\n    |---|---|\n", false)]            // indented code
    [InlineData("```\n| a | b |\n|---|---|\n```\n", false)]          // fenced code
    [InlineData("---\ntitle: x | y\n---\n| a |\n", false)]
    [InlineData("Title\n---\n", false)]
    [InlineData("a | b\nnot a delimiter\n", false)]
    public void Tables_are_found_where_the_preview_draws_them(string text, bool table)
    {
        Assert.Equal(table, Markdown.ToHtml(text, Preview).Contains("<table>"));
        Assert.Equal(table, MarkdownTables.Find(text).Count == 1);
    }

    [Fact]
    public void Cells_are_split_at_pipes_but_not_escaped_ones_or_ones_in_code()
    {
        const string text = "| a | b |\n|---|---|\n| `x|y` | p \\| q |\n";
        var table = Assert.Single(MarkdownTables.Find(text));
        Assert.Equal(3, table.Lines.Count);
        Assert.Equal(2, table.Columns);
        var row = table.Lines[2];
        Assert.Equal(["`x|y`", "p \\| q"], row.Cells.Select(c => text[c.ContentStart..c.ContentEnd]));
        Assert.Equal((2, 1), table.CellAt(text.IndexOf("q |")));
        Assert.Equal((0, 0), table.CellAt(0));
        Assert.Null(table.CellAt(text.Length));
    }

    [Fact]
    public void Reformat_lines_the_pipes_up_and_keeps_alignment()
    {
        var after = Run(Plain, Plain.IndexOf("pear"), TableAction.Reformat);
        Assert.Equal("# Notes\n\n| Name | Qty |\n| ---- | --: |\n| pear |  10 |\n| fig  |   9 |\n\nAfter.\n", after);
        // Formatting a formatted table changes nothing.
        Assert.Equal(after, Run(after, after.IndexOf("pear"), TableAction.Reformat));
    }

    [Fact]
    public void Reformat_keeps_the_caret_in_its_cell_and_gives_short_rows_their_cells()
    {
        const string text = "|a|b|c|\n|:-:|-|-|\n|wide cell|x|\n";
        var edit = MarkdownTables.Apply(text, text.IndexOf("cell") + 2, TableAction.Reformat)!;
        Assert.Equal("|     a     | b   | c   |\n| :-------: | --- | --- |\n| wide cell | x   |     |", edit.Text);
        Assert.Equal("ce", edit.Text[(edit.SelectionStart - 2)..edit.SelectionStart]);
        Assert.Equal(0, edit.SelectionLength);
    }

    [Fact]
    public void Wide_characters_count_twice()
    {
        Assert.Equal(4, MarkdownTables.Width("日本"));
        Assert.Equal(2, MarkdownTables.Width("👍"));
        Assert.Equal(1, MarkdownTables.Width("é"));
        Assert.Equal(1, MarkdownTables.Width("é"));
        var after = Run("| 日本 | x |\n|-|-|\n| a | b |\n", 2, TableAction.Reformat);
        Assert.Equal("| 日本 | x   |\n| ---- | --- |\n| a    | b   |\n", after);
    }

    [Fact]
    public void Rows_are_added_inserted_duplicated_moved_and_deleted()
    {
        var fig = Plain.IndexOf("fig");
        Assert.Contains("| pear |  10 |\n| fig  |   9 |\n|      |     |\n\n", Run(Plain, fig, TableAction.AddRowAfter));
        Assert.Contains("| pear |  10 |\n|      |     |\n| fig  |   9 |\n", Run(Plain, fig, TableAction.AddRowBefore));
        Assert.Contains("| fig  |   9 |\n| fig  |   9 |\n", Run(Plain, fig, TableAction.DuplicateRow));
        Assert.Contains("| ---- | --: |\n| fig  |   9 |\n| pear |  10 |\n", Run(Plain, fig, TableAction.MoveRowUp));
        Assert.Contains("| ---- | --: |\n| pear |  10 |\n\nAfter", Run(Plain, fig, TableAction.DeleteRow));
        // From the header a new row is the first one of the body; the header itself cannot be deleted or moved.
        Assert.Contains("| --: |\n|      |     |\n| pear", Run(Plain, Plain.IndexOf("Name"), TableAction.AddRowAfter));
        Assert.Contains("| --: |\n|      |     |\n| pear", Run(Plain, Plain.IndexOf("Name"), TableAction.AddRowBefore));
        Assert.Null(MarkdownTables.Apply(Plain, Plain.IndexOf("Name"), TableAction.DeleteRow));
        Assert.Null(MarkdownTables.Apply(Plain, Plain.IndexOf("pear"), TableAction.MoveRowUp));
        Assert.Null(MarkdownTables.Apply(Plain, fig, TableAction.MoveRowDown));
    }

    [Fact]
    public void Columns_are_added_inserted_moved_aligned_and_deleted()
    {
        var qty = Plain.IndexOf("10");
        Assert.Contains("| Name | Qty |     |\n| ---- | --: | --- |\n| pear |  10 |     |", Run(Plain, qty, TableAction.AddColumnAfter));
        Assert.Contains("| Name |     | Qty |\n| ---- | --- | --: |\n| pear |     |  10 |", Run(Plain, qty, TableAction.AddColumnBefore));
        Assert.Contains("| Qty | Name |\n| --: | ---- |\n|  10 | pear |", Run(Plain, qty, TableAction.MoveColumnLeft));
        Assert.Contains("| Name |\n| ---- |\n| pear |\n| fig  |\n", Run(Plain, qty, TableAction.DeleteColumn));
        Assert.Contains("| Name | Qty |\n| ---- | :-: |\n| pear | 10  |\n| fig  |  9  |", Run(Plain, qty, TableAction.AlignCenter));
        Assert.Contains("| Name | Qty |\n| ---- | :-- |\n| pear | 10  |", Run(Plain, qty, TableAction.AlignLeft));
        Assert.Contains("| Name | Qty |\n| ---- | --- |\n| pear | 10  |", Run(Plain, qty, TableAction.AlignNone));
        Assert.Null(MarkdownTables.Apply(Plain, qty, TableAction.MoveColumnRight));
        // The last column cannot go.
        var one = "| a |\n|---|\n| 1 |\n";
        Assert.Null(MarkdownTables.Apply(one, 2, TableAction.DeleteColumn));
    }

    [Fact]
    public void The_caret_lands_in_the_new_cell()
    {
        var edit = MarkdownTables.Apply(Plain, Plain.IndexOf("fig"), TableAction.AddRowAfter)!;
        var after = Plain[..edit.Start] + edit.Text + Plain[(edit.Start + edit.Length)..];
        var table = MarkdownTables.At(after, edit.SelectionStart)!;
        Assert.Equal((4, 0), table.CellAt(edit.SelectionStart));
        edit = MarkdownTables.Apply(Plain, Plain.IndexOf("10"), TableAction.AddColumnBefore)!;
        after = Plain[..edit.Start] + edit.Text + Plain[(edit.Start + edit.Length)..];
        Assert.Equal((2, 1), MarkdownTables.At(after, edit.SelectionStart)!.CellAt(edit.SelectionStart));
    }

    [Fact]
    public void Sorting_puts_numbers_in_order_by_value_and_empty_cells_last()
    {
        const string text = "| n | w |\n|---|---|\n| 10 | b |\n|  | z |\n| 9 | a |\n| 1,200 | c |\n";
        var up = Run(text, text.IndexOf("10"), TableAction.SortAscending);
        Assert.Equal(["9", "10", "1,200", ""], Column(up, 0));
        var down = Run(text, text.IndexOf("10"), TableAction.SortDescending);
        Assert.Equal(["1,200", "10", "9", ""], Column(down, 0));
        var words = Run(text, text.IndexOf("| b") + 2, TableAction.SortAscending);
        Assert.Equal(["a", "b", "c", "z"], Column(words, 1));
        const string items = "| x |\n|---|\n| Item 10 |\n| item 9 |\n| Item 1 |\n";
        Assert.Equal(["Item 1", "item 9", "Item 10"], Column(Run(items, items.IndexOf("Item 10"), TableAction.SortAscending), 0));
    }

    private static List<string> Column(string text, int column)
    {
        var table = MarkdownTables.Find(text)[0];
        return table.Lines.Skip(2).Select(l => text[l.Cells[column].ContentStart..l.Cells[column].ContentEnd]).ToList();
    }

    [Fact]
    public void Tab_goes_from_cell_to_cell_and_adds_a_row_at_the_end()
    {
        const string text = "| a | b |\n|---|---|\n| 1 | 2 |\n";
        var edit = MarkdownTables.NextCell(text, 2, back: false)!;
        Assert.Equal("b", edit.Text.Substring(edit.SelectionStart - edit.Start, edit.SelectionLength));
        edit = MarkdownTables.NextCell(text, text.IndexOf("b |"), back: false)!;
        Assert.Equal("1", edit.Text.Substring(edit.SelectionStart - edit.Start, edit.SelectionLength));
        edit = MarkdownTables.NextCell(text, text.IndexOf("2 |"), back: false)!;
        Assert.Equal("| a   | b   |\n| --- | --- |\n| 1   | 2   |\n|     |     |", edit.Text);
        Assert.Equal(0, edit.SelectionLength);
        Assert.Equal((3, 0), MarkdownTables.At(edit.Text, edit.SelectionStart)!.CellAt(edit.SelectionStart));
        edit = MarkdownTables.NextCell(text, text.IndexOf("1 |"), back: true)!;
        Assert.Equal("b", edit.Text.Substring(edit.SelectionStart - edit.Start, edit.SelectionLength));
        Assert.Null(MarkdownTables.NextCell("no table", 2, back: false));
    }

    [Fact]
    public void Delete_takes_the_table_and_one_blank_line_away()
    {
        Assert.Equal("# Notes\n\nAfter.\n", Run(Plain, Plain.IndexOf("fig"), TableAction.Delete));
    }

    [Fact]
    public void Tables_become_csv_and_spreadsheet_text_becomes_a_table()
    {
        const string text = "| a | b, c |\n|---|---|\n| x \\| y | \"q\" |\n";
        var table = MarkdownTables.Find(text)[0];
        Assert.Equal("a,\"b, c\"\nx | y,\"\"\"q\"\"\"\n", MarkdownTables.ToDelimited(table, text, ','));
        Assert.Equal("a\tb, c\nx | y\t\"q\"\n", MarkdownTables.ToDelimited(table, text, '\t'));

        Assert.Equal("| Name | Qty |\n| ---- | --- |\n| pear | 10  |\n| a\\|b |     |", MarkdownTables.FromDelimited("Name\tQty\r\npear\t10\r\na|b\n"));
        Assert.Equal("| x    | y   |\n| ---- | --- |\n| 1, 2 | 3   |", MarkdownTables.FromDelimited("x,y\n\"1, 2\",3\n"));
        Assert.Equal("| one |\n| --- |\n| two |", MarkdownTables.FromDelimited("one\ntwo"));
        Assert.Null(MarkdownTables.FromDelimited("  \n"));
        var fresh = MarkdownTables.NewTable();
        Assert.Equal("| Column 1 | Column 2 | Column 3 |\n| -------- | -------- | -------- |\n|          |          |          |\n|          |          |          |", fresh);
        Assert.Single(MarkdownTables.Find(fresh));
    }

    [Fact]
    public void Json_of_a_tables_shape_becomes_a_table()
    {
        // A list of objects: a column for each key, in the order they first appear; nested values as compact JSON.
        Assert.Equal("| name | qty | tags       |\n| ---- | --- | ---------- |\n| pear | 10  |            |\n| fig  |     | [\"a\", \"b\"] |",
            MarkdownTables.FromText("[{\"name\": \"pear\", \"qty\": 10}, {\"name\": \"fig\", \"tags\": [\"a\", \"b\"]}]"));
        // A list of lists: the first is the header.
        Assert.Equal("| a   | b    |\n| --- | ---- |\n| 1   | true |", MarkdownTables.FromText("[[\"a\",\"b\"],[1,true]]"));
        // An object of objects: a row each, its key first.
        Assert.Equal("| Key  | qty |\n| ---- | --- |\n| pear | 10  |\n| fig  | 9   |", MarkdownTables.FromText("{\"pear\": {\"qty\": 10}, \"fig\": {\"qty\": 9}}"));
        // A plain object: its keys and values; one holding only a list is that list.
        Assert.Equal("| Key  | Value  |\n| ---- | ------ |\n| name | a \\| b |\n| on   | false  |\n| none |        |", MarkdownTables.FromText("{\"name\": \"a | b\", \"on\": false, \"none\": null}"));
        Assert.Equal("| id  |\n| --- |\n| 1   |\n| 2   |", MarkdownTables.FromText("{\"items\": [{\"id\": 1}, {\"id\": 2}],}"));
        Assert.Equal("| Value |\n| ----- |\n| x     |\n| 2     |", MarkdownTables.FromText("[\"x\", 2]"));
        Assert.Null(MarkdownTables.FromJson("[]"));
        Assert.Null(MarkdownTables.FromJson("{\"broken\": "));
        Assert.Null(MarkdownTables.FromJson("plain"));
    }

    [Fact]
    public void Yaml_of_a_tables_shape_becomes_a_table_and_csv_stays_csv()
    {
        Assert.Equal("| name | qty |\n| ---- | --- |\n| pear | 10  |\n| fig  | 9   |", MarkdownTables.FromText("- name: pear\n  qty: 10\n- name: fig\n  qty: 9\n"));
        Assert.Equal("| Key   | Value      |\n| ----- | ---------- |\n| title | Notes      |\n| tags  | [\"a\", \"b\"] |\n| draft |            |", MarkdownTables.FromText("title: Notes\ntags: [a, b]\ndraft: ~\n"));
        Assert.Equal("| Key  | qty | color |\n| ---- | --- | ----- |\n| pear | 10  |       |\n| fig  | 9   | green |", MarkdownTables.FromText("pear:\n  qty: 10\nfig:\n  qty: 9\n  color: green\n"));
        Assert.Equal("| Value |\n| ----- |\n| one   |\n| two   |", MarkdownTables.FromText("- one\n- two\n"));
        // Not YAML of a table's shape: comma- or tab-separated lines, or one line a row.
        Assert.Equal("| Name | Qty |\n| ---- | --- |\n| pear | 10  |", MarkdownTables.FromText("Name,Qty\npear,10\n"));
        Assert.Equal("| Name | Qty |\n| ---- | --- |\n| pear | 10  |", MarkdownTables.FromText("Name\tQty\npear\t10\n"));
        Assert.Equal("| one |\n| --- |\n| two |", MarkdownTables.FromText("one\ntwo"));
        Assert.Null(MarkdownTables.FromYaml("just a line"));
        Assert.Null(MarkdownTables.FromYaml("key: [unclosed"));
    }
}
