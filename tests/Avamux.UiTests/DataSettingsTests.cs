extern alias data;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avamux.Core.Plugins;
using Avamux.Plugins;
using data::Avamux.Plugins.Data;

namespace Avamux.UiTests;

/// <summary>The Data plugin's first-use question and its switch under Settings → Plugins → Data.</summary>
public class DataSettingsTests
{
    /// <summary>Says yes to every question, as a click on its action button does.</summary>
    private sealed class YesUi : IPluginUi
    {
        public int Asked;
        public string ThemeColor(string token) => "#888888";
        public event Action? ThemeChanged { add { } remove { } }
        public void Post(Action action) => Dispatcher.UIThread.Post(action);
        public void Toast(string title, string message) { }
        public Task<string?> PromptAsync(string title, string label, string initial) => Task.FromResult<string?>(null);
        public Task<bool> ConfirmAsync(string title, string message, string action) { Asked++; return Task.FromResult(true); }
        public IPluginWindow ShowWindow(string title, object content, double width, double height) => throw new NotSupportedException();
        public IPluginWindow ShowWindow(string title, object content, PluginWindowOptions options) => throw new NotSupportedException();
        public Task SpeakAsync(string text) => Task.CompletedTask;
        public object CreateWebView(string url, string? title) => throw new NotSupportedException();
    }

    [AvaloniaFact]
    public void Allowing_commands_when_asked_switches_on_the_settings_toggle_while_it_is_shown()
    {
        var ui = new YesUi();
        DataPlugin? plugin = null;
        using var h = new WikiHarness(x =>
        {
            x.Services.Plugins.Ui = ui;
            x.Services.Plugins.AddBuiltIn(() => plugin = new DataPlugin());
            x.Services.Plugins.Start();
        });
        var settings = (Control)Assert.Single(h.Services.Plugins.Get("data").SettingsViews)();
        var window = new Window { Width = 700, Height = 200, Content = settings };
        window.Show();
        h.Settle();
        var toggle = settings.GetVisualDescendants().OfType<ToggleSwitch>().Single();
        Assert.False(toggle.IsChecked);
        Assert.Equal(0, ui.Asked);

        // Settings is open when the first-use question is answered with Allow Commands.
        var asking = plugin!.AskAboutCommandsAsync();
        h.Settle();
        Assert.True(asking.IsCompletedSuccessfully);
        Assert.Equal(1, ui.Asked);
        Assert.True(plugin.State.CommandsAllowed);
        Assert.True(toggle.IsChecked);

        // And the toggle still switches it off.
        toggle.IsChecked = false;
        Assert.False(plugin.State.CommandsAllowed);
        window.Close();
    }
}
