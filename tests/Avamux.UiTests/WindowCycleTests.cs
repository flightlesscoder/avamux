using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avamux.Core;
using Avamux.Views;

namespace Avamux.UiTests;

/// <summary>Meta+` (Cmd+` on macOS) steps through avamux's windows wherever the keyboard is, unless ui.windowCycleKeys is off.</summary>
public sealed class WindowCycleTests
{
    [AvaloniaFact]
    public void Meta_grave_brings_the_next_window_forward_and_Shift_the_previous_one()
    {
        var root = Path.Combine(Path.GetTempPath(), "avamux-cycle-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, "home"));
        var services = new AppServices(new AppPaths(Path.Combine(root, "data"), Path.Combine(root, "home"), root));
        typeof(App).GetProperty(nameof(App.Services))!.SetValue(null, services);
        var box = new TextBox();
        var windows = new[]
        {
            new Window { Title = "avamux — Terminals", Content = box },
            new Window { Title = "avamux — Wiki — Home.md" },
            new Window { Title = "avamux — Repositories" },
        };
        var helper = new Window { Title = "helper", ShowInTaskbar = false };
        AppWindows.OpenWindows = () => [.. windows, helper];
        AppWindows.Install();
        try
        {
            foreach (var w in windows) w.Show();
            helper.Show();
            Assert.Equal(["Terminals", "Wiki — Home.md", "Repositories"], AppWindows.List().Select(AppWindows.Name));

            windows[0].Activate();
            box.Focus();
            Dispatcher.UIThread.RunJobs();
            windows[0].KeyPressQwerty(PhysicalKey.Backquote, RawInputModifiers.Meta);
            Dispatcher.UIThread.RunJobs();
            Assert.True(windows[1].IsActive);
            Assert.True(string.IsNullOrEmpty(box.Text)); // the key went nowhere else

            // A minimised window is passed over, as the Mac's Cmd+` does.
            windows[2].WindowState = WindowState.Minimized;
            windows[1].KeyPressQwerty(PhysicalKey.Backquote, RawInputModifiers.Meta);
            Dispatcher.UIThread.RunJobs();
            Assert.True(windows[0].IsActive);

            windows[2].WindowState = WindowState.Normal;
            windows[0].KeyPressQwerty(PhysicalKey.Backquote, RawInputModifiers.Meta | RawInputModifiers.Shift);
            Dispatcher.UIThread.RunJobs();
            Assert.True(windows[2].IsActive);

            // Off: the key is left to what has the keyboard.
            services.Config.Set("ui.windowCycleKeys", System.Text.Json.Nodes.JsonValue.Create(false));
            Assert.False(AppWindows.CycleKeysOn);
            windows[0].Activate();
            Dispatcher.UIThread.RunJobs();
            windows[0].KeyPressQwerty(PhysicalKey.Backquote, RawInputModifiers.Meta);
            Dispatcher.UIThread.RunJobs();
            Assert.True(windows[0].IsActive);
        }
        finally
        {
            AppWindows.OpenWindows = null;
            foreach (var w in windows) w.Close();
            helper.Close();
            try { services.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3)); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Theory]
    [InlineData(Key.OemTilde, "`", KeyModifiers.Meta, true, false)]
    [InlineData(Key.OemTilde, "~", KeyModifiers.Meta | KeyModifiers.Shift, true, true)]
    [InlineData(Key.OemTilde, "`", KeyModifiers.Control, false, false)]
    [InlineData(Key.OemTilde, "`", KeyModifiers.Meta | KeyModifiers.Alt, false, false)]
    [InlineData(Key.OemTilde, "`", KeyModifiers.None, false, false)]
    [InlineData(Key.A, "a", KeyModifiers.Meta, false, false)]
    // A layout where the key left of 1 is something else, but ` is typed elsewhere.
    [InlineData(Key.Oem8, "`", KeyModifiers.Meta, true, false)]
    public void Which_keys_step(Key key, string symbol, KeyModifiers mods, bool steps, bool back)
    {
        Assert.Equal(steps, AppWindows.IsCycleKey(key, symbol, mods, out var b));
        if (steps) Assert.Equal(back, b);
    }

    [Theory]
    [InlineData("grave", 1u << 26, true, false)]           // Super
    [InlineData("grave", 1u << 6, true, false)]            // Mod4, as X11 reports Super
    [InlineData("asciitilde", (1u << 26) | 1, true, true)] // Super+Shift
    [InlineData("dead_grave", 1u << 26, true, false)]      // layouts where ` is a dead key
    [InlineData("grave", (1u << 26) | 4, false, false)]    // Super+Ctrl
    [InlineData("grave", 0u, false, false)]
    [InlineData("a", 1u << 26, false, false)]
    public void Which_web_view_keys_step(string name, uint state, bool steps, bool back)
    {
        Assert.Equal(steps, AppWindows.IsCycleKey(name, state, out var b));
        if (steps) Assert.Equal(back, b);
    }
}
