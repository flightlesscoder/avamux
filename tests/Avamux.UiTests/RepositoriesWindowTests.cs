using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avamux.Core;
using Avamux.Views;

namespace Avamux.UiTests;

/// <summary>Repositories opens in a window of its own from the button at the top right of the page.</summary>
public sealed class RepositoriesWindowTests
{
    private static Button? WindowButton(Control page) =>
        page.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => ToolTip.GetTip(b) as string == "Open Repositories in a new window");

    [AvaloniaFact]
    public void The_window_button_opens_another_Repositories_window_which_has_none_of_its_own()
    {
        var root = Path.Combine(Path.GetTempPath(), "avamux-repos-window-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, "home"));
        var services = new AppServices(new AppPaths(Path.Combine(root, "data"), Path.Combine(root, "home"), root));
        typeof(App).GetProperty(nameof(App.Services))!.SetValue(null, services);
        var page = new RepositoriesPage();
        var main = new Window { Width = 1200, Height = 800, Content = page };
        main.Show();
        RepositoriesWindow? opened = null;
        try
        {
            Dispatcher.UIThread.RunJobs(); main.UpdateLayout();
            WindowButton(page)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            opened = Assert.Single(RepositoriesWindow.All);
            Assert.NotNull(opened);
            opened!.UpdateLayout();
            Assert.Null(WindowButton(opened.Page));
            Assert.Contains("Repositories", opened.Title);
        }
        finally
        {
            opened?.Close();
            main.Close();
            try { services.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3)); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
