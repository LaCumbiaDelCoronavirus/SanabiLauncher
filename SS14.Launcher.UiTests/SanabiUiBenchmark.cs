using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using SS14.Launcher.Tests;
using SS14.Launcher.Views;
using SS14.Launcher.Views.MainWindowTabs;
using static SS14.Launcher.UiTests.SanabiUiTestApp;

namespace SS14.Launcher.UiTests;

/// <summary>
///     How long the UI thread is busy with common actions in a list of 300 servers. Only runs when asked for, see §4 of
///         CLAUDE.md for how, also on a simulated slow computer.
/// </summary>
[TestFixture]
[Explicit("A benchmark")]
public sealed class SanabiUiBenchmark
{
    private const int Servers = 300;
    private const int Runs = 3;

    [AvaloniaTest]
    public async Task ServerList()
    {
        var handler = new SanabiRecordingHttpHandler(request => Answer(request, Servers));
        var (window, viewModel) = Start(handler);
        var tab = viewModel.ServersTab;
        await WaitFor(() => tab.SearchedServers.Count == Servers);
        Render(window);

        var results = new Dictionary<string, List<double>>();
        for (var run = 0; run < Runs; run++)
        {
            Measure("open tab", () => viewModel.SelectTabServers());

            var list = window.GetVisualDescendants().OfType<ServerList>().Single();
            var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().First();
            Measure("scroll a page", () => scroll.Offset = new Vector(0, 3000));
            scroll.Offset = default;
            Render(window);

            // Without the delay before a search starts.
            tab.SearchString = "server 1";
            Measure("search", tab.UpdateSearchedList);
            tab.SearchString = "";
            Measure("clear search", tab.UpdateSearchedList);

            // Its parts on the UI thread, as the answers are there at once.
            var previous = tab.SearchedServers[0];
            var refresh = Stopwatch.StartNew();
            tab.RefreshPressed();
            await WaitFor(() => tab.SearchedServers.Count == Servers && tab.SearchedServers[0] != previous);
            Render(window);
            Add("refresh", refresh);

            if (run == Runs - 1)
                TestContext.Progress.WriteLine($"controls in the window: {window.GetVisualDescendants().Count()}");

            Measure("leave tab", () => viewModel.SelectedIndex = 0);
        }

        // The first time is what counts here, the user rarely comes back.
        for (var i = 2; i < viewModel.Tabs.Count; i++)
        {
            var index = i;
            for (var run = 0; run < Runs; run++)
            {
                Measure(viewModel.Tabs[index].GetType().Name, () => viewModel.SelectedIndex = index);
                viewModel.SelectedIndex = 0;
                Render(window);
            }
        }

        foreach (var (name, times) in results)
        {
            TestContext.Progress.WriteLine(
                $"{name,-24} median {times.Order().ElementAt(Runs / 2),7:F1} ms, first {times[0],7:F1} ms");
        }

        window.Close();

        void Measure(string name, Action action)
        {
            var elapsed = Stopwatch.StartNew();
            action();
            Render(window);
            Add(name, elapsed);
        }

        void Add(string name, Stopwatch elapsed)
        {
            if (!results.TryGetValue(name, out var times))
                results.Add(name, times = []);

            times.Add(elapsed.Elapsed.TotalMilliseconds);
        }
    }

    private static void Render(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        window.CaptureRenderedFrame();
    }
}
