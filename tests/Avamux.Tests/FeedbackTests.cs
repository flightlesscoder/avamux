using Avamux.Core;
using Avamux.Core.Config;
using Avamux.Core.Repos;
using Avamux.Core.SystemInfo;
using Avamux.Core.Text;
using Avamux.Core.Wiki;

namespace Avamux.Tests;

public class OptionalCommitMessageTests
{
    [Fact]
    public void A_missing_message_describes_the_files()
    {
        Assert.Equal("Update Home.md", RepoService.DefaultCommitMessage([('M', "Home.md")]));
        Assert.Equal("Add a.md and b.md", RepoService.DefaultCommitMessage([('A', "x/a.md"), ('A', "b.md")]));
        Assert.Equal("Delete a, b and c", RepoService.DefaultCommitMessage([('D', "a"), ('D', "b"), ('D', "c")]));
        Assert.Equal("Update 4 files", RepoService.DefaultCommitMessage([('A', "a"), ('M', "b"), ('D', "c"), ('M', "d")]));
        Assert.Equal("Rename new.md", RepoService.DefaultCommitMessage([('R', "new.md")]));
        Assert.Equal("Update", RepoService.DefaultCommitMessage([]));
        // git diff --name-status -z: a rename carries the old and the new path.
        Assert.Equal([('M', "a.txt"), ('R', "new name.txt"), ('A', "c")], RepoService.ParseNameStatus("M\0a.txt\0R100\0old.txt\0new name.txt\0A\0c\0"));
    }

    [Fact]
    public async Task Committing_without_a_message_uses_one_made_from_the_files()
    {
        using var box = new Sandbox();
        using var config = new ConfigService(box.Paths);
        var dir = Path.Combine(box.Root, "repo");
        Directory.CreateDirectory(dir);
        async Task<string> Git(params string[] args) { var r = await Shell.RunAsync("git", args, dir); Assert.True(r.ExitCode == 0, r.Stderr); return r.Stdout.Trim(); }
        await Git("init", "-q", "-b", "main");
        await Git("config", "user.email", "t@example.com"); await Git("config", "user.name", "T"); await Git("config", "commit.gpgsign", "false");
        var repos = new RepoService(box.Paths, config);
        var repo = await repos.AddAsync(dir);

        File.WriteAllText(Path.Combine(dir, "Home.md"), "# Home\n");
        await repos.StageAllAsync(repo);
        await repos.CommitAsync(repo, "");
        Assert.Equal("Add Home.md", await Git("log", "-1", "--format=%s"));

        File.WriteAllText(Path.Combine(dir, "Home.md"), "# Home, again\n");
        await repos.StageAllAsync(repo);
        await repos.CommitAsync(repo, "   \n ");
        Assert.Equal("Update Home.md", await Git("log", "-1", "--format=%s"));

        // A message given is kept as it is.
        File.WriteAllText(Path.Combine(dir, "b.md"), "b\n");
        await repos.StageAllAsync(repo);
        await repos.CommitAsync(repo, "My own words");
        Assert.Equal("My own words", await Git("log", "-1", "--format=%s"));
        // Or no message at all, when asked for.
        File.WriteAllText(Path.Combine(dir, "c.md"), "c\n");
        await repos.StageAllAsync(repo);
        await repos.CommitAsync(repo, "", blank: true);
        Assert.Equal("", await Git("log", "-1", "--format=%B"));
        Assert.Equal("c.md", await Git("show", "--name-only", "--format=", "HEAD"));
        // Nothing staged is still an error, message or not.
        await Assert.ThrowsAsync<InvalidOperationException>(() => repos.CommitAsync(repo, null));
    }
}

public class MarkdownTaskTests
{
    [Theory]
    [InlineData("- [ ] milk", "- [x] milk")]
    [InlineData("- [x] milk", "- [ ] milk")]
    [InlineData("  * [X] nested", "  * [ ] nested")]
    [InlineData("1. [ ] first", "1. [x] first")]
    [InlineData("> - [ ] quoted", "> - [x] quoted")]
    public void A_box_toggles(string line, string toggled) => Assert.Equal(toggled, MarkdownTasks.Set(line));

