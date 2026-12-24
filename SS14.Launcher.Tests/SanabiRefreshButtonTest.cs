#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using NUnit.Framework;
using Splat;
using SS14.Launcher.Api;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.ServerStatus;
using SS14.Launcher.ViewModels.MainWindowTabs;
using static SS14.Launcher.Tests.SanabiRecordingHttpHandler;

namespace SS14.Launcher.Tests;

/// <summary>
///     Refresh pressed while the hub list is loading, on the home page and the server list tab.
/// </summary>
[TestFixture]
[NonParallelizable] // Registers services, and status requests queue behind downloads.
public sealed class SanabiRefreshButtonTest
{
    public enum Screen
    {
        Home,
        ServerList,
    }

    private const string HubA = "https://a.hub.invalid/";
    private const string HubB = "https://b.hub.invalid/";
    private const string Favorite = "ss14://favorite.invalid";

    [OneTimeSetUp]
    public void RegisterLocalization() => SanabiAuthApiTest.RegisterLocalization();

    [OneTimeTearDown]
    public void UnregisterLocalization() => SanabiAuthApiTest.UnregisterLocalization();

    [TearDown]
    public void UnregisterServices()
    {
        Locator.CurrentMutable.UnregisterCurrent<HttpClient>();
        Locator.CurrentMutable.UnregisterCurrent<DataManager>();
        Locator.CurrentMutable.UnregisterCurrent<ServerListCache>();
    }

    [Test]
    public async Task PressingRefreshWhileLoadingDoesNothing(
        [Values] Screen screen,
        [Values(RefreshListStatus.Updated, RefreshListStatus.PartialError, RefreshListStatus.Error)]
        RefreshListStatus outcome)
    {
        var release = new TaskCompletionSource();
        var handler = new SanabiRecordingHttpHandler(async (request, _) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath != "/api/servers")
                return Json("""{"name":"A"}""");

            await release.Task;
            var fails = outcome == RefreshListStatus.Error
                        || outcome == RefreshListStatus.PartialError && uri.Host == "b.hub.invalid";

            return fails
                ? Json("{}", HttpStatusCode.InternalServerError)
                : Json($$$"""[{"address":"ss14://{{{uri.Host}}}","statusData":{"name":"A"}}]""");
        });
        var (cache, open, press, enabled) = Open(screen, handler);
        // Only the home page shows favourites, and so asks them for their status.
        var favorites = screen == Screen.Home ? 1 : 0;

        Assert.That(enabled(), Is.True);
        open();
        await WaitFor(() => handler.Requests.Count == 2 + favorites);
        Assert.That(enabled(), Is.False);

        for (var i = 0; i < 3; i++)
            press();

        open();
        await Task.Delay(200); // Status requests are sent asynchronously.
        AssertRequests(handler, hubRounds: 1, statuses: favorites);

        release.SetResult();
        await WaitFor(() => cache.Status == outcome);
        Assert.That(enabled(), Is.True);

        press();
        await WaitFor(() => handler.Requests.Count >= 2 * (2 + favorites));
        await WaitFor(() => cache.Status == outcome);
        AssertRequests(handler, hubRounds: 2, statuses: 2 * favorites);
    }

    [Test]
    public async Task RefreshStaysOffWhileOnlySomeHubsAnswered([Values] Screen screen)
    {
        var release = new TaskCompletionSource();
        var handler = new SanabiRecordingHttpHandler(async (request, _) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath != "/api/servers")
                return Json("""{"name":"A"}""");

            if (uri.Host == "b.hub.invalid")
                await release.Task;

            return Json($$$"""[{"address":"ss14://{{{uri.Host}}}","statusData":{"name":"A"}}]""");
        });
        var (cache, open, press, enabled) = Open(screen, handler);
        var favorites = screen == Screen.Home ? 1 : 0;

        open();
        await WaitFor(() => cache.AllServers.Count == 1);
        Assert.That(enabled(), Is.False);

        press();
        await Task.Delay(200); // Status requests are sent asynchronously.
        AssertRequests(handler, hubRounds: 1, statuses: favorites);

        release.SetResult();
        await WaitFor(() => cache.AllServers.Count == 2);
        await WaitFor(() => enabled());
    }

    private static void AssertRequests(SanabiRecordingHttpHandler handler, int hubRounds, int statuses)
    {
        var expected = new List<string>();
        for (var i = 0; i < hubRounds; i++)
            expected.AddRange([HubA + "api/servers", HubB + "api/servers"]);

        expected.AddRange(Enumerable.Repeat("http://favorite.invalid:1212/status", statuses));

        Assert.That(handler.Requests.Select(r => r.Uri.AbsoluteUri), Is.EquivalentTo(expected));
    }

    /// <summary>
    ///     The screen with what its tab does when opened, its refresh button, and whether that is enabled. The
    ///         enabled state is as last announced, which is what the button shows.
    /// </summary>
    private static (ServerListCache, Action Open, Action Press, Func<bool> Enabled) Open(
        Screen screen,
        SanabiRecordingHttpHandler handler)
    {
        var http = new HttpClient(handler);
        // Never loaded, so nothing is read from or written to disk.
        var dataManager = new DataManager();
        dataManager.InitializeCVars();
        dataManager.Hubs.Add(new Hub(new Uri(HubA), 0));
        dataManager.Hubs.Add(new Hub(new Uri(HubB), 1));
        var cache = new ServerListCache(new HubApi(http), dataManager, () => [], TimeSpan.FromSeconds(30));

        if (screen == Screen.ServerList)
        {
            // The window is only needed to connect.
            var tab = new ServerListTabViewModel(null!, dataManager, cache);
            var shown = tab.RefreshEnabled;
            tab.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(tab.RefreshEnabled))
                    shown = tab.RefreshEnabled;
            };
            return (cache, tab.Selected, tab.RefreshPressed, () => shown);
        }

        dataManager.AddFavoriteServer(new FavoriteServer("F", Favorite));
        Locator.CurrentMutable.RegisterConstant(http);
        Locator.CurrentMutable.RegisterConstant(dataManager);
        Locator.CurrentMutable.RegisterConstant(cache);

        var home = new HomePageViewModel(null!);
        var homeShown = home.RefreshEnabled;
        home.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(home.RefreshEnabled))
                homeShown = home.RefreshEnabled;
        };
        return (cache, home.Selected, home.RefreshPressed, () => homeShown);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var waited = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.That(waited.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)), "Timed out waiting");
            await Task.Delay(10);
        }
    }
}
