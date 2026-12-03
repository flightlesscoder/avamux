using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avamux.Core.Ai;
using Avamux.Core.Media;
using Avamux.Plugins;

namespace Avamux.Views;

/// <summary>
/// What a chat runs on, chosen in one window: an agent (Claude Code, pi, avamux …) and its model, or a media mode and
/// one of its presets. Each choice is described beside the list: what it can do and is (tags), its context, how much of
/// the card it takes, where it runs and whether it runs now (with Start and Stop), and how to write for it.
/// </summary>
public sealed class ModelPicker : AppWindow
{
    /// <param name="Media">A media chat: <paramref name="Source"/> is then a mode and <paramref name="Model"/> a preset.
    /// A Help chat is an agent choice whose source is <see cref="HelpProvider.ProviderId"/>.</param>
    public sealed record Choice(bool Media, string Source, string Model, string? Effort);

    private readonly bool _kindFixed;
    private bool _media;
    /// <summary>A Help chat: a chat model given what avamux knows of itself (the one source is the Help provider).</summary>
    private bool _help;
    private string? _source;
    private string? _selected;
    private string? _effort;
    private readonly Dictionary<string, string> _chosenIn = [];
    private readonly ToggleButton _agentsTab = Tab("Agents", "A conversation with an agent: Claude Code, pi, avamux …");
    private readonly ToggleButton _mediaTab = Tab("Media", "Pictures, video, speech, transcription, vision, receipts, music — on the workloads that serve them");
    private readonly ToggleButton _helpTab = Tab("Help", "Ask about avamux: a chat model of yours that knows avamux's features, your models and presets, and where things are kept");
    private readonly ListBox _sources = new() { Background = Brushes.Transparent };
    private readonly TextBox _search = new() { PlaceholderText = "Search, or type a model's name…", FontSize = 12.5 };
    private readonly WrapPanel _filters = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly ListBox _list = new() { Background = Brushes.Transparent };
    private readonly TextBlock _listNote = new() { Foreground = Ui.Dim, FontSize = 12.5, Margin = new Thickness(10), TextWrapping = TextWrapping.Wrap };
    private readonly ScrollViewer _details = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly StackPanel _effortRow = new() { Orientation = Orientation.Horizontal, Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _effortLabel = new() { Text = "Effort", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    internal readonly Button UseButton = new() { Content = "Use", MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center, IsDefault = true };
    private IReadOnlyList<ModelInfo> _items = [];
    private readonly HashSet<string> _activeFilters = new(StringComparer.OrdinalIgnoreCase);
    private int _loading;
    private bool _filling, _busy;

    public Choice? Result { get; private set; }

    private static AiService Ai => App.Services.Ai;

    /// <param name="kindFixed">The chat has begun: it stays an agent chat or a media chat.</param>
    public ModelPicker(Choice current, bool kindFixed)
    {
        _kindFixed = kindFixed;
        _media = current.Media;
        _help = !current.Media && current.Source == HelpProvider.ProviderId;
        _source = current.Source;
        _selected = current.Model;
        _effort = current.Effort is { Length: > 0 } e ? e : null;
        if (_source is { } s) _chosenIn[s] = current.Model;
        Title = "Choose what this chat runs on";
        Width = 1040;
        Height = 660;
        MinWidth = 760;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Ui.Tk("panel");

        _agentsTab.CornerRadius = new CornerRadius(4, 0, 0, 4);
        _mediaTab.CornerRadius = new CornerRadius(0);
        _helpTab.CornerRadius = new CornerRadius(0, 4, 4, 0);
        _agentsTab.Click += (_, _) => SwitchKind(false);
        _mediaTab.Click += (_, _) => SwitchKind(true);
        _helpTab.Click += (_, _) => SwitchKind(false, help: true);
        _sources.SelectionChanged += (_, _) =>
        {
            if (_filling || _sources.SelectedItem is not ListBoxItem { Tag: string id } || id == _source) return;
            _source = id;
            _selected = _chosenIn.GetValueOrDefault(id);
            _activeFilters.Clear();
            RefreshEffort();
            _ = LoadAsync();
        };
        _search.TextChanged += (_, _) => FillList();
        _search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Down && _list.ItemCount > 0) { e.Handled = true; _list.Focus(); SelectNext(1); }
        };
        _list.SelectionChanged += (_, _) =>
        {
            if (_filling) return;
            if (_list.SelectedItem is ListBoxItem { Tag: ModelInfo m }) { _selected = m.Id; if (_source is { } src) _chosenIn[src] = m.Id; }
            else if (_list.SelectedItem is ListBoxItem { Tag: string typed }) { _selected = typed; }
            if (_media) RefreshOptions();
            ShowDetails();
        };
        _list.DoubleTapped += (_, _) => Use();
        ListKeys.Attach(_list, new ListActions { Open = _ => Use(), OpenLabel = "Use it" });
        Regions.Mark(_sources, "Sources");
        Regions.Mark(_list, "Models");
        UseButton.Classes.Add("accent");
        UseButton.Click += (_, _) => Use();
        var cancel = new Button { Content = "Cancel", MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center, IsCancel = true };
        cancel.Click += (_, _) => Close();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };

