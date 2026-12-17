using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avamux.Plugins;
using Avamux.Views;

namespace Avamux.UiTests;

/// <summary>The host every place puts its editor in: the chosen editor, and the built-in one when it stops.</summary>
public sealed class EditorSurfaceTests
{
    private sealed class FlakyEditor(EditorRequest r) : IEmbeddedEditor
    {
        public string ProviderId => "flaky";
        public object Control { get; } = new Avalonia.Controls.TextBlock { Text = "flaky" };
        private string _text = r.Text;
        public string Text { get => _text; set { _text = value; TextChanged?.Invoke(); } }
        public event Action? TextChanged;
        public string SelectedText => "";
        public void ReplaceSelection(string text) { }
        public bool IsReadOnly { get; set; } = r.ReadOnly;
        public bool IsModified => false;
        public void MarkSaved() { }
        public bool Focus() => false;
        public event Action<string>? SaveRequested;
        public event Action<EditorClose>? CloseRequested;
        public event Action<string>? Failed;
        public bool Disposed;
        public void Save() => SaveRequested?.Invoke(_text);
        public void Close(EditorClose how) => CloseRequested?.Invoke(how);
        public void Crash(string why) => Failed?.Invoke(why);
        public void Dispose() => Disposed = true;
    }

    private sealed class FlakyProvider : IEditorProvider
    {
        public readonly List<FlakyEditor> Made = [];
        public string Id => "flaky";
        public string Title => "Flaky";
        public IEmbeddedEditor Create(EditorRequest request)
        {
            var e = new FlakyEditor(request);
            Made.Add(e);
            return e;
        }
    }

    private sealed class FlakyPlugin(FlakyProvider provider) : IAvamuxPlugin
    {
        public string Id => "flaky";
        public string Name => "Flaky";
        public string Description => "";
        public void Activate(IPluginContext context) => context.AddEditorProvider(provider);
        public void Deactivate() { }
    }

    [AvaloniaFact]
    public void A_stopped_editor_gives_way_to_the_built_in_one_with_the_text_and_can_be_started_again()
    {
        using var h = new WikiHarness();
        var flaky = new FlakyProvider();
        h.Services.Editors.BuiltIn = new BuiltInEditorProvider();
        h.Services.Plugins.Ui = new AppPluginUi();
        h.Services.Plugins.AddBuiltIn(() => new FlakyPlugin(flaky));
        h.Services.Plugins.Start();
        h.Services.Config.Settings.Editor.Files = "flaky";
        Assert.Equal(["built-in", "flaky"], h.Services.Editors.Providers().Select(p => p.Id));

        using var surface = new EditorSurface(new EditorRequest { Place = EditorPlaces.Files, Text = "one\n", FileType = "md" });
        h.Window.Content = surface;
        h.Settle();
        Assert.Equal("flaky", surface.Editor.ProviderId);

        var saved = new List<string>();
        var closes = new List<EditorClose>();
        var changed = 0;
        surface.SaveRequested += saved.Add;
        surface.CloseRequested += closes.Add;
        surface.EditorChanged += () => changed++;

        flaky.Made[0].Text = "one\ntwo\n";
        Assert.True(surface.IsModified);
        flaky.Made[0].Save();
        Assert.Equal(["one\ntwo\n"], saved);
        Assert.False(surface.IsModified);
        flaky.Made[0].Close(EditorClose.Cancelled);
        Assert.Equal([EditorClose.Cancelled], closes);

        flaky.Made[0].Text = "one\ntwo\nthree\n";
        flaky.Made[0].Crash("Neovim exited (code 137).");
        h.Settle();
        Assert.True(flaky.Made[0].Disposed);
        Assert.IsType<BuiltInEditor>(surface.Editor);
        Assert.Equal("one\ntwo\nthree\n", surface.Text);
        Assert.True(surface.IsModified);   // still not saved, in the built-in editor too
        Assert.Equal(1, changed);
        var strip = h.Window.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Single(t => t.Text?.Contains("flaky stopped") == true);
        Assert.Contains("nothing you typed was lost", strip.Text);

        surface.Text = "edited here\n";
        surface.SwitchTo("flaky");        // Start It Again
        h.Settle();
        Assert.Equal(2, flaky.Made.Count);
        Assert.Equal("edited here\n", flaky.Made[1].Text);
        Assert.True(surface.IsModified);
        Assert.False(strip.IsEffectivelyVisible);

        flaky.Made[1].Save();
        surface.SwitchTo("built-in");
        Assert.False(surface.IsModified);
        Assert.Equal("edited here\n", surface.Text);
    }

    [AvaloniaFact]
    public void Settings_offers_the_editors_there_are_and_a_place_follows_the_default_until_it_chooses()
    {
        using var h = new WikiHarness();
        h.Services.Editors.BuiltIn = new BuiltInEditorProvider();
        h.Services.Plugins.Ui = new AppPluginUi();
        h.Services.Plugins.AddBuiltIn(() => new FlakyPlugin(new FlakyProvider()));
        h.Services.Plugins.Start();
        var page = new SettingsPage();
        h.Window.Content = page;
        page.ShowSection("editor");
        h.Settle(minMs: 200);

        Avalonia.Controls.ComboBox Row(string label) =>
            page.GetVisualDescendants().OfType<Avalonia.Controls.Grid>()
                .First(g => g.Children.OfType<Avalonia.Controls.StackPanel>().FirstOrDefault()?.Children.OfType<Avalonia.Controls.TextBlock>().FirstOrDefault()?.Text == label)
                .Children.OfType<Avalonia.Controls.ComboBox>().Single();

        var all = Row("Default editor");
        var files = Row("Files");
        Assert.Equal(["built-in", "flaky"], all.Items.Cast<string>());
        Assert.Equal(["default", "built-in", "flaky"], files.Items.Cast<string>());
        Assert.Equal("built-in", all.SelectedItem);
        Assert.Equal("default", files.SelectedItem);

        files.SelectedItem = "flaky";
        h.Settle();
        Assert.Equal("flaky", h.Services.Config.Settings.Editor.Files);
        Assert.Equal("flaky", h.Services.Editors.ChosenFor(EditorPlaces.Files));
        Assert.Equal("built-in", h.Services.Editors.ChosenFor(EditorPlaces.Wiki));
    }
}
