using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avamux.Core.Repos;
using Avamux.Core.Wiki;

namespace Avamux.Views;

/// <summary>
/// The commit window of the wiki and of the Repositories page: the Changes view of one repository (every changed
/// file, its diff or the whole file, staging and unstaging of files, hunks and lines, all the same code the
/// Repositories page runs), with the commit's message and options under the list of files. It commits everything
/// that changed (staged or not) or only what is staged, whichever is chosen.
/// </summary>
public sealed class CommitWindow : AppWindow
{
    private readonly RepoEntry _repo;
    private readonly RadioButton _all = new() { GroupName = "commit-what", FontSize = 12.5 }, _staged = new() { GroupName = "commit-what", FontSize = 12.5 };
    private readonly TextBlock _summary = new() { FontSize = 12.5, Foreground = Ui.Dim, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _message = new() { AcceptsReturn = true, MinHeight = 76, MaxHeight = 220, TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox _blank = new() { Content = "Leave the message blank", FontSize = 12.5 };
    private readonly ContentControl _warning = new();
    private readonly TextBlock _error = new() { Foreground = Ui.Tk("error"), TextWrapping = TextWrapping.Wrap, IsVisible = false, FontSize = 12.5 };
    private readonly Button _commit = new() { Content = "Commit", MinWidth = 100, HorizontalContentAlignment = HorizontalAlignment.Center, Classes = { "accent" } };
    private RepoStatus? _status;
    private string _heavySignature = "";
    private List<HeavyFile> _heavy = [];
    private CheckBox? _leaveOut;
    private bool _busy;
    /// <summary>The message in the editor Settings → Editors → Commit messages chooses (avim), when that is not the built-in one.</summary>
    private readonly EditorSurface? _editor;

    /// <summary>Whether a commit was made before it closed.</summary>
    public bool Committed { get; private set; }

    public RepositoriesPage Page { get; }

    private static RepoService Repos => App.Services.Repos;

    public CommitWindow(RepoEntry repo, bool everything)
    {
        _repo = repo;
        Icon = AppIcon.Window;
        Title = PageTitle.Compose(null, $"Commit to {repo.Name}");
        Width = 1180; Height = 760; MinWidth = 760; MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CloseOnEscape = true;
        Page = new RepositoriesPage(repo, windowed: true, compose: true);

        _all.IsChecked = everything;
        _staged.IsChecked = !everything;
        ToolTip.SetTip(_all, "Stages every change, new files included, and commits them");
        ToolTip.SetTip(_staged, "Commits only the files, hunks and lines that are staged; the rest stays as it is");
        _all.IsCheckedChanged += (_, _) => Update();
        // Or no message at all, when that is what is wanted (Settings → Repositories gives the box's starting state).
        _blank.IsChecked = App.Services.Config.Settings.Repositories.BlankCommitMessage;
        ToolTip.SetTip(_blank, "Commit with an empty message instead of one describing the files. Writing a message keeps it.");
        _blank.IsCheckedChanged += (_, _) => Update();
        _commit.Click += (_, _) => _ = CommitAsync();
        ToolTip.SetTip(_commit, "Commit (Ctrl+Enter)");
        var cancel = new Button { Content = "Cancel", MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancel.Click += (_, _) => Close();
        _message.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control)) { e.Handled = true; _ = CommitAsync(); }
        };
        Control message = _message;
        if (UsesOtherEditor())
        {
            // As git does it: the message, then '#' lines that say what goes in (left out of the commit).
            var editor = _editor = new EditorSurface(new Avamux.Plugins.EditorRequest
            {
                Place = Avamux.Plugins.EditorPlaces.Commit, Text = WithComments(""), FileType = "gitcommit", Title = "COMMIT_EDITMSG",
                StartInsert = true, Actions = [Avamux.Plugins.EditorActions.Run],
            });
            editor.ActionHandler = a =>
            {
                if (a.Name != Avamux.Plugins.EditorActions.Run) return false;
                Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = CommitAsync());
                return true;
            };
            // :wq commits; :q, :q! and :cq leave without committing, as with git.
            editor.CloseRequested += how => Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
            {
                if (how != Avamux.Plugins.EditorClose.Saved) { Close(); return; }
                await CommitAsync();
                // It did not go through: the message stays, in the built-in editor, to try again.
                if (!Committed) editor.SwitchTo(Core.Editing.EditorService.BuiltInId);
            });
            message = new Border { Height = 220, Child = editor, BorderBrush = Ui.Line, BorderThickness = new Thickness(1) };
            Closed += (_, _) => editor.Dispose();
        }

        var composer = new Border
        {
            BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 1, 0, 0), Background = Ui.Panel, Padding = new Thickness(12, 10, 12, 12),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    _summary,
                    Ui.Column(2, _all, _staged),
                    _warning,
                    Ui.Field("Message", message),
                    _blank,
                    _error,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, _commit } },
                },
            },
        };
        Page.AddComposer(composer);
        Page.StatusRead += st => { if (st.Id == _repo.Id) { _status = st; Update(); } };
        Body = Page;
        Opened += (_, _) => { if (_editor is not null) _editor.FocusEditor(); else _message.Focus(); };
        Update();
    }

    /// <summary>Opens the window over <paramref name="from"/>'s window and waits until it closes; true when a commit was made.</summary>
    public static async Task<bool> ShowAsync(Control from, RepoEntry repo, bool everything)
    {
        var status = await Repos.StatusAsync(repo);
        if (status.Changes.Count == 0)
        {
            Ui.Toast(from, "Nothing to commit", $"{repo.Name} has no changes since the last commit.");
            return false;
        }
        var window = new CommitWindow(repo, everything);
        var owner = Ui.Owner(from);
        window.Width = Math.Clamp(owner.Width * 0.85, 900, 1500);
        window.Height = Math.Clamp(owner.Height * 0.85, 560, 1000);
        await window.ShowDialog(owner);
        return window.Committed;
    }

    private bool Everything => _all.IsChecked == true;

    private static bool UsesOtherEditor() =>
        App.Services.Editors.For(Avamux.Plugins.EditorPlaces.Commit) is { } p && p.Id != Core.Editing.EditorService.BuiltInId;

    /// <summary>The message as it will be committed: without the '#' lines (git's "strip" clean-up).</summary>
    internal static string Message(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').Where(l => !l.StartsWith('#')).Select(l => l.TrimEnd());
        return string.Join("\n", lines).Trim('\n');
    }

    /// <summary>The message with the '#' lines after it saying what the commit takes, as git writes COMMIT_EDITMSG.</summary>
    private string WithComments(string text)
    {
        var message = string.Join("\n", text.Replace("\r\n", "\n").Split('\n').TakeWhile(l => !l.StartsWith('#'))).TrimEnd('\n');
        var lines = new List<string>
        {
            "# Write the message above. Lines starting with '#' are left out; an empty message is as the Commit button says.",
            "# :wq (or Ctrl+Enter) commits; :q!, :cq and :q close without committing.",
            "#",
            $"# On branch {_status?.Branch ?? "?"}",
        };
        var taken = Taken();
        if (taken.Count > 0)
        {
            lines.Add(Everything ? "# Everything that changed goes in:" : "# Only what is staged goes in:");
            foreach (var (kind, path) in taken)
                lines.Add($"#\t{(kind switch { 'A' => "new file", 'D' => "deleted", 'R' => "renamed", _ => "modified" }) + ":",-12}{path}");
        }
        else if (_status is not null) lines.Add("# Nothing to commit yet: stage something, or commit everything.");
        return message + "\n\n" + string.Join("\n", lines) + "\n";
    }

    /// <summary>The files the commit would take, with how each changed (for the message git gets when none is written).</summary>
    private List<(char Kind, string Path)> Taken() => _status is not { } st ? [] : st.Changes
        .Where(c => Everything || c.Staged)
        .Select(c => (c.Untracked ? 'A' : Everything && !c.Staged ? c.WorkTree : c.Index, c.Path)).DistinctBy(c => c.Path).ToList();

    private void Update()
    {
        if (_status is not { } st) { _summary.Text = "Reading the changes…"; _commit.IsEnabled = false; return; }
        var all = st.Changes.Select(c => c.Path).Distinct().Count();
        var staged = st.Changes.Where(c => c.Staged).Select(c => c.Path).Distinct().Count();
        var conflicts = st.Changes.Count(c => c.Description == "conflict");
        _all.Content = $"Everything that changed ({Files(all)})";
        _staged.Content = $"Only what is staged ({Files(staged)})";
        var taken = Taken();
        _summary.Text = all == 0 ? $"Nothing has changed on {st.Branch ?? "?"} since the last commit."
            : $"{Files(all)} changed on {st.Branch ?? "?"}, {staged} staged." + (conflicts > 0 ? $" {conflicts} still {(conflicts == 1 ? "has" : "have")} conflicts." : "");
        var fallback = taken.Count == 0 ? "" : RepoService.DefaultCommitMessage(taken);
        _message.PlaceholderText = _blank.IsChecked == true ? "Optional. Left empty, the commit has no message."
            : fallback.Length > 0 ? $"Optional. Left empty: \"{fallback}\"" : "Optional.";
        _commit.Content = taken.Count == 0 ? "Commit" : $"Commit {Files(taken.Count)}";
        _commit.IsEnabled = !_busy && taken.Count > 0;
        ToolTip.SetTip(_commit, taken.Count > 0 ? "Commit (Ctrl+Enter)" : Everything ? "Nothing has changed" : "Nothing is staged: stage files, hunks or lines, or commit everything");
        _ = CheckHeavyAsync(taken.Select(t => t.Path).ToList(), st);
        // The '#' lines in the editor follow what the commit takes.
        if (_editor is not null && WithComments(_editor.Text) is var fresh && fresh != _editor.Text) _editor.Text = fresh;
    }

    private static string Files(int n) => $"{n} file{(n == 1 ? "" : "s")}";

    /// <summary>The wiki: points out big and binary files before git keeps them forever (Settings → Wiki can turn this off).</summary>
    private async Task CheckHeavyAsync(List<string> taken, RepoStatus st)
    {
        var wiki = App.Services.Config.Settings.Wiki;
        if (_repo.Id != WikiService.RepoId || !wiki.CommitWarning) return;
        var candidates = st.Changes.Where(c => taken.Contains(c.Path) && c.Description is not ("deleted" or "conflict")).Select(c => c.Path).Distinct().ToList();
        var signature = string.Join("\n", candidates);
        if (signature == _heavySignature) return;
        _heavySignature = signature;
        var limit = (long)(Math.Max(0.01, wiki.CommitWarningMegabytes) * 1024 * 1024);
        var heavy = await Task.Run(() => RepoService.HeavyFiles(_repo, candidates, limit));
        if (signature != _heavySignature) return;
        var was = _leaveOut?.IsChecked == true;
        _heavy = heavy;
        if (heavy.Count == 0) { _warning.Content = null; _leaveOut = null; return; }
        _warning.Content = RepositoriesPage.HeavyWarning(heavy, wiki.CommitWarningMegabytes, out var leaveOut);
        leaveOut.IsChecked = was;
        _leaveOut = leaveOut;
    }

    private async Task CommitAsync()
    {
        if (_busy || !_commit.IsEnabled || _status is not { } status) return;
        _busy = true;
        _commit.IsEnabled = false;
        _error.IsVisible = false;
        try
        {
            var everything = Everything;
            var leaveOut = _leaveOut?.IsChecked == true;
            if (leaveOut)
                foreach (var f in _heavy)
                {
                    var change = status.Changes.First(c => c.Path == f.Path);
                    await Repos.IgnoreAsync(_repo, GitIgnore.PatternFor(f.Path), change.Untracked ? [] : [f.Path]);
                }
            if (leaveOut && !everything) await Repos.StageAsync(_repo, ".gitignore"); // the new patterns go in with this commit
            if (everything) await Repos.StageAllAsync(_repo);
            else if (leaveOut && (await Repos.StatusAsync(_repo)).Changes.All(c => !c.Staged)) throw new InvalidOperationException("Nothing is left to commit: everything staged was left out.");
            await Repos.CommitAsync(_repo, _editor is not null ? Message(_editor.Text) : _message.Text, _blank.IsChecked == true);
            Committed = true;
            Close();
        }
        catch (Exception ex)
        {
            _error.Text = ex.GetBaseException().Message;
            _error.IsVisible = true;
        }
        finally
        {
            _busy = false;
            if (!Committed) Update();
        }
    }
}