        var left = new DockPanel
        {
            Children =
            {
                new Border
                {
                    Padding = new Thickness(10, 10, 10, 8),
                    Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { _agentsTab, _mediaTab, _helpTab } },
                }.Dock(Dock.Top),
                _sources,
            },
        };
        var middle = new DockPanel
        {
            Children =
            {
                new StackPanel { Margin = new Thickness(10, 10, 10, 4), Children = { _search, _filters } }.Dock(Dock.Top),
                _listNote.Dock(Dock.Top),
                _list,
            },
        };
        var footer = new Border
        {
            BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(14, 10),
            Child = new DockPanel
            {
                Children =
                {
                    Ui.Row(8, cancel, UseButton).Dock(Dock.Right),
                    new StackPanel { Orientation = Orientation.Horizontal, Children = { _effortLabel, _effortRow } },
                },
            },
        };
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("210,*,380") };
        columns.Children.Add(new Border { BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 0, 1, 0), Background = Ui.Tk("bgSide"), Child = left }.At(0, 0));
        columns.Children.Add(middle.At(0, 1));
        columns.Children.Add(new Border { BorderBrush = Ui.Line, BorderThickness = new Thickness(1, 0, 0, 0), Background = Ui.Tk("bgDeep"), Padding = new Thickness(16, 14), Child = _details }.At(0, 2));
        Body = new DockPanel { Children = { footer.Dock(Dock.Bottom), columns } };

        RefreshKind();
        Opened += (_, _) => { _search.Focus(); _ = LoadAsync(); };
    }

    private static ToggleButton Tab(string text, string tip)
    {
        var b = new ToggleButton { Content = text, Padding = new Thickness(14, 4), FontSize = 12.5 };
        ToolTip.SetTip(b, tip);
        return b;
    }

    /// <summary>Opens the picker over a control's window; the choice, or null when it was closed without one.</summary>
    public static async Task<Choice?> ShowAsync(Control from, Choice current, bool kindFixed)
    {
        var picker = new ModelPicker(current, kindFixed);
        Opening?.Invoke(picker);
        await picker.ShowDialog(Ui.Owner(from));
        return picker.Result;
    }

    /// <summary>For tests: told of each picker as it opens.</summary>
    internal static event Action<ModelPicker>? Opening;

    // ---- agents or media, and which one ----

    private void SwitchKind(bool media, bool help = false)
    {
        if (_kindFixed && (media != _media || help != _help)) { RefreshKind(); return; }
        if (media == _media && help == _help) { RefreshKind(); return; }
        _media = media;
        _help = help;
        _source = null;
        _selected = null;
        _activeFilters.Clear();
        RefreshKind();
        _ = LoadAsync();
    }

    private void RefreshKind()
    {
        _agentsTab.IsChecked = !_media && !_help;
        _mediaTab.IsChecked = _media;
        _helpTab.IsChecked = _help;
        foreach (var (tab, on) in new[] { (_agentsTab, !_media && !_help), (_mediaTab, _media), (_helpTab, _help) })
        {
            tab.IsEnabled = !_kindFixed || on;
            if (_kindFixed && !on) ToolTip.SetTip(tab, "A chat keeps its kind once it has begun: start a new chat for this.");
        }
        _search.PlaceholderText = _media ? "Search the presets…" : "Search, or type a model's name…";
        _filling = true;
        try
        {
            _sources.Items.Clear();
            if (_media)
                foreach (var m in MediaModes.All)
                    _sources.Items.Add(SourceItem(m.Id, m.Name, m.Description, ModeIcon(m)));
            else if (_help)
                _sources.Items.Add(SourceItem(HelpProvider.ProviderId, "Ask about avamux",
                    "Its features, which of your models and settings suit a job, prompts for them, where things are kept, what went wrong. It answers; it does not act.", Icons.HelpCircle));
            else
                foreach (var p in Ai.Providers.Where(p => p.Id is not (MediaProvider.ProviderId or HelpProvider.ProviderId)))
                    _sources.Items.Add(SourceItem(p.Id, p.Name, Ai.Kind(p.Kind)?.Description ?? p.Kind, p.Kind switch
                    {
                        HarnessProvider.KindId => Icons.Sparkles, "claude-code" => Icons.Robot, "pi" => Icons.Console, _ => Icons.Forum,
                    }));
            var items = _sources.Items.OfType<ListBoxItem>().ToList();
            if (_source is null || items.All(i => (string)i.Tag! != _source)) _source = (string?)items.FirstOrDefault()?.Tag;
            _sources.SelectedItem = items.FirstOrDefault(i => (string)i.Tag! == _source);
        }
        finally { _filling = false; }
        RefreshEffort();
    }

    /// <summary>A mode's icon: the one a plugin gave its mode, else avamux's for its own.</summary>
    internal static Geometry ModeIcon(MediaMode? mode) =>
        mode is { Icon.Length: > 0 } && Icons.Resolve(mode.Icon) is { } own ? own : ModeIcon(mode?.Id ?? MediaModes.Image);

    private static Geometry ModeIcon(string mode) => mode switch
    {
        MediaModes.Image => Icons.Image, MediaModes.Edit => Icons.Pencil, MediaModes.Video => Icons.Video, MediaModes.Speech => Icons.VolumeHigh, MediaModes.Transcription => Icons.TextBoxOutline,
        MediaModes.Vision => Icons.Eye, MediaModes.Receipts => Icons.File, MediaModes.Music => Icons.MusicNote, _ => Icons.Sparkles,
    };

    private static ListBoxItem SourceItem(string id, string name, string description, Geometry icon)
    {
        var item = new ListBoxItem
        {
            Tag = id, Padding = new Thickness(10, 7),
            Content = new DockPanel
            {
                Children =
                {
                    new PathIcon { Data = icon, Width = 15, Height = 15, Margin = new Thickness(0, 2, 9, 0), VerticalAlignment = VerticalAlignment.Top }.Dock(Dock.Left),
                    new StackPanel
                    {
                        Spacing = 1,
                        Children =
                        {
                            new TextBlock { Text = name, FontWeight = FontWeight.SemiBold, FontSize = 13 },
                            new TextBlock { Text = description, Foreground = Ui.Dim, FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis },
                        },
                    },
                },
            },
        };
        ToolTip.SetTip(item, description);
        return item;
    }

    /// <summary>The selected preset's options (Fast, Balanced, High quality, Auto): a media chat's "effort".</summary>
    private void RefreshOptions()
    {
        _effortRow.Children.Clear();
        var preset = _selected is { } id ? App.Services.Media.Preset(id) : null;
        var choices = preset is null ? [] : MediaService.OptionChoices(preset);
        _effortLabel.Text = "Option";
        _effortLabel.IsVisible = _effortRow.IsVisible = choices.Count > 0;
        if (choices.Count == 0) return;
        // Not one of this preset's: its default (the option called default, else its first).
        if (_effort is { } e && !choices.Any(c => c.Id.Equals(e, StringComparison.OrdinalIgnoreCase))) _effort = null;
        var shown = _effort ?? preset!.Options.FirstOrDefault(o => o.Id == MediaOptionLevels.Default)?.Id ?? preset!.Options[0].Id;
        for (var i = 0; i < choices.Count; i++)
        {
            var (value, label, tip) = choices[i];
            var option = preset!.Options.FirstOrDefault(o => o.Id == value);
            var fits = option?.MemoryGb is { } need && _memory is { } m ? need <= m.FreeGb : (bool?)null;
            var b = new ToggleButton
            {
                Content = fits == false ? label + " ⚠" : label, Padding = new Thickness(10, 3), FontSize = 12,
                IsChecked = value.Equals(shown, StringComparison.OrdinalIgnoreCase),
                CornerRadius = i == 0 ? new CornerRadius(4, 0, 0, 4) : i == choices.Count - 1 ? new CornerRadius(0, 4, 4, 0) : new CornerRadius(0),
            };
            ToolTip.SetTip(b, tip + (fits == false && _memory is { } mm ? $"\nNot enough memory now ({mm}): close other programs first, or it may be very slow." : ""));
            b.Click += (_, _) => { _effort = value; RefreshOptions(); ShowDetails(); };
            _effortRow.Children.Add(b);
        }
    }

    private MediaMemory? _memory;

    private void RefreshEffort()
    {
        if (_media) { RefreshOptions(); return; }
        _effortLabel.Text = "Effort";
        _effortRow.Children.Clear();
        var levels = !_media && _source is { } id && Ai.Config(id) is { } config && Ai.Kind(config.Kind) is { } kind ? kind.Capabilities.EffortLevels : [];
        _effortLabel.IsVisible = _effortRow.IsVisible = levels.Count > 0;
        if (levels.Count == 0) return;
        if (_effort is { } e && !levels.Contains(e)) _effort = null;
        var all = new List<(string Label, string? Value)> { ("Default", null) };
        all.AddRange(levels.Select(l => (l, (string?)l)));
        for (var i = 0; i < all.Count; i++)
        {
            var (label, value) = all[i];
            var b = new ToggleButton
            {
                Content = label, Padding = new Thickness(10, 3), FontSize = 12, IsChecked = _effort == value,
                CornerRadius = i == 0 ? new CornerRadius(4, 0, 0, 4) : i == all.Count - 1 ? new CornerRadius(0, 4, 4, 0) : new CornerRadius(0),
            };
            ToolTip.SetTip(b, value is null ? "As the provider is set (Settings → AI Chat)" : $"Effort / thinking: {value}");
            b.Click += (_, _) => { _effort = value; RefreshEffort(); };
            _effortRow.Children.Add(b);
        }
    }

    // ---- the list ----

    private async Task LoadAsync()
    {
        if (_source is not { } source) { _items = []; FillList(); return; }
        var generation = ++_loading;
        _busy = true;
        _listNote.Text = _media ? "Looking at what serves it…" : "Asking for its models…";
        _listNote.IsVisible = true;
        _items = [];
        FillList(loading: true);
        IReadOnlyList<ModelInfo> items;
        try
        {
            items = await Task.Run(() => _media ? ModelCatalog.ForMediaModeAsync(App.Services, source) : ModelCatalog.ForProviderAsync(App.Services, source));
            if (_media) _memory = await Task.Run(() => App.Services.Media.MemoryNowAsync());
        }
        catch (Exception ex)
        {
            if (generation != _loading) return;
            _busy = false;
            _listNote.Text = "Could not list them: " + ex.GetBaseException().Message;
            return;
        }
        if (generation != _loading) return;
        _busy = false;
        _items = items;
        _listNote.IsVisible = false;
        FillFilters();
        FillList();
        if (_media) RefreshOptions();
    }

    /// <summary>Refreshes what is shown after a server started or stopped, keeping the choice.</summary>
    private Task ReloadAsync() => LoadAsync();

    private void FillFilters()
    {
        _filters.Children.Clear();
        // The tags that tell the choices apart: what they can do, where they run, whether they run.
        var counts = _items.SelectMany(m => m.Tags.Where(t => t.Kind is TagKind.On or TagKind.Ability or TagKind.Where).Select(t => t.Text)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(t => (Tag: t, Count: _items.Count(m => m.Tags.Any(x => x.Text.Equals(t, StringComparison.OrdinalIgnoreCase)))))
            .Where(x => x.Count < _items.Count && x.Count > 0).OrderByDescending(x => x.Tag == "Running").ThenByDescending(x => x.Count).Take(9).ToList();
        foreach (var (tag, count) in counts)
        {
            var b = new ToggleButton { Content = $"{tag} {count}", FontSize = 11.5, Padding = new Thickness(8, 1), Margin = new Thickness(0, 0, 5, 5), IsChecked = _activeFilters.Contains(tag) };
            ToolTip.SetTip(b, $"Only those tagged {tag}");
            b.Click += (_, _) => { if (b.IsChecked == true) _activeFilters.Add(tag); else _activeFilters.Remove(tag); FillList(); };
            _filters.Children.Add(b);
        }
        _filters.IsVisible = counts.Count > 0;
    }

    private bool Matches(ModelInfo m, string text) =>
        _activeFilters.All(f => m.Tags.Any(t => t.Text.Equals(f, StringComparison.OrdinalIgnoreCase)))
        && (text.Length == 0 || text.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word =>
            m.Name.Contains(word, StringComparison.OrdinalIgnoreCase) || m.Id.Contains(word, StringComparison.OrdinalIgnoreCase)
            || m.Subtitle?.Contains(word, StringComparison.OrdinalIgnoreCase) == true || m.Tags.Any(t => t.Text.Contains(word, StringComparison.OrdinalIgnoreCase))));

    private void FillList(bool loading = false)
    {
        var text = (_search.Text ?? "").Trim();
        var shown = _items.Where(m => Matches(m, text)).ToList();
        ListBoxItem? select = null;
        _filling = true;
        try
        {
            _list.Items.Clear();
            string? group = null;
            // Grouped as the catalog says (running ones first), keeping its order within each group.
            var groups = shown.GroupBy(m => m.Group).OrderBy(g => g.Key == "Running" ? 0 : g.Key == "" ? 1 : 2);
            foreach (var g in groups)
                foreach (var m in g)
                {
                    if (m.Group != group)
                    {
                        group = m.Group;
                        if (group.Length > 0 && groups.Count() > 1)
                            _list.Items.Add(new ListBoxItem
                            {
                                Content = new TextBlock { Text = group.ToUpperInvariant(), FontSize = 10.5, FontWeight = FontWeight.SemiBold, Foreground = Ui.Dim },
                                IsHitTestVisible = false, Focusable = false, Padding = new Thickness(12, 10, 12, 2),
                            });
                    }
                    var item = new ListBoxItem { Tag = m, Content = Row(m), Padding = new Thickness(12, 6) };
                    _list.Items.Add(item);
                    if (m.Id == _selected) select = item;
                }
            // A model typed in that is not listed (a pi or API model by its name).
            if (!_media && text.Length > 0 && !_items.Any(m => m.Id.Equals(text, StringComparison.OrdinalIgnoreCase) || m.Name.Equals(text, StringComparison.OrdinalIgnoreCase)))
            {
                var typed = new ListBoxItem
                {
                    Tag = text, Padding = new Thickness(12, 8),
                    Content = new TextBlock { Text = $"Use “{text}” as the model's name", FontStyle = FontStyle.Italic, Foreground = Ui.Tk("accent") },
                };
                _list.Items.Add(typed);
                if (_selected == text) select = typed;
            }
            if (select is null && !loading)
            {
                // Not shown: the one the chat has is kept, unless it is not there at all.
                if (_selected is null || !_items.Any(m => m.Id == _selected)) select = _list.Items.OfType<ListBoxItem>().FirstOrDefault(i => i.Tag is ModelInfo);
            }
            _list.SelectedItem = select;
            if (select?.Tag is ModelInfo chosen) _selected = chosen.Id;
            if (!loading && _items.Count > 0 && shown.Count == 0)
            {
                _listNote.Text = "Nothing matches." + (_activeFilters.Count > 0 ? " (Some tags are switched on above.)" : "");
                _listNote.IsVisible = true;
            }
            else if (!loading && _items.Count == 0 && _source is not null)
            {
                _listNote.Text = _media ? "No presets for this mode." : "It has no models to list: type a model's name above, or use its default.";
                _listNote.IsVisible = true;
            }
            else if (!loading) _listNote.IsVisible = false;
        }
        finally { _filling = false; }
        if (select is not null) _list.ScrollIntoView(select);
        ShowDetails();
    }

    private void SelectNext(int step)
    {
        var items = _list.Items.OfType<ListBoxItem>().Where(i => i.Tag is not null).ToList();
        if (items.Count == 0) return;
        var at = _list.SelectedItem is ListBoxItem now ? items.IndexOf(now) : -1;
        _list.SelectedItem = items[Math.Clamp(at + step, 0, items.Count - 1)];
    }

    private static Control Row(ModelInfo m)
    {
        var dot = new Border
        {
            Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 5, 9, 0), VerticalAlignment = VerticalAlignment.Top,
            Background = m.State switch
            {
                ModelRunState.Running => Ui.Tk("ok"), ModelRunState.Loading => Ui.Tk("warn"), ModelRunState.Stopped => Ui.Tk("lineStrong"), _ => Brushes.Transparent,
            },
        };
        ToolTip.SetTip(dot, m.StateText);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 1, 0, 0) };
        if (m.Context is > 0) right.Children.Add(Small(ModelCatalog.Tokens(m.Context.Value), "Context: tokens it can keep in mind"));
        if (m.Vram is { } vram) right.Children.Add(Small(vram, m.VramDetail ?? "Of the card"));
        var title = new StackPanel { Spacing = 1 };
        title.Children.Add(new TextBlock { Text = m.Name, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
        var line = string.Join("  ·  ", new[] { m.Subtitle }.Concat(m.Tags.Where(t => t.Kind is TagKind.Ability or TagKind.Warn).Take(4).Select(t => t.Text)).Where(x => !string.IsNullOrEmpty(x)));
        if (line.Length > 0) title.Children.Add(new TextBlock { Text = line, FontSize = 11, Foreground = Ui.Dim, TextTrimming = TextTrimming.CharacterEllipsis });
        return new DockPanel { Children = { dot.Dock(Dock.Left), right.Dock(Dock.Right), title } };
    }

    private static TextBlock Small(string text, string tip)
    {
        var t = new TextBlock { Text = text, FontSize = 11.5, Foreground = Ui.Dim };
        ToolTip.SetTip(t, tip);
        return t;
    }

    // ---- the one chosen, described ----

    private void ShowDetails()
    {
        if (_list.SelectedItem is ListBoxItem { Tag: string typed })
        {
            _details.Content = Ui.Column(8,
                new TextBlock { Text = typed, FontSize = 17, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                Ui.Text("A model the provider is told by this name. avamux knows nothing more about it.", "dim", 12.5));
            UseButton.IsEnabled = true;
            return;
        }
        if (_list.SelectedItem is not ListBoxItem { Tag: ModelInfo m })
        {
            _details.Content = Ui.Text(_items.Count == 0 ? "" : "Choose one on the left to see what it is.", "dim", 12.5);
            UseButton.IsEnabled = !_media && _source is not null && _items.Count == 0; // a provider that lists nothing: its default
            return;
        }
        UseButton.IsEnabled = true;
        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 14, 8) }; // clear of the scroll bar
        panel.Children.Add(new SelectableTextBlock { Text = m.Name, FontSize = 17, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (m.Subtitle is { Length: > 0 } sub) panel.Children.Add(new SelectableTextBlock { Text = sub, FontSize = 11.5, Foreground = Ui.Dim, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -6, 0, 0) });
        if (m.Tags.Count > 0)
        {
            var tags = new WrapPanel();
            foreach (var t in m.Tags)
            {
                var chip = Ui.Chip(t.Text, TagBrush(t.Kind), 11);
                chip.Margin = new Thickness(0, 0, 5, 5);
                chip.Padding = new Thickness(6, 1);
                if (t.Kind is TagKind.Off or TagKind.Attribute) ((TextBlock)chip.Child!).Foreground = Ui.Tk("textStrong");
                if (t.Tip is { } tip) ToolTip.SetTip(chip, tip);
                tags.Children.Add(chip);
            }
            panel.Children.Add(tags);
        }
        if (m.Description is { Length: > 0 } d) panel.Children.Add(new SelectableTextBlock { Text = d, FontSize = 12.5, TextWrapping = TextWrapping.Wrap });

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowSpacing = 6, ColumnSpacing = 12 };
        void Line(string label, Control value)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var row = grid.RowDefinitions.Count - 1;
            grid.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = Ui.Dim, VerticalAlignment = VerticalAlignment.Top }.At(row, 0));
            grid.Children.Add(value.At(row, 1));
        }
        TextBlock Value(string text, string? tip = null)
        {
            var t = new TextBlock { Text = text, FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
            if (tip is not null) ToolTip.SetTip(t, tip);
            return t;
        }
        if (m.Context is > 0)
            Line("Context", Value(ModelCatalog.Tokens(m.Context.Value) + " tokens" + (m.ContextMax is > 0 and var max ? $" (the model can take {ModelCatalog.Tokens(max)})" : ""),
                "How much of the conversation it keeps in mind at once."));
        if (m.Vram is { } vram)
            Line("Card", Ui.Column(2, Value(vram), new TextBlock { Text = m.VramDetail, FontSize = 11, Foreground = Ui.Dim, TextWrapping = TextWrapping.Wrap, IsVisible = m.VramDetail is not null }));
        if (m.Where.Length > 0) Line("Runs on", Value(m.Where));
        if (m.StateText is { } state || m.StartProfile is not null || m.StopWorkload is not null)
            Line("Now", StateControl(m));
        if (grid.RowDefinitions.Count > 0) panel.Children.Add(grid);

        if (m.Hints is { Length: > 0 } hints)
        {
            panel.Children.Add(Heading(_media ? "How to write for it" : "Good to know"));
            panel.Children.Add(new Border
            {
                Background = Ui.Tk("panel"), CornerRadius = Ui.R(4), Padding = new Thickness(10, 8), BorderBrush = Ui.Tk("lineSoft"), BorderThickness = new Thickness(1),
                Child = new SelectableTextBlock { Text = hints, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, LineHeight = 18 },
            });
        }
        if (_media && App.Services.Media.Preset(m.Id) is { Options.Count: > 0 } withOptions)
        {
            panel.Children.Add(Heading("Options"));
            var options = new StackPanel { Spacing = 6 };
            foreach (var o in withOptions.Options)
            {
                var memory = o.MemoryGb is { } need
                    ? $"about {need:0} GB of RAM and card together" + (_memory is { } free ? need <= free.FreeGb ? " · fits now" : " · more than is free now" : "")
                    : null;
                var runs = o.Profile.Length > 0 ? App.Services.Workloads.Profile(o.Profile)?.Name ?? o.Profile : null;
                options.Children.Add(Ui.Column(1,
                    new TextBlock { Text = o.Name.Length > 0 ? o.Name : MediaOptionLevels.Label(o.Id), FontSize = 12.5, FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = string.Join(" · ", new[] { o.Description.TrimEnd('.', ' '), memory, runs is null ? null : "runs on " + runs }.Where(x => !string.IsNullOrEmpty(x))),
                        FontSize = 11.5, Foreground = Ui.Dim, TextWrapping = TextWrapping.Wrap }));
            }
            if (_memory is { } now) options.Children.Add(new TextBlock { Text = $"Now: {now}. Auto picks the best that fits when the job starts.", FontSize = 11, Foreground = Ui.Dim, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(options);
        }
        if (m.Facts.Count > 0)
        {
            panel.Children.Add(Heading("Details"));
            var facts = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowSpacing = 4, ColumnSpacing = 12 };
            foreach (var (label, value) in m.Facts)
            {
                facts.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                var row = facts.RowDefinitions.Count - 1;
                facts.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Foreground = Ui.Dim }.At(row, 0));
                facts.Children.Add(new SelectableTextBlock { Text = value, FontSize = 11.5, TextWrapping = TextWrapping.Wrap }.At(row, 1));
            }
            panel.Children.Add(facts);
        }
        _details.Content = panel;
    }

    private static TextBlock Heading(string text) => new() { Text = text.ToUpperInvariant(), FontSize = 10.5, FontWeight = FontWeight.SemiBold, Foreground = Ui.Dim, Margin = new Thickness(0, 6, 0, -4) };

    private static IBrush TagBrush(string kind) => kind switch
    {
        TagKind.On => Ui.Tk("ok"), TagKind.Off => Ui.Tk("lineSoft"), TagKind.Ability => Ui.Tk("accent"), TagKind.Where => Ui.Tk("purple"), TagKind.Warn => Ui.Tk("warn"),
        _ => Ui.Tk("lineStrong"),
    };

    /// <summary>Whether it runs, with Start or Stop for the workload that serves it.</summary>
    private Control StateControl(ModelInfo m)
    {
        var text = new TextBlock { Text = m.StateText ?? "", FontSize = 12.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var row = new StackPanel { Spacing = 6, Children = { text } };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (m.StartProfile is { } id && App.Services.Workloads.Profile(id) is { } profile)
        {
            var start = new Button { Content = "Start it now", Padding = new Thickness(10, 3), FontSize = 12 };
            ToolTip.SetTip(start, $"Start {profile.Name} now (AI Workloads; it may stop what holds the card first). It starts by itself when the chat needs it, too.");
            start.Click += async (_, _) =>
            {
                start.IsEnabled = false;
                text.Text = $"Starting {profile.Name}…";
                try { await WorkloadsPage.StartProfileAsync(this, profile, askContext: false); }
                finally { await ReloadAsync(); }
            };
            buttons.Children.Add(start);
        }
        if (m.StopWorkload is { } workload)
        {
            var stop = new Button { Content = "Stop", Padding = new Thickness(10, 3), FontSize = 12 };
            ToolTip.SetTip(stop, "Stop its server (frees the card). A chat using it fails until it runs again.");
            stop.Click += async (_, _) =>
            {
                if (!await Ui.ConfirmAsync(this, "Stop it?", $"Stop {m.Name}? A chat using it stops getting replies until it runs again.", "Stop")) return;
                stop.IsEnabled = false;
                text.Text = "Stopping…";
                try { await App.Services.Workloads.ActAsync(workload, WorkloadActions.Stop); }
                catch (Exception ex) { Ui.Toast(this, "Could not stop it", ex.GetBaseException().Message); }
                finally { await ReloadAsync(); }
            };
            buttons.Children.Add(stop);
        }
        var workloads = Ui.Link("AI Workloads", () => { Close(); App.Services.Host.Navigate("workloads"); }, "See and manage every model server");
        workloads.FontSize = 12;
        if (m.StartProfile is not null || m.StopWorkload is not null) buttons.Children.Add(workloads);
        if (buttons.Children.Count > 0) row.Children.Add(buttons);
        return row;
    }

    // ---- choosing ----

    private void Use()
    {
        if (_source is not { } source) return;
        var model = _list.SelectedItem switch
        {
            ListBoxItem { Tag: ModelInfo m } => m.Id,
            ListBoxItem { Tag: string typed } => typed,
            _ => _media ? null : "",
        };
        if (model is null) return;
        Result = new Choice(_media, source, model, _effort);
        Close();
    }

    /// <summary>For tests: shows an agent's models or a mode's presets, as a click on it would.</summary>
    internal void ShowSource(bool media, string source)
    {
        var help = !media && source == HelpProvider.ProviderId;
        if (media != _media || help != _help) SwitchKind(media, help);
        _sources.SelectedItem = _sources.Items.OfType<ListBoxItem>().First(i => (string)i.Tag! == source);
    }

    /// <summary>For tests: whether the list is filled (not still being asked for).</summary>
    internal bool Loaded => !_busy;

    /// <summary>For tests: chooses one listed (by id or name; else types it in), and an effort, then Use.</summary>
    internal void Pick(string? model, string? effort = null)
    {
        if (model is not null)
        {
            var item = _list.Items.OfType<ListBoxItem>().FirstOrDefault(i => i.Tag is ModelInfo m && (m.Id == model || m.Name == model));
            if (item is null)
            {
                _search.Text = model;
                FillList(); // its own change is told a moment later
                item = _list.Items.OfType<ListBoxItem>().First(i => i.Tag is string);
            }
            _list.SelectedItem = item;
        }
        if (effort is not null) { _effort = effort.Length > 0 ? effort : null; RefreshEffort(); }
        Use();
    }

    /// <summary>For tests: what the list shows now.</summary>
    internal IReadOnlyList<ModelInfo> Listed => _list.Items.OfType<ListBoxItem>().Select(i => i.Tag).OfType<ModelInfo>().ToList();
    internal Control Details => (Control?)_details.Content ?? new Panel();
}