    [Fact]
    public void Lines_without_a_box_are_left_alone()
    {
        Assert.Null(MarkdownTasks.Find("[ ] not in a list"));
        Assert.Null(MarkdownTasks.Find("- plain item"));
        Assert.Null(MarkdownTasks.Set("-[ ] no space"));
        Assert.Equal("- [x] a", MarkdownTasks.Set("- [x] a", true));
        Assert.Equal((3, false), MarkdownTasks.Find("- [ ] a"));
    }
}

public class MarkdownFormatTests
{
    private static (string Text, string Selected, int Caret) Run(string text, int start, int length, MarkdownStyle style)
    {
        var edit = MarkdownFormat.Apply(text, start, length, style)!;
        var result = text[..edit.Start] + edit.Text + text[(edit.Start + edit.Length)..];
        return (result, result.Substring(edit.SelectionStart, edit.SelectionLength), edit.SelectionStart);
    }

    [Fact]
    public void A_selection_is_wrapped_and_unwrapped()
    {
        var (text, selected, _) = Run("say hello world", 4, 5, MarkdownStyle.Bold);
        Assert.Equal("say **hello** world", text);
        Assert.Equal("hello", selected);
        Assert.Equal("say hello world", Run(text, 6, 5, MarkdownStyle.Bold).Text);
        // A selection that holds the markers itself.
        Assert.Equal("say hello world", Run(text, 4, 9, MarkdownStyle.Bold).Text);
        Assert.Equal("a <u>b</u> c", Run("a b c", 2, 1, MarkdownStyle.Underline).Text);
        Assert.Equal("a ~~b~~ c", Run("a b c", 2, 1, MarkdownStyle.Strikethrough).Text);
        Assert.Equal("a `b` c", Run("a b c", 2, 1, MarkdownStyle.Code).Text);
        Assert.Equal("a ==b== c", Run("a b c", 2, 1, MarkdownStyle.Highlight).Text);
        // Spaces at the ends of the selection stay outside.
        Assert.Equal("a **b** c", Run("a b c", 1, 3, MarkdownStyle.Bold).Text);
    }

    [Fact]
    public void Bold_and_italic_tell_their_stars_apart()
    {
        Assert.Equal("***x***", Run("**x**", 2, 1, MarkdownStyle.Italic).Text);
        Assert.Equal("*x*", Run("***x***", 3, 1, MarkdownStyle.Bold).Text);
        Assert.Equal("**x**", Run("***x***", 3, 1, MarkdownStyle.Italic).Text);
        Assert.Equal("***x***", Run("*x*", 1, 1, MarkdownStyle.Bold).Text);
        Assert.Equal("x", Run("*x*", 1, 1, MarkdownStyle.Italic).Text);
    }

    [Fact]
    public void At_the_caret_the_word_is_styled_or_an_empty_pair_made()
    {
        var (text, _, caret) = Run("one two three", 5, 0, MarkdownStyle.Bold); // in "two"
        Assert.Equal("one **two** three", text);
        Assert.Equal(7, caret); // still between "t" and "wo"
        Assert.Equal(("one two three", 5), (Run(text, 7, 0, MarkdownStyle.Bold).Text, Run(text, 7, 0, MarkdownStyle.Bold).Caret));
        (text, _, caret) = Run("a  b", 2, 0, MarkdownStyle.Italic); // between the spaces
        Assert.Equal("a ** b", text);
        Assert.Equal(3, caret);
        Assert.Equal("a  b", Run(text, 3, 0, MarkdownStyle.Italic).Text);
    }

    [Fact]
    public void Links_take_the_words_or_the_address()
    {
        var (text, selected, _) = Run("see docs here", 4, 4, MarkdownStyle.Link);
        Assert.Equal("see [docs](https://) here", text);
        Assert.Equal("https://", selected);
        (text, selected, _) = Run("go https://example.com now", 3, 19, MarkdownStyle.Link);
        Assert.Equal("go [link](https://example.com) now", text);
        Assert.Equal("link", selected);
        Assert.Equal("[text](https://)", Run("", 0, 0, MarkdownStyle.Link).Text);
    }

