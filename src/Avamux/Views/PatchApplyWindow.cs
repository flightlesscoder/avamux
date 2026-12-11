using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avamux.Core.Repos;

namespace Avamux.Views;

/// <summary>
/// Applying a .patch or .diff file to one of the repositories avamux knows: which files it changes, the repository
/// (the one the file is in, if any), and how: as commits (git am, for a series of mailed commits such as GitHub's
/// .patch of a pull request) or as changes to commit later (git apply). Check tries it without changing anything.
/// </summary>
public sealed class PatchApplyWindow : AppWindow
{
    private readonly string _file;
    private readonly ComboBox _repo = new() { MinWidth = 320 };
    private readonly RadioButton _commits = new() { GroupName = "patch-how", Content = "As commits, with their authors and messages (git am)" };
    private readonly RadioButton _changes = new() { GroupName = "patch-how", Content = "As changes to commit yourself (git apply)" };
    private readonly TextBlock _result = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, IsVisible = false };
    private readonly Button _check = new() { Content = "Check", MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly Button _apply = new() { Content = "Apply", MinWidth = 100, HorizontalContentAlignment = HorizontalAlignment.Center, Classes = { "accent" }, IsDefault = true };
    private bool _busy;

    public static async Task ShowAsync(string file)
    {
        var text = await File.ReadAllTextAsync(file);
        var repos = App.Services.Repos.Items;
        if (repos.Count == 0)
        {
            Ui.Toast(null, "No repositories", "Add one on the Repositories page first; then open the patch again.", "Repositories", () => App.Services.Host.Navigate("repositories"));
            MarkdownFiles.OpenInAvamux(file);
            return;
        }
        var window = new PatchApplyWindow(file, text, repos);
        if (Ui.Main is { } main) { main.Activate(); window.Show(main); } else window.Show();
        window.Activate();
    }

    private PatchApplyWindow(string file, string text, IReadOnlyList<RepoEntry> repos)
    {
        _file = file;
        Icon = AppIcon.Window;
        Title = PageTitle.Compose(null, "Apply " + Path.GetFileName(file));
        Width = 620; SizeToContent = SizeToContent.Height; MinWidth = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CloseOnEscape = true;

        var mail = RepoService.IsMailPatch(text);
        var commits = mail ? System.Text.RegularExpressions.Regex.Matches(text, @"^From [0-9a-f]{40} ", System.Text.RegularExpressions.RegexOptions.Multiline).Count : 0;
        var files = RepoService.PatchFiles(text);
        _commits.IsEnabled = mail;
        _commits.IsChecked = mail;
        _changes.IsChecked = !mail;
        if (!mail) ToolTip.SetTip(_commits, "This patch is a plain diff, not mailed commits, so it can only be applied as changes");
        _commits.IsCheckedChanged += (_, _) => { _check.IsEnabled = _changes.IsChecked == true; _result.IsVisible = false; };
        _check.IsEnabled = !mail;
        ToolTip.SetTip(_check, "Try it without changing anything (git apply --check)");

        // The repository the file is in comes first; then the rest, by name.
        var full = Path.GetFullPath(file);
        var ordered = repos.OrderByDescending(r => full.StartsWith(Path.GetFullPath(r.Path).TrimEnd('/') + "/", StringComparison.Ordinal)).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var r in ordered) _repo.Items.Add(new ComboBoxItem { Content = $"{r.Name}  ({r.Path})", Tag = r });
        _repo.SelectedIndex = 0;
        _repo.SelectionChanged += (_, _) => _result.IsVisible = false;

        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancel.Click += (_, _) => Close();
        var view = new Button { Content = "View" };
        ToolTip.SetTip(view, "Show the patch in avamux's editor");
        view.Click += (_, _) => MarkdownFiles.OpenInAvamux(_file, this);
        _check.Click += (_, _) => _ = RunAsync(checkOnly: true);
        _apply.Click += (_, _) => _ = RunAsync(checkOnly: false);

        var summary = (mail ? $"{commits} commit{(commits == 1 ? "" : "s")}, " : "A diff, ") + $"changing {files.Count} file{(files.Count == 1 ? "" : "s")}";
        var fileList = string.Join("\n", files.Take(12)) + (files.Count > 12 ? $"\n… and {files.Count - 12} more" : "");
        Body = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 12,
            Children =
            {
                Ui.Text(summary + ":", null, 13),
                new TextBlock { Text = fileList, FontFamily = Ui.Mono, FontSize = 12, Foreground = Ui.Dim, TextWrapping = TextWrapping.Wrap },
                Ui.Field("Repository", _repo),
                Ui.Column(4, _commits, _changes),
                _result,
                new DockPanel
                {
                    Children = { view.Dock(Dock.Left), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, _check, _apply } } },
                },
            },
        };
    }

    private async Task RunAsync(bool checkOnly)
    {
        if (_busy || _repo.SelectedItem is not ComboBoxItem { Tag: RepoEntry repo }) return;
        _busy = true;
        _check.IsEnabled = _apply.IsEnabled = false;
        try
        {
            var said = await App.Services.Repos.ApplyFileAsync(repo, _file, asCommits: _commits.IsChecked == true, checkOnly);
            Show(said, ok: true);
            if (checkOnly) return;
            App.Services.Host.Navigate("repositories");
            App.Services.Host.SelectRepository(repo.Id);
            App.Services.Host.Activate();
            Ui.Toast(null, $"Applied {Path.GetFileName(_file)} to {repo.Name}", _commits.IsChecked == true ? "The commits are in its history." : "The changes are in its working tree, ready to look over and commit.");
            Close();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            Show((checkOnly ? "It does not apply: " : "Nothing was changed: ") + ex.Message, ok: false);
        }
        finally
        {
            _busy = false;
            _apply.IsEnabled = true;
            _check.IsEnabled = _changes.IsChecked == true;
        }
    }

    private void Show(string text, bool ok)
    {
        _result.Text = text;
        _result.Foreground = ok ? Ui.Tk("ok") : Ui.Tk("error");
        _result.IsVisible = true;
    }
}
