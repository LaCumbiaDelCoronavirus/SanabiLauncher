using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using SS14.Launcher.Models.ServerStatus;
using SS14.Launcher.Tests;
using SS14.Launcher.ViewModels.MainWindowTabs;
using SS14.Launcher.Views;
using SS14.Launcher.Views.MainWindowTabs;
using static SS14.Launcher.UiTests.SanabiUiTestApp;

namespace SS14.Launcher.UiTests;

/// <summary>
///     The server list on screen: how much of it is built, and what looking at it sends.
/// </summary>
[TestFixture]
public sealed class SanabiServerListViewTest
{
    private const int Servers = 300;

    [AvaloniaTest]
    public async Task OnlyRowsInViewAreBuilt()
    {
        var (window, _) = await OpenList();
        Assert.That(Rows(window), Has.Count.InRange(5, 60));

        // Negative control: without virtualization there is a row for every server.
        List(window).IsVirtualized = false;
        window.UpdateLayout();
        Assert.That(Rows(window), Has.Count.EqualTo(Servers));
        window.Close();
    }

    [AvaloniaTest]
    public async Task ScreenIsFilledAFewRowsAtATime()
    {
        var (window, viewModel) = Start(new SanabiRecordingHttpHandler(request => Answer(request, Servers)));
        await WaitFor(() => viewModel.ServersTab.SearchedServers.Count == Servers);
        viewModel.SelectTabServers();
        window.UpdateLayout();
        Assert.That(Rows(window), Has.Count.InRange(1, SanabiServerRows.RowsPerStep));

        // Until idle.
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var rows = Rows(window);
        Assert.Multiple(() =>
        {
            Assert.That(rows, Has.Count.GreaterThan(SanabiServerRows.RowsPerStep));
            Assert.That(rows.Select(row => row.DataContext),
                Is.EquivalentTo(viewModel.ServersTab.SearchedServers.Take(rows.Count)));
            Assert.That(rows.Select(row => ((ServerEntryViewModel)row.DataContext!).IsActive), Has.All.True);
        });

        // Twice, as the length of the list is only an estimate at first.
        Scroll(window, 1_000_000);
        Scroll(window, 1_000_000);
        Assert.That(Rows(window).Select(row => row.DataContext), Has.Member(viewModel.ServersTab.SearchedServers[^1]));
        window.Close();
    }

    [AvaloniaTest]
    public async Task ScrollingReusesRowsAndKeepsColumnsInPlace()
    {
        var (window, _) = await OpenList();
        var before = Rows(window).ToHashSet();
        var columns = ColumnPositions(window);
        Assert.That(columns, Has.Count.EqualTo(1), "Rows aren't aligned");

        for (var i = 0; i < 20; i++)
        {
            Scroll(window, 400 * i);
            Assert.That(ColumnPositions(window), Is.EqualTo(columns));
        }

        var added = Rows(window).Count(row => !before.Contains(row));
        Assert.That(added, Is.LessThan(before.Count), "Scrolling builds new rows");
        window.Close();
    }

    [AvaloniaTest]
    public async Task ScrollingAnOpenServerOutOfViewAndBackSendsNothing()
    {
        var hostLookups = 0;
        var (window, handler) = await OpenList();
        var row = Rows(window).Single(r => r.DataContext is ServerEntryViewModel { Name: "server 1 [EN]" });
        var entry = (ServerEntryViewModel)row.DataContext!;
        entry.CacheData.ResolveHost = _ =>
        {
            hostLookups++;
            return Task.FromResult<IPAddress?>(IPAddress.Loopback);
        };

        row.GetVisualDescendants().OfType<Expander>().Single().IsExpanded = true;
        await WaitFor(() => entry.CacheData.StatusInfo == ServerStatusInfoCode.Fetched);
        window.UpdateLayout();
        var sent = handler.Requests.Count;

        for (var i = 0; i < 3; i++)
        {
            Scroll(window, 6000);
            Assert.That(entry.IsActive, Is.False, "Still in view");
            Scroll(window, 0);
            Assert.That(entry.IsActive, Is.True);
        }

        await Task.Delay(200);
        Assert.Multiple(() =>
        {
            Assert.That(entry.IsExpanded, Is.True);
            Assert.That(Entries(window).Count(e => e.IsExpanded), Is.EqualTo(1), "Another server was opened");
            Assert.That(handler.Requests, Has.Count.EqualTo(sent));
            Assert.That(hostLookups, Is.EqualTo(1));
        });
        window.Close();
    }

