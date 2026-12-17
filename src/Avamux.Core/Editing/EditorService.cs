using Avamux.Core.Config;
using Avamux.Core.Logging;
using Avamux.Plugins;

namespace Avamux.Core.Editing;

/// <summary>
/// The editors places can use (Settings → Editors): avamux's own (registered by the UI as <see cref="BuiltInId"/>) and
/// those plugins add. <see cref="Create"/> picks the one the settings choose for a place, and falls back to the
/// built-in one when that one is not there or cannot make an editor.
/// </summary>
public sealed class EditorService
{
    public const string BuiltInId = "built-in";

    private readonly ConfigService _config;
    private readonly Func<IEnumerable<IEditorProvider>> _pluginProviders;
    private IEditorProvider? _builtIn;

    public EditorService(ConfigService config, Func<IEnumerable<IEditorProvider>> pluginProviders)
    {
        _config = config;
        _pluginProviders = pluginProviders;
    }

    /// <summary>avamux's own editor; the UI sets it at start (headless runs have none).</summary>
    public IEditorProvider? BuiltIn { get => _builtIn; set => _builtIn = value; }

    /// <summary>Every editor there is now: the built-in one first, then plugins'.</summary>
    public IReadOnlyList<IEditorProvider> Providers()
    {
        var list = new List<IEditorProvider>();
        if (_builtIn is not null) list.Add(_builtIn);
        list.AddRange(_pluginProviders());
        return list;
    }

    public IEditorProvider? Find(string id) =>
        Providers().FirstOrDefault(p => string.Equals(p.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The setting for <paramref name="place"/> (its own, else editor.default).</summary>
    public string ChosenFor(string place) => _config.Settings.Editor.For(place);

    /// <summary>The editor <paramref name="place"/> uses now: the chosen one when it is there, else the built-in one.</summary>
    public IEditorProvider? For(string place) => Find(ChosenFor(place)) ?? _builtIn;

    /// <summary>
    /// Makes an editor for <paramref name="request"/> with the provider the settings choose (or <paramref name="providerId"/>),
    /// falling back to the built-in one when that one is missing or fails. Call from the UI thread.
    /// </summary>
    public IEmbeddedEditor Create(EditorRequest request, string? providerId = null)
    {
        var wanted = providerId ?? ChosenFor(request.Place);
        var provider = Find(wanted);
        if (provider is null && !string.Equals(wanted, BuiltInId, StringComparison.OrdinalIgnoreCase))
            Log.Info("editor", $"No editor '{wanted}' (its plugin is off or not installed): {EditorPlaces.Describe(request.Place)} use the built-in editor.");
        if (provider is not null && !ReferenceEquals(provider, _builtIn))
        {
            try { return provider.Create(request); }
            catch (Exception ex) { Log.Warn("editor", $"{provider.Title} could not make an editor for {EditorPlaces.Describe(request.Place)}, using the built-in one: {ex.Message}"); }
        }
        return (_builtIn ?? throw new InvalidOperationException("avamux's editor needs the window (this is a headless run).")).Create(request);
    }
}
