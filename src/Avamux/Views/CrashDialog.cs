using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avamux.Core;
using Avamux.Core.Logging;

namespace Avamux.Views;

/// <summary>
/// Shows a crash report: what happened, the report itself, and ways to pass it on (a GitHub issue filled in from it,
/// a file, the clipboard). At startup it comes up before anything else starts, and can start avamux without its
/// plugins; for an error avamux carried on after, it comes up over the main window.
/// </summary>
public static class CrashDialog
{
    public enum Outcome { Continue, WithoutPlugins, Quit }

    private static bool _open;
    private static readonly HashSet<string> ShownThisRun = [];

    /// <summary>
    /// At startup, before the main window: shows the report and waits for it to be closed (a dispatcher loop of its
    /// own, since nothing else runs yet).
    /// </summary>
    public static Outcome ShowAtStartup(CrashReport report)
    {
        var result = Outcome.Continue;
        var dlg = Build(report, startup: true, o => result = o);
        dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        using var done = new CancellationTokenSource();
        dlg.Closed += (_, _) => done.Cancel();
        App.Services.Crashes.MarkSeen(report.Name);
        _open = true;
        // The socket is already up: `avamux app quit` closes the dialog and ends this run, and starting avamux again
        // (`app activate`) brings the dialog forward. There is no main window to do either yet.
        var host = App.Services.Host;
        App.Services.Host = new StartupHost(dlg, () => result = Outcome.Quit);
        try
        {
            dlg.Show();
            dlg.Activate();
            Dispatcher.UIThread.MainLoop(done.Token);
        }
        finally { _open = false; App.Services.Host = host; }
        return result;
    }

    private sealed class StartupHost(Window dialog, Action quitting) : NullAppHost
    {
        public override void Activate() => Dispatcher.UIThread.Post(dialog.Activate);
        public override void Quit() => Dispatcher.UIThread.Post(() => { quitting(); dialog.Close(); });
    }

    /// <summary>An error on the UI thread that avamux carried on after: shown once per kind of error per run, one at a time.</summary>
    public static void ShowLive(string reportPath, Exception ex)
    {
        if (!App.Services.Config.Settings.Logs.ShowCrashReports || _open) return;
        // The same error again (a handler failing on every frame) is not shown again; its reports stay in Logs.
        var signature = ex.GetType().FullName + "|" + ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim();
        // Nor brought up at the next start: that kind was shown already.
        if (!ShownThisRun.Add(signature)) { App.Services.Crashes.MarkSeen(System.IO.Path.GetFileName(reportPath)); return; }
        Dispatcher.UIThread.Post(async () =>
        {
            if (_open || Ui.Main is not { } owner || App.Services.Crashes.Read(reportPath) is not { } report) return;
            App.Services.Crashes.MarkSeen(report.Name);
            _open = true;
            try
            {
                var dlg = Build(report, startup: false, _ => { });
                dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                await dlg.ShowDialog(owner);
            }
            catch (Exception failed) { Log.Error("app", "Could not show the crash dialog", failed); }
            finally { _open = false; }
        }, DispatcherPriority.Background);
    }

    /// <summary>Opens a report from Logs → Crashes in the dialog.</summary>
    public static async Task ShowAsync(Window owner, string reportPath)
    {
        if (App.Services.Crashes.Read(reportPath) is not { } report) return;
        App.Services.Crashes.MarkSeen(report.Name);
        var dlg = Build(report with { MoreUnseen = 0 }, startup: false, _ => { }, fromLogs: true);
        dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        await dlg.ShowDialog(owner);
    }