    [AvaloniaTest]
    public async Task ServersWithoutARowAreInactive()
    {
        var (window, _) = await OpenList();
        var tab = (ServerListTabViewModel)List(window).DataContext!;
        var all = tab.SearchedServers.ToList();
        Assert.That(all.Count(entry => entry.IsActive), Is.EqualTo(Rows(window).Count));

        // Leaves rows waiting to be reused, which still know their last server.
        tab.SearchString = "server 299 ";
        await WaitFor(() => tab.SearchedServers.Count == 1);
        window.UpdateLayout();
        Assert.That(all.Where(entry => entry.IsActive).Select(entry => entry.Name), Is.EqualTo(new[] { "server 299 [EN]" }));
        window.Close();
    }

    [AvaloniaTest]
    public async Task DetailsAreBuiltWhenAServerIsOpenedAndItsLinksLookConnected()
    {
        var (window, _) = await OpenList();
        Assert.That(window.GetVisualDescendants().OfType<SanabiServerDetailsView>(), Is.Empty);

        var entry = (ServerEntryViewModel)Rows(window)[0].DataContext!;
        entry.CacheData.ResolveHost = _ => Task.FromResult<IPAddress?>(null);
        Rows(window)[0].GetVisualDescendants().OfType<Expander>().Single().IsExpanded = true;
        await WaitFor(() => entry.CacheData.StatusInfo == ServerStatusInfoCode.Fetched);
        await WaitFor(() => window.GetVisualDescendants().OfType<ServerInfoLinkControl>().Any());
        Dispatcher.UIThread.RunJobs();

        var links = window.GetVisualDescendants().OfType<ServerInfoLinkControl>()
            .Select(link => link.GetVisualDescendants().OfType<Button>().Single().Classes
                .Single(name => name.StartsWith("Open", StringComparison.Ordinal)));
        Assert.That(links, Is.EqualTo(new[] { "OpenRight", "OpenBoth", "OpenLeft" }));
        window.Close();
    }

    [AvaloniaTest]
    public async Task TheOldListCannotBeUsedDuringARefresh()
    {
        TaskCompletionSource? hold = null;
        var handler = new SanabiRecordingHttpHandler(async (request, cancel) =>
        {
            if (hold is { } held && request.RequestUri!.AbsolutePath.EndsWith("/api/servers", StringComparison.Ordinal))
                await held.Task.WaitAsync(cancel);

            return Answer(request, Servers);
        });
        var (window, viewModel) = Start(handler);
        var tab = await OpenServersTab(viewModel);
        window.UpdateLayout();
        Assert.That(Rows(window)[0].IsEffectivelyEnabled, Is.True);
        var old = tab.SearchedServers[0];

        hold = new TaskCompletionSource();
        tab.RefreshPressed();
        window.UpdateLayout();
        Assert.Multiple(() =>
        {
            Assert.That(tab.SearchedServers[0], Is.SameAs(old));
            Assert.That(Rows(window).Select(row => row.IsEffectivelyEnabled), Has.All.False);
        });

        hold.SetResult();
        await WaitFor(() => tab.IsListCurrent);
        window.UpdateLayout();
        Assert.Multiple(() =>
        {
            Assert.That(tab.SearchedServers[0], Is.Not.SameAs(old));
            Assert.That(Rows(window).Select(row => row.IsEffectivelyEnabled), Has.All.True);
        });
        window.Close();
    }

    private static async Task<(MainWindow Window, SanabiRecordingHttpHandler Handler)> OpenList()
    {
        var handler = new SanabiRecordingHttpHandler(request => Answer(request, Servers));
        var (window, viewModel) = Start(handler);
        await OpenServersTab(viewModel);
        window.UpdateLayout();
        return (window, handler);
    }

    private static ServerList List(MainWindow window) => window.GetVisualDescendants().OfType<ServerList>().Single();

    private static List<ServerEntryView> Rows(MainWindow window)
        => List(window).GetVisualDescendants().OfType<ServerEntryView>().Where(row => row.IsEffectivelyVisible).ToList();

    private static IEnumerable<ServerEntryViewModel> Entries(MainWindow window)
        => ((ServerListTabViewModel)List(window).DataContext!).SearchedServers;

    private static void Scroll(MainWindow window, double offset)
    {
        List(window).GetVisualDescendants().OfType<ScrollViewer>().First().Offset = new Vector(0, offset);
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    /// <summary>
    ///     The distinct positions of the columns over all rows and the header, as text.
    /// </summary>
    private static HashSet<string> ColumnPositions(MainWindow window)
        => List(window).GetVisualDescendants().OfType<SanabiColumnCell>()
            .Where(cell => cell.IsEffectivelyVisible && cell.Classes.Contains("GridCell"))
            .GroupBy(cell => cell.GetVisualParent())
            .Select(row => string.Join(" ", row.Select(cell => cell.TranslatePoint(default, window)!.Value.X)))
            .ToHashSet();
}
