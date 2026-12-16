using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avamux.Core;
using Avamux.Plugins;
using Avamux.Views;

namespace Avamux.UiTests;

/// <summary>Settings → Plugins.</summary>
public sealed class PluginsCardTests
{
    private sealed class Wordy : IAvamuxPlugin
    {
        public string Id => "wordy";
        public string Name => "Wordy";
        public string Description => string.Join(" ", Enumerable.Repeat("A plugin that says a great deal about itself.", 8));
        public void Activate(IPluginContext context) { }
        public void Deactivate() { }
    }

    private sealed class Terse : IAvamuxPlugin
    {
        public string Id => "terse";
        public string Name => "Terse";
        public string Description => "Short.";
        public void Activate(IPluginContext context) { }
        public void Deactivate() { }
    }

    private static TextBlock DescriptionOf(Control card, string start) =>
        card.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text?.StartsWith(start, StringComparison.Ordinal) == true);

    [AvaloniaFact]
    public void A_long_description_shows_two_lines_and_More_opens_it_until_Less()
    {
        var root = Path.Combine(Path.GetTempPath(), "avamux-plugins-card-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, "home"));
        var services = new AppServices(new AppPaths(Path.Combine(root, "data"), Path.Combine(root, "home"), root));
        typeof(App).GetProperty(nameof(App.Services))!.SetValue(null, services);
        services.Plugins.AddBuiltIn(() => new Wordy());
        services.Plugins.AddBuiltIn(() => new Terse());
        services.Plugins.Start();
        var card = new PluginsCard();
        var window = new Window { Width = 900, Height = 800, Content = new ScrollViewer { Content = card } };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.True(new Wordy().Description.Length > PluginsCard.LongDescription);
            var text = DescriptionOf(card, "A plugin that says");
            Assert.Equal(2, text.MaxLines);
            Assert.Equal(TextTrimming.CharacterEllipsis, text.TextTrimming);
            var more = card.GetVisualDescendants().OfType<Button>().Single(b => (b.Content as TextBlock)?.Text == "More");
            more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(0, text.MaxLines);
            Assert.Equal("Less", ((TextBlock)more.Content!).Text);

            // Stays open when the list is built again (a plugin switched off, say).
            services.Plugins.SetEnabled("terse", false);
            for (var i = 0; i < 50 && DescriptionOf(card, "A plugin that says") == text; i++) { Thread.Sleep(20); Dispatcher.UIThread.RunJobs(); }
            Assert.NotSame(text, DescriptionOf(card, "A plugin that says"));
            Assert.Equal(0, DescriptionOf(card, "A plugin that says").MaxLines);

            // A short one has no link.
            Assert.Equal(0, DescriptionOf(card, "Short.").MaxLines);
            Assert.Single(card.GetVisualDescendants().OfType<Button>(), b => (b.Content as TextBlock)?.Text is "More" or "Less");
        }
        finally
        {
            window.Close();
            services.DisposeAsync().AsTask().Wait(3000);
        }
    }
}
