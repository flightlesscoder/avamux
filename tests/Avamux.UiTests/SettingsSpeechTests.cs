using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avamux.Core.Ai;
using Avamux.Views;

namespace Avamux.UiTests;

/// <summary>Settings → Speech: the engines found here, and the voice list that follows the engine.</summary>
public sealed class SettingsSpeechTests
{
    private static ComboBox Row(Control page, string label) =>
        page.GetVisualDescendants().OfType<Grid>()
            .First(g => g.Children.OfType<StackPanel>().FirstOrDefault()?.Children.OfType<TextBlock>().FirstOrDefault()?.Text == label)
            .Children.OfType<ComboBox>().Single();

    private static List<string> Labels(ComboBox combo) => combo.Items.OfType<ComboBoxItem>().Select(i => (string)i.Content!).ToList();
    private static string? Selected(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Content as string;

    private static void Script(string dir, string name, string body)
    {
        var file = Path.Combine(dir, name);
        File.WriteAllText(file, "#!/bin/sh\n" + body);
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [AvaloniaFact]
    public void The_engines_found_here_are_offered_and_the_voice_follows_the_engine()
    {
        var bin = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "avamux-speech-bin-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        Script(bin, "espeak-ng", "printf 'Pty Language Age/Gender VoiceName File Other\\n 5 en-gb --/M English_(Great_Britain) gmw/en\\n 5 fr-fr --/M French gmw/fr\\n'\n");
        Script(bin, "flite", "echo 'Voices available: kal slt'\n");
        SpeechEngines.SearchPath = bin;
        try
        {
            using var h = new ChatHarness(c => c.Services.Config.Set("speech.voice", JsonValue.Create("bf_emma")));
            h.Services.Workloads.PutProfile(new Avamux.Core.Workloads.WorkloadProfile
            {
                Id = "chatter", Name = "Chatterbox", Kind = Avamux.Core.Workloads.WorkloadProfile.CommandKind, Command = "exec python speech-server.py", Url = "http://127.0.0.1:1",
                Capabilities = [Avamux.Core.Workloads.WorkloadCapabilities.Speech], Group = "",
            });
            var page = new SettingsPage();
            h.Window.Content = page;
            h.Settle(minMs: 300);

            var engine = Row(page, "Engine");
            Assert.Equal(["Kokoro  (not set up)", "eSpeak NG", "Flite", "Chatterbox  ·  AI Workloads"], Labels(engine));
            Assert.Equal("Kokoro  (not set up)", Selected(engine)); // the default
            var status = page.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text?.StartsWith("Found on this computer") == true);
            Assert.Contains("eSpeak NG, Flite", status.Text);
            Assert.Contains("Speech servers under AI Workloads: Chatterbox.", status.Text);
            Assert.Contains("speech.kokoro.python", status.Text); // what Kokoro still needs

            // Kokoro has no voices file yet, so the voice set is shown as it is.
            h.WaitFor(() => Selected(Row(page, "Voice")) == "bf_emma");

            // eSpeak has no bf_emma, so the voice goes back to eSpeak's own, and its voices are listed.
            engine.SelectedItem = engine.Items.OfType<ComboBoxItem>().First(i => (string)i.Content! == "eSpeak NG");
            h.WaitFor(() => h.Services.Config.Settings.Speech.Voice == "");
            Assert.Equal("espeak-ng", h.Services.Config.Settings.Speech.Engine);
            h.WaitFor(() => Labels(Row(page, "Voice")).Count == 3);
            var voice = Row(page, "Voice");
            Assert.Equal("eSpeak NG's own", Selected(voice));
            Assert.Contains("French (fr-fr)", Labels(voice));

            voice.SelectedItem = voice.Items.OfType<ComboBoxItem>().First(i => (string)i.Content! == "French (fr-fr)");
            h.WaitFor(() => h.Services.Config.Settings.Speech.Voice == "fr-fr");
            if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { Length: > 0 } dir)
            {
                page.Find("speech.");
                h.Settle(minMs: 400);
                h.Window.CaptureRenderedFrame()?.Save(Path.Combine(dir, "settings-speech.png"));
            }
        }
        finally { SpeechEngines.SearchPath = null; try { Directory.Delete(bin, true); } catch { } }
    }
}
