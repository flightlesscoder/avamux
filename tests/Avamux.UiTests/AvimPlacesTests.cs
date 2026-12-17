extern alias avim;

using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avamux.Neovim.Rpc;
using Avamux.Plugins;
using Avamux.Views;
using AvimEditor = avim::Avamux.Plugins.Avim.AvimEditor;
using AvimPlugin = avim::Avamux.Plugins.Avim.AvimPlugin;

namespace Avamux.UiTests;

/// <summary>avim in avamux's places, with the real plugin and a real nvim (--clean), in a headless window.</summary>
public sealed class AvimPlacesTests
{
    private static readonly NvimInstall? Nvim = NvimLocator.Find(null).Found;

    /// <summary>The avim plugin on, with a clean nvim, and <paramref name="place"/> using it.</summary>
    internal static void UseAvim(Avamux.Core.AppServices services, string place)
    {
        var data = Path.Combine(services.Paths.DataDir, "plugin-data", "avim");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "settings.json"), """{ "clean": true, "args": ["-n", "-i", "NONE"], "noteRecent": false }""");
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
}
