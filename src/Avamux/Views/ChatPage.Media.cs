using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avamux.Core.Ai;
using Avamux.Core.Media;
using Avamux.Core.Workloads;

namespace Avamux.Views;

/// <summary>
/// Media chats in the chat page: the Agent | Media switch, the mode or preset (in the model dropdown, which lists
/// presets for a media chat), and the chat's own settings for its mode.
/// </summary>
public sealed partial class ChatPage
{
    private readonly ToggleButton _agentKind = new() { Content = "Agent", Padding = new Thickness(10, 3), FontSize = 12.5, CornerRadius = new CornerRadius(4, 0, 0, 4) };
    private readonly ToggleButton _mediaKind = new() { Content = "Media", Padding = new Thickness(10, 3), FontSize = 12.5, CornerRadius = new CornerRadius(0, 4, 4, 0) };
    private readonly StackPanel _kindSwitch = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _mediaButton = Ui.IconButton(Icons.Cog, "This chat's settings for its mode: size, steps, voice, the workload it runs on…", () => { }, "Settings");
    private readonly Dictionary<string, string> _pendingMedia = [];
    private string? _lastAgent;
    private bool _mediaDraft;

    /// <summary>Whether the chat shown (or the one the next message starts) is a media chat.</summary>
    private bool MediaChat => Current is { } c ? c.ProviderId == MediaProvider.ProviderId : _mediaDraft;

    private MediaPreset? CurrentPreset =>
        MediaChat ? App.Services.Media.Preset(Current?.Model is { Length: > 0 } m ? m : _pendingModel ?? MediaModes.Image) ?? App.Services.Media.Preset(MediaModes.Image) : null;

    private string? MediaPlaceholder => CurrentPreset is { } p ? MediaModes.Get(p.Mode).Placeholder : null;

    private void BuildMediaControls()
    {
        _kindSwitch.Children.Add(_agentKind);
        _kindSwitch.Children.Add(_mediaKind);
        ToolTip.SetTip(_agentKind, "A conversation with an agent: Claude Code, pi, avamux …");
        ToolTip.SetTip(_mediaKind, "Media: pictures, video, speech, transcription, vision, receipts — on the workloads that serve them");
        _agentKind.Click += (_, _) =>
        {
            if (!MediaChat) { _agentKind.IsChecked = true; return; }
            var agent = _lastAgent is { } last && Ai.Config(last) is not null ? last : Ai.Providers.FirstOrDefault()?.Id;
            if (agent is not null) Later(() => ConfigureAsync(provider: agent, model: ""));
        };
        _mediaKind.Click += (_, _) =>
        {
            if (MediaChat) { _mediaKind.IsChecked = true; return; }
            Later(() => ConfigureAsync(provider: MediaProvider.ProviderId, model: MediaModes.Image));
        };
        var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        flyout.Opening += (_, _) => flyout.Content = MediaSettingsPanel();
        _mediaButton.Flyout = flyout;
        _mediaButton.IsVisible = false;
    }

    private void RefreshMediaControls(AiChat? chat, bool media, string model)
    {
        if (chat is null) _mediaDraft = media;
        _agentKind.IsChecked = !media;
        _mediaKind.IsChecked = media;
        // A chat keeps its kind: the switch is for the chat the next message starts.
        _kindSwitch.IsEnabled = chat is null;
        _kindSwitch.IsVisible = _only is null;
        if (media)
        {
            _provider.IsVisible = false;
            _effort.IsVisible = false;
            _tools.IsVisible = false;
            _folder.IsVisible = false;
        }
        else
        {
            _provider.IsVisible = _only is null;
            _folder.IsVisible = _only is null;
        }
        _mediaButton.IsVisible = media && _only is null;
        ToolTip.SetTip(_model, media ? "The mode, or a preset of it (a mode with its own settings and workload)" : "Model: pick one or type its name");
        RefreshBusy();
    }

    private string MediaEmptyText()
    {
        if (CurrentPreset is not { } p) return "";
        var mode = MediaModes.Get(p.Mode);
        var on = p.Profile.Length > 0 ? App.Services.Workloads.Profile(p.Profile)?.Name ?? p.Profile
            : App.Services.Workloads.ProfilesFor(mode.Capability).FirstOrDefault()?.Name
              ?? (p.Mode == MediaModes.Speech ? "Kokoro" : null);
        return $"{p.Name}: {mode.Description}\n" + (on is null
            ? $"Nothing here serves {mode.Name.ToLowerInvariant()} yet: add an AI Workloads profile that does (AI Workloads → Profiles)."
            : $"It runs on {on}, started when it is needed.");
    }

    private string? MediaValue(string key) => Current is { } c ? c.MediaSettings.GetValueOrDefault(key) : _pendingMedia.GetValueOrDefault(key);

    private void SetMedia(string key, string? value)
    {
        if (_chatId is { } id) Chats.SetMediaSetting(id, key, value);
        else if (string.IsNullOrWhiteSpace(value)) _pendingMedia.Remove(key);
        else _pendingMedia[key] = value.Trim();
        if (key == "profile" && _chatId is null) UpdateEmpty();
    }

