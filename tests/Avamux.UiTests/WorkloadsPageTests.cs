using Avalonia.Headless;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avamux.Core;
using Avamux.Plugins;
using Avamux.Views;

namespace Avamux.UiTests;

/// <summary>The AI Workloads page over a stand-in queue source (a plugin's, as another machine's would be).</summary>
public sealed class WorkloadsPageTests
{
    private sealed class FakeQueue : IWorkloadSource
    {
        public List<(string Id, string Action)> Done { get; } = [];
        public string Id => "queue";
        public string Name => "Fake queue";
        public string Machine => "Other machine";
        public event Action? Changed { add { } remove { } }

        public Task<WorkloadSnapshot> ListAsync(CancellationToken ct = default) => Task.FromResult(new WorkloadSnapshot(
        [
            new WorkloadInfo
            {
                Id = "job-1", Kind = WorkloadKind.Job, Name = "Summarise the news", State = WorkloadState.Running, Detail = "Writing (1,234 tokens)", Model = "my-model",
                Started = DateTime.Now.AddMinutes(-3), Progress = 0.4, Actions = [new(WorkloadActions.Cancel, "Cancel")],
            },
            new WorkloadInfo { Id = "job-0", Kind = WorkloadKind.Job, Name = "Read receipts", State = WorkloadState.Failed, Error = "The model ran out of memory.", Finished = DateTime.Now.AddMinutes(-1) },
            new WorkloadInfo
            {
                Id = "model", Kind = WorkloadKind.Server, Name = "A model on the other machine", State = WorkloadState.Running, VramMiB = 6144, Actions = [new(WorkloadActions.Unload, "Unload", "Unload it?")],
                Facts = new Dictionary<string, string> { [WorkloadFacts.Command] = "llama-server \\\n  --model /models/my-model.gguf \\\n  --port 8080 \\\n  --jinja", ["Notes"] = "A note" },
            },
        ], Problem: "Part of it could not be read."));

        public Task<string> ActAsync(string workloadId, string action, CancellationToken ct = default) { lock (Done) Done.Add((workloadId, action)); return Task.FromResult("done"); }
        public Task<string> LogAsync(string workloadId, int lines = 200, CancellationToken ct = default) => Task.FromResult("line one\nline two");
    }

