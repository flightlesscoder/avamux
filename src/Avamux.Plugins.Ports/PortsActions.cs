using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avamux.Plugins.Shared;

namespace Avamux.Plugins.Ports;

/// <summary>What can be done with a row, from the page and from its details window.</summary>
internal sealed class PortsActions(Look look, PortCatalog catalog)
{
    private Dictionary<(string Proto, int Port), string>? _containers;
    private DateTime _containersRead;

    /// <summary>Raised after something was killed or stopped, so the list is read again.</summary>
    public event Action? Changed;

    private IPluginContext Context => look.Context;

    /// <summary>The rows, with the containers behind container engines' port proxies named.</summary>
    public async Task<List<PortRow>> ReadAsync(bool connections, bool listening = true)
    {
        var rows = await catalog.ReadAsync(connections, listening);
        if (rows.Any(r => Lookup.IsContainerProxy(r.ProcessName)))
        {
            // podman ps takes a moment: read again only every half minute.
            if (_containers is null || DateTime.Now - _containersRead > TimeSpan.FromSeconds(30))
            {
                _containers = await Lookup.ContainerPortsAsync();
                _containersRead = DateTime.Now;
            }
            foreach (var r in rows.Where(r => r.Listening && Lookup.IsContainerProxy(r.ProcessName)))
                r.Container = _containers.GetValueOrDefault((r.Proto, r.Port));
        }
        return rows;
    }

    /// <summary>The row's whole story: the process, its parents, its service and package.</summary>
    public async Task<(string Text, ProcessInfo? Process)> DescribeAsync(PortRow row, IReadOnlyList<PortRow> all)
    {
        var p = row.Pid is { } pid ? await catalog.Source.ProcessAsync(pid) : null;
        var parents = p is null ? [] : await Lookup.AncestorsAsync(catalog.Source, p);
        var unit = Lookup.IsService(p?.Unit) && !OperatingSystem.IsMacOS() ? await Lookup.UnitAsync(p!.Unit!, p.UserUnit) : null;
        var package = await Lookup.PackageOfAsync(p?.Exe);
        return (Lookup.Describe(row, p, parents, unit, package, all), p);
    }

    public void OpenInBrowser(PortRow r) => Proc.Open($"http://localhost:{r.Port}/");

    public void SearchWeb(PortRow r)
    {
        var what = r.Listening ? $"port {r.Port} {r.Proto} {r.Who}" : r.Who;
        Proc.Open("https://duckduckgo.com/?q=" + Uri.EscapeDataString(what + (OperatingSystem.IsMacOS() ? " macOS" : " Linux")));
    }

    public async Task CopyAsync(PortRow r, IReadOnlyList<PortRow> all, IClipboard? clipboard)
    {
        if (clipboard is null) return;
        var (text, _) = await Task.Run(() => DescribeAsync(r, all));
        await clipboard.SetTextAsync(text);
        Context.Toast("Copied", $"Port {r.Port} and {r.Who}");
    }

    public async Task AskAiAsync(PortRow r, IReadOnlyList<PortRow> all)
    {
        var (text, _) = await Task.Run(() => DescribeAsync(r, all));
        var question = r.Listening
            ? $"On my computer ({Lookup.SystemName()}), this is listening on port {r.Port}/{r.Proto}. What is it, why would it be running, is it safe to leave it as it is " +
              $"(it can be reached from {Net.Describe(r.Reach)}), and how would I turn it off for good if I do not need it?"
            : $"On my computer ({Lookup.SystemName()}), this program has a connection to {r.Remote}. What is it, and why might it be connecting there?";
        await Context.Ai.OpenChatAsync(new AiChatRequest
        {
            Title = r.Listening ? $"Port {r.Port}: {r.Who}" : $"{r.Who} → {r.Remote}",
            Draft = question + "\n\n```\n" + text.TrimEnd() + "\n```\n",
        });
    }

