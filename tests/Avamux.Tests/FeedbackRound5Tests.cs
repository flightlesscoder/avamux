using Avamux.Core.Terminal;
using Avamux.Core.Text;
using Avamux.Core.Wiki;
using Markdig;

namespace Avamux.Tests;

/// <summary>HTML in markdown: the editor colours tags and comments, and the preview renders HTML tables, nested ones too.</summary>
public class MarkdownHtmlTests
{
    private static List<Span> Line(string text, int line = 0) => Syntax.Highlight(text, "markdown")[line];
    private static string Of(List<Span> spans, Tok kind) => string.Concat(spans.Where(s => s.Kind == kind).Select(s => s.Text));

    [Fact]
    public void Tags_their_attributes_and_comments_are_coloured()
    {
        var spans = Line("Hi <td colspan=\"2\">x</td> <!-- note --> <br/>");
        Assert.Equal("<td></td><br/>", Of(spans, Tok.Tag));
        Assert.Equal("colspan", Of(spans, Tok.Attr));
        Assert.Equal("\"2\"", Of(spans, Tok.String));
        Assert.Equal("<!-- note -->", Of(spans, Tok.Comment));
        Assert.Equal(new Span(Tok.Text, "Hi "), spans[0]);
        Assert.Contains(new Span(Tok.Text, "x"), spans);
    }

    [Fact]
    public void A_tag_or_comment_can_go_on_over_several_lines()
    {
        var lines = Syntax.Highlight("<table\n  class=\"wide\">\n<!-- a\nb -->\ntext", "markdown");
        Assert.Equal("<table", Of(lines[0], Tok.Tag));
        Assert.Equal("class", Of(lines[1], Tok.Attr));
        Assert.Equal(">", Of(lines[1], Tok.Tag));
        Assert.Equal("<!-- a", Of(lines[2], Tok.Comment));
        Assert.Equal("b -->", Of(lines[3], Tok.Comment));
        Assert.Equal([new Span(Tok.Text, "text")], lines[4]);
    }

    [Theory]
    [InlineData("if a <b and c")]           // not closed on its line, not at its start
    [InlineData("see <https://example.com>")] // an autolink
    [InlineData("1 < 2 and 3 <4")]
    [InlineData("`<td>` is a cell")]          // in code
    public void Text_that_only_looks_like_a_tag_is_left_alone(string text)
    {
        var spans = Line(text);
        Assert.DoesNotContain(spans, s => s.Kind is Tok.Tag or Tok.Attr);
    }

    [Fact]
    public void Tags_in_a_table_cell_and_after_a_list_marker_are_coloured()
    {
        Assert.Equal("<b></b>", Of(Line("| <b>x</b> | y |"), Tok.Tag));
        Assert.Equal("<i></i>", Of(Line("- <i>x</i>"), Tok.Tag));
        Assert.Equal("", Of(Syntax.Highlight("```\n<b>x</b>\n```", "markdown")[1], Tok.Tag)); // in a fenced block
    }

    [Fact]
    public void The_preview_renders_HTML_tables_nested_and_holding_markdown_tables()
    {
        var nested = WikiService.Render("<table>\n<tr><td>\n<table><tr><td>inner</td></tr></table>\n</td></tr>\n</table>\n");
        Assert.Contains("<table><tr><td>inner</td></tr></table>", nested);
        var inside = WikiService.Render("<table>\n<tr><td>\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\n</td></tr>\n</table>\n");
        Assert.Contains("<th>a</th>", inside);
        var inCell = WikiService.Render("| a | b |\n|---|---|\n| <table><tr><td>x</td></tr></table> | 2 |\n");
        Assert.Contains("<td><table><tr><td>x</td></tr></table></td>", inCell);
    }

    [Fact]
    public void Two_tables_with_only_blank_lines_between_are_two_tables_with_space_between()
    {
        var html = WikiService.Render("| a |\n|---|\n| 1 |\n\n\n\n| b |\n|---|\n| 2 |\n");
        Assert.Equal(2, html.Split("<table>").Length - 1);
        var css = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Avamux.Core", "Web", "wiki", "preview.css"));
        Assert.Matches(@"(?m)^table \{[^}]*margin: 0 0 1em", css);
    }
}

/// <summary>Coding agents found on this computer are offered as terminal profiles, under a heading of their own.</summary>
public class TerminalAgentProfileTests
{
    [Fact]
    public void Agents_on_the_PATH_run_by_name_and_ones_found_elsewhere_by_their_full_path()
    {
        var files = new HashSet<string> { "/usr/bin/codex", "/home/me/.local/bin/claude", "/home/me/My Tools/aider" };
        var found = TerminalProfiles.Agents(["/usr/bin"], ["/home/me/.local/bin", "/home/me/My Tools"], files.Contains);
        Assert.Equal(["Claude Code", "Codex", "Aider"], found.Select(p => p.Name));
        Assert.Equal(["/home/me/.local/bin/claude", "codex", "'/home/me/My Tools/aider'"], found.Select(p => p.Command));
        Assert.All(found, p => { Assert.True(p.Detected); Assert.Equal(TerminalProfiles.AgentsGroup, p.Group); });
    }

    [Fact]
    public void Agents_come_after_the_other_profiles_and_one_already_configured_is_not_offered_twice()
    {
        var settings = new Avamux.Core.Config.TerminalSettings { Profiles = [new TerminalProfile { Name = "Mine", Command = "codex" }] };
        var detected = new List<TerminalProfile> { new() { Name = "Bash", Shell = "/usr/bin/bash", Detected = true } };
        detected.AddRange(TerminalProfiles.Agents(["/usr/bin"], [], new HashSet<string> { "/usr/bin/codex", "/usr/bin/gemini" }.Contains));
        var all = TerminalProfiles.All(settings, detected);
        Assert.Equal(["Mine", "Bash", "Gemini CLI"], all.Select(p => p.Name));
        Assert.Null(all[1].Group);
        Assert.Equal(TerminalProfiles.AgentsGroup, all[2].Group);
    }
}

/// <summary>Code and other text whose preview only repeats it opens in Edit mode.</summary>
public class PreviewAddsNothingTests
{
    [Theory]
    [InlineData("Program.cs", true)]
    [InlineData("script.py", true)]
    [InlineData("config.json", true)]
    [InlineData("notes.txt", true)]
    [InlineData("README.md", false)]
    [InlineData("page.html", false)]
    [InlineData("data.csv", false)]
    [InlineData("data.tsv", false)]
    [InlineData("photo.png", false)]
    public void Only_text_whose_preview_shows_the_same_text(string name, bool expected) =>
        Assert.Equal(expected, WikiService.PreviewAddsNothing(name));
}
