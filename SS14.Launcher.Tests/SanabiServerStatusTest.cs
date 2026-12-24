#nullable enable
using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using SS14.Launcher.Api;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.ServerStatus;
using static SS14.Launcher.Tests.SanabiRecordingHttpHandler;

namespace SS14.Launcher.Tests;

/// <summary>
///     Server status, server info and the hub list against malformed, failing and overlapping responses.
/// </summary>
[TestFixture]
[NonParallelizable] // Status requests queue behind downloads, which other tests start process-wide.
public sealed class SanabiServerStatusTest
{
    private const string ServerAddress = "ss14://server.invalid";
    private const string HubA = "https://a.hub.invalid/";
    private const string HubB = "https://b.hub.invalid/";

    [Test]
    public async Task UnreadableRoundStartTimeIsIgnored()
    {
        var handler = new SanabiRecordingHttpHandler(_ => Json("""{"name":"A","round_start_time":"soon"}"""));
        var data = new ServerStatusData(ServerAddress);

        await ServerStatusCache.UpdateStatusFor(data, new HttpClient(handler), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(data.Status, Is.EqualTo(ServerStatusCode.Online));
            Assert.That(data.RoundStartTime, Is.Null);
            Assert.That(handler.Requests, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void StatusReplacesOldRoundStartTimeAndDropsNullTags()
    {
        var data = new ServerStatusData(ServerAddress) { RoundStartTime = DateTime.UtcNow };
        var status = new ServerApi.ServerStatus("A [EN]", 0, 0, null, null, [null!, "rp:low"], null, null);

        ServerStatusCache.ApplyStatus(data, status, null);

        Assert.Multiple(() =>
        {
            Assert.That(data.RoundStartTime, Is.Null);
            Assert.That(data.Tags, Is.EqualTo(new[] { "rp:low", "lang:en" }));
        });
    }

    [Test]
    public async Task UnexpectedStatusErrorDoesNotEscape()
    {
        var handler = new SanabiRecordingHttpHandler(_ => throw new InvalidOperationException("boom"));
        var data = new ServerStatusData(ServerAddress);

        await ServerStatusCache.UpdateStatusFor(data, new HttpClient(handler), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(data.Status, Is.EqualTo(ServerStatusCode.HostErr));
            Assert.That(handler.Requests, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task CancelledStatusFetchLeavesStateAlone()
    {
        var handler = new SanabiRecordingHttpHandler(async (_, cancel) =>
        {
            await Task.Delay(Timeout.Infinite, cancel);
            return Json("{}");
        });
        var data = new ServerStatusData(ServerAddress);
        using var cancelSource = new CancellationTokenSource();

        var update = ServerStatusCache.UpdateStatusFor(data, new HttpClient(handler), cancelSource.Token);
        await WaitFor(() => handler.Requests.Count == 1);
        data.Status = ServerStatusCode.Online; // As written by whoever supersedes this fetch.
        await cancelSource.CancelAsync();
        await update;

        Assert.That(data.Status, Is.EqualTo(ServerStatusCode.Online));
    }

    [TestCase(typeof(InvalidOperationException))]
    [TestCase(typeof(OperationCanceledException))] // Our own timeout: the caller didn't cancel.
    public async Task FailedInfoFetchEndsInError(Type exception)
    {
        var data = OnlineServer();

        await ServerStatusCache.FetchInfoInto(data,
            _ => Task.FromException<ServerInfo?>((Exception)Activator.CreateInstance(exception)!));

        Assert.That(data.StatusInfo, Is.EqualTo(ServerStatusInfoCode.Error));
    }

    [Test]
    public async Task SupersededInfoFetchWritesNothing()
    {
        var data = OnlineServer();
        var slow = new TaskCompletionSource<ServerInfo?>();
        var first = ServerStatusCache.FetchInfoInto(data, _ => slow.Task);

        // What a refresh does.
        await data.InfoCancel!.CancelAsync();
        data.StatusInfo = ServerStatusInfoCode.NotFetched;
        await ServerStatusCache.FetchInfoInto(data, _ => Task.FromResult<ServerInfo?>(new ServerInfo { Desc = "new" }));

        slow.SetResult(new ServerInfo { Desc = "old" });
        await first;

        Assert.Multiple(() =>
        {
            Assert.That(data.StatusInfo, Is.EqualTo(ServerStatusInfoCode.Fetched));
            Assert.That(data.Description, Is.EqualTo("new"));
        });
    }

    [Test]
    public async Task BadHubEntriesAreSkippedAlone()
    {
        const string status = """{"name":"A","round_start_time":"soon","tags":[null]}""";
        var handler = new SanabiRecordingHttpHandler(request => Json(request.RequestUri!.Host == "a.hub.invalid"
            ? $$"""
                [null, {"statusData": {{status}} }, {"address":"ss14://shared.invalid"},
                 {"address":"ss14://one.invalid","statusData": {{status}} }]
                """
            : $$"""[{"address":"ss14://shared.invalid","statusData": {{status}} }]"""));
        var cache = Cache(handler);

        await Refresh(cache);

        Assert.Multiple(() =>
        {
            Assert.That(cache.Status, Is.EqualTo(RefreshListStatus.Updated));
            // The unusable copy from the first hub must not hide the good one from the second.
            Assert.That(cache.AllServers.Select(s => s.Address),
                Is.EqualTo(new[] { "ss14://one.invalid", "ss14://shared.invalid" }));
            Assert.That(handler.Requests, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task FailingHubsAreAskedOncePerRefresh()
    {
        var handler = new SanabiRecordingHttpHandler(_ => Json("{}", HttpStatusCode.InternalServerError));
        var cache = Cache(handler);

        await Refresh(cache);
        Assert.That(cache.Status, Is.EqualTo(RefreshListStatus.Error));
        await Refresh(cache);

        Assert.Multiple(() =>
        {
            Assert.That(cache.Status, Is.EqualTo(RefreshListStatus.Error));
            Assert.That(handler.Requests.Select(r => r.Uri.AbsoluteUri), Is.EquivalentTo(new[]
            {
                HubA + "api/servers", HubB + "api/servers", HubA + "api/servers", HubB + "api/servers",
            }));
        });
    }

    [Test]
    public async Task TimedOutRefreshEndsInPartialError()
    {
        var handler = new SanabiRecordingHttpHandler(async (request, cancel) =>
        {
            if (request.RequestUri!.Host == "b.hub.invalid")
                await Task.Delay(Timeout.Infinite, cancel);

            return ListOf(request);
        });
        var cache = Cache(handler, timeout: TimeSpan.FromMilliseconds(500));

        await Refresh(cache);

        Assert.That(cache.Status, Is.EqualTo(RefreshListStatus.PartialError));
    }

    [Test]
    public async Task SupersededRefreshChangesNothing()
    {
        // Hub B's first answer ignores cancellation, so the first refresh finishes after the second.
        var release = new TaskCompletionSource();
        var hubBRequests = 0;
        var handler = new SanabiRecordingHttpHandler(async (request, _) =>
        {
            if (request.RequestUri!.Host == "b.hub.invalid" && Interlocked.Increment(ref hubBRequests) == 1)
                await release.Task;

            return ListOf(request);
        });
        var cache = Cache(handler);

        cache.RequestRefresh();
        await WaitFor(() => handler.Requests.Count == 2);
        await Refresh(cache);
        release.SetResult();
        await Task.Delay(500); // Nothing observable marks the end of a refresh that does nothing.

        Assert.Multiple(() =>
        {
            Assert.That(cache.Status, Is.EqualTo(RefreshListStatus.Updated));
            Assert.That(cache.AllServers, Has.Count.EqualTo(2));
            Assert.That(handler.Requests, Has.Count.EqualTo(4));
        });
    }

    [Test]
    public async Task ASlowHubDoesNotHoldUpThoseBeforeIt()
    {
        var release = new TaskCompletionSource();
        var handler = new SanabiRecordingHttpHandler(async (request, _) =>
        {
            if (request.RequestUri!.Host == "b.hub.invalid")
                await release.Task;

            return ListOf(request);
        });
        var cache = Cache(handler);

        cache.RequestRefresh();
        await WaitFor(() => cache.AllServers.Count != 0);
        var first = cache.AllServers.Single();
        Assert.Multiple(() =>
        {
            Assert.That(first.HubAddress, Is.EqualTo(HubA));
            Assert.That(cache.IsListCurrent, Is.True);
            Assert.That(cache.Status, Is.EqualTo(RefreshListStatus.UpdatingMaster), "Not done yet");
        });

        release.SetResult();
        await WaitFor(() => cache.Status == RefreshListStatus.Updated);
        Assert.Multiple(() =>
        {
            Assert.That(cache.AllServers, Has.Count.EqualTo(2));
            Assert.That(cache.AllServers[0], Is.SameAs(first), "Open entries would be closed");
            Assert.That(handler.Requests, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task ServersAreNeverShownFromAHubOfLowerPriorityFirst()
    {
        var release = new TaskCompletionSource();
        var handler = new SanabiRecordingHttpHandler(async (request, _) =>
        {
            if (request.RequestUri!.Host == "a.hub.invalid")
                await release.Task;

            return Json("""[{"address":"ss14://shared.invalid","statusData":{"name":"A"}}]""");
        });
        var cache = Cache(handler);

        cache.RequestRefresh();
        await WaitFor(() => handler.Requests.Count == 2);
        await Task.Delay(300); // Hub B has long answered.
        Assert.That(cache.AllServers, Is.Empty);

        release.SetResult();
        await WaitFor(() => cache.Status == RefreshListStatus.Updated);
        Assert.That(cache.AllServers.Single().HubAddress, Is.EqualTo(HubA));
    }

    [Test]
    public async Task TheOldListStaysUnusableUntilTheRefreshIsOverAndGoesAwayIfItFails()
    {
        TaskCompletionSource? release = null;
        var handler = new SanabiRecordingHttpHandler(async (request, _) =>
        {
            if (release == null)
                return ListOf(request);

            await release.Task;
            return Json("{}", HttpStatusCode.InternalServerError);
        });
        var cache = Cache(handler);
        await Refresh(cache);
        Assert.That(cache.IsListCurrent, Is.True);

        release = new TaskCompletionSource();
        cache.RequestRefresh();
        Assert.Multiple(() =>
        {
            Assert.That(cache.AllServers, Has.Count.EqualTo(2));
            Assert.That(cache.IsListCurrent, Is.False);
        });

        release.SetResult();
        await WaitFor(() => cache.Status == RefreshListStatus.Error);
        Assert.Multiple(() =>
        {
            Assert.That(cache.AllServers, Is.Empty);
            Assert.That(cache.IsListCurrent, Is.True);
        });
    }

    private static ServerStatusData OnlineServer() => new(ServerAddress) { Status = ServerStatusCode.Online };

    private static HttpResponseMessage ListOf(HttpRequestMessage request)
        => Json($$$"""[{"address":"ss14://{{{request.RequestUri!.Host}}}","statusData":{"name":"A"}}]""");

    private static ServerListCache Cache(SanabiRecordingHttpHandler handler, TimeSpan? timeout = null)
    {
        // Never loaded, so the hubs stay in memory.
        var dataManager = new DataManager();
        dataManager.Hubs.Add(new Hub(new Uri(HubA), 0));
        dataManager.Hubs.Add(new Hub(new Uri(HubB), 1));

        return new ServerListCache(new HubApi(new HttpClient(handler)), dataManager, () => [],
            timeout ?? TimeSpan.FromSeconds(30));
    }

    private static async Task Refresh(ServerListCache cache)
    {
        cache.RequestRefresh();
        await WaitFor(() => cache.Status is RefreshListStatus.Updated or RefreshListStatus.PartialError
            or RefreshListStatus.Error);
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
