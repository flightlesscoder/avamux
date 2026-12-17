extern alias data;
extern alias avim;

using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avamux.Neovim.Rpc;
using Avamux.Plugins;
using Avamux.Views;
using Avamux.Core;
using AvimEditor = avim::Avamux.Plugins.Avim.AvimEditor;
using AvimPlugin = avim::Avamux.Plugins.Avim.AvimPlugin;

namespace Avamux.UiTests;

/// <summary>avim in avamux's places, with the real plugin and a real nvim (--clean), in a headless window.</summary>
public sealed class AvimPlacesTests
{
    private static readonly NvimInstall? Nvim = NvimLocator.Find(null).Found;

    /// <summary>The avim plugin on, with a clean nvim, and <paramref name="place"/> using it.</summary>
    internal static void UseAvim(Avamux.Core.AppServices services, string place, string extra = "")
    {
        var data = Path.Combine(services.Paths.DataDir, "plugin-data", "avim");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "settings.json"), """{ "clean": true, "args": ["-n", "-i", "NONE"], "noteRecent": false """ + extra + " }");
        services.Editors.BuiltIn = new BuiltInEditorProvider();
        services.Plugins.Ui = new AppPluginUi();
        services.Plugins.AddBuiltIn(() => new AvimPlugin());
        services.Plugins.Start();
        typeof(Avamux.Core.Config.EditorSettings).GetProperty(char.ToUpperInvariant(place[0]) + place[1..])!.SetValue(services.Config.Settings.Editor, "avim");
    }

    internal static void Pump(Func<bool> done, int ms = 15000, string? what = null)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            Dispatcher.UIThread.RunJobs();
            if (watch.ElapsedMilliseconds > ms) throw new TimeoutException(what ?? "The condition never held.");
            Thread.Sleep(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    internal static string Buffer(AvimEditor e)
    {
        var t = e.Session.Api!.ExecLuaAsync("return table.concat(vim.api.nvim_buf_get_lines(0, 0, -1, false), '\\n')");
        Pump(() => t.IsCompleted);
        return t.Result as string ?? "";
    }

    [AvaloniaFact]
    public void A_wiki_page_is_edited_in_avim_and_the_page_keeps_up()
    {
        if (Nvim is null) return;
        using var h = new WikiHarness(w =>
        {
            w.Wiki.Write("Home.md", "# Home\n\nSee [[Other]] here.\n");
            w.Wiki.Write("Third.md", "Ünïcödé: héllo wörld.\r\nSecond line.\r\n");
            w.Wiki.Write("Other.md", "# Other\n\nThe other page.\n");
            UseAvim(w.Services, EditorPlaces.Wiki);
        }, open: "Home.md");
        var view = h.Page.ActiveView!;
        try { Pump(() => view.OtherEditor is AvimEditor { IsOpen: true }); }
        catch (TimeoutException)
        {
            var o = view.OtherEditor as AvimEditor;
            throw new Exception($"avim never opened the page: shown {view.EditorShown}, chosen {h.Services.Editors.ChosenFor(EditorPlaces.Wiki)}, providers {string.Join(",", h.Services.Editors.Providers().Select(p => p.Id))}, " +
                                $"session {o?.Session.State} {o?.Session.End?.Message}\nlog: " +
                                string.Join("\n", Avamux.Core.Logging.Log.Recent().TakeLast(30).Select(l => l.ToString())));
        }
        var e = (AvimEditor)view.OtherEditor!;
        Assert.False(h.Editor.IsVisible);
        Assert.Equal("# Home\n\nSee [[Other]] here.", Buffer(e));

        // Typing in nvim reaches the page (and its preview, title and autosave).
        e.Session.Input("ggOTyped<Esc>");
        Pump(() => h.Editor.Text.StartsWith("Typed\n# Home"), what: "the typing never reached the page");
        Assert.True(view.IsDirty);

        // A change avamux makes (a plugin, another tab of the page) reaches nvim.
        h.Editor.Document.Insert(h.Editor.Document.TextLength, "From avamux.\n");
        Pump(() => Buffer(e).EndsWith("From avamux."), what: "avamux's change never reached nvim");

        // :w saves the page.
        e.Session.Input(":w<CR>");
        Pump(() => File.ReadAllText(h.Full("Home.md")) == "Typed\n# Home\n\nSee [[Other]] here.\nFrom avamux.\n", what: "never saved");
        Assert.False(view.IsDirty);

        // \b on a visual selection makes it bold, through avamux's formatting.
        e.Session.Input("gg/Home<CR>viw\\b");
        Pump(() => h.Editor.Text.Contains("# **Home**"), what: "never formatted");
        Pump(() => Buffer(e).Contains("# **Home**"));

        // The formatting bar's buttons work on nvim's selection too.
        e.Session.Input("<Esc>/avamux<CR>viw");
        Pump(() => e.Session.Model.Mode.StartsWith("visual"));
        view.Format(Avamux.Core.Text.MarkdownStyle.Italic);
        Pump(() => h.Editor.Text.Contains("From *avamux*."), what: "the bar never formatted nvim's selection");

        // Characters of more than one byte, and CRLF line ends: avamux's offsets and nvim's bytes meet in the middle.
        view.Open("Third.md");
        Pump(() => e.IsOpen && Buffer(e).StartsWith("Ünïcödé"), what: "nvim never showed the third page");
        e.Session.Input("gg/wörld<CR>viw\\b");
        Pump(() => h.Editor.Text == "Ünïcödé: héllo **wörld**.\r\nSecond line.\r\n", what: "multi-byte formatting went wrong: " + h.Editor.Text);
        Pump(() => e.Session.Model.Mode.StartsWith("visual"));
        var sel = ((Avamux.Plugins.IEditorExtras)e).SelectionAsync();
        Pump(() => sel.IsCompleted);
        Assert.Equal("wörld", h.Editor.Text.Substring(sel.Result!.Value.Start, sel.Result.Value.Length));
        e.Session.Input("<Esc>:w<CR>");
        Pump(() => File.ReadAllText(h.Full("Third.md")) == "Ünïcödé: héllo **wörld**.\r\nSecond line.\r\n", what: "CRLF lost on save");
        view.Open("Home.md");
        Pump(() => e.IsOpen && Buffer(e).StartsWith("Typed"));

        // gf on a wiki link follows it, in the same nvim.
        e.Session.Input("<Esc>/Other<CR>gf");
        Pump(() => view.CurrentPath == "Other.md", what: "the link was never followed");
        Pump(() => e.IsOpen && Buffer(e) == "# Other\n\nThe other page.", what: "nvim never showed the other page");
        Assert.Same(e, view.OtherEditor);

        // The tab can go back to the built-in editor, and to avim again.
        view.EditorChoice = Avamux.Core.Editing.EditorService.BuiltInId;
        Assert.Null(view.OtherEditor);
        Assert.True(h.Editor.IsVisible);
        view.EditorChoice = "avim";
        Pump(() => view.OtherEditor is AvimEditor { IsOpen: true } again && Buffer(again) == "# Other\n\nThe other page.");

        // :q closes the tab.
        var again2 = (AvimEditor)view.OtherEditor!;
        again2.Session.Input(":q<CR>");
        Pump(() => h.Page.ActiveView is null || !ReferenceEquals(h.Page.ActiveView, view), what: "the tab never closed");
    }

    [AvaloniaFact]
    public async Task A_commit_message_is_written_in_avim_as_git_would_have_it()
    {
        if (Nvim is null) return;
        var root = Path.Combine(Path.GetTempPath(), "avamux-avim-commit-" + Guid.NewGuid().ToString("N")[..8]);
        var dir = Path.Combine(root, "repo");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(root, "home"));
        var services = new Avamux.Core.AppServices(new Avamux.Core.AppPaths(Path.Combine(root, "data"), Path.Combine(root, "home"), root));
        typeof(App).GetProperty(nameof(App.Services))!.SetValue(null, services);
        async Task<string> Git(params string[] args) { var r = await Shell.RunAsync("git", args, dir); Assert.True(r.ExitCode == 0, r.Stderr); return r.Stdout; }
        await Git("init", "-q", "-b", "main");
        await Git("config", "user.email", "t@example.com"); await Git("config", "user.name", "T"); await Git("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(dir, "a.txt"), "one\n");
        await Git("add", "."); await Git("commit", "-q", "-m", "first");
        UseAvim(services, EditorPlaces.Commit);
        var repo = await services.Repos.AddAsync(dir);

        CommitWindow Open()
        {
            var w = new CommitWindow(repo, everything: true);
            w.Show();
            return w;
        }
        AvimEditor EditorOf(CommitWindow w)
        {
            var surface = (EditorSurface)typeof(CommitWindow).GetField("_editor", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(w)!;
            Pump(() => surface.Editor is AvimEditor { IsOpen: true }, what: "avim never opened the message");
            return (AvimEditor)surface.Editor;
        }
        try
        {
            // :wq commits, without the '#' lines, which said what goes in.
            File.WriteAllText(Path.Combine(dir, "a.txt"), "two\n");
            File.WriteAllText(Path.Combine(dir, "b.txt"), "new\n");
            var window = Open();
            var e = EditorOf(window);
            Pump(() => Buffer(e).Contains("#\tnew file:   b.txt") && Buffer(e).Contains("#\tmodified:   a.txt") && Buffer(e).Contains("# On branch main"), what: "the '#' lines never came: " + Buffer(e));
            Assert.Equal("gitcommit", e.Session.Api!.ExecLuaAsync("return vim.bo.filetype").Result);
            e.Session.Input("Fix the things<CR><CR>Because.<Esc>:wq<CR>");
            Pump(() => window.Committed, what: "never committed");
            Assert.Equal("Fix the things\n\nBecause.", (await Git("log", "-1", "--format=%B")).Trim());
            Assert.Equal("a.txt\nb.txt", (await Git("show", "--name-only", "--format=", "HEAD")).Trim());
            Pump(() => !window.IsVisible, what: "the window stayed");

            // :cq leaves without committing.
            File.WriteAllText(Path.Combine(dir, "a.txt"), "three\n");
            window = Open();
            e = EditorOf(window);
            e.Session.Input("Not this<Esc>:cq<CR>");
            Pump(() => !window.IsVisible, what: "the window stayed after :cq");
            Assert.False(window.Committed);
            Assert.Equal("Fix the things", (await Git("log", "-1", "--format=%s")).Trim());

            // Ctrl+Enter commits from inside nvim, as in the built-in box.
            window = Open();
            e = EditorOf(window);
            Pump(() => Buffer(e).Contains("modified:   a.txt"));
            e.Session.Input("Third<C-CR>");
            Pump(() => window.Committed, what: "Ctrl+Enter never committed");
            Assert.Equal("Third", (await Git("log", "-1", "--format=%s")).Trim());
            window.Close();
        }
        finally
        {
            try { await services.DisposeAsync(); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [AvaloniaFact]
    public async Task A_merge_result_is_edited_in_avim_and_quitting_keeps_it_or_not()
    {
        if (Nvim is null) return;
        var root = Path.Combine(Path.GetTempPath(), "avamux-avim-merge-" + Guid.NewGuid().ToString("N")[..8]);
        var dir = Path.Combine(root, "repo");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(root, "home"));
        var services = new Avamux.Core.AppServices(new Avamux.Core.AppPaths(Path.Combine(root, "data"), Path.Combine(root, "home"), root));
        typeof(App).GetProperty(nameof(App.Services))!.SetValue(null, services);
        async Task<Avamux.Core.Shell.RunResult> Git(params string[] args) => await Shell.RunAsync("git", args, dir);
        await Git("init", "-q", "-b", "main");
        await Git("config", "user.email", "t@example.com"); await Git("config", "user.name", "T"); await Git("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(dir, "a.txt"), "one\ntwo\nthree\n");
        await Git("add", "."); await Git("commit", "-q", "-m", "first");
        await Git("switch", "-q", "-c", "other");
        File.WriteAllText(Path.Combine(dir, "a.txt"), "one\nTWO from other\nthree\n");
        await Git("commit", "-q", "-am", "other");
        await Git("switch", "-q", "main");
        File.WriteAllText(Path.Combine(dir, "a.txt"), "one\ntwo from main\nthree\n");
        await Git("commit", "-q", "-am", "main");
        await Git("merge", "other");   // conflicts
        UseAvim(services, EditorPlaces.Merge);
        var repo = await services.Repos.AddAsync(dir);
        var view = new MergeView();
        var window = new Avalonia.Controls.Window { Width = 1300, Height = 700, Content = view };
        window.Show();
        try
        {
            var state = await services.Repos.MergeStateAsync(repo);
            var change = (await services.Repos.StatusAsync(repo)).Changes.First(c => c.Path == "a.txt");
            await view.ShowFileAsync(repo, change, state, false);
            Pump(() => true);
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var slot = (EditorSlot)typeof(MergeView).GetField("_slot", flags)!.GetValue(view)!;
            var doc = (Avamux.Core.Repos.MergeDoc)typeof(MergeView).GetField("_doc", flags)!.GetValue(view)!;
            Assert.Null(slot.Other);   // no nvim until editing starts
            Avalonia.Controls.Button EditButton() => view.GetVisualDescendants().OfType<Avalonia.Controls.Button>().First(b => b.Content is "Edit Result" or "Done Editing");

            EditButton().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Pump(() => slot.Other is AvimEditor { IsOpen: true }, what: "avim never opened the result");
            var e = (AvimEditor)slot.Other!;
            Assert.Contains("<<<<<<<", Buffer(e));
            // :q! drops what was typed.
            e.Session.Input(":%d<CR>ithrown away<Esc>:q!<CR>");
            Pump(() => slot.Other is null, what: "the edit never ended");
            Assert.False(doc.Done);
            Assert.Contains("<<<<<<<", doc.EditableText("ours", "theirs"));

            // :wq keeps it: the conflict is settled.
            EditButton().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Pump(() => slot.Other is AvimEditor { IsOpen: true }, what: "avim never opened the result again");
            e = (AvimEditor)slot.Other!;
            e.Session.Input(":%d<CR>ione<CR>two, both<CR>three<Esc>:wq<CR>");
            Pump(() => slot.Other is null, what: "the edit never ended after :wq");
            Assert.True(doc.Done);
            Assert.Equal("one\ntwo, both\nthree\n", doc.ResultText());
        }
        finally
        {
            window.Close();
            try { await services.DisposeAsync(); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [AvaloniaFact]
    public async Task Any_multi_line_box_opens_in_avim_with_ctrl_e_and_takes_the_text_back()
    {
        if (Nvim is null) return;
        var root = Path.Combine(Path.GetTempPath(), "avamux-avim-box-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, "home"));
        var services = new Avamux.Core.AppServices(new Avamux.Core.AppPaths(Path.Combine(root, "data"), Path.Combine(root, "home"), root));
        typeof(App).GetProperty(nameof(App.Services))!.SetValue(null, services);
        TextBoxEditing.Install();
        var box = new Avalonia.Controls.TextBox { AcceptsReturn = true, Text = "echo one", Height = 80, Classes = { "mono", "ft-sh" } };
        var plain = new Avalonia.Controls.TextBox { AcceptsReturn = true, Text = "left alone", Classes = { "noavim" } };
        var window = new Avalonia.Controls.Window { Width = 600, Height = 400, Content = new Avalonia.Controls.StackPanel { Children = { Ui.Field("Run when it ends", box), plain } } };
        window.Show();
        Avalonia.Controls.Window? popup = null;
        EditorSurface SurfaceOf(Avalonia.Controls.Window w) => (EditorSurface)w.GetType().GetProperty("Surface")!.GetValue(w)!;
        AvimEditor OpenIt()
        {
            Pump(() => true);
            popup = null;
            box.Focus();
            popup = TextBoxEditing.Open(box)!;
            Assert.Equal("Run when it ends", TextBoxEditing.LabelOf(box));
            var surface = SurfaceOf(popup);
            Pump(() => surface.Editor is AvimEditor { IsOpen: true }, what: "avim never opened the box");
            return (AvimEditor)surface.Editor;
        }
        try
        {
            // Built-in for other boxes: nothing offered, and Ctrl+E is left to the box.
            Assert.False(TextBoxEditing.Offered());
            UseAvim(services, EditorPlaces.Fields);
            Assert.True(TextBoxEditing.Offered());
            Pump(() => true);

            // Ctrl+E opens it; the file type comes from the box's ft- class; :w puts the text in and carries on.
            box.Focus();
            box.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.E, KeyModifiers = Avalonia.Input.KeyModifiers.Control });
            var e = OpenIt();
            Assert.Equal("sh", e.Session.Api!.ExecLuaAsync("return vim.bo.filetype").Result);
            e.Session.Input("A; echo two<Esc>:w<CR>");
            Pump(() => box.Text == "echo one; echo two", what: ":w never reached the box: " + box.Text);
            // :cq leaves the box as it was before the window opened.
            e.Session.Input("otypo<Esc>:cq<CR>");
            Pump(() => popup is { IsVisible: false }, what: "the window stayed after :cq");
            Assert.Equal("echo one", box.Text);

            // :wq puts it in and closes.
            e = OpenIt();
            e.Session.Input("oecho three<Esc>:wq<CR>");
            Pump(() => popup is { IsVisible: false }, what: "the window stayed after :wq");
            Assert.Equal("echo one\necho three", box.Text);

            // :q! after a :w keeps what :w put in.
            e = OpenIt();
            e.Session.Input(":%d<CR>iecho one<CR>echo four<Esc>:w<CR>oecho five<Esc>:q!<CR>");
            Pump(() => popup is { IsVisible: false }, what: "the window stayed after :q!");
            Assert.Equal("echo one\necho four", box.Text);
            Assert.Contains("noavim", plain.Classes);
        }
        finally
        {
            popup?.Close();
            window.Close();
            try { await services.DisposeAsync(); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [AvaloniaFact]
    public async Task A_query_is_written_in_avim_run_from_it_and_completes_the_schema_names()
    {
        if (Nvim is null) return;
        var root = Path.Combine(Path.GetTempPath(), "avamux-avim-data-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, "home"));
        var services = new Avamux.Core.AppServices(new Avamux.Core.AppPaths(Path.Combine(root, "data"), Path.Combine(root, "home"), root));
        typeof(App).GetProperty(nameof(App.Services))!.SetValue(null, services);
        var db = Path.Combine(root, "fruit.db");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + db))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "create table fruits (name text, colour text); insert into fruits values ('apple', 'red'), ('banana', 'yellow');";
            cmd.ExecuteNonQuery();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        services.Plugins.AddBuiltIn(() => new data::Avamux.Plugins.Data.DataPlugin());
        UseAvim(services, EditorPlaces.Data);
        var entry = services.Plugins.Get("data");
        var context = entry.GetType().GetProperty("Context", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)!.GetValue(entry)!;
        var page = (Avalonia.Controls.Control)((List<PluginPage>)context.GetType().GetProperty("Pages")!.GetValue(context)!).Single().CreateView!();
        var plugin = (data::Avamux.Plugins.Data.DataPlugin)page.GetType().GetField("_plugin", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(page)!;
        plugin.Store.Put(new data::Avamux.Plugins.Data.DataConnection { Name = "Fruit", Kind = "sqlite", ConnectionString = "Data Source=" + db });
        var window = new Avalonia.Controls.Window { Width = 1200, Height = 800, Content = page };
        window.Show();
        try
        {
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var type = page.GetType();
            AvimEditor? Other() => type.GetField("_other", flags)!.GetValue(page) as AvimEditor;
            var editor = (AvaloniaEdit.TextEditor)type.GetField("_editor", flags)!.GetValue(page)!;
            Pump(() => Other() is { IsOpen: true }, what: "avim never opened the query");
            var e = Other()!;
            Assert.Equal("sql", e.Session.Api!.ExecLuaAsync("return vim.bo.filetype").Result);

            // The schema's names complete (omni completion).
            Pump(() => (e.Session.Api!.ExecLuaAsync("return #(vim.b.avamux_words or {})").Result is { } n) && Avamux.Neovim.Rpc.MsgPack.ToLong(n) >= 3, what: "the schema's names never reached nvim");
            var found = (object?[])e.Session.Api!.ExecLuaAsync("return vim.tbl_map(function(w) return w.word end, require('avamux').complete(0, 'fr'))").Result!;
            Assert.Equal(["fruits"], found.Select(x => (string)x!));
            found = (object?[])e.Session.Api!.ExecLuaAsync("return vim.tbl_map(function(w) return w.word end, require('avamux').complete(0, 'COL'))").Result!;
            Assert.Equal(["colour"], found.Select(x => (string)x!));

            // Two statements; Ctrl+Enter on the second runs only that one.
            e.Session.Input(":%d<CR>iselect name from fruits where colour = 'red';<CR>select count(*) as n from fruits;<Esc>");
            Pump(() => editor.Text.Contains("count(*)"), what: "the page's editor never got the text: " + editor.Text);
            e.Session.Input("<C-CR>");
            var results = (Avalonia.Controls.TabControl)type.GetField("_results", flags)!.GetValue(page)!;
            Pump(() => results.Items.OfType<Avalonia.Controls.TabItem>().Any(t => t.Header as string == "Result"), what: "nothing ran");
            var grid = results.Items.OfType<Avalonia.Controls.TabItem>().First(t => t.Header as string == "Result").Content!;
            var table = ((data::Avamux.Plugins.Data.ResultGrid)grid).Table;
            Assert.Equal("n", table.Columns[0].ColumnName);
            Assert.Equal(2L, Convert.ToInt64(table.Rows[0][0]));

            // :q (no :w needed: the draft is kept as it changes) puts the page's own editor back, with the text, and says so.
            Pump(() => !(bool)e.Session.Api!.ExecLuaAsync("return vim.bo.modified").Result!, what: "the draft was never kept");
            e.Session.Input(":q<CR>");
            Pump(() => Other() is null, what: "the page kept avim after :q");
            Assert.Contains("count(*)", editor.Text);
            Assert.True(((Avalonia.Controls.Border)type.GetField("_strip", flags)!.GetValue(page)!).IsVisible);
        }
        finally
        {
            window.Close();
            (page as IDisposable)?.Dispose();
            try { await services.DisposeAsync(); } catch { }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [AvaloniaFact]
    public void A_chat_message_is_written_in_avim_and_ctrl_enter_sends_it()
    {
        if (Nvim is null) return;
        using var h = new ChatHarness(x => UseAvim(x.Services, EditorPlaces.Chat));
        h.Page.OnShown();
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        EditorSurface? Surface() => typeof(ChatPage).GetField("_inputEditor", flags)!.GetValue(h.Page) as EditorSurface;
        Pump(() => Surface()?.Editor is AvimEditor { IsOpen: true }, what: "avim never opened the message box");
        var e = (AvimEditor)Surface()!.Editor;
        Assert.False(h.Input.IsVisible);
        Assert.Equal("markdown", e.Session.Api!.ExecLuaAsync("return vim.bo.filetype").Result);
        // It starts in insert mode: type, and Enter is a new line.
        Pump(() => e.Session.Api!.ExecLuaAsync("return vim.fn.mode()").Result as string == "i", what: "not in insert mode");
        e.Session.Input("hello<CR>avim");
        Pump(() => h.Input.Text == "hello\navim", what: "the box never got the text: " + h.Input.Text);
        e.Session.Input("<C-CR>");
        var chats = h.Services.Ai.Chats;
        h.WaitFor(() => chats.List().Count == 1 && !chats.IsBusy(chats.List()[0].Id) && h.Texts().Any(t => t.Contains("Echo: hello")));
        // Sending empties it, in nvim too, which is still the message box.
        Pump(() => Buffer(e) == "", what: "nvim kept the message: " + Buffer(e));
        Assert.Same(e, Surface()!.Editor);

        // :q (no :w needed) gives the text box back, with what was written.
        e.Session.Input("not sent<Esc>");
        Pump(() => h.Input.Text == "not sent");
        Pump(() => !(bool)e.Session.Api!.ExecLuaAsync("return vim.bo.modified").Result!, what: "the draft was never marked kept");
        e.Session.Input(":q<CR>");
        Pump(() => Surface() is null && h.Input.IsVisible, what: "the box never came back");
        Assert.Equal("not sent", h.Input.Text);
    }

    [AvaloniaFact]
    public async Task Nvim_takes_the_themes_colours_and_follows_the_theme_as_it_changes()
    {
        if (Nvim is null) return;
        var root = Path.Combine(Path.GetTempPath(), "avamux-avim-colours-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, "home"));
        var services = new Avamux.Core.AppServices(new Avamux.Core.AppPaths(Path.Combine(root, "data"), Path.Combine(root, "home"), root));
        typeof(App).GetProperty(nameof(App.Services))!.SetValue(null, services);
        Ui.ApplyTheme(Avamux.Core.Theming.Themes.Simple);
        UseAvim(services, EditorPlaces.Files, extra: ", \"colors\": \"clean\"");
        var surface = new EditorSurface(new EditorRequest { Place = EditorPlaces.Files, Text = "# Heading\n", FileType = "markdown", Title = "t.md" });
        var window = new Avalonia.Controls.Window { Width = 800, Height = 500, Content = surface };
        window.Show();
        try
        {
            Pump(() => surface.Editor is AvimEditor { IsOpen: true }, what: "avim never opened");
            var e = (AvimEditor)surface.Editor;
            long Bg(string group) => Avamux.Neovim.Rpc.MsgPack.ToLong(e.Session.Api!.ExecLuaAsync($"return vim.api.nvim_get_hl(0, {{ name = '{group}', link = false }}).bg or -1").Result);
            string Background() => (string)e.Session.Api!.ExecLuaAsync("return vim.o.background").Result!;
            long Hex(string token) => Convert.ToInt64(Ui.Theme[token].TrimStart('#')[^6..], 16);
            // A --clean nvim with "clean": avamux's colours once it has started.
            Pump(() => Bg("Normal") == Hex("bgEditor"), what: "nvim never took the theme's colours");
            Assert.Equal("dark", Background());
            Assert.Equal(Hex("addBg"), Bg("DiffAdd"));

            // The theme changes: nvim follows, light now.
            Ui.ApplyTheme(Avamux.Core.Theming.Themes.Classic90s);
            Pump(() => Bg("Normal") == Hex("bgEditor"), what: "nvim never followed the theme");
            Assert.Equal("light", Background());
        }
        finally
        {
            Ui.ApplyTheme(Avamux.Core.Theming.Themes.Simple);
            window.Close();
            surface.Dispose();
            try { await services.DisposeAsync(); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }
}

