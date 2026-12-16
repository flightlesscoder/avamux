using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avamux.Neovim;
using Avamux.Neovim.Grid;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Avim;

/// <summary>
/// The avim page: the Neovim view filling it, and a slim strip above it only when something is wrong (nvim not
/// found, exited, or its output was not msgpack), with Start Again and Settings.
/// </summary>
internal sealed class AvimPage : DockPanel, IPageVisibility, IPageFocus, IKeyCapturingView, IPageTitle, IDisposable
{
    private readonly AvimHost _host;
    private readonly Look _look;
    private readonly Border _strip;
    private readonly StackPanel _stripBody = new() { Spacing = 6 };
    private readonly Panel _viewHost = new();
    private NeovimSession? _watched;
    private bool _disposed;

    public AvimPage(AvimHost host, Look look)
    {
        _host = host;
        _look = look;
        _strip = new Border { Background = look.Brush("panel"), Padding = new Thickness(14, 10), IsVisible = false, Child = _stripBody };
        SetDock(_strip, Dock.Top);
        Children.Add(_strip);
        Children.Add(_viewHost);
        host.Page = this;
        host.StateChanged += Sync;
        var view = host.View;
        (view.Parent as Panel)?.Children.Remove(view);
        _viewHost.Children.Add(view);
        Sync();
    }

    public string? PageDetail { get; private set; }
    public event Action? PageDetailChanged;

    public void OnShown()
    {
        if (_disposed) return;
        if (_host.Session is null) _host.Start();
        FocusView();
    }

    public void OnHidden() { }

    public bool FocusDefault() => FocusView();

    public bool FocusView() => _host.View.Focus();

    public bool WantsKey(string gesture) => _host.WantsKey(gesture);

    /// <summary>Follows the session: its title, and the strip when it has ended.</summary>
    private void Sync()
    {
        if (_disposed) return;
        var s = _host.Session;
        if (!ReferenceEquals(s, _watched))
        {
            if (_watched is not null) _watched.Redrawn -= OnRedrawn;
            _watched = s;
            if (s is not null) s.Redrawn += OnRedrawn;
        }
        SetDetail(s?.Model.Title is { Length: > 0 } t ? t : null);
        _stripBody.Children.Clear();
        var end = s?.End;
        if (s is null || end is null) { _strip.IsVisible = false; return; }
        _strip.IsVisible = true;
        var tone = end.State == SessionState.Failed ? "error" : end.ExitCode is null or 0 ? "dim" : "warn";
        _stripBody.Children.Add(new DockPanel
        {
            Children =
            {
                Right(_look.Row(6,
                    _look.Button("Start Again", () => _ = _host.RestartAsync(), accent: true, tip: "Start Neovim again"),
                    _look.Button("Settings", () => _host.Context.Navigate("settings:avim"), tip: "avim's settings: which nvim, its arguments and config"))),
                _look.Text(end.Message, 13, tone, bold: true),
            },
        });
        if (end.CorruptOutput is { Length: > 0 } corrupt)
        {
            _stripBody.Children.Add(_look.Text("What came instead:", 12, "dim"));
            _stripBody.Children.Add(_look.Box(_look.Text(Trim(corrupt, 12), 12, mono: true)));
        }
        else if (end.ExitCode is not (null or 0) || end.State == SessionState.Failed)
        {
            if (end.Stderr.Count > 0) _stripBody.Children.Add(_look.Box(_look.Text(string.Join('\n', end.Stderr.TakeLast(12)), 12, mono: true)));
        }
    }

    private static Control Right(Control c)
    {
        SetDock(c, Dock.Right);
        c.VerticalAlignment = VerticalAlignment.Center;
        return c;
    }

    private static string Trim(string s, int lines) => string.Join('\n', s.Split('\n').Take(lines)).TrimEnd();

    private void OnRedrawn(ModelChanges changes)
    {
        if ((changes & ModelChanges.Title) != 0) SetDetail(_watched?.Model.Title);
    }

    private void SetDetail(string? detail)
    {
        if (detail == PageDetail) return;
        PageDetail = detail;
        PageDetailChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.StateChanged -= Sync;
        if (_watched is not null) _watched.Redrawn -= OnRedrawn;
        _viewHost.Children.Clear();
        if (ReferenceEquals(_host.Page, this)) _host.Page = null;
    }
}
