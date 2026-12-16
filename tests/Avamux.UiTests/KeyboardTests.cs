using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avamux.Views;

namespace Avamux.UiTests;

/// <summary>Keys that work everywhere: the menu key, list keys, regions, leaving editors, tabs, the calendar, Esc, tooltips and names.</summary>
public sealed class KeyboardTests
{
    private static void Run() => Dispatcher.UIThread.RunJobs();

    private static (Window Window, ListBox List, List<string> Done) ListWindow()
    {
        AppKeys.Install();
        var done = new List<string>();
        var list = new ListBox { Height = 200 };
        foreach (var name in new[] { "Alpha", "Bravo", "Charlie", "Beta" })
            list.Items.Add(new ListBoxItem { Content = new TextBlock { Text = name }, Tag = name, ContextMenu = new ContextMenu { Items = { new MenuItem { Header = "Do " + name } } } });
        ListKeys.Attach(list, new ListActions
        {
            Selected = () => (list.SelectedItem as Control)?.Tag,
            Open = o => done.Add("open " + o), Delete = o => done.Add("delete " + o), Rename = o => done.Add("rename " + o),
            Toggle = o => done.Add("toggle " + o), ToggleLabel = "Star", Name = o => o as string,
        });
        var w = new Window { Width = 600, Height = 400, Content = new StackPanel { Children = { list } } };
        w.Show();
        list.SelectedIndex = 0;
        Run();
        (list.ContainerFromIndex(0) as Control)!.Focus(NavigationMethod.Tab);
        Run();
        return (w, list, done);
    }

    [AvaloniaFact]
    public void Lists_answer_Enter_Delete_F2_and_Space_and_typing_finds_an_entry()
    {
        var (w, list, done) = ListWindow();
        try
        {
            w.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            w.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
            w.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
            w.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            Run();
            Assert.Equal(["open Alpha", "delete Alpha", "rename Alpha", "toggle Alpha"], done);
            w.KeyTextInput("b");
            Run();
            Assert.Equal("Bravo", (list.SelectedItem as Control)?.Tag);
            w.KeyTextInput("b"); // the same letter again: the next one starting with it
            Run();
            Assert.Equal("Beta", (list.SelectedItem as Control)?.Tag);
            w.KeyTextInput("c");
            Run();
            Assert.Equal("Charlie", (list.SelectedItem as Control)?.Tag);
        }
        finally { w.Close(); }
    }

    [AvaloniaFact]
    public void Shift_F10_and_the_menu_key_open_the_menu_of_what_has_the_keyboard()
    {
        var (w, list, _) = ListWindow();
        try
        {
            var menu = (list.ContainerFromIndex(0) as Control)!.ContextMenu!;
            w.KeyPressQwerty(PhysicalKey.F10, RawInputModifiers.Shift);
            Run();
            Assert.True(menu.IsOpen);
            menu.Close();
            Run();
            w.KeyPressQwerty(PhysicalKey.ContextMenu, RawInputModifiers.None);
            Run();
            Assert.True(menu.IsOpen);
            menu.Close();
            Run();
            Assert.True(AppKeys.OpenMenu(list.ContainerFromIndex(0)));
            Assert.True(menu.IsOpen);
            menu.Close();
            Assert.False(AppKeys.OpenMenu(new Border()));
        }
        finally { w.Close(); }
    }

