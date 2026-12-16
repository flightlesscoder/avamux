using Avamux.Core;

namespace Avamux.Tests;

public class ChildEnvironmentTests
{
    [Fact]
    public void GTKs_fake_WAYLAND_DISPLAY_is_not_handed_to_programs_avamux_starts()
    {
        if (!OperatingSystem.IsLinux()) return;
        const string fake = "/proc/fake-display-to-prevent-wayland-initialization-by-gtk3";
        var real = ChildEnvironment.RealWaylandDisplay();
        Assert.False(ChildEnvironment.IsFakeWayland(real));

        var env = new Dictionary<string, string?> { ["WAYLAND_DISPLAY"] = fake, ["HOME"] = "/home/x" };
        ChildEnvironment.Repair(env);
        Assert.Equal(real, env.GetValueOrDefault("WAYLAND_DISPLAY"));
        Assert.Equal(real is not null, env.ContainsKey("WAYLAND_DISPLAY"));
        Assert.Equal("/home/x", env["HOME"]);

        var terminal = new Dictionary<string, string> { ["WAYLAND_DISPLAY"] = fake };
        ChildEnvironment.RepairValues(terminal);
        Assert.Equal(real, terminal.GetValueOrDefault("WAYLAND_DISPLAY"));

        // A real one is left alone.
        var fine = new Dictionary<string, string?> { ["WAYLAND_DISPLAY"] = "wayland-7" };
        ChildEnvironment.Repair(fine);
        Assert.Equal("wayland-7", fine["WAYLAND_DISPLAY"]);
    }
}
