using Avalonia.Controls;
using Avalonia.Threading;
using Avamux.Core.Editing;
using Avamux.Plugins;

namespace Avamux.Views;

/// <summary>
/// The message box can be another editor (Settings → Editors → AI Chat: avim). The text box stays, hidden, and keeps
/// the text, so drafts, prompt templates and sending work as before; Ctrl+Enter (or :AvamuxSend) in the editor sends.
/// </summary>
public sealed partial class ChatPage
{
    private readonly Border _inputHost = new() { Height = 150, IsVisible = false, BorderBrush = Ui.Line, BorderThickness = new Avalonia.Thickness(1), CornerRadius = Ui.R(6), ClipToBounds = true };
    private EditorSurface? _inputEditor;
    private bool _inputPulling, _inputPaused;

    /// <summary>Shows the editor Settings → Editors chooses for chats in place of the text box, or the box when that is the built-in one.</summary>
    private void UseInputEditor()
    {
        var chosen = App.Services.Editors.For(EditorPlaces.Chat)?.Id ?? EditorService.BuiltInId;
        if (chosen == EditorService.BuiltInId || _inputPaused) { DropInputEditor(); return; }
        if (_inputEditor is { } shown && shown.Editor.ProviderId == chosen) return;
        DropInputEditor();
        var surface = _inputEditor = new EditorSurface(new EditorRequest
        {
            Place = EditorPlaces.Chat, Text = _input.Text ?? "", FileType = "markdown", Title = "message",
            StartInsert = true, Actions = [EditorActions.Send],
        });
        if (surface.Editor.ProviderId == EditorService.BuiltInId) { DropInputEditor(); return; }
        surface.TextChanged += () =>
        {
            if (_inputEditor != surface || surface.Text == (_input.Text ?? "")) return;
            _inputPulling = true;
            try { _input.Text = surface.Text; }
            finally { _inputPulling = false; }
            // The draft is kept as it changes: :q needs no :w.
            surface.MarkSaved();
        };
        surface.ActionHandler = a =>
        {
            if (a.Name != EditorActions.Send) return false;
            if (_send.IsEnabled) _ = SendAsync();
            return true;
        };
        // :w has nothing to save (the draft is kept as it changes); quitting gives the text box back.
        surface.SaveRequested += _ => surface.MarkSaved();
        surface.CloseRequested += _ => Dispatcher.UIThread.Post(() =>
        {
            if (_inputEditor != surface) return;
            _inputPaused = true;
            DropInputEditor();
            _input.Focus();
        });
        // A failure: the surface itself carries on in the built-in editor; the text box does that better here.
        surface.EditorChanged += () => Dispatcher.UIThread.Post(() =>
        {
            if (_inputEditor != surface || surface.Editor.ProviderId != EditorService.BuiltInId) return;
            _inputPaused = true;
            DropInputEditor();
            Ui.Toast(this, "AI Chat", "The message editor stopped; carrying on in the message box. Nothing you typed was lost.");
        });
        _inputHost.Child = surface;
        _inputHost.IsVisible = true;
        _input.IsVisible = false;
    }

    private void DropInputEditor()
    {
        if (_inputEditor is not { } surface) return;
        _inputEditor = null;
        if (surface.Text != (_input.Text ?? "")) _input.Text = surface.Text;
        _inputHost.Child = null;
        _inputHost.IsVisible = false;
        _input.IsVisible = true;
        surface.Dispose();
    }

    /// <summary>Text put in the box (a draft, another chat, a template, sending emptied it) goes to the editor.</summary>
    private void PushToInputEditor()
    {
        if (_inputPulling || _inputEditor is not { } surface || surface.Text == (_input.Text ?? "")) return;
        surface.Text = _input.Text ?? "";
        surface.MarkSaved();
    }

    private bool FocusInput() => _inputEditor is { } surface ? surface.FocusEditor() : _input.Focus();
}