    /// <summary>Kills the row's process (with everything it started, for a tree), asking first; offers an administrator's kill when it is not the user's.</summary>
    public async Task KillAsync(PortRow r, bool tree)
    {
        if (r.Pid is not { } pid) return;
        var source = catalog.Source;
        var protectedPids = await Lookup.AvamuxAndParentsAsync(source);
        if (Signals.Refusal(pid, protectedPids) is { } why) { await Context.ConfirmAsync("Not killed", why, "OK"); return; }
        var p = await source.ProcessAsync(pid);
        var targets = new List<(int Pid, string Name)> { (pid, p?.Name ?? r.Who) };
        if (tree)
            foreach (var child in await source.DescendantsAsync(pid))
                if (Signals.Refusal(child, protectedPids) is null) targets.Add((child, (await source.ProcessAsync(child))?.Name ?? child.ToString()));

        var force = new CheckBox { Content = "Force (SIGKILL): for a program that does not quit when asked. It gets no chance to save anything." };
        var body = look.Column(10,
            look.Text(tree
                ? $"Ask {targets[0].Name} (pid {pid}) and the {targets.Count - 1} process{(targets.Count == 2 ? "" : "es")} it started to quit:"
                : $"Ask {targets[0].Name} (pid {pid}) to quit?", 13),
            look.Text(p?.CommandLine ?? "", 11.5, "dim", mono: true));
        if (tree && targets.Count > 1)
            body.Children.Add(look.Text(string.Join("\n", targets.Skip(1).Take(40).Select(t => $"  {t.Name} ({t.Pid})")) + (targets.Count > 41 ? $"\n  and {targets.Count - 41} more" : ""), 11.5, mono: true));
        if (Lookup.IsService(p?.Unit))
            body.Children.Add(look.Text($"It runs as the service {p!.Unit}, which may start it again: stopping the service is the lasting way.", 12, "warn"));
        body.Children.Add(force);
        var go = await look.FormAsync(tree ? "Kill the process tree" : "Kill the process", body, () => Task.FromResult<string?>(null), "Kill", width: 560, height: tree ? 520 : 340);
        if (!go) return;
        // The children first, so the parent does not start new ones as they go.
        var order = targets.Select(t => t.Pid).Reverse().ToList();
        var hard = force.IsChecked == true;
        var outcome = Signals.Send(order, hard);
        if (outcome.Denied.Count > 0)
        {
            if (await Context.ConfirmAsync("Kill as administrator?", $"{(outcome.Denied.Count == 1 ? "It belongs" : $"{outcome.Denied.Count} of them belong")} to another user. " +
                    "Ask for an administrator's password and kill as administrator?", "Kill as Administrator"))
                await look.TryAsync("Could not kill it", () => Signals.SendAsAdminAsync(outcome.Denied, hard));
        }
        Changed?.Invoke();
        if (hard) return;
        // A polite request can be ignored: say so after a moment, and offer the hard way.
        await Task.Delay(2500);
        var still = order.Where(Signals.Alive).ToList();
        if (still.Count > 0 && still.Contains(pid)
            && await Context.ConfirmAsync("Still running", $"{targets[0].Name} (pid {pid}) did not quit when asked. Force it (SIGKILL)?", "Force Kill"))
        {
            var again = Signals.Send(still, force: true);
            if (again.Denied.Count > 0) await look.TryAsync("Could not kill it", () => Signals.SendAsAdminAsync(again.Denied, true));
            Changed?.Invoke();
        }
    }

    public async Task StopServiceAsync(PortRow r)
    {
        if (r.Pid is not { } pid || await catalog.Source.ProcessAsync(pid) is not { Unit: { } unit } p) return;
        if (!await Context.ConfirmAsync("Stop the service", $"Stop {unit}{(p.UserUnit ? "" : " (a system service: it asks for a password)")}? " +
                "It starts again at the next login or boot if it is enabled; the Startup page switches that off.", "Stop")) return;
        await look.TryAsync("Could not stop it", async () =>
        {
            await Lookup.StopUnitAsync(p);
            Context.Toast("Stopped", unit);
        });
        Changed?.Invoke();
    }