    [AvaloniaFact]
    public void F6_moves_between_regions_and_Shift_F6_back()
    {
        AppKeys.Install();
        var a = new TextBox { Name = "a" };
        var b = new ListBox { Items = { new ListBoxItem { Content = "one" }, new ListBoxItem { Content = "two" } }, Height = 80 };
        var c = new Button { Content = "c" };
        var w = new Window
        {
            Width = 600, Height = 400,
            Content = new StackPanel { Children = { Regions.Mark(new Border { Child = a, Height = 40 }, "Search"), Regions.Mark(b, "List"), Regions.Mark(new Border { Child = c, Height = 40 }, "Buttons") } },
        };
        w.Show();
        Run();
        try
        {
            a.Focus();
            w.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.None); Run();
            Assert.Same(b.ContainerFromIndex(0), w.FocusManager?.GetFocusedElement());
            w.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.None); Run();
            Assert.Same(c, w.FocusManager?.GetFocusedElement());
            w.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.None); Run();
            Assert.Same(a, w.FocusManager?.GetFocusedElement());
            w.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.Shift); Run();
            Assert.Same(c, w.FocusManager?.GetFocusedElement());
            Assert.Equal(["Search", "List", "Buttons"], Regions.In(w).Select(r => Regions.NameOf(r)));
        }
        finally { w.Close(); }
    }

    private sealed class Capturing : Border, Avamux.Plugins.IKeyCapturingView
    {
        public readonly List<string> Got = [];
        public Capturing() { Focusable = true; }
        public bool WantsKey(string gesture) => gesture is "F6" or "Ctrl+Tab";
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            Got.Add((e.KeyModifiers == KeyModifiers.Control ? "Ctrl+" : "") + e.Key);
            e.Handled = true;
        }
    }

    [AvaloniaFact]
    public void A_control_that_captures_keys_gets_F6_and_Ctrl_Tab_but_not_the_ones_it_leaves()
    {
        AppKeys.Install();
        var vim = new Capturing { Height = 100 };
        var other = new TextBox();
        var w = new Window
        {
            Width = 600, Height = 400,
            Content = new StackPanel { Children = { Regions.Mark(new Border { Child = vim }, "Editor"), Regions.Mark(new Border { Child = other, Height = 40 }, "Other") } },
        };
        w.Show();
        Run();
        try
        {
            vim.Focus();
            w.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.None); Run();
            w.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Control); Run();
            Assert.Same(vim, w.FocusManager?.GetFocusedElement());
            Assert.Equal(["F6", "Ctrl+Tab"], vim.Got);
            Assert.True(AppKeys.Captured(w, "F6"));
            Assert.False(AppKeys.Captured(w, "Shift+F6"));
            // Shift+F6 it does not want: avamux moves to the previous region.
            w.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.Shift); Run();
            Assert.Same(other, w.FocusManager?.GetFocusedElement());
            Assert.False(AppKeys.Captured(w, "F6"));
        }
        finally { w.Close(); }
    }

    [AvaloniaFact]
    public void Ctrl_Tab_leaves_an_editor_where_Tab_indents()
    {
        using var h = new WikiHarness(x => x.Wiki.Write("Home", "# Home\n"), open: "Home.md");
        AppKeys.Install();
        h.Editor.TextArea.Focus();
        h.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Control);
        h.Settle();
        var now = h.Window.FocusManager?.GetFocusedElement() as Visual;
        Assert.NotNull(now);
        Assert.DoesNotContain(h.Editor, now!.GetSelfAndVisualAncestors());
        Assert.Equal("# Home\n", h.Text); // no tab typed
    }

    [AvaloniaFact]
    public void Wiki_tabs_take_the_keyboard()
    {
        using var h = new WikiHarness(x => { x.Wiki.Write("Home", "# Home\n"); x.Wiki.Write("Ideas", "# Ideas\n"); x.Wiki.Write("Zebra", "# Z\n"); }, open: "Home.md");
        h.Page.OpenIn("Ideas.md", WikiPlace.NewTab);
        h.Settle();
        var strip = h.Page.GetVisualDescendants().OfType<StackPanel>().First(p => p.Children.Count == 2 && p.Children.All(c => c.Focusable && c is Border));
        strip.Children[0].Focus(NavigationMethod.Tab);
        h.Window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        h.Settle();
        Assert.True(strip.Children[1].IsFocused);
        h.Window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
        h.Settle();
        h.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        h.Settle();
        Assert.Equal("Home.md", h.Page.CurrentPath);

        h.Settle(minMs: 300);
        Assert.Equal("Home.md", h.Page.CurrentPath); // and it stays
    }

    [AvaloniaFact]
    public void The_explorer_moves_with_the_arrows_without_opening_and_opens_on_Enter()
    {
        using var h = new WikiHarness(x => { x.Wiki.Write("Home", "# Home\n"); x.Wiki.Write("Ideas", "# Ideas\n"); x.Wiki.Write("Zebra", "# Z\n"); }, open: "Home.md");
        var tree = h.Page.GetVisualDescendants().OfType<TreeView>().First();
        var item = tree.GetVisualDescendants().OfType<TreeViewItem>().First(i => (i.Tag as Avamux.Core.Wiki.WikiNode)?.Path == "Home.md");
        item.Focus(NavigationMethod.Tab);
        h.Window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
        h.Settle();
        Assert.Equal("Home.md", h.Page.CurrentPath);
        var selected = ((tree.SelectedItem as TreeViewItem)?.Tag as Avamux.Core.Wiki.WikiNode)?.Path;
        Assert.NotNull(selected);
        Assert.NotEqual("Home.md", selected);
        h.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        h.Settle();
        Assert.Equal(selected, h.Page.CurrentPath);
    }

    [AvaloniaFact]
    public void The_which_key_panel_shows_and_runs_the_keys_of_the_selected_entry()
    {
        using var h = new WikiHarness(x => { x.Wiki.Write("Home", "# Home\n"); x.Services.Config.Set("ui.whichKeyDelayMs", System.Text.Json.Nodes.JsonValue.Create(0)); }, open: "Home.md");
        var (w, list, done) = ListWindow();
        try
        {
            var panel = new WhichKeyWindow(new CommandContext(w, list.ContainerFromIndex(0)));
            panel.ShowOver(w);
            Run();
            Assert.Equal(["Enter", "Space", "F2", "Del", "Shift+F10"], panel.SelectionKeys);
            if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { } dir) panel.CaptureRenderedFrame()?.Save(Path.Combine(dir, "which-key-selection.png"));
            panel.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
            var until = DateTime.Now.AddSeconds(2);
            while (done.Count == 0 && DateTime.Now < until) { Run(); Thread.Sleep(20); }
            Assert.Equal(["rename Alpha"], done);
            Assert.False(panel.IsVisible);
        }
        finally { w.Close(); }
    }

    [AvaloniaFact]
    public void The_calendar_moves_by_day_and_week_from_the_keyboard()
    {
        using var h = new WikiHarness(x => x.Wiki.Write("Home", "# Home\n"), open: "Home.md");
        var page = new EventsPage();
        var w = new Window { Width = 1200, Height = 800, Content = page };
        w.Show();
        page.OnShown();
        h.Settle();
        try
        {
            var calendar = page.GetVisualDescendants().OfType<Control>().First(c => AutomationProperties.GetName(c) == "Calendar");
            var actions = ListKeys.Get(calendar)!;
            string Day() => actions.Name!(actions.Selected!()!)!;
            calendar.Focus(NavigationMethod.Tab);
            var start = (DateTime)actions.Selected!()!;
            w.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None); Run();
            Assert.Equal(start.AddDays(1).ToString("dddd d MMMM"), Day());
            w.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None); Run();
            Assert.Equal(start.AddDays(8).ToString("dddd d MMMM"), Day());
            w.KeyPressQwerty(PhysicalKey.Home, RawInputModifiers.None); Run();
            Assert.Equal(DateTime.Today.ToString("dddd d MMMM"), Day());
            Assert.True(calendar.IsFocused);
        }
        finally { w.Close(); }
    }

    [AvaloniaFact]
    public void Esc_closes_windows_that_ask_for_it_tooltips_show_on_keyboard_focus_and_icon_buttons_get_names()
    {
        AppKeys.Install();
        var plain = new AppWindow { Width = 300, Height = 200, CloseOnEscape = true, Content = new Button { Content = "x" } };
        plain.Show();
        Run();
        plain.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Run();
        Assert.False(plain.IsVisible);

        var first = new Button { Content = "first" };
        var icon = new Button { Content = new PathIcon { Data = Icons.Plus } };
        ToolTip.SetTip(icon, "Add a thing\nwith more words");
        var w = new Window { Width = 400, Height = 300, Content = new StackPanel { Children = { first, icon } } };
        w.Show();
        Run();
        try
        {
            Assert.Equal("Add a thing", AutomationProperties.GetName(icon));
            first.Focus();
            w.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Run();
            Assert.True(icon.IsFocused);
            Assert.True(ToolTip.GetIsOpen(icon));
            w.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Shift);
            Run();
            Assert.False(ToolTip.GetIsOpen(icon));
        }
        finally { w.Close(); }
    }

    [AvaloniaFact]
    public void The_navigation_bar_moves_without_opening_pages_and_opens_on_Enter()
    {
        using var h = new WikiHarness(x => x.Wiki.Write("Home", "# Home\n"), open: "Home.md");
        var main = new MainWindow();
        main.Show();
        h.Settle();
        try
        {
            Assert.Equal("terminals", main.CurrentPage);
            Assert.True(main.FocusNav());
            // Search, Today, Open, Settings.
            for (var i = 0; i < 4; i++) main.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
            Run();
            Assert.Equal("terminals", main.CurrentPage); // only the highlight moved
            var focused = main.FocusManager?.GetFocusedElement() as ListBoxItem;
            Assert.NotNull(focused);
            main.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            h.Settle();
            Assert.Equal("settings", focused!.Tag);
            Assert.Equal("settings", main.CurrentPage);
            Assert.Equal(AutomationProperties.GetName(focused), main.Destinations().First(d => d.Key == main.CurrentPage).Label);
        }
        finally { main.Close(); }
    }
    [AvaloniaFact]
    public void Going_to_a_page_gives_the_keyboard_to_what_the_page_is_for()
    {
        using var h = new WikiHarness(x => x.Wiki.Write("Home", "# Home\n"), open: "Home.md");
        var main = new MainWindow();
        main.Show();
        main.Activate();
        h.Settle();
        try
        {
            // What which-key's g does: show the page, then give it the keyboard.
            IInputElement? GoTo(string page)
            {
                main.Navigate(page);
                main.FocusPage();
                h.Settle();
                return main.FocusManager?.GetFocusedElement();
            }
            T Inside<T>(IInputElement? e, string page) where T : Control
            {
                var c = Assert.IsAssignableFrom<T>(e);
                Assert.Contains(main.Page<Control>(page)!, c.GetVisualAncestors());
                return c;
            }
            Inside<AvaloniaEdit.Editing.TextArea>(GoTo("interactive"), "interactive");
            Inside<TextBox>(GoTo("chat"), "chat");
            Inside<TextBox>(GoTo("search"), "search");
            Inside<TextBox>(GoTo("settings"), "settings");
            Inside<AvaloniaEdit.Editing.TextArea>(GoTo("wiki"), "wiki");
            // Pages without a choice of their own: their first region (the calendar), or the first thing in them.
            Assert.Equal("Calendar", Regions.NameOf(Inside<Control>(GoTo("events"), "events")));
            Inside<Control>(GoTo("logs"), "logs");
        }
        finally { main.Close(); }
    }
}
