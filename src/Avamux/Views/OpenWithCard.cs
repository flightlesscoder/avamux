using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avamux.Core;
using Avamux.Core.Config;
using Avamux.Core.OpenWith;

namespace Avamux.Views;

/// <summary>
/// Settings → Open with avamux: which kinds of file the system's "Open with" offers avamux for (a box each), how
/// avamux opens each kind (a dropdown where there is more than one way, with "Ask each time"; these settings also
/// apply to `avamux open`), what adding means on this system and whether it can be taken back, and the buttons.
/// </summary>
public sealed class OpenWithCard : UserControl
{
    private readonly StackPanel _kinds = new() { Spacing = 8 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly TextBlock _about = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = Ui.Dim };
    private readonly Border _aboutBox;
    private readonly StackPanel _result = new() { Spacing = 4, IsVisible = false };
    private readonly Button _apply, _remove;
    private readonly Dictionary<string, CheckBox> _boxes = [];
    private OpenWithStatus _state;
    private bool _busy, _building;
    private string _listed = "";

    private static ConfigService Config => App.Services.Config;
    private static OpenWithService Service => App.Services.OpenWith;

    public OpenWithCard()
    {
        _apply = Ui.IconButton(Icons.Check, "Make the system's Open with offer avamux for the kinds ticked above", () => _ = ApplyAsync(), "Add to Open With");
        _remove = Ui.IconButton(Icons.Delete, "Take out everything avamux added to the system's Open with, and nothing else", () => _ = RemoveAsync(), "Remove from Open With");
        _aboutBox = new Border
        {
            BorderBrush = Ui.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 10),
            Child = new DockPanel
            {
                Children =
                {
                    new PathIcon { Data = Icons.AlertCircle, Width = 16, Height = 16, Foreground = Ui.Dim, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 10, 0) }.Dock(Dock.Left),
                    _about,
                },
            },
        };
        Content = Ui.Card(new StackPanel
        {
            Spacing = 12,
            Children =
            {
                Ui.Text("Open with avamux", "h2"),
                Ui.Text("File managers (and Finder) can offer avamux under Open with for the kinds of file ticked here. The dropdowns say how avamux opens each kind, " +
                        "from there or from `avamux open <file>`; \"Ask each time\" asks, with a box to remember the answer.", "dim", 12.5),
                _status,
                _kinds,
                Ui.Row(8, _apply, _remove),
                _result,
                _aboutBox,
            },
        });
        _state = Service.Status();
        var refresh = Ui.Debounced(Build);
        Config.Changed += refresh;
        App.Services.Plugins.Changed += refresh;
        Service.Changed += refresh;
        DetachedFromVisualTree += (_, _) => { Config.Changed -= refresh; App.Services.Plugins.Changed -= refresh; Service.Changed -= refresh; };
        Build();
    }

    public bool Matches(string query) =>
        "open with avamux file manager finder association default app mime type extension double-click".Contains(query, StringComparison.OrdinalIgnoreCase)
        || FileKinds.All.Any(k => k.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || k.Extensions.Any(e => e.Contains(query, StringComparison.OrdinalIgnoreCase)));

    private void Build()
    {
        if (_busy) return;
        _building = true;
        try
        {
            _state = Service.Status();
            var listedNow = string.Join(",", _state.Kinds.Concat(_state.Missing));
            // Ticks being changed survive a refresh (a setting saved, a plugin switched on), unless what is listed changed.
            var ticked = _boxes.Count == 0 || listedNow != _listed ? null : _boxes.Where(b => b.Value.IsChecked == true).Select(b => b.Key).ToHashSet();
            _listed = listedNow;
            var handlers = App.Services.Plugins.FileHandlers().Select(h => h.Handler).ToList();
            _kinds.Children.Clear();
            _boxes.Clear();
            foreach (var kind in FileKinds.All)
            {
                var listed = _state.Kinds.Contains(kind.Id);
                var lost = _state.Missing.Contains(kind.Id);
                var box = new CheckBox { Content = kind.Name, IsChecked = ticked?.Contains(kind.Id) ?? (listed || lost), IsEnabled = _state.Supported, MinWidth = 190, VerticalAlignment = VerticalAlignment.Center };
                // Where avamux cannot take a kind back out (macOS), a listed one stays ticked.
                if (listed && !_state.CanRemove) { box.IsChecked = true; box.IsEnabled = false; ToolTip.SetTip(box, "Listed already; on this system avamux cannot take it back out"); }
                else ToolTip.SetTip(box, kind.Help + (kind.Extensions.Length > 0 ? $" ({string.Join(" ", kind.Extensions)})" : ""));
                box.IsCheckedChanged += (_, _) => UpdateButtons();
                _boxes[kind.Id] = box;

                var actions = FileKinds.ActionsFor(kind, handlers);
                Control how;
                if (actions.Count > 1)
                {
                    var combo = new ComboBox { MinWidth = 230, VerticalAlignment = VerticalAlignment.Center };
                    var current = FileKinds.Pick(kind, actions, Config.Settings.OpenWith.For(kind.Id));
                    foreach (var a in actions)
                    {
                        var item = new ComboBoxItem { Content = a.Title, Tag = a.Id };
                        ToolTip.SetTip(item, a.Help);
                        combo.Items.Add(item);
                    }
                    combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag! == current.Id);
                    ToolTip.SetTip(combo, current.Help);
                    combo.SelectionChanged += (_, _) =>
                    {
                        if (_building || combo.SelectedItem is not ComboBoxItem { Tag: string id }) return;
                        Ui.Try(this, () => Config.Set(kind.SettingKey, JsonValue.Create(id), Scope(kind.SettingKey)), "Could not save the choice");
                    };
                    how = combo;
                }
                else how = new TextBlock { Text = actions[0].Title, Foreground = Ui.Dim, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0) };
                how.Width = 240;

                var note = lost ? "Was listed, but the entry lost it (reinstalled?): add again to put it back." : kind.Help;
                _kinds.Children.Add(new DockPanel
                {
                    Children =
                    {
                        box.Dock(Dock.Left),
                        Ui.Apply(how, h => h.Margin = new Thickness(0, 0, 12, 0)).Dock(Dock.Left),
                        new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = lost ? Ui.Tk("warn") : Ui.Dim, VerticalAlignment = VerticalAlignment.Center },
                    },
                });
            }

            _status.Text = !_state.Supported ? "avamux cannot add itself to Open with here; the dropdowns still say how `avamux open` opens files."
                : _state.Kinds.Count == 0 ? "avamux is not in the system's Open with."
                : $"The system's Open with offers avamux for {string.Join(", ", _state.Kinds.Select(k => FileKinds.Find(k)?.InText ?? k))}"
                  + (_state.Program is { } p ? $" (it runs {p})." : ".");
            _about.Text = _state.About;
            _aboutBox.BorderBrush = _state.Supported && !_state.CanRemove ? Ui.Tk("warn") : Ui.Line;
            _remove.IsVisible = _state.Supported && _state.CanRemove;
            UpdateButtons();
        }
        finally { _building = false; }
    }

    private HashSet<string> Ticked() => _boxes.Where(b => b.Value.IsChecked == true).Select(b => b.Key).ToHashSet();

    private void UpdateButtons()
    {
        var ticked = Ticked();
        var listed = _state.Kinds.ToHashSet();
        var changes = !ticked.SetEquals(listed) || _state.Missing.Count > 0;
        if (_apply.Content is StackPanel row && row.Children.OfType<TextBlock>().LastOrDefault() is { } label)
            label.Text = listed.Count == 0 ? "Add to Open With" : "Update Open With";
        _apply.IsEnabled = !_busy && _state.Supported && changes && (ticked.Count > 0 || listed.Count > 0);
        _remove.IsEnabled = !_busy && (listed.Count > 0 || _state.Missing.Count > 0);
    }

    /// <summary>The settings file a key is saved to: the one it comes from, else the home folder's.</summary>
    private static ConfigScope Scope(string key) =>
        Config.Describe().FirstOrDefault(v => v.Path == key)?.Source is { } s && s != ConfigScope.Default ? s : ConfigScope.Home;

    private async Task ApplyAsync()
    {
        var kinds = Ticked();
        if (!_state.CanRemove && kinds.Except(_state.Kinds).Any())
        {
            var names = string.Join(", ", kinds.Except(_state.Kinds).Select(k => FileKinds.Find(k)?.InText ?? k));
            if (!await Ui.ConfirmAsync(Ui.Owner(this), "Add to Open With", $"Add avamux to Open With for {names}?\n\n{_state.About}", "Add")) return;
        }
        await RunAsync(() => Service.ApplyAsync(kinds));
    }

    private async Task RemoveAsync()
    {
        if (!await Ui.ConfirmAsync(Ui.Owner(this), "Remove from Open With",
                "Take out everything avamux added to the system's Open with? Things avamux did not write (a default you set yourself, say) stay, and you will be told about them.", "Remove")) return;
        await RunAsync(Service.RemoveAsync);
    }

    private async Task RunAsync(Func<Task<OpenWithResult>> work)
    {
        _busy = true;
        UpdateButtons();
        _result.Children.Clear();
        try
        {
            var r = await work();
            foreach (var line in r.Done) _result.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = Ui.Tk("ok") });
            if (r.Left.Count > 0)
            {
                _result.Children.Add(new TextBlock { Text = "Left as it was:", FontSize = 12.5, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 4, 0, 0) });
                foreach (var line in r.Left) _result.Children.Add(new TextBlock { Text = "• " + line, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = Ui.Tk("warn") });
            }
        }
        catch (Exception ex)
        {
            Core.Logging.Log.Error("open-with", "Open with failed", ex);
            _result.Children.Add(new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = Ui.Tk("error") });
        }
        finally
        {
            _result.IsVisible = _result.Children.Count > 0;
            _busy = false;
            Build();
        }
    }
}
