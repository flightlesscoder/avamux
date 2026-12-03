using Avalonia.Controls;
using Avamux.Core.Ai;

namespace Avamux.Views;

/// <summary>
/// Speaking from the window. Speech is off until wanted: the first time something is to be spoken, this asks to turn
/// it on (or says what is missing when the engine set is not set up), and does nothing if the answer is no.
/// </summary>
public static class SpeechUi
{
    private static SpeechService Speech => App.Services.Speech;

    /// <summary>Settings, narrowed to the Speech settings.</summary>
    public static void OpenSettings()
    {
        Ui.Main?.Navigate("settings");
        Ui.Main?.Page<SettingsPage>("settings")?.Find("speech.");
    }

    /// <summary>True when speech is on (switched on just now, if the user said so).</summary>
    public static async Task<bool> EnsureOnAsync(Control from)
    {
        if (Speech.Enabled && Speech.Configured) return true;
        var owner = Ui.Owner(from);
        var engine = Speech.Engine;
        if (!Speech.Configured)
        {
            var missing = string.Join("\n", Speech.Problems().Select(p => "• " + p));
            if (await Ui.ConfirmAsync(owner, $"{engine.Name} is not set up",
                    $"Speaking uses {engine.Name}, which is not set up yet:\n\n" + missing + "\n\nSet it up, or choose another engine, under Settings → Speech.", "Open Settings"))
                OpenSettings();
            return false;
        }
        var idle = App.Services.Config.Settings.Speech.Kokoro.IdleMinutes;
        var loads = engine.IsKokoro ? " It loads its model now" + (idle > 0 ? $" and unloads it after {idle:0.#} minutes without speaking" : "") + "." : "";
        if (!await Ui.ConfirmAsync(owner, "Turn on speech?",
                $"Speaking uses {engine.Name}, and speech is off. Turn it on?{loads} Switching it off under Settings → Speech stops it.", "Turn On"))
            return false;
        Ui.Try(from, () => App.Services.Config.Set("speech.enabled", System.Text.Json.Nodes.JsonValue.Create(true)), "Could not switch speech on");
        return Speech.Enabled;
    }

    /// <summary>Speaks text, or stops if it is what is being spoken (the same <paramref name="tag"/>).</summary>
    public static async Task ToggleAsync(Control from, string text, string tag)
    {
        if (Speech.State == SpeechState.Speaking && Speech.SpeakingTag == tag) { Speech.Stop(); return; }
        if (!await EnsureOnAsync(from)) return;
        var error = await Speech.SpeakAsync(text, tag);
        if (error is not null) Ui.Toast(from, "Could not speak", error);
    }
}