    [Fact]
    public void Line_styles_apply_to_every_line_and_switch_between_lists()
    {
        Assert.Equal("- a\n- b", Run("a\nb", 0, 3, MarkdownStyle.Bullet).Text);
        Assert.Equal("a\nb", Run("- a\n- b", 0, 7, MarkdownStyle.Bullet).Text);
        Assert.Equal("1. a\n2. b", Run("- a\n- b", 0, 7, MarkdownStyle.Numbered).Text);
        Assert.Equal("- [ ] a\n\n- [ ] b", Run("- a\n\n* b", 0, 8, MarkdownStyle.Task).Text); // blank lines stay blank
        Assert.Equal("  - [ ] nested", Run("  - nested", 4, 0, MarkdownStyle.Task).Text);
        Assert.Equal("> a\n> b", Run("a\nb", 0, 3, MarkdownStyle.Quote).Text);
        Assert.Equal("a\nb", Run("> a\n> b", 0, 7, MarkdownStyle.Quote).Text);
        Assert.Equal("## Title", Run("# Title", 3, 0, MarkdownStyle.Heading2).Text);
        Assert.Equal("Title", Run("## Title", 3, 0, MarkdownStyle.Heading2).Text);
        // Only the lines the selection touches; a selection ending at a line's start leaves that line out.
        Assert.Equal("x\n- a\nb", Run("x\na\nb", 2, 2, MarkdownStyle.Bullet).Text);
        // The caret stays with its words.
        var (_, _, caret) = Run("hello", 2, 0, MarkdownStyle.Bullet);
        Assert.Equal(4, caret);
    }

    [Fact]
    public void Code_blocks_fence_the_lines_and_unfence_them()
    {
        var (text, selected, _) = Run("a\nb", 0, 3, MarkdownStyle.CodeBlock);
        Assert.Equal("```\na\nb\n```", text);
        Assert.Equal("a\nb", selected);
        Assert.Equal("a\nb", Run(text, 0, text.Length, MarkdownStyle.CodeBlock).Text);
    }
}

public class ExternalMarkdownTests
{
    [Fact]
    public void A_file_outside_the_wiki_opens_reads_and_saves_where_it_is()
    {
        using var box = new Sandbox();
        var wiki = new WikiService(box.Paths);
        var outside = Path.Combine(box.Root, "elsewhere", "docs");
        Directory.CreateDirectory(Path.Combine(outside, "pics"));
        var readme = Path.Combine(outside, "README.md");
        File.WriteAllText(readme, "# Readme\n");
        File.WriteAllText(Path.Combine(box.Root, "elsewhere", "secret.txt"), "no");

        var path = wiki.External(readme);
        Assert.True(WikiService.IsExternal(path));
        Assert.EndsWith("/README.md", path);
        Assert.Equal(path, wiki.External(readme));            // the same folder, the same name
        Assert.Equal(readme, wiki.Resolve(path));
        Assert.Equal(path, wiki.FindPage(path));
        Assert.Equal(path, wiki.FindPage(path[..^3]));          // without .md, as links have it
        Assert.True(wiki.IsEditable(path));

        var raised = 0;
        wiki.Changed += () => raised++;
        Assert.Equal(path, wiki.Write(path, "# Changed\n"));
        Assert.Equal("# Changed\n", File.ReadAllText(readme));
        Assert.Equal(0, raised);                                // not the wiki's own news
        var picture = wiki.ImportBytes([1, 2, 3], WikiService.ExternalPrefix + path.Split('/')[1] + "/pics", "p.png");
        Assert.True(File.Exists(Path.Combine(outside, "pics", "p.png")));
        Assert.Equal(Path.Combine(outside, "pics", "p.png"), wiki.Resolve(picture));

        // Only that folder: not its parent, and not folders never opened.
        var folder = path[..path.LastIndexOf('/')];
        Assert.Throws<UnauthorizedAccessException>(() => wiki.Resolve(folder + "/../secret.txt"));
        Assert.Throws<UnauthorizedAccessException>(() => wiki.Resolve(WikiService.ExternalPrefix + "000000000000/x.md"));
        Assert.Null(wiki.FindPage(WikiService.ExternalPrefix + "000000000000/x.md"));
        // Missing files beside it are not looked for in the wiki.
        wiki.Write("Other", "# Other\n");
        Assert.Null(wiki.FindPage(folder + "/Other"));

        // A file inside the wiki is just a page of it.
        wiki.Write("Notes/Page", "# Page\n");
        Assert.Equal("Notes/Page.md", wiki.External(Path.Combine(wiki.Root, "Notes", "Page.md")));
    }
}