    /// <summary>The chat's settings for its mode, each over the preset's: the workload, then the mode's own (size, steps, voice …).</summary>
    private Control MediaSettingsPanel()
    {
        if (CurrentPreset is not { } preset) return new TextBlock { Text = "Not a media chat." };
        var mode = MediaModes.Get(preset.Mode);
        var panel = new StackPanel { Spacing = 8, Width = 360, Margin = new Thickness(4) };
        panel.Children.Add(Ui.Apply(Ui.Text($"{preset.Name} · {mode.Name}"), t => t.FontWeight = Avalonia.Media.FontWeight.SemiBold));
        if (preset.Description.Length > 0 && preset.Description != mode.Description) panel.Children.Add(Ui.Text(preset.Description, "dim", 12));

        var workloads = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        var named = preset.Profile.Length > 0 ? App.Services.Workloads.Profile(preset.Profile)?.Name ?? preset.Profile : null;
        workloads.Items.Add(new ComboBoxItem { Content = named is null ? "The best for the mode" : $"The preset's ({named})", Tag = "" });
        if (mode.Id == MediaModes.Speech) workloads.Items.Add(new ComboBoxItem { Content = "Kokoro (avamux's own voice)", Tag = MediaService.Kokoro });
        foreach (var p in App.Services.Workloads.ProfilesFor(mode.Capability))
            workloads.Items.Add(new ComboBoxItem { Content = p.Name + (p.ImportedFrom is { } from ? $" ({from})" : ""), Tag = p.Id });
        workloads.SelectedItem = workloads.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == (MediaValue("profile") ?? "")) ?? workloads.Items[0];
        workloads.SelectionChanged += (_, _) => { if (workloads.SelectedItem is ComboBoxItem { Tag: string id }) SetMedia("profile", id); };
        panel.Children.Add(Ui.Field("Runs on", workloads));

        // Where it runs, when another machine can run it too.
        if (App.Services.Media.Runners.Items.FirstOrDefault() is { } runner)
        {
            var where = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            var dflt = App.Services.Config.Settings.Ai.Placement;
            where.Items.Add(new ComboBoxItem { Content = $"As avamux is set ({Placement.Label(Placement.Parse(dflt), runner.Name)})", Tag = "" });
            foreach (var p in Placement.All) where.Items.Add(new ComboBoxItem { Content = Placement.Label(p, runner.Name), Tag = p });
            where.SelectedItem = where.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == (MediaValue("placement") ?? "")) ?? where.Items[0];
            where.SelectionChanged += (_, _) => { if (where.SelectedItem is ComboBoxItem { Tag: string v }) SetMedia("placement", v); };
            panel.Children.Add(Ui.Field("Where", where, $"This PC or {runner.Name}: when this PC's card is busy (a game, another job), \"first\" goes to the other."));
        }

        foreach (var setting in mode.Settings)
        {
            var own = MediaValue(setting.Key);
            var inherited = preset.Settings.GetValueOrDefault(setting.Key) is { Length: > 0 } pv ? $"the preset's: {pv}" : setting.Default.Length > 0 ? $"default: {setting.Default}" : "its own default";
            Control editor;
            if (setting.Choices is { Count: > 0 } choices)
            {
                var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
                combo.Items.Add(new ComboBoxItem { Content = $"As set ({inherited})", Tag = "" });
                foreach (var c in choices) combo.Items.Add(new ComboBoxItem { Content = c, Tag = c });
                if (own is not null && !choices.Contains(own)) combo.Items.Add(new ComboBoxItem { Content = own, Tag = own });
                combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == (own ?? "")) ?? combo.Items[0];
                var key = setting.Key;
                combo.SelectionChanged += (_, _) => { if (combo.SelectedItem is ComboBoxItem { Tag: string v }) SetMedia(key, v); };
                editor = combo;
            }
            else
            {
                var box = new TextBox { Text = own ?? "", PlaceholderText = inherited, AcceptsReturn = setting.Key == "lyrics", MinHeight = setting.Key == "lyrics" ? 70 : 0 };
                var key = setting.Key;
                box.TextChanged += (_, _) => SetMedia(key, box.Text);
                editor = box;
            }
            panel.Children.Add(Ui.Field(setting.Name, editor, setting.Help.Length > 0 ? setting.Help : null));
        }
        panel.Children.Add(Ui.Row(6, Ui.Apply(new Button { Content = "Save as a preset…", Padding = new Thickness(10, 4) }, b => b.Click += (_, _) => _ = SavePresetAsync(preset))));
        return new ScrollViewer { MaxHeight = 560, Content = panel };
    }

    /// <summary>The chat's preset with its settings on top, kept as a preset of the user's (and the chat moves to it).</summary>
    private async Task SavePresetAsync(MediaPreset preset)
    {
        var name = await Ui.PromptAsync(Ui.Owner(this), "Save as a preset", "Its name", preset.From is null ? preset.Name : $"{preset.Name} (mine)");
        if (string.IsNullOrWhiteSpace(name)) return;
        var settings = new Dictionary<string, string>(preset.Settings);
        foreach (var (k, v) in Current?.MediaSettings ?? _pendingMedia) settings[k] = v;
        var profile = settings.Remove("profile", out var p) ? p : preset.Profile;
        try
        {
            var saved = App.Services.Media.SavePreset(new MediaPreset
            {
                Name = name.Trim(), Mode = preset.Mode, Description = preset.Description, Profile = profile, Settings = settings,
                SystemPrompt = preset.SystemPrompt, PromptHelper = preset.PromptHelper,
            });
            // The chat's own settings are now the preset's.
            foreach (var key in (Current?.MediaSettings ?? _pendingMedia).Keys.ToList()) SetMedia(key, null);
            await ConfigureAsync(model: saved.Id);
            _modelsOf = null; // the list of presets changed
            RefreshHeader();
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException) { Ui.Toast(this, "Could not save the preset", ex.Message); }
    }
}