    private static void Settle(Window w, int ms = 0)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        do { Dispatcher.UIThread.RunJobs(); w.UpdateLayout(); Thread.Sleep(20); } while (watch.ElapsedMilliseconds < ms);
    }

    private static IEnumerable<string> Texts(Control c) => c.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").Where(t => t.Length > 0);

    [AvaloniaFact]
    public void Jobs_from_a_plugin_source_show_and_can_be_cancelled()
    {
        var root = Path.Combine(Path.GetTempPath(), "avamux-workloads-ui-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, "home"));
        var services = new AppServices(new AppPaths(Path.Combine(root, "data"), Path.Combine(root, "home"), root));
        typeof(App).GetProperty(nameof(App.Services))!.SetValue(null, services);
        try
        {
            services.Workloads.SetScriptFolders([]);
            var queue = new FakeQueue();
            services.Workloads.AddSource(queue);
            var page = new WorkloadsPage();
            var window = new Window { Width = 1200, Height = 800, Content = page };
            window.Show();
            page.OpenPart("tasks");
            for (var i = 0; i < 100 && !Texts(page).Contains("Summarise the news"); i++) Settle(window, 50);
            var texts = Texts(page).ToList();
            Assert.Contains("Summarise the news", texts);
            Assert.Contains("Read receipts", texts);
            Assert.Contains("The model ran out of memory.", texts);
            Assert.Contains(texts, t => t.StartsWith("Fake queue: Part of it could not be read.", StringComparison.Ordinal));
            Assert.DoesNotContain("A model on the other machine", texts); // a server: on Running, not here

            var cancel = page.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "Cancel");
            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 100 && queue.Done.Count == 0; i++) Settle(window, 50);
            Assert.Equal([("job-1", WorkloadActions.Cancel)], queue.Done);

            page.OpenPart("running:queue:model");
            for (var i = 0; i < 100 && !Texts(page).Contains("A model on the other machine"); i++) Settle(window, 50);
            Assert.Contains("Other machine", Texts(page));
            for (var i = 0; i < 100 && !page.GetVisualDescendants().OfType<TextBox>().Any(t => t.Text == "line one\nline two"); i++) Settle(window, 50);
            Assert.Contains(page.GetVisualDescendants().OfType<TextBox>(), t => t.Text == "line one\nline two");
            // The command line it runs with: whole, in a fixed-width font, with a button to copy it.
            var command = page.GetVisualDescendants().OfType<SelectableTextBlock>().Single(t => t.Text?.Contains("--port 8080") == true);
            Assert.Contains("mono", command.Classes);
            Assert.Contains(page.GetVisualDescendants().OfType<Button>(), b => ToolTip.GetTip(b) as string == "Copy command");
            Assert.DoesNotContain("mono", page.GetVisualDescendants().OfType<SelectableTextBlock>().Single(t => t.Text == "A note").Classes);
            if (Environment.GetEnvironmentVariable("AVAMUX_UI_CAPTURE") is { Length: > 0 } dir) window.CaptureRenderedFrame()?.Save(Path.Combine(dir, "workload-command.png"));
            window.Close();
        }
        finally
        {
            services.DisposeAsync().AsTask().GetAwaiter().GetResult();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    /// <summary>A source that answers only when let go: a slow one (ssh to a machine far away, podman starting).</summary>
    private sealed class HeldSource : IWorkloadSource
    {
        private TaskCompletionSource _go = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Id => "held";
        public string Name => "Slow box";
        public string Machine => "Slow box";
        public event Action? Changed { add { } remove { } }
        public void Hold() => _go = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Go() => _go.TrySetResult();

        public async Task<WorkloadSnapshot> ListAsync(CancellationToken ct = default)
        {
            await _go.Task.WaitAsync(ct);
            return new([new WorkloadInfo { Id = "far", Kind = WorkloadKind.Server, Name = "A far-away model", State = WorkloadState.Running }]);
        }

        public Task<string> ActAsync(string workloadId, string action, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> LogAsync(string workloadId, int lines = 200, CancellationToken ct = default) => Task.FromResult("");
    }

    [AvaloniaFact]
    public void While_the_workloads_are_being_looked_for_the_page_says_so()
    {
        var root = Path.Combine(Path.GetTempPath(), "avamux-workloads-ui-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, "home"));
        var services = new AppServices(new AppPaths(Path.Combine(root, "data"), Path.Combine(root, "home"), root));
        typeof(App).GetProperty(nameof(App.Services))!.SetValue(null, services);
        try
        {
            services.Workloads.SetScriptFolders([]);
            services.Workloads.SourceTimeout = TimeSpan.FromSeconds(30);
            var held = new HeldSource();
            services.Workloads.AddSource(held);
            var page = new WorkloadsPage();
            var window = new Window { Width = 1200, Height = 800, Content = page };
            window.Show();
            Settle(window, 100);
            var bar = page.GetVisualDescendants().OfType<LoadingBar>().Single();

            // The first listing: the page is empty until it is back, so both show at once.
            Assert.True(bar.Showing);
            Assert.Contains("Looking for AI workloads…", Texts(page));
            held.Go();
            for (var i = 0; i < 100 && !Texts(page).Contains("A far-away model"); i++) Settle(window, 50);
            Assert.Contains("A far-away model", Texts(page));
            Assert.DoesNotContain("Looking for AI workloads…", Texts(page));
            Assert.False(bar.Showing);

            // Looked for again, and slow: the bar shows once the moment has passed, and goes when the answer is back.
            held.Hold();
            page.OnShown();
            Settle(window, (int)LoadingBar.Grace.TotalMilliseconds + 250);
            Assert.True(bar.Showing);
            Assert.Contains("A far-away model", Texts(page)); // what was there stays while it looks
            held.Go();
            for (var i = 0; i < 100 && bar.Showing; i++) Settle(window, 50);
            Assert.False(bar.Showing);

            // Quick: over before the moment passes, so the bar never flashes.
            page.OnShown();
            Settle(window, (int)LoadingBar.Grace.TotalMilliseconds + 250);
            Assert.False(bar.Showing);
            window.Close();
        }
        finally
        {
            services.DisposeAsync().AsTask().GetAwaiter().GetResult();
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
