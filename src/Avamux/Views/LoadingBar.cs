using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Avamux.Views;

/// <summary>
/// The app's loading indicator: a thin bar, under a page's header or wherever the wait is, that runs while something
/// someone is waiting for is under way. It holds its line even when idle, so nothing below it jumps when it shows.
/// <see cref="Set"/> waits a moment before showing it, so work that is over quickly never flashes it; pass
/// <c>now</c> when there is nothing on screen yet (a page's first load).
/// </summary>
public sealed class LoadingBar : Decorator
{
    /// <summary>How long work runs before the bar shows.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(250);

    private readonly ProgressBar _bar = new() { Height = 3, MinHeight = 3, Minimum = 0, Maximum = 1, IsIndeterminate = true, IsVisible = false };
    /// <summary>Counts Set calls, so a wait that a later Set overtook does nothing when it ends.</summary>
    private int _turn;
    private bool _pending;

    public LoadingBar(Thickness margin = default)
    {
        Height = 3;
        Margin = margin;
        Child = _bar;
    }

    /// <summary>Whether the bar is showing now.</summary>
    public bool Showing => _bar.IsVisible;

    /// <summary>Work under way (shows after <see cref="Grace"/>, or at once with <paramref name="now"/>) or over (hides at once).</summary>
    public void Set(bool busy, bool now = false)
    {
        if (!busy || now) { _turn++; _pending = false; _bar.IsVisible = busy; return; }
        if (_bar.IsVisible || _pending) return;
        _pending = true;
        var turn = ++_turn;
        // A delay then a post (not a DispatcherTimer, which the headless test platform never fires).
        _ = Task.Delay(Grace).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
        {
            if (turn != _turn) return;
            _pending = false;
            _bar.IsVisible = true;
        }));
    }

    /// <summary>How far the work is, 0 to 1, when that is known; null runs the bar without a measure.</summary>
    public double? Fraction
    {
        set { _bar.IsIndeterminate = value is null; _bar.Value = value ?? 0; }
    }
}
