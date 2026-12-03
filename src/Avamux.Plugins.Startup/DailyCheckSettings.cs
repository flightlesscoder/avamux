using Avalonia.Controls;
using Avalonia.Layout;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Startup;

/// <summary>Settings → Plugins → Startup: the daily check (off until switched on), the same switch as on the Snapshots tab.</summary>
internal sealed class DailyCheckSettings : UserControl
{
    public DailyCheckSettings(Look look, DailyCheck daily)
    {
        var toggle = look.Toggle(daily.State.Daily, "Once a day, take a snapshot and compare it with the latest; keep it only if something changed, and say what", on => daily.SetDaily(on));
        void Changed() => look.Context.Post(() => toggle.IsChecked = daily.State.Daily);
        AttachedToVisualTree += (_, _) => { daily.Changed += Changed; toggle.IsChecked = daily.State.Daily; };
        DetachedFromVisualTree += (_, _) => daily.Changed -= Changed;
        Content = look.Column(6,
            look.Row(10, toggle, look.Text("Check what starts at login every day: take a snapshot, keep it only when something changed, and say what", 12.5)
                .With(t => t.VerticalAlignment = VerticalAlignment.Center)),
            look.Text("Off unless you switch it on. Startup → Snapshots shows them, and `avamux startup daily on|off` switches it too.", 11.5, "dim"));
    }
}