public class ProcessTableTests
{
    [Fact]
    public void Processes_are_listed_with_cpu_memory_and_owner_and_sort_by_any_column()
    {
        var table = new ProcessTable();
        var first = table.Sample();
        var me = first.FirstOrDefault(r => r.Pid == Environment.ProcessId);
        Assert.NotNull(me);
        Assert.Null(me.Cpu); // nothing to measure against yet
        Assert.True(me.Memory > 0);
        Assert.True(me.Threads > 0);
        // Burn a little CPU so the second sample has something to show.
        var until = DateTime.UtcNow.AddMilliseconds(250);
        while (DateTime.UtcNow < until) { }
        var second = table.Sample();
        me = second.First(r => r.Pid == Environment.ProcessId);
        Assert.NotNull(me.Cpu);
        Assert.True(me.Cpu > 0, $"cpu {me.Cpu}");
        Assert.True(table.Count == second.Count);
        if (OperatingSystem.IsLinux()) Assert.Equal(Environment.UserName, me.User);
        Assert.False(string.IsNullOrEmpty(me.CommandLine));

        var byMemory = ProcessTable.Sorted(second, ProcessSort.Memory, true).Select(r => r.Memory).ToList();
        Assert.Equal(byMemory.OrderDescending(), byMemory);
        var byName = ProcessTable.Sorted(second, ProcessSort.Name, false).Select(r => r.Name).ToList();
        Assert.Equal(byName.Order(StringComparer.OrdinalIgnoreCase), byName);
        Assert.True(ProcessTable.DescendingByDefault(ProcessSort.Cpu));
        Assert.False(ProcessTable.DescendingByDefault(ProcessSort.Name));
        Assert.Contains(ProcessTable.Filter(second, Environment.ProcessId.ToString()), r => r.Pid == Environment.ProcessId);
        Assert.Contains(ProcessTable.Filter(second, me.Name.ToUpperInvariant()), r => r.Pid == Environment.ProcessId);
    }
}

public class TaskPreviewTests
{
    [Fact]
    public void Each_task_checkbox_sits_in_a_block_that_names_its_line()
    {
        var html = WikiService.Render("# T\n\n- [ ] milk\n- [x] bread\n\n- item\n\n  - [ ] nested\n", sourceLines: true);
        // The preview finds the nearest element with data-line around each box: it must be the box's own line.
        foreach (var (line, word) in new[] { (3, "milk"), (4, "bread"), (8, "nested") })
        {
            var at = html.IndexOf(word, StringComparison.Ordinal);
            var box = html.LastIndexOf("<input", at, StringComparison.Ordinal);
            var block = html.LastIndexOf("data-line=\"", box, StringComparison.Ordinal);
            Assert.True(box > 0 && block > 0, html);
            Assert.Equal(line.ToString(), html[(block + 11)..html.IndexOf('"', block + 11)]);
        }
    }
}

public class HtmlPageTests
{
    [Fact]
    public void Html_files_are_known_by_their_names()
    {
        Assert.True(WikiService.IsHtml("a/page.html"));
        Assert.True(WikiService.IsHtml("PAGE.HTM"));
        Assert.True(WikiService.IsHtml("x.xhtml"));
        Assert.False(WikiService.IsHtml("notes.md"));
        Assert.False(WikiService.IsHtml("html"));
    }

