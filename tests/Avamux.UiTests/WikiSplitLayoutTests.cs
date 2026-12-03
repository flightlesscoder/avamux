using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avamux.Views;

namespace Avamux.UiTests;

/// <summary>
/// The wiki's split layout: however the groups are split, closed and resized, they share the room between them, with
/// nothing left empty, nothing overlapping and nothing cut off, and every divider can be dragged.
/// </summary>
public sealed class WikiSplitLayoutTests
{
    private const double Tolerance = 1.5;

    private static void Pages(WikiHarness w)
    {
        w.Wiki.Write("Home", "# Home\n\nStart here.\n");
        w.Wiki.Write("Ideas", "# Ideas\n");
    }

    private static List<WikiGroup> Groups(WikiHarness h) => h.Page.Groups().ToList();

    private static Rect InPage(WikiHarness h, Visual v) =>
        new(v.TranslatePoint(default, h.Page)!.Value, v.Bounds.Size);

    private static List<GridSplitter> Dividers(WikiHarness h) =>
        h.Page.Workspace.GetVisualDescendants().OfType<GridSplitter>().Where(s => s.IsEffectivelyVisible).ToList();

    /// <summary>The groups and dividers tile the workspace exactly: each inside it, none overlapping, together filling it.</summary>
    private static void AssertTiled(WikiHarness h)
    {
        h.Settle();
        var space = InPage(h, h.Page.Workspace);
        var groups = Groups(h).Select(g => (Group: g, Rect: InPage(h, g))).ToList();
        var dividers = Dividers(h).Select(d => InPage(h, d)).ToList();
        foreach (var (g, r) in groups)
        {
            Assert.True(g.IsEffectivelyVisible, "a group is hidden");
            Assert.True(r.Width >= 160 - Tolerance && r.Height >= 90 - Tolerance, $"a group is squeezed to {r}");
            Assert.True(r.X >= space.X - Tolerance && r.Y >= space.Y - Tolerance && r.Right <= space.Right + Tolerance && r.Bottom <= space.Bottom + Tolerance,
                $"group at {r} is outside the workspace {space}");
        }
        var all = groups.Select(x => x.Rect).Concat(dividers).ToList();
        for (var i = 0; i < all.Count; i++)
            for (var j = i + 1; j < all.Count; j++)
            {
                var overlap = all[i].Intersect(all[j]);
                Assert.True(overlap.Width <= Tolerance || overlap.Height <= Tolerance, $"{all[i]} and {all[j]} overlap");
            }
        var area = all.Sum(r => r.Width * r.Height);
        Assert.True(Math.Abs(area - space.Width * space.Height) <= (space.Width + space.Height) * Tolerance * 2,
            $"groups and dividers cover {area:0} of the workspace's {space.Width * space.Height:0}: a part is left empty");
    }

    private static WikiGroup Active(WikiHarness h) => Groups(h).Single(g => h.Page.IsActive(g));

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Splitting_a_split_halves_it_and_leaves_nothing_empty(bool down)
    {
        using var h = new WikiHarness(Pages, open: "Home.md", width: 1400, height: 900);
        h.Page.SplitActive(down);
        AssertTiled(h);
        // The new group (the second half) is split again: halves of it.
        h.Page.SplitActive(down);
        AssertTiled(h);
        var sizes = Groups(h).Select(g => down ? g.Bounds.Height : g.Bounds.Width).ToList();
        Assert.Equal(3, sizes.Count);
        Assert.InRange(sizes[0] / (sizes[1] + sizes[2]), 0.95, 1.08);
        Assert.InRange(sizes[1] / sizes[2], 0.95, 1.05);
        // And the first group: its halves sit where it was.
        h.Page.Activate(Groups(h)[0]);
        h.Page.SplitActive(down);
        AssertTiled(h);
        Assert.Equal(4, Groups(h).Count);
    }

