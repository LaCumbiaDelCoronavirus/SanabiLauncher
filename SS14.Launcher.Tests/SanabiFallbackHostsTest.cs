#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using Sanabi.Framework.Data;
using SS14.Launcher.Api;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.Logins;
using SS14.Launcher.Models.ServerStatus;
using SS14.Launcher.ViewModels.Login;
using static SS14.Launcher.Tests.SanabiRecordingHttpHandler;

namespace SS14.Launcher.Tests;

/// <summary>
///     Official services have a fallback host, asked only if the main one fails, as in vanilla. Other hubs have none.
/// </summary>
[TestFixture]
[NonParallelizable] // Uses settings.db and the localization manager.
public sealed class SanabiFallbackHostsTest
{
    private const string Hub = "https://hub.spacestation14.com/";
    private const string HubFallback = "https://hub.fallback.spacestation14.com/";
    private const string Custom = "https://custom.hub.invalid/";

    private DataManager _cfg = null!;

    [OneTimeSetUp]
    public void RegisterLocalization() => SanabiAuthApiTest.RegisterLocalization();

    [OneTimeTearDown]
    public void UnregisterLocalization() => SanabiAuthApiTest.UnregisterLocalization();

    [SetUp]
    public void LoadFreshSettings()
    {
        LauncherPaths.CreateDirs();
        SqliteConnection.ClearAllPools();
        File.Delete(Path.Combine(LauncherPaths.DirUserData, "settings.db"));
        _cfg = new DataManager();
        _cfg.Load();
    }

    [TearDown]
    public void CloseSettings() => _cfg.Close();

    [Test]
    public async Task HubListFallsBackButServerInfoDoesNot()
    {
        _cfg.Hubs.Add(new Hub(new Uri(Custom), 0));
        var handler = MainHostsDown();

        var cache = await RefreshAsync(handler);

        Assert.That(Urls(handler), Is.EquivalentTo(new[]
        {
            Hub + "api/servers", HubFallback + "api/servers", Custom + "api/servers",
        }));

        // The filters and saved settings know the hub by its main address, whichever host answered.
        var server = cache.AllServers.Single();
        Assert.That(server.HubAddress, Is.EqualTo(Hub));

        ((IServerSource)cache).UpdateInfoFor(server);
        await WaitForAsync(() => server.StatusInfo == ServerStatusInfoCode.Error);
        Assert.That(Urls(handler).Skip(3), Is.EqualTo(new[] { Hub + "api/servers/info?url=ss14%3A%2F%2Fserver.invalid" }));
    }

    [Test]
    public async Task AWorkingHubIsAskedOnce()
    {
        var handler = new SanabiRecordingHttpHandler(ServerList);
        await RefreshAsync(handler);
        Assert.That(Urls(handler), Is.EqualTo(new[] { Hub + "api/servers" }));
    }

    [Test]
    public async Task AHubBothBuiltInAndAddedByHandIsAskedOnce()
    {
        _cfg.SetCVar(SanabiCVars.EnableCommunityHubs, true);
        _cfg.Hubs.Add(new Hub(new Uri("https://HUB.simplestation.org"), 0));
        _cfg.Hubs.Add(new Hub(new Uri(Hub), 1));
        _cfg.Hubs.Add(new Hub(new Uri(Custom), 2));
        var handler = new SanabiRecordingHttpHandler(ServerList);

        await RefreshAsync(handler);

        Assert.That(Urls(handler), Is.EquivalentTo(ConfigConstants.CommunityHubUrls.Select(hub => hub.AbsoluteUri)
            .Append(Hub).Append(Custom).Select(hub => hub + "api/servers")));
    }

    [TestCase("https://auth.spacestation14.com/", true)]
    [TestCase("https://AUTH.spacestation14.com", true)]
    [TestCase("https://auth.custom.invalid/", false)]
    public async Task FreshLoginFallsBackOnTheOfficialServer(string typed, bool official)
    {
        var handler = new SanabiRecordingHttpHandler(_ => throw new HttpRequestException("down"));
        var authApi = new AuthApi(new HttpClient(handler), _cfg);
        var logins = new LoginManager(_cfg, authApi);
        logins.Initialise();
        var screen = new LoginViewModel(null!, authApi, logins, _cfg)
        {
            EditingUsername = "user",
            EditingPassword = "pass",
            EditingPrimaryAuthServer = typed,
        };

        screen.OnLogInButtonPressed();
        await WaitForAsync(() => !screen.Busy);

        string[] servers = official
            ? ["https://auth.spacestation14.com/", "https://auth.fallback.spacestation14.com/"]
            : [typed];
        Assert.That(Urls(handler), Is.EqualTo(servers.Select(server => server + "api/auth/authenticate")));
    }

    [Test]
    public async Task CopiedLauncherInfoRequestFallsBack()
    {
        var handler = MainHostsDown();
        await new SanabiUpstreamMimicry(new HttpClient(handler), _cfg).FireStartupRequestsAsync();

        Assert.That(Urls(handler), Is.EqualTo(new[]
        {
            "https://launcher-data.cdn.spacestation14.com/info.json",
            "https://launcher-data.fallback.cdn.spacestation14.com/info.json",
        }));
    }

    private static SanabiRecordingHttpHandler MainHostsDown() => new(request
        => request.RequestUri!.Host.Contains(".fallback.") ? ServerList(request) : throw new HttpRequestException("down"));

    private static HttpResponseMessage ServerList(HttpRequestMessage request)
        => Json("""[{"address":"ss14://server.invalid","statusData":{"name":"A"}}]""");

    private async Task<ServerListCache> RefreshAsync(SanabiRecordingHttpHandler handler)
    {
        var cache = new ServerListCache(new HubApi(new HttpClient(handler)), _cfg,
            () => SanabiBuiltInHubs.GetEnabled(_cfg), TimeSpan.FromSeconds(30));
        cache.RequestRefresh();
        await WaitForAsync(() => cache.Status is RefreshListStatus.Updated or RefreshListStatus.PartialError or RefreshListStatus.Error);
        return cache;
    }

    private static IEnumerable<string> Urls(SanabiRecordingHttpHandler handler)
        => handler.Requests.Select(request => request.Uri.AbsoluteUri);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(10, cancel.Token);
    }
}
