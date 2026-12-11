using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avamux.Core.Events;

namespace Avamux.Views;

/// <summary>
/// Importing an .ics file into Events: the events it holds, each with a box (ticked unless it was imported before),
/// when it happens, how it repeats, and what could not be carried over; Import adds the ticked ones.
/// </summary>
public sealed class CalendarImportWindow : AppWindow
{
    private readonly List<(CheckBox Box, IcsEvent Event)> _rows = [];
    private readonly Button _import = new() { MinWidth = 110, HorizontalContentAlignment = HorizontalAlignment.Center, Classes = { "accent" }, IsDefault = true };

    /// <summary>Reads the file and shows the window (or says there is nothing in it).</summary>
    public static async Task ShowAsync(string file)
    {
        var events = IcsImport.Read(await File.ReadAllTextAsync(file));
        if (events.Count == 0) { Ui.Toast(null, "No events in " + Path.GetFileName(file), "It has no events (VEVENT) that avamux can import."); return; }
        var window = new CalendarImportWindow(file, events);
        if (Ui.Main is { } main) { main.Activate(); window.Show(main); } else window.Show();
        window.Activate();
    }

    private CalendarImportWindow(string file, IReadOnlyList<IcsEvent> events)
    {
        Icon = AppIcon.Window;
        Title = PageTitle.Compose(null, "Import " + Path.GetFileName(file));
        Width = 640; Height = Math.Min(260 + events.Count * 64, 680); MinWidth = 480; MinHeight = 280;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CloseOnEscape = true;

        var known = App.Services.Events.Items.Where(i => i.Uid is not null).Select(i => i.Uid!).ToHashSet();
        var list = new StackPanel { Spacing = 10 };
        foreach (var e in events)
        {
            var item = e.Item;
            var before = item.Uid is not null && known.Contains(item.Uid);
            var box = new CheckBox { IsChecked = !before, VerticalAlignment = VerticalAlignment.Top };
            box.IsCheckedChanged += (_, _) => Update();
            var details = new StackPanel { Spacing = 2 };
            details.Children.Add(new TextBlock { Text = item.Title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
            details.Children.Add(Ui.Text(When(item) + (item.Location is { } loc ? " · " + loc : ""), "dim", 12.5));
            if (item.Recurrence.Freq != RecurrenceFreq.None) details.Children.Add(Ui.Text(RecurrenceCalculator.Describe(item.Recurrence), "dim", 12.5));
            if (before) details.Children.Add(Ui.Text("Imported before: it is in Events already.", "dim", 12.5));
            foreach (var note in e.Notes) details.Children.Add(new TextBlock { Text = note, Foreground = Ui.Tk("warn"), FontSize = 12, TextWrapping = TextWrapping.Wrap });
            list.Children.Add(new DockPanel { Children = { box.Dock(Dock.Left), details } });
            _rows.Add((box, e));
        }

        var all = new Button { Content = "All" };
        all.Click += (_, _) => { foreach (var r in _rows) r.Box.IsChecked = true; };
        var none = new Button { Content = "None" };
        none.Click += (_, _) => { foreach (var r in _rows) r.Box.IsChecked = false; };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancel.Click += (_, _) => Close();
        _import.Click += (_, _) => Import();

        Body = new DockPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                Ui.Text($"{events.Count} event{(events.Count == 1 ? "" : "s")} in {file}. Times are shown in this computer's time zone.", "dim", 12.5).Dock(Dock.Top),
                new DockPanel
                {
                    Margin = new Thickness(0, 12, 0, 0),
                    Children = { Ui.Row(6, all, none).Dock(Dock.Left), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, _import } } },
                }.Dock(Dock.Bottom),
                new ScrollViewer { Margin = new Thickness(0, 12, 0, 0), Content = list },
            },
        };
        Update();
    }

    private static string When(EventItem e)
    {
        if (e.AllDay)
            return e.Start.ToString("ddd yyyy-MM-dd") + (e.End is { } end && end.Date > e.Start.Date ? " → " + end.ToString("ddd yyyy-MM-dd") : "") + ", all day";
        var when = e.Start.ToString("ddd yyyy-MM-dd HH:mm");
        if (e.End is { } finish) when += " → " + (finish.Date == e.Start.Date ? finish.ToString("HH:mm") : finish.ToString("ddd yyyy-MM-dd HH:mm"));
        return when;
    }

    private void Update()
    {
        var n = _rows.Count(r => r.Box.IsChecked == true);
        _import.Content = n == 1 ? "Import 1 Event" : $"Import {n} Events";
        _import.IsEnabled = n > 0;
    }

    private void Import()
    {
        var added = 0;
        foreach (var (box, e) in _rows.Where(r => r.Box.IsChecked == true))
        {
            try { App.Services.Events.Add(e.Item); added++; }
            catch (ArgumentException ex) { Ui.Toast(this, "Could not import " + e.Item.Title, ex.Message); }
        }
        if (added == 0) return;
        App.Services.Host.Navigate("events");
        App.Services.Host.Activate();
        Ui.Toast(null, added == 1 ? "Imported 1 event" : $"Imported {added} events", "They are on the Events page.");
        Close();
    }
}
