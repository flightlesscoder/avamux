using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avamux.Core.Config;
using Avamux.Core.Terminal;
using Avamux.Views;

namespace Avamux.UiTests;

/// <summary>Settings → Terminal → Profiles: the list of profiles, kept in terminal.profiles.</summary>
public sealed class TerminalProfilesCardTests
{
    private static List<string> Names(Control card) =>
        card.GetVisualDescendants().OfType<TextBlock>().Where(t => t.FontWeight == Avalonia.Media.FontWeight.SemiBold).Select(t => t.Text ?? "").ToList();

    private static Button Button(Control card, int row, string tip) =>
        card.GetVisualDescendants().OfType<Grid>().Where(g => g.ColumnDefinitions.Count == 3 && g.Children.Count == 3).ElementAt(row)
            .GetVisualDescendants().OfType<Button>().First(b => ToolTip.GetTip(b) as string == tip);

    [AvaloniaFact]
    public void Profiles_are_listed_reordered_made_default_and_saved_to_the_settings()
    {
        using var h = new ChatHarness();
        var config = h.Services.Config;
        config.Set("terminal.profiles", Avamux.Core.JsonUtil.ToNode(new List<TerminalProfile>
        {
            new() { Name = "Work", Command = "ssh me@example.com", Color = "#3fb950" },
            new() { Name = "Fish", Shell = "/usr/bin/fish" },
        }), ConfigScope.Home);
        var card = new TerminalProfilesCard();
        h.Window.Content = card;
        h.Settle(minMs: 200);
        Assert.Contains("Work", Names(card));
        Assert.Contains("default", card.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));

        Button(card, 1, "Move up").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        h.WaitFor(() => config.Settings.Terminal.Profiles.FirstOrDefault()?.Name == "Fish");
        Assert.Equal(["Fish", "Work"], config.Settings.Terminal.Profiles.Select(p => p.Name));
        Assert.Equal("#3fb950", config.Settings.Terminal.Profiles[1].Color); // everything else kept

        h.Settle(minMs: 100);
        Button(card, 1, "Make it the default (Ctrl+Shift+T and +)").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        h.WaitFor(() => config.Settings.Terminal.DefaultProfile == "Work");
        Assert.Equal("Work", TerminalProfiles.Default(config.Settings.Terminal).Name);
        Assert.True(card.Matches("ssh"));
        Assert.False(card.Matches("zzz-nothing"));
    }
}