    /// <summary>A window with everything known about the row's port and process, and what can be done with them.</summary>
    public async Task DetailsAsync(PortRow r, IReadOnlyList<PortRow> all)
    {
        var body = look.Column(10);
        var scroll = new ScrollViewer { Content = new Border { Padding = new Thickness(18, 14, 18, 8), Child = body } };
        var buttons = look.Row(6);
        buttons.Margin = new Thickness(18, 8, 18, 14);
        DockPanel.SetDock(buttons, Avalonia.Controls.Dock.Bottom);
        var window = Context.ShowWindow(r.Listening ? $"Port {r.Port}: {r.Who}" : $"{r.Who} → {r.Remote}", new DockPanel { Children = { buttons, scroll } }, 820, 600);
        body.Children.Add(look.Text("Looking it up…", 12.5, "dim"));
        string text;
        ProcessInfo? p;
        try { (text, p) = await Task.Run(() => DescribeAsync(r, all)); }
        catch (Exception ex) { body.Children.Clear(); body.Children.Add(look.Text("Could not look it up: " + ex.GetBaseException().Message, 12.5, "error")); return; }
        body.Children.Clear();
        var lines = text.TrimEnd().Split('\n');
        body.Children.Add(new SelectableTextBlock { Text = lines[0], FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("130,*") };
        var row = 0;
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon < 0) continue;
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = look.Text(line[..colon], 12.5, "dim");
            label.Margin = new Thickness(0, 3);
            var value = new SelectableTextBlock { Text = line[(colon + 2)..], FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3) };
            if (line.StartsWith("Command", StringComparison.Ordinal) || line.StartsWith("Program", StringComparison.Ordinal) || line.StartsWith("Folder", StringComparison.Ordinal)) value.FontFamily = Look.Mono;
            Grid.SetRow(label, row); Grid.SetRow(value, row); Grid.SetColumn(value, 1);
            grid.Children.Add(label);
            grid.Children.Add(value);
            row++;
        }
        body.Children.Add(grid);
        if (Lookup.IsService(p?.Unit))
            body.Children.Add(look.Text("It runs as a service: stopping the service stops it for now; the Startup page decides whether it starts again.", 12, "dim"));
        else if (p is not null && r.Listening)
            body.Children.Add(look.Text("Why it is there: the program it was started by is under \"Started by\"; the Startup page lists what starts at login.", 12, "dim"));

        buttons.Children.Add(look.Icon(PathIcons.Sparkles, "Open AI Chat with this in the message box", () => _ = AskAiAsync(r, all), "Ask AI…"));
        buttons.Children.Add(look.Icon(PathIcons.Copy, "Copy all of it", () => _ = CopyText(text, buttons), "Copy"));
        buttons.Children.Add(look.Icon(PathIcons.Web, "Search the web for this port and program", () => SearchWeb(r), "Search"));
        if (p?.Exe is { } exe) buttons.Children.Add(look.Icon(PathIcons.Folder, exe, () => Proc.Reveal(exe), "Program"));
        if (Lookup.IsService(p?.Unit))
            buttons.Children.Add(look.Icon(PathIcons.Stop, $"Stop {p!.Unit}", () => _ = StopServiceAsync(r), "Stop Service…"));
        if (r.Pid is not null)
        {
            buttons.Children.Add(look.Icon(PathIcons.Close, "Ask it to quit", () => { window.Close(); _ = KillAsync(r, tree: false); }, "Kill…"));
            buttons.Children.Add(look.Icon(PathIcons.Close, "It and everything it started", () => { window.Close(); _ = KillAsync(r, tree: true); }, "Kill Tree…"));
        }
    }

    private async Task CopyText(string text, Control from)
    {
        if (TopLevel.GetTopLevel(from)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
            Context.Toast("Copied", "");
        }
    }
}