    [Fact]
    public void An_html_file_is_edited_as_text_and_previewed_as_the_page_it_makes_in_a_sandbox()
    {
        using var box = new Sandbox();
        var wiki = new WikiService(box.Paths);
        File.WriteAllText(Path.Combine(wiki.Root, "site.html"), "<h1 class=\"t\">Saved</h1><script>alert(1)</script>");
        Assert.True(wiki.IsEditable("site.html"));

        var html = wiki.RenderFile("site.html");
        Assert.Contains("<iframe class=\"page\" sandbox=\"allow-scripts allow-forms allow-modals\"", html);
        // Its scripts run, but never in the preview's own origin.
        Assert.DoesNotContain("allow-same-origin", html);
        Assert.Contains("srcdoc=\"&lt;h1 class=&quot;t&quot;&gt;Saved&lt;/h1&gt;&lt;script&gt;", html);
        // Unsaved text from the editor is what shows.
        Assert.Contains("Unsaved", wiki.RenderFile("site.html", "<p>Unsaved</p>"));

        // One outside the wiki too, opened from a link.
        var outside = Path.Combine(box.Root, "work", "report.htm");
        File.WriteAllText(outside, "<p>Report</p>");
        var path = wiki.External(outside);
        Assert.True(wiki.IsEditable(path));
        Assert.Contains("iframe class=\"page\"", wiki.RenderFile(path));
    }
}

public class RepoFileVersionTests
{
    [Fact]
    public async Task A_file_is_read_from_the_working_tree_the_index_or_a_commit_bytes_and_all()
    {
        using var box = new Sandbox();
        using var config = new ConfigService(box.Paths);
        var dir = Path.Combine(box.Root, "repo");
        Directory.CreateDirectory(dir);
        async Task Git(params string[] args) { var r = await Shell.RunAsync("git", args, dir); Assert.True(r.ExitCode == 0, r.Stderr); }
        await Git("init", "-q", "-b", "main");
        await Git("config", "user.email", "t@example.com"); await Git("config", "user.name", "T"); await Git("config", "commit.gpgsign", "false");
        var repos = new RepoService(box.Paths, config);
        var repo = await repos.AddAsync(dir);
        byte[] committed = [0, 1, 2, 255, 10, 13, 0], staged = [9, 8, 7, 0, 255], working = [42];
        File.WriteAllBytes(Path.Combine(dir, "p.bin"), committed);
        File.WriteAllText(Path.Combine(dir, "t.md"), "committed\n");
        await Git("add", "."); await Git("commit", "-q", "-m", "first");
        File.WriteAllBytes(Path.Combine(dir, "p.bin"), staged);
        File.WriteAllText(Path.Combine(dir, "t.md"), "staged\n");
        await Git("add", ".");
        File.WriteAllBytes(Path.Combine(dir, "p.bin"), working);
        File.WriteAllText(Path.Combine(dir, "t.md"), "working\n");

        Assert.Equal(committed, await repos.FileBytesAsync(repo, "p.bin", "HEAD"));
        Assert.Equal(staged, await repos.FileBytesAsync(repo, "p.bin", ":"));
        Assert.Equal(working, await repos.FileBytesAsync(repo, "p.bin"));
        Assert.Equal(staged.Length, await repos.FileSizeAsync(repo, "p.bin", ":"));
        Assert.Null(await repos.FileBytesAsync(repo, "missing.png", "HEAD"));
        Assert.Null(await repos.FileBytesAsync(repo, "missing.png"));
        Assert.Null(await repos.FileSizeAsync(repo, "p.bin", "HEAD^"));
        // The index, for a staged file's File view (git wants ":path" for it, not "::path").
        Assert.Equal("staged\n", await repos.FileTextAsync(repo, "t.md", ":"));
        Assert.Equal("committed\n", await repos.FileTextAsync(repo, "t.md", "HEAD"));
    }
}