    [AvaloniaFact]
    public void Splits_across_and_down_mixed_and_closed_in_any_order_always_fill_the_room()
    {
        using var h = new WikiHarness(Pages, open: "Home.md", width: 1600, height: 1000);
        var random = new Random(7);
        for (var round = 0; round < 3; round++)
        {
            // Split groups chosen at random, either way, while there is room.
            for (var i = 0; i < 6; i++)
            {
                var groups = Groups(h);
                h.Page.Activate(groups[random.Next(groups.Count)]);
                var before = groups.Count;
                h.Page.SplitActive(random.Next(2) == 0);
                h.Settle();
                AssertTiled(h);
                Assert.InRange(Groups(h).Count, before, before + 1);
            }
            // Then close them down to one, again at random.
            while (Groups(h).Count > 1)
            {
                var groups = Groups(h);
                h.Page.Activate(groups[random.Next(groups.Count)]);
                h.Page.CloseTab();
                AssertTiled(h);
            }
        }
    }

    [AvaloniaFact]
    public void Splitting_side_by_side_stops_when_there_is_no_more_room_and_nothing_is_cut_off()
    {
        using var h = new WikiHarness(Pages, open: "Home.md", width: 1400, height: 900);
        // Split the last group right, again and again: each time it is halved, until a half would be too narrow.
        for (var i = 0; i < 10; i++)
        {
            h.Page.Activate(Groups(h)[^1]);
            h.Page.SplitActive(down: false);
            AssertTiled(h);
        }
        var count = Groups(h).Count;
        Assert.InRange(count, 3, 6);
        Assert.All(Groups(h), g => Assert.True(g.Bounds.Width >= 160 - Tolerance));
        // The same from the first group: groups already split keep their room.
        for (var i = 0; i < 4; i++)
        {
            h.Page.Activate(Groups(h)[0]);
            h.Page.SplitActive(down: false);
            AssertTiled(h);
        }
        // The window made narrower than the groups need: they keep their least widths (and the page clips), none overlap.
        h.Window.Width = 700;
        AssertNoOverlap(h);
    }

    private static void AssertNoOverlap(WikiHarness h)
    {
        h.Settle();
        var rects = Groups(h).Select(g => InPage(h, g)).ToList();
        for (var i = 0; i < rects.Count; i++)
            for (var j = i + 1; j < rects.Count; j++)
            {
                var overlap = rects[i].Intersect(rects[j]);
                Assert.True(overlap.Width <= Tolerance || overlap.Height <= Tolerance, $"{rects[i]} and {rects[j]} overlap");
            }
    }

