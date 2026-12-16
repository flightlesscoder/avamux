namespace Avamux.Plugins;

/// <summary>
/// A section of a plugin's settings at the top level of Settings (<see cref="IPluginContext.AddSettingsSection"/>):
/// an entry of its own in the list on the left, after avamux's sections, for as long as the plugin is switched on.
/// </summary>
public sealed class PluginSettingsSection
{
    /// <summary>Unique within the plugin, lower case with dashes. Settings knows it as plugin.&lt;plugin id&gt;.&lt;this&gt;.</summary>
    public required string Id { get; init; }
    /// <summary>Its name in the list and its heading ("avim").</summary>
    public required string Title { get; init; }
    /// <summary>An icon name (as for pages) or SVG path data drawn in a 24x24 box.</summary>
    public string Icon { get; init; } = "";
    /// <summary>More words Settings' search finds it by (its title always does).</summary>
    public IReadOnlyList<string> Words { get; init; } = [];
    /// <summary>Builds its body: an Avalonia Control, on the UI thread, each time Settings shows it anew.</summary>
    public required Func<object> CreateView { get; init; }
}

/// <summary>
/// What would be lost if avamux quit now, from a plugin's quit check (<see cref="IPluginContext.AddQuitCheck"/>):
/// avamux asks once, with every plugin's answer and its own (AI servers still running), before it quits.
/// </summary>
/// <param name="Title">What it is about ("Unsaved changes in avim").</param>
/// <param name="Lines">What would be lost, one line each (file names).</param>
public sealed record PluginQuitCheck(string Title, IReadOnlyList<string> Lines)
{
    /// <summary>A button that shows it instead of quitting ("Show avim"), with what it does (on the UI thread).</summary>
    public string? ShowLabel { get; init; }
    public Func<Task>? Show { get; init; }
}

/// <summary>
/// For a control that wants keys avamux takes everywhere (an editor of its own, a game): implement it on the control
/// (or one around it), and avamux's own keys — F6 and Shift+F6 between regions, Shift+F10 and the Menu key, Ctrl+Tab —
/// are left to it while the keyboard is inside it and it wants them. The palette key and the boss key are never offered.
/// </summary>
public interface IKeyCapturingView
{
    /// <summary>Whether the control takes this key: a gesture as avamux writes them ("F6", "Shift+F6", "Ctrl+Tab", "Shift+F10", "Menu").</summary>
    bool WantsKey(string gesture);
}

/// <summary>Optional, on a plugin page's control: gives the keyboard to what the page is for when it is gone to from the keyboard.</summary>
public interface IPageFocus
{
    /// <summary>True when it took the keyboard; false leaves it to avamux (the page's first region).</summary>
    bool FocusDefault();
}

/// <summary>Optional, on a plugin page's control: what the page shows now, for the window's title ("avamux — avim — notes.md").</summary>
public interface IPageTitle
{
    string? PageDetail { get; }
    /// <summary>Raised on the UI thread when <see cref="PageDetail"/> changed.</summary>
    event Action? PageDetailChanged;
}