    internal static AppWindow Build(CrashReport report, bool startup, Action<Outcome> chosen, bool fromLogs = false)
    {
        var dlg = new AppWindow { Title = "avamux: crash report", Width = 760, Height = 600, MinWidth = 520, MinHeight = 380, CanResize = true, Background = Ui.Tk("panel") };

        var (heading, intro) = Describe(report, startup, fromLogs);
        var status = new TextBlock { Foreground = Ui.Dim, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        void Say(string text) { status.Text = text; status.IsVisible = true; }

        var header = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = heading, FontSize = 17, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = intro, TextWrapping = TextWrapping.Wrap },
                new SelectableTextBlock
                {
                    Text = $"{(report.UncleanExit ? "" : report.Summary + "\n")}{report.Time:yyyy-MM-dd HH:mm:ss} · {report.Source}{(report.RanFor is { } r ? " · after " + Duration(r) : "")} · {report.Name}",
                    Foreground = Ui.Dim, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                },
            },
        };
        if (report.MoreUnseen > 0)
            header.Children.Add(new TextBlock
            {
                Text = $"{report.MoreUnseen} more report{(report.MoreUnseen == 1 ? "" : "s")} since the last one you saw: Logs → Crashes.",
                Foreground = Ui.Dim, FontSize = 12, TextWrapping = TextWrapping.Wrap,
            });

        var text = new TextBox
        {
            Text = report.Text, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, Classes = { "mono" }, FontSize = 11.5,
            FontFamily = Ui.Mono, Background = Ui.Tk("bg"),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(text, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);

        var privacy = new TextBlock
        {
            Text = "The report holds file paths and names from this computer and the last lines of the app log. Nothing is sent anywhere by itself: " +
                   "\"Report on GitHub\" opens a new issue in your browser, filled in with the error, for you to read and submit.",
            Foreground = Ui.Dim, FontSize = 11.5, TextWrapping = TextWrapping.Wrap,
        };

        var showAgain = new CheckBox { Content = "Show crash reports like this", IsChecked = App.Services.Config.Settings.Logs.ShowCrashReports, FontSize = 12 };
        ToolTip.SetTip(showAgain, "Settings → Logs → Show crash reports. The reports are kept in Logs → Crashes either way.");
        showAgain.IsCheckedChanged += (_, _) => Ui.Try(dlg, () => App.Services.Config.Set("logs.showCrashReports", JsonValue.Create(showAgain.IsChecked == true)), "Could not save the setting");

        var issue = Ui.TextButton("Report on GitHub", () =>
        {
            Shell.Open(CrashReports.IssueUrl(report, App.Services.Paths.HomeDir));
            Say("A new issue is open in your browser, filled in from the report (with your home folder written as ~). Nothing is posted until you submit it. To attach the whole report, save it and drag the file into the issue.");
        }, "Opens a new issue on " + CrashReports.Repository + " with a template filled in from this report.");
        issue.Classes.Add("accent");
        var save = Ui.TextButton("Save as…", () => _ = SaveAsync(dlg, report, Say), "Save the whole report as a text file.");
        var copy = Ui.TextButton("Copy", async () =>
        {
            if (dlg.Clipboard is { } c) { await c.SetTextAsync(report.Text); Say("The whole report is on the clipboard."); }
        }, "Copy the whole report.");

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        if (startup && report.EarlyInRun)
        {
            var safe = Ui.TextButton("Start without plugins", () => { chosen(Outcome.WithoutPlugins); dlg.Close(); },
                "It ended soon after it started. Start this once without switching any plugin on, in case one of them did it. They stay as they are for next time.");
            right.Children.Add(safe);
        }
        var close = new Button { Content = startup ? "Continue" : "Close", IsCancel = true, IsDefault = true, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        close.Click += (_, _) => { chosen(Outcome.Continue); dlg.Close(); };
        right.Children.Add(close);

        var buttons = new DockPanel
        {
            LastChildFill = false,
            Children = { right.Dock(Dock.Right), Ui.Row(8, issue, save, copy).Dock(Dock.Left) },
        };

        dlg.Body = new DockPanel
        {
            Margin = new Thickness(18, 16, 18, 16),
            Children =
            {
                header.Dock(Dock.Top),
                new StackPanel { Spacing = 10, Margin = new Thickness(0, 12, 0, 0), Children = { privacy, status, showAgain, buttons } }.Dock(Dock.Bottom),
                new Border { Margin = new Thickness(0, 12, 0, 0), CornerRadius = new CornerRadius(6), ClipToBounds = true, Child = text },
            },
        };
        dlg.Opened += (_, _) => close.Focus();
        return dlg;
    }

    private static (string Heading, string Intro) Describe(CrashReport report, bool startup, bool fromLogs)
    {
        if (!report.Fatal)
            return ("avamux ran into an error", "Something went wrong on the UI thread. avamux carried on, but what you were doing may not have finished. " +
                                                "This is the report it wrote; if it keeps happening, please report it.");
        var when = startup ? "last time" : "";
        if (report.UncleanExit)
            return ($"avamux did not close normally {when}".TrimEnd(),
                "It ended without writing a report of its own, so something outside its code stopped it: a crash in native code (web views, the graphics driver), " +
                "the system running out of memory, or being killed. This report is pieced together from what it logged and what the system kept." +
                (startup && report.EarlyInRun ? " It ended soon after it started; if it happens again, start once without plugins." : ""));
        return ($"avamux crashed {when}".TrimEnd(),
            (fromLogs ? "" : "It wrote this report before it closed. ") + "The error and where it happened are at the top; the app log from just before is at the end." +
            (startup && report.EarlyInRun ? " It ended soon after it started; if it happens again, start once without plugins." : ""));
    }

    private static string Duration(TimeSpan t) =>
        t.TotalSeconds < 90 ? $"{(int)t.TotalSeconds} s" : t.TotalMinutes < 90 ? $"{(int)t.TotalMinutes} min" : t.TotalHours < 48 ? $"{t.TotalHours:0.#} h" : $"{(int)t.TotalDays} days";

    private static async Task SaveAsync(Window dlg, CrashReport report, Action<string> say)
    {
        var file = await dlg.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save the crash report", SuggestedFileName = $"avamux-crash-{report.Time:yyyyMMdd-HHmmss}.txt", DefaultExtension = "txt",
            FileTypeChoices = [new FilePickerFileType("Text") { Patterns = ["*.txt", "*.log"] }, new FilePickerFileType("Markdown") { Patterns = ["*.md"] }],
        });
        if (file?.TryGetLocalPath() is not { } target) return;
        try
        {
            var content = Path.GetExtension(target).Equals(".md", StringComparison.OrdinalIgnoreCase)
                ? $"# avamux crash report\n\n{report.Summary}\n\n```text\n{report.Text.TrimEnd()}\n```\n"
                : report.Text;
            await File.WriteAllTextAsync(target, content);
            say("Saved: " + target);
        }
        catch (Exception ex) { say("Could not save it: " + ex.Message); }
    }
}
