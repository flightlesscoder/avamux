using Avalonia;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;

[assembly: AvaloniaTestApplication(typeof(Avamux.UiTests.TestApp))]
// One application for the whole run. Per test, Avalonia drops its UI dispatcher between tests, and a timer or task
// left over from the test before that touches Dispatcher.UIThread in that gap makes its own thread the new UI thread:
// the next test then fails to start ("The calling thread cannot access this object").
[assembly: AvaloniaTestIsolation(AvaloniaTestIsolationLevel.PerAssembly)]

namespace Avamux.UiTests;

/// <summary>A bare application with the styles the editor needs, drawn by Skia so text is shaped and wrapped for real.</summary>
public sealed class TestApp : Application
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<TestApp>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    public override void Initialize()
    {
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
        Styles.Add(new StyleInclude(new Uri("avares://Avamux.UiTests/")) { Source = new Uri("avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml") });
    }
}