    /// <summary>Drags a divider by <paramref name="by"/> along its direction with the mouse.</summary>
    private static void Drag(WikiHarness h, GridSplitter divider, double by)
    {
        var center = divider.TranslatePoint(new Point(divider.Bounds.Width / 2, divider.Bounds.Height / 2), h.Window)!.Value;
        var rows = divider.ResizeDirection == GridResizeDirection.Rows;
        var step = rows ? new Point(0, by / 4) : new Point(by / 4, 0);
        h.Window.MouseMove(center);
        h.Window.MouseDown(center, MouseButton.Left);
        var at = center;
        for (var i = 0; i < 4; i++) { at += step; h.Window.MouseMove(at); Dispatcher.UIThread.RunJobs(); }
        h.Window.MouseUp(at, MouseButton.Left);
        h.Settle();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dividers_can_be_dragged_and_where_they_are_let_go_is_kept(bool down)
    {
        using var h = new WikiHarness(Pages, open: "Home.md", width: 1400, height: 900);
        h.Page.SplitActive(down);
        h.Settle();
        var divider = Assert.Single(Dividers(h));
        // A divider is a strip across the whole split; one between groups above and below is styled as a line
        // across (App.axaml, which the test app does not load), not as a line down.
        var strip = InPage(h, divider);
        var space = InPage(h, h.Page.Workspace);
        Assert.Equal(down, divider.Classes.Contains("rows"));
        Assert.Equal(down ? space.Width : space.Height, down ? strip.Width : strip.Height, 1);

        double First() => down ? Groups(h)[0].Bounds.Height : Groups(h)[0].Bounds.Width;
        var before = First();
        Drag(h, divider, -120);
        Assert.InRange(First(), before - 125, before - 115);
        AssertTiled(h);
        var saved = h.Services.Ui.Data.WikiLayout!;
        Assert.InRange(saved.Ratio, 0.2, 0.47);

        // As far as it goes: the groups keep their least size.
        Drag(h, divider, -2000);
        Assert.InRange(First(), down ? 89 : 159, down ? 95 : 165);
        AssertTiled(h);
    }

    [AvaloniaFact]
    public void Dragging_an_outer_divider_never_cuts_off_the_groups_split_inside()
    {
        using var h = new WikiHarness(Pages, open: "Home.md", width: 1400, height: 900);
        h.Page.SplitActive(down: false);
        h.Page.SplitActive(down: false); // the right half split again
        h.Page.SplitActive(down: true);  // and its right half split down
        AssertTiled(h);
        var outer = Dividers(h).OrderBy(d => InPage(h, d).X).First(d => d.ResizeDirection == GridResizeDirection.Columns);
        Drag(h, outer, 3000);
        AssertTiled(h);
        Assert.All(Groups(h), g => Assert.True(g.Bounds.Width >= 160 - Tolerance, $"a group is {g.Bounds.Width} wide"));
        // Every divider still moves its groups, the inner ones too.
        foreach (var divider in Dividers(h))
        {
            var rects = Groups(h).Select(g => InPage(h, g)).ToList();
            Drag(h, divider, -40);
            AssertTiled(h);
            Assert.NotEqual(rects, Groups(h).Select(g => InPage(h, g)).ToList());
        }
    }

    [AvaloniaFact]
    public void The_keyboard_resizes_splits_and_evening_out_puts_every_divider_back_in_the_middle()
    {
        using var h = new WikiHarness(Pages, open: "Home.md", width: 1400, height: 900);
        h.Page.SplitActive(down: false);
        h.Page.SplitActive(down: true);
        h.Settle();
        var before = Active(h).Bounds.Height;
        Assert.True(h.Page.ResizeActive(0.1));
        h.Settle();
        // The new group is the lower half: growing it moves the divider up.
        Assert.True(Active(h).Bounds.Height > before + 40);
        AssertTiled(h);
        h.Page.EvenOutSplits();
        AssertTiled(h);
        var groups = Groups(h);
        Assert.Equal(groups[1].Bounds.Height, groups[2].Bounds.Height, 2);
    }

    [AvaloniaFact]
    public void A_layout_split_several_ways_comes_back_filling_the_room()
    {
        using (var h = new WikiHarness(Pages, open: "Home.md", width: 1400, height: 900))
        {
            h.Page.SplitActive(down: false);
            h.Page.SplitActive(down: false);
            h.Page.Activate(Groups(h)[0]);
            h.Page.SplitActive(down: true);
            AssertTiled(h);

            var again = new WikiPage();
            var window = new Window { Width = 1400, Height = 900, Content = again };
            window.Show();
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            try
            {
                Assert.Equal(4, again.Groups().Count());
                var space = new Rect(again.Workspace.TranslatePoint(default, again)!.Value, again.Workspace.Bounds.Size);
                var area = again.Groups().Sum(g => g.Bounds.Width * g.Bounds.Height)
                    + again.Workspace.GetVisualDescendants().OfType<GridSplitter>().Sum(d => d.Bounds.Width * d.Bounds.Height);
                Assert.InRange(area, space.Width * space.Height - 4000, space.Width * space.Height + 4000);
            }
            finally { window.Close(); }
        }
    }
}
