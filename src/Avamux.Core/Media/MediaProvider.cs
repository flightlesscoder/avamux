using Avamux.Core.Logging;
using Avamux.Plugins;

namespace Avamux.Core.Media;

/// <summary>
/// Media chats: a chat in a media mode (image, video, speech, transcription, vision, receipts, music) rather than with
/// an agent. Each message is one job on the workload the chat's preset runs on; its files are the reply. It is not an
/// AI Chat provider people pick: avamux keeps one setup of it ("media"), and a media chat's model is its preset's id.
/// </summary>
public sealed class MediaProvider(AppServices app) : IAiProvider, IAiModelCapabilities
{
    public const string KindId = "media", ProviderId = "media";
    public string Kind => KindId;
    public string DisplayName => "Media";
    public string Description => "Pictures, video, speech, transcription, vision and receipts, on the workloads that serve them.";
    public AiCapabilities Capabilities { get; } = new() { Images = true };

    /// <summary>The presets, as a media chat's "models".</summary>
    public Task<IReadOnlyList<AiModel>> ListModelsAsync(AiProviderConfig config, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AiModel>>(app.Media.Presets.Select(p => new AiModel(p.Id, p.Name, Note: MediaModes.Get(p.Mode).Name)).ToList());

    /// <summary>Conversations (a mode a plugin runs as one): given their history, their replies editable, thinking shown.</summary>
    private static readonly AiCapabilities Conversation = new() { History = true, EditReplies = true, Thinking = true };

    public AiCapabilities CapabilitiesFor(AiProviderConfig config, string? model) =>
        ModeOf(model)?.Converse is not null ? Conversation : Capabilities;

    private MediaMode? ModeOf(string? preset) =>
        preset is { Length: > 0 } && app.Media.Preset(preset) is { } p ? MediaModes.Find(p.Mode) : null;

    public IAiSession StartSession(AiSessionOptions options) =>
        ModeOf(options.Model)?.Converse is { } converse ? converse(options) : new MediaSession(app, options);
}

internal sealed class MediaSession(AppServices app, AiSessionOptions options) : IAiSession
{
    private string _preset = options.Model ?? MediaModes.Image;
    /// <summary>The preset's option (Fast, Balanced, High quality, Auto …): a media chat's effort.</summary>
    private string _option = options.Effort ?? "";
    private CancellationTokenSource? _cts;
    private Task? _turn;

    public string? ProviderSessionId => null;
    public bool IsBusy => _turn is { IsCompleted: false };
    public event Action<AiEvent>? Event;

    private void Emit(AiEvent e) { try { Event?.Invoke(e); } catch (Exception ex) { Log.Error("media", "A chat event handler failed", ex); } }

    public Task SendAsync(AiUserMessage message, CancellationToken ct = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        return _turn = RunAsync(message, _cts.Token);
    }

    private async Task RunAsync(AiUserMessage message, CancellationToken ct)
    {
        Emit(new AiTurnStarted(null));
        try
        {
            var preset = app.Media.GetPreset(_preset.Length > 0 ? _preset : MediaModes.Image);
            // A preset of a mode that holds conversations, chosen after this chat began: it needs a session of its own.
            if (MediaModes.Find(preset.Mode)?.Converse is not null)
                throw new InvalidOperationException($"{preset.Name} holds a conversation: start a new chat for it.");
            var files = message.Attachments;
            // An edit without a picture of its own changes the last picture in the chat (the last one made, or attached).
            if (preset.Mode == MediaModes.Edit && !files.Any(f => f.IsImage) && LastPicture() is { } last) files = [last, .. files];
            // The option chosen (its workload and settings), and the image-to-video workload when a first frame is given.
            var choice = await app.Media.ResolveOptionAsync(preset, _option, preset.Mode == MediaModes.Video && files.Any(f => f.IsImage), ct);
            if (choice.Note is { } why) Emit(new AiProgress(why));
            preset = choice.Preset;
            var settings = app.Media.SettingsFor(preset, options.ChatId);
            // The chat can pick another workload than its preset's.
            if (settings.Remove("profile", out var profile) && profile.Length > 0) { preset = preset.Clone(); preset.Profile = profile; }
            var outDir = Path.Combine(options.StateDirectory ?? Path.Combine(Path.GetTempPath(), "avamux-media"), "media");
            var streamed = false;
            var result = await app.Media.RunAsync(new MediaRequest(preset, message.Text, files, settings, outDir), p =>
            {
                if (p.TextDelta is { } delta) { streamed = true; Emit(new AiTextDelta(delta)); }
                else Emit(new AiProgress(p.Text, p.Fraction));
            }, ct);
            Emit(new AiProgress(null));
            // Streamed text (vision, a chat model's transcript) is there already; the rest is said now.
            if (result.Text.Length > 0 && !streamed) Emit(new AiTextDelta(result.Text));
            if (result.Files.Count > 0) Emit(new AiFiles(result.Files));
            Emit(new AiStatus($"{preset.Name}{(choice.Option is { } o ? $" ({o.Name})" : "")} on {result.RanOn}"));
            Emit(new AiTurnFinished(true, "done"));
        }
        catch (OperationCanceledException)
        {
            Emit(new AiProgress(null));
            Emit(new AiError("Stopped."));
            Emit(new AiTurnFinished(false, "stopped"));
        }
        catch (Exception ex)
        {
            Emit(new AiProgress(null));
            Emit(new AiError(ex.Message));
            Emit(new AiTurnFinished(false, "failed"));
        }
    }

    private AiAttachment? LastPicture()
    {
        if (options.ChatId is not { } id || app.Ai.Chats.Find(id) is not { } chat) return null;
        foreach (var m in Enumerable.Reverse(Ai.ChatService.Thread(chat)))
            foreach (var a in Enumerable.Reverse(m.Attachments))
                if (a.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && File.Exists(a.Path)) return new AiAttachment(a.Path, a.MimeType, a.Name);
        return null;
    }

    public Task AbortAsync() { _cts?.Cancel(); return Task.CompletedTask; }
    public Task SetModelAsync(string model) { _preset = model; return Task.CompletedTask; }
    public Task SetEffortAsync(string effort) { _option = effort; return Task.CompletedTask; }
    public Task AnswerAsync(string requestId, AiAnswer answer) => Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        if (_turn is { } t) try { await t.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
    }
}
