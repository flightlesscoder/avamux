using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avamux.Core;
using Avamux.Plugins;

namespace Avamux.Views;

/// <summary>
/// A file in an editor window (`avamux edit`): the editor Settings → Editors chooses for files (avim or the built-in
/// one), Save, and a question on closing with changes not saved. Neovim's :w saves, :wq/ZZ save and close, :q!/ZQ
/// close without saving and :cq cancels (for `--wait`: git and friends then abort).
/// </summary>
public sealed class EditorWindow : AppWindow
{
    private static readonly List<EditorWindow> Open = [];

    private readonly string _path;
    private readonly EditorSurface _surface;
    private readonly TextBlock _status = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0) };
    private readonly TaskCompletionSource<EditOutcome> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private EditOutcome? _how;
    private bool _closeConfirmed;

    /// <summary>Opens <paramref name="path"/> in a new editor window; the task completes once the window has closed.</summary>
    public static Task<EditOutcome> Show(string path, int line)
    {
        var text = File.Exists(path) ? File.ReadAllText(path) : "";
        var window = new EditorWindow(path, text, line);
        Open.Add(window);
        App.Services.Recent.Note(path, Avamux.Core.OpenWith.FileKinds.Of(path)?.Id, "edit");
        window.Show();
        window.Activate();
        return window._done.Task;
    }

    /// <summary>Editor windows with changes not saved (for the question before avamux quits).</summary>
    public static IReadOnlyList<string> Unsaved() => Open.Where(w => w._surface.IsModified).Select(w => w._path).ToList();

    /// <summary>Brings the editor windows with unsaved changes to the front.</summary>
    public static void RaiseUnsaved()
    {
        foreach (var w in Open.Where(w => w._surface.IsModified))
        {
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            w.Activate();
        }
    }

    private EditorWindow(string path, string text, int line)
    {
        _path = path;
        Icon = AppIcon.Window;
        Width = 960; Height = 720; MinWidth = 420; MinHeight = 240;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _surface = new EditorSurface(new EditorRequest
        {
            Place = PlaceOf(path), Text = text, FilePath = path, Title = Path.GetFileName(path), Line = line,
        });
        _surface.SaveRequested += Save;
        _surface.TextChanged += UpdateTitle;
        _surface.EditorChanged += UpdateTitle;
        _surface.CloseRequested += OnCloseRequested;

        var save = Ui.IconButton(Icons.ContentSave, "Save (Ctrl+S, :w)", () => Save(_surface.Text), "Save");
        var where = new TextBlock
        {
            Text = path, FontSize = 12, Foreground = Ui.Tk("dim"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.PathSegmentEllipsis,
        };
        ToolTip.SetTip(where, path);
        var bar = new DockPanel
        {
            Margin = new Thickness(8, 6),
            Children = { save.Dock(Dock.Left), _status.Dock(Dock.Right), where },
        };
        Body = new DockPanel { Children = { bar.Dock(Dock.Top), _surface } };
        UpdateTitle();
        Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => _surface.FocusEditor(), Avalonia.Threading.DispatcherPriority.Input);
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            Open.Remove(this);
            var how = _how ?? (_surface.IsModified ? EditOutcome.Unsaved : EditOutcome.Done);
            _surface.Dispose();
            _done.TrySetResult(how);
        };
    }

    private void UpdateTitle()
    {
        var dirty = _surface.IsModified;
        Title = PageTitle.Compose(null, (dirty ? "● " : "") + Path.GetFileName(_path));
        _status.Text = (dirty ? "Not saved" : "Saved") + " · " + _surface.Editor.ProviderId;
        _status.Foreground = Ui.Tk(dirty ? "warn" : "dim");
    }

    private void Save(string text)
    {
        try
        {
            File.WriteAllText(_path, text);
            _surface.MarkSaved();
        }
        catch (Exception ex)
        {
            Ui.Toast(this, "Could not save " + Path.GetFileName(_path), ex.Message);
            throw; // avim shows it too, and the buffer stays modified
        }
        finally { UpdateTitle(); }
    }

    private void OnCloseRequested(EditorClose how)
    {
        _how = how switch
        {
            EditorClose.Cancelled => EditOutcome.Cancelled,
            EditorClose.Discarded => EditOutcome.Unsaved,
            _ => _surface.IsModified ? EditOutcome.Unsaved : EditOutcome.Done,
        };
        _closeConfirmed = true;
        Close();
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closeConfirmed || !_surface.IsModified || e.IsProgrammatic && e.CloseReason == WindowCloseReason.ApplicationShutdown) return;
        e.Cancel = true;
        var choice = await Ui.ChoiceAsync(this, "Unsaved changes", $"Save the changes to {Path.GetFileName(_path)}?", null,
            ("Cancel", false), ("Don't Save", false), ("Save", true));
        if (choice is null or 0) return;
        if (choice == 2)
        {
            try { Save(_surface.Text); }
            catch { return; }
        }
        _closeConfirmed = true;
        Close();
    }

    /// <summary>
    /// Git's own files (a commit message, a merge or tag message, a rebase's todo list) are commit messages to
    /// Settings → Editors; every other file is a file.
    /// </summary>
    internal static string PlaceOf(string path) => Path.GetFileName(path) switch
    {
        "COMMIT_EDITMSG" or "MERGE_MSG" or "TAG_EDITMSG" or "SQUASH_MSG" or "EDIT_DESCRIPTION" or "git-rebase-todo" or "addp-hunk-edit.diff" => EditorPlaces.Commit,
        _ => EditorPlaces.Files,
    };
}

