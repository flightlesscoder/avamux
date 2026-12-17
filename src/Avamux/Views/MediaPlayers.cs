using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avamux.Core;
using Avamux.Core.Logging;

namespace Avamux.Views;

/// <summary>
/// Playing what media chats make, inside the chat: audio in a row of its own (play, pause, a position to drag), video
/// as a picture of its first frame that opens a player. Audio plays through ffplay without a window, one file at a
/// time across avamux; web views cannot sit inside a scrolling list, so video gets its own window.
/// </summary>
public static class MediaPlayers
{
    // ---- audio ----

    private static Process? s_playing;
    private static string? s_file;
    private static double s_from;
    private static readonly Stopwatch s_clock = new();
    /// <summary>Raised when what plays changes (started, paused, ended), so every row can show it.</summary>
    private static event Action? Changed;

    private static double Position(string file) => s_file == file ? s_from + (s_clock.IsRunning ? s_clock.Elapsed.TotalSeconds : 0) : 0;
    private static bool Playing(string file) => s_file == file && s_playing is { HasExited: false };

    private static void Play(string file, double from)
    {
        Stop(keepPlace: false);
        var psi = new ProcessStartInfo("ffplay") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "-nodisp", "-autoexit", "-loglevel", "quiet", "-ss", from.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), file }) psi.ArgumentList.Add(a);
        try
        {
            var p = Process.Start(psi)!;
            p.EnableRaisingEvents = true;
            s_playing = p;
            s_file = file;
            s_from = from;
            s_clock.Restart();
            p.Exited += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (s_playing != p) return;
                s_clock.Stop();
                s_playing = null;
                s_from = 0; // played to the end (or stopped from outside): the next play starts again
                Changed?.Invoke();
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Warn("media", "ffplay did not start: " + ex.Message);
        }
        Changed?.Invoke();
    }

    /// <summary>Stops what plays; <paramref name="keepPlace"/> remembers where, so play goes on from there.</summary>
    public static void Stop(bool keepPlace = true)
    {
        if (s_playing is { } p)
        {
            var at = keepPlace && s_file is { } f ? Position(f) : 0;
            s_playing = null;
            s_clock.Stop();
            try { p.Kill(); } catch (InvalidOperationException) { }
            s_from = at;
        }
        Changed?.Invoke();
    }

    private static readonly Dictionary<string, double> s_lengths = [];

    /// <summary>How long it plays, from its header (WAV) or ffprobe.</summary>
    private static async Task<double> LengthAsync(string file)
    {
        lock (s_lengths) if (s_lengths.TryGetValue(file, out var known)) return known;
        double seconds = 0;
        try
        {
            if (file.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) seconds = Wav.Seconds(file);
            else
            {
                var r = await Shell.RunAsync("ffprobe", ["-v", "error", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", file], timeout: TimeSpan.FromSeconds(10));
                double.TryParse(r.Stdout.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out seconds);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.ComponentModel.Win32Exception) { }
        lock (s_lengths) s_lengths[file] = seconds;
        return seconds;
    }

    private static string Clock(double s) => TimeSpan.FromSeconds(Math.Max(0, s)) is var t && t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    /// <summary>A row that plays an audio file: play or pause, where it is (drag to move), how long, and the file.</summary>
    public static Control AudioRow(string file, string name)
    {
        var button = new Button { Padding = new Thickness(6), Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center };
        var icon = new PathIcon { Width = 16, Height = 16, Data = Icons.Play };
        button.Content = icon;
        var slider = new Slider { Minimum = 0, Maximum = 1, Width = 220, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0) };
        var time = new TextBlock { Foreground = Ui.Dim, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, MinWidth = 80 };
        double length = 0;
        var dragging = false;
        void Show()
        {
            var playing = Playing(file);
            icon.Data = playing ? Icons.Pause : Icons.Play;
            ToolTip.SetTip(button, playing ? "Pause" : "Play");
            if (!dragging) slider.Value = Math.Min(Position(file), slider.Maximum);
            time.Text = $"{Clock(Position(file))} / {Clock(length)}";
        }
        button.Click += (_, _) => { if (Playing(file)) Stop(); else Play(file, s_file == file ? s_from : 0); };
        slider.AddHandler(InputElement.PointerPressedEvent, (_, _) => dragging = true, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        slider.AddHandler(InputElement.PointerReleasedEvent, (_, _) =>
        {
            dragging = false;
            if (Playing(file)) Play(file, slider.Value);
            else { s_file = file; s_from = slider.Value; Show(); }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) => Show();
        var row = new Border
        {
            Background = Ui.Tk("bgDeep"), CornerRadius = Ui.R(8), Padding = new Thickness(6, 4), HorizontalAlignment = HorizontalAlignment.Left,
            Child = Ui.Row(2, button, slider, time,
                Ui.Apply(new TextBlock { Text = name, FontSize = 11.5, Foreground = Ui.Tk("faint"), VerticalAlignment = VerticalAlignment.Center, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis }, t => ToolTip.SetTip(t, file)),
                Ui.IconButton(Icons.FolderOpen, "Show it in the file manager", () => Shell.ShowInFolder(file)),
                Ui.IconButton(Icons.OpenInNew, "Open it in the system's player", () => Shell.Open(file))),
        };
        void OnChanged() => Show();
        row.AttachedToVisualTree += async (_, _) =>
        {
            Changed += OnChanged;
            timer.Start();
            length = await LengthAsync(file);
            slider.Maximum = Math.Max(0.1, length);
            Show();
        };
        row.DetachedFromVisualTree += (_, _) => { Changed -= OnChanged; timer.Stop(); };
        return row;
    }

    // ---- video ----

    /// <summary>A picture of its first frame (made with ffmpeg, kept), with a play mark; clicking plays it.</summary>
    public static Control VideoTile(string file, string name)
    {
        var holder = new Grid { Cursor = new Cursor(StandardCursorType.Hand), HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 220, MinHeight = 124 };
        var image = new Image { Stretch = Stretch.Uniform, MaxWidth = 480, MaxHeight = 300 };
        var mark = new Border
        {
            Width = 54, Height = 54, CornerRadius = new CornerRadius(27), Background = new SolidColorBrush(Colors.Black, 0.55),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = new PathIcon { Data = Icons.Play, Width = 22, Height = 22, Foreground = Brushes.White },
        };
        holder.Children.Add(new Border { Background = Ui.Tk("bgDeep"), CornerRadius = Ui.R(6), ClipToBounds = true, Child = image });
        holder.Children.Add(mark);
        ToolTip.SetTip(holder, $"Play {name}");
        holder.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left) PlayVideo(file, name); };
        holder.AttachedToVisualTree += async (_, _) =>
        {
            if (image.Source is not null) return;
            if (await ThumbnailAsync(file) is { } thumb)
                try { image.Source = new Bitmap(thumb); } catch (Exception ex) { Log.Warn("media", "A video's picture could not be shown: " + ex.Message); }
        };
        return Ui.Column(4, holder, Ui.Row(4,
            Ui.Apply(new TextBlock { Text = name, FontSize = 11.5, Foreground = Ui.Tk("faint"), VerticalAlignment = VerticalAlignment.Center }, t => ToolTip.SetTip(t, file)),
            Ui.IconButton(Icons.FolderOpen, "Show it in the file manager", () => Shell.ShowInFolder(file)),
            Ui.IconButton(Icons.OpenInNew, "Open it in the system's player", () => Shell.Open(file))));
    }

    private static async Task<string?> ThumbnailAsync(string file)
    {
        var dir = Path.Combine(App.Services.Paths.DataDir, "ai", "thumbnails");
        Directory.CreateDirectory(dir);
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(file + File.GetLastWriteTimeUtc(file).Ticks)))[..24];
        var thumb = Path.Combine(dir, key + ".png");
        if (File.Exists(thumb)) return thumb;
        try
        {
            var r = await Shell.RunAsync("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", "-i", file, "-frames:v", "1", "-vf", "scale=480:-2", thumb], timeout: TimeSpan.FromSeconds(30));
            return r.ExitCode == 0 && File.Exists(thumb) ? thumb : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    /// <summary>
    /// Plays a video: webm and mp4 in a window of avamux's (a web view's player, with its controls), anything else in
    /// ffplay's own window.
    /// </summary>
    public static void PlayVideo(string file, string name)
    {
        Stop();
        var ext = Path.GetExtension(file).ToLowerInvariant();
        if (ext is not (".webm" or ".mp4" or ".m4v"))
        {
            try { Process.Start(new ProcessStartInfo("ffplay") { ArgumentList = { "-autoexit", "-loglevel", "quiet", "-window_title", name, file }, UseShellExecute = false }); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { Shell.Open(file); }
            return;
        }
        // A page beside the video, so the player may read it (file pages read their own folder).
        var page = Path.Combine(Path.GetDirectoryName(file)!, ".play-" + Path.GetFileNameWithoutExtension(file) + ".html");
        var src = Uri.EscapeDataString(Path.GetFileName(file));
        File.WriteAllText(page, $"<!doctype html><html><body style=\"margin:0;background:#000\"><video src=\"{src}\" controls autoplay style=\"width:100vw;height:100vh;object-fit:contain\"></video></body></html>");
        var web = new NativeWebView { Source = new Uri(page) };
        web.EnvironmentRequested += (_, e) => WebViews.Configure(e);
        WebViews.FocusOnClick(web); // and the app's keys (the palette, Super+`) work over the video too
        var window = new AppWindow { Title = name, Width = 900, Height = 560, Content = web };
        window.Closed += (_, _) => { try { File.Delete(page); } catch (IOException) { } };
        window.Show();
    }
}
