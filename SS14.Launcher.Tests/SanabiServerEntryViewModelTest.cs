#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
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
///     Server entries being shown, hidden, filtered and refreshed, and what that sends.
/// </summary>
[TestFixture]
[NonParallelizable] // Registers services, and status requests queue behind downloads.
public sealed class SanabiServerEntryViewModelTest
{
    private const string Hub = "https://a.hub.invalid/";
    private const string Server = "ss14://server.invalid";

    private int _hostLookups;

    [OneTimeSetUp]
    public void RegisterLocalization() => SanabiAuthApiTest.RegisterLocalization();

    [OneTimeTearDown]
    public void UnregisterLocalization() => SanabiAuthApiTest.UnregisterLocalization();

    [SetUp]
    public void SetUp() => _hostLookups = 0;

    [Test]
    public async Task SearchingKeepsEntriesAndReplacesTheListAtOnce()
    {
        var handler = Handler();
        var (tab, _) = await Tab(handler);
        var entry = tab.SearchedServers.Single();
        Expand(entry);
        await WaitFor(() => entry.CacheData.StatusInfo == ServerStatusInfoCode.Fetched);

        var changes = new List<NotifyCollectionChangedAction>();
        tab.SearchedServers.CollectionChanged += (_, args) => changes.Add(args.Action);
        for (var i = 0; i < 3; i++)
        {
            // What the view does when the list is replaced.
            entry.IsActive = false;
            tab.UpdateSearchedList();
            entry.IsActive = true;
            entry.IsExpanded = true;
        }

        Assert.Multiple(() =>
        {
            Assert.That(tab.SearchedServers.Single(), Is.SameAs(entry));
            Assert.That(entry.IsExpanded, Is.True);
            Assert.That(changes, Is.EqualTo(Enumerable.Repeat(NotifyCollectionChangedAction.Reset, 3)));
            Assert.That(InfoRequests(handler), Is.EqualTo(1));
            Assert.That(_hostLookups, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ANewServerListGetsNewEntries()
    {
        var handler = Handler();
        var (tab, cache) = await Tab(handler);
        var old = tab.SearchedServers.Single();

        await Refresh(cache);

        Assert.That(tab.SearchedServers.Single(), Is.Not.SameAs(old));
        Assert.That(tab.SearchedServers.Single().CacheData, Is.SameAs(cache.AllServers.Single()));
    }

    [Test]
    public async Task AFailedInfoRequestIsOnlyRepeatedByExpandingAgain()
    {
        var handler = Handler(infoCode: HttpStatusCode.InternalServerError);
        var (tab, _) = await Tab(handler);
        var entry = tab.SearchedServers.Single();
        Expand(entry);
        await WaitFor(() => entry.CacheData.StatusInfo == ServerStatusInfoCode.Error);

        for (var i = 0; i < 3; i++)
        {
            entry.IsActive = false;
            entry.IsActive = true;
            entry.IsExpanded = true;
        }

        Assert.That(InfoRequests(handler), Is.EqualTo(1));

        entry.IsExpanded = false;
        entry.IsExpanded = true;
        await WaitFor(() => InfoRequests(handler) == 2);
        Assert.That(_hostLookups, Is.EqualTo(1));
    }

    [Test]
    public async Task AFailedHostLookupIsShownAndNotRepeated()
    {
        var (tab, _) = await Tab(Handler());
        var entry = tab.SearchedServers.Single();
        entry.CacheData.ResolveHost = _ =>
        {
            _hostLookups++;
            return Task.FromException<IPAddress?>(new InvalidOperationException("no such host"));
        };
        entry.IsActive = true;

        entry.IsExpanded = true;
        entry.IsExpanded = false;
        entry.IsExpanded = true;

        Assert.That(entry.CacheData.HostState, Is.EqualTo(ServerHostState.LookupFailed));
        Assert.That(_hostLookups, Is.EqualTo(1));
    }

    [Test]
    public async Task OnlyAnEntryOnScreenListensToItsServer()
    {
        var (tab, _) = await Tab(Handler());
        var entry = tab.SearchedServers.Single();
        var data = entry.CacheData;
        var changed = new List<string?>();
        entry.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        for (var i = 0; i < 3; i++)
            tab.UpdateSearchedList();

        Assert.That(data.MiscDataUpdateCallback, Is.Null);

        entry.IsActive = true;
        Assert.Multiple(() =>
        {
            Assert.That(data.MiscDataUpdateCallback!.GetInvocationList(), Has.Length.EqualTo(1));
            Assert.That(changed, Does.Contain(string.Empty), "Nothing shown may be stale");
        });

        entry.IsActive = false;
        Assert.That(data.MiscDataUpdateCallback, Is.Null);
    }

    [Test]
    public void MapAndGamemodeAreShownAsTheyArrive()
    {
        // The status cache wants one, nothing is sent through it.
        var handler = Handler();
        Locator.CurrentMutable.RegisterConstant(new HttpClient(handler));
        var statuses = new ServerStatusCache();
        Locator.CurrentMutable.UnregisterCurrent<HttpClient>();
        var data = statuses.GetStatusFor(Server);
        var entry = new ServerEntryViewModel(null!, data, statuses, Settings()) { IsActive = true };
        var changed = new List<string?>();
        entry.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        string[] shown = [nameof(ServerEntryViewModel.MapName), nameof(ServerEntryViewModel.DisplayedPreset)];

        // The placeholder shown without a value depends on this.
        data.Status = ServerStatusCode.Online;
        Assert.That(changed, Is.SupersetOf(shown));

        changed.Clear();
        data.MapName = "Box";
        data.Preset = "Secret";
        Assert.That(changed, Is.SupersetOf(shown));
        entry.IsActive = false;
        Assert.That(handler.Requests, Is.Empty);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ARefreshedFavouriteFetchesItsDetailsAgainOnce(bool onScreenDuringRefresh)
    {
        var handler = Handler();
        var http = new HttpClient(handler);
        Locator.CurrentMutable.RegisterConstant(http);
        try
        {
            var statuses = new ServerStatusCache();
            var data = statuses.GetStatusFor(Server);
            CountLookups(data);
            var entry = new ServerEntryViewModel(null!, data, statuses, Settings()) { IsActive = true };
            entry.IsExpanded = true;
            statuses.InitialUpdateStatus(data);
            await WaitFor(() => data.StatusInfo == ServerStatusInfoCode.Fetched);
            Assert.That(InfoRequests(handler), Is.EqualTo(1));

            entry.IsActive = onScreenDuringRefresh;
            statuses.Refresh();
            await WaitFor(() => data.Status == ServerStatusCode.Online && (!onScreenDuringRefresh
                                 || data.StatusInfo == ServerStatusInfoCode.Fetched));
            entry.IsActive = true;
            await WaitFor(() => data.StatusInfo == ServerStatusInfoCode.Fetched);

            Assert.Multiple(() =>
            {
                Assert.That(InfoRequests(handler), Is.EqualTo(2));
                Assert.That(_hostLookups, Is.EqualTo(2));
            });
            entry.IsActive = false;
        }
        finally
        {
            Locator.CurrentMutable.UnregisterCurrent<HttpClient>();
        }
    }

    // Never loaded, so nothing is read from or written to disk.
    private static DataManager Settings()
    {
        var dataManager = new DataManager();
        dataManager.InitializeCVars();
        return dataManager;
    }

    private static SanabiRecordingHttpHandler Handler(HttpStatusCode infoCode = HttpStatusCode.OK)
        => new(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/servers" => Json($$$"""[{"address":"{{{Server}}}","statusData":{"name":"A"}}]"""),
            "/status" => Json("""{"name":"A"}"""),
            _ => Json("""{"desc":"d"}""", infoCode),
        });

    private static int InfoRequests(SanabiRecordingHttpHandler handler)
        => handler.Requests.Count(r => r.Uri.AbsolutePath.EndsWith("/info"));

    private async Task<(ServerListTabViewModel, ServerListCache)> Tab(SanabiRecordingHttpHandler handler)
    {
        var dataManager = Settings();
        dataManager.Hubs.Add(new Hub(new Uri(Hub), 0));
        var cache = new ServerListCache(new HubApi(new HttpClient(handler)), dataManager, () => [],
            TimeSpan.FromSeconds(30));
        // The window is only needed to connect.
        var tab = new ServerListTabViewModel(null!, dataManager, cache);
        await Refresh(cache);
        return (tab, cache);
    }

    /// <summary>
    ///     Shows the entry and opens it, counting its host lookups instead of doing them.
    /// </summary>
    private void Expand(ServerEntryViewModel entry)
    {
        CountLookups(entry.CacheData);
        entry.IsActive = true;
        entry.IsExpanded = true;
    }

    private void CountLookups(ServerStatusData data)
        => data.ResolveHost = _ =>
        {
            _hostLookups++;
            return Task.FromResult<IPAddress?>(IPAddress.Loopback);
        };

    private static async Task Refresh(ServerListCache cache)
    {
        cache.RequestRefresh();
        await WaitFor(() => cache.Status == RefreshListStatus.Updated);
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
