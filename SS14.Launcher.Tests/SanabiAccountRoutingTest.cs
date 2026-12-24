#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using Sanabi.Framework.Data;
using Sanabi.Framework.Proxy;
using SS14.Launcher.Api;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.Logins;
using SS14.Launcher.Models.SanabiProxy;
using SS14.Launcher.ViewModels.Login;

namespace SS14.Launcher.Tests;

/// <summary>
///     Requests of an account go through its own proxy profile and carry its own fingerprint, whichever account is
///         active. Uses the launcher's real HTTP stack, with a loopback proxy per account.
/// </summary>
[TestFixture]
[NonParallelizable] // Uses settings.db, the localization manager and LazySanabiConfig.
public sealed partial class SanabiAccountRoutingTest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private const string Direct = "direct";

    private FakeAuthServer _auth = null!;
    private List<IAsyncDisposable> _proxies = null!;
    private DataManager _cfg = null!;
    private SanabiProxyManager _proxyManager = null!;
    private LoginManager _logins = null!;
    private HttpClient _http = null!;
    private AuthApi _authApi = null!;

    [OneTimeSetUp]
    public void RegisterLocalization() => SanabiAuthApiTest.RegisterLocalization();

    [OneTimeTearDown]
    public void UnregisterLocalization() => SanabiAuthApiTest.UnregisterLocalization();

    [SetUp]
    public void SetUp()
    {
        LauncherPaths.CreateDirs();
        SqliteConnection.ClearAllPools();
        File.Delete(Path.Combine(LauncherPaths.DirUserData, "settings.db"));

        _auth = new FakeAuthServer();
        _proxies = [];
    }

    [TearDown]
    public async Task TearDown()
    {
        // Also stops the health checks.
        foreach (var profile in _proxyManager.Profiles.ToArray())
            _proxyManager.RemoveProfile(profile.Id);

        _http.Dispose();
        _cfg.Close();
        _auth.Dispose();
        foreach (var proxy in _proxies)
            await proxy.DisposeAsync();
    }

    [Test]
    public async Task LoggingInAgainUsesTheAccountsOwnProxyAndFingerprint([Values] bool twoFactor)
    {
        Guid other = Guid.Empty, expired = Guid.Empty;
        Start(cfg =>
        {
            other = AddAccount(cfg, "other", StartProxy("other"));
            expired = AddAccount(cfg, "expired", StartProxy("expired"));
        });
        ShowLoginOf(expired, previouslyActive: other);

        BaseLoginViewModel screen;
        if (twoFactor)
        {
            var request = new AuthApi.AuthenticateRequest(expired, "pass", new AuthServerInfo(new([_auth.Url])));
            _logins.EnsureAuthServersLoaded(Account(expired));
            var twoFactorScreen = new AuthTfaViewModel(null!, request, _logins, _authApi, _cfg) { Code = "123456" };
            twoFactorScreen.ConfirmTfa();
            screen = twoFactorScreen;
        }
        else
        {
            var expiredScreen = ExpiredScreen(expired);
            expiredScreen.OnLogInButtonPressed();
            screen = expiredScreen;
        }

        // The login, and the logout of the old token.
        await WaitForAsync(() => !screen.Busy);
        Assert.That(_logins.ActiveAccount?.UserId, Is.EqualTo(expired));
        AssertRequests(
            ("expired", "authenticate", Fingerprint(expired)),
            ("expired", "logout", Fingerprint(expired)));
        Assert.That(Fingerprint(expired), Is.Not.EqualTo(Fingerprint(other)));
    }

    [Test]
    public async Task LoggingInAgainWithoutAProfileConnectsDirectly()
    {
        Guid other = Guid.Empty, expired = Guid.Empty;
        Start(cfg =>
        {
            other = AddAccount(cfg, "other", StartProxy("other"));
            expired = AddAccount(cfg, "expired", profile: null);
        });
        ShowLoginOf(expired, previouslyActive: other);

        var screen = ExpiredScreen(expired);
        screen.OnLogInButtonPressed();

        await WaitForAsync(() => !screen.Busy);
        AssertRequests(
            (Direct, "authenticate", Fingerprint(expired)),
            (Direct, "logout", Fingerprint(expired)));
    }

    /// <summary>
    ///     The previous account's proxy works, so only the check of the account's own can stop the password.
    /// </summary>
    [Test]
    public async Task LoggingInAgainSendsNothingWhileTheAccountsProxyIsDown()
    {
        Guid other = Guid.Empty, expired = Guid.Empty;
        Start(cfg =>
        {
            other = AddAccount(cfg, "other", StartProxy("other"));
            expired = AddAccount(cfg, "expired", DeadProxy("dead"));
        });
        ShowLoginOf(expired, previouslyActive: other);

        var screen = ExpiredScreen(expired);
        screen.OnLogInButtonPressed();

        await WaitForAsync(() => !screen.Busy);
        Assert.That(screen.OverlayControl, Is.Not.Null, "The failure must be shown.");
        Assert.That(_auth.Requests, Is.Empty);
    }

    /// <summary>
    ///     Nothing about the abandoned login may stick to what is sent afterwards.
    /// </summary>
    [Test]
    public async Task OtherRequestsKeepTheProfileInUse()
    {
        Guid other = Guid.Empty, expired = Guid.Empty;
        Start(cfg =>
        {
            other = AddAccount(cfg, "other", StartProxy("other"));
            expired = AddAccount(cfg, "expired", StartProxy("expired"));
        });
        ShowLoginOf(expired, previouslyActive: other);

        _ = ExpiredScreen(expired);
        await _authApi.LogoutTokenAsync("token", new AuthServerInfo(new([_auth.Url])), expired);
        using (await _http.GetAsync(_auth.Url + "background"))
        {
        }

        Assert.That(_auth.Requests.Select(request => (request.Via, request.Path)), Is.EqualTo(new[]
        {
            ("expired", "logout"),
            ("other", "background"),
        }));
    }

    /// <summary>
    ///     A request waiting for the check of one account's proxy goes out as whoever is active by then.
    /// </summary>
    [Test]
    public async Task SwitchingAccountsWhileARequestWaitsSwitchesItsWholeIdentity()
    {
        // Accepts connections but never answers, so the check doesn't finish.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();

        Guid first = Guid.Empty, second = Guid.Empty;
        Start(cfg =>
        {
            first = AddAccount(cfg, "first", Profile("silent", ((IPEndPoint)silent.LocalEndpoint).Port));
            second = AddAccount(cfg, "second", StartProxy("second"));
        });
        _logins.SetActiveAccountById(first);

        var request = _http.GetAsync(_auth.Url + "background");
        _logins.SetActiveAccountById(second);
        (await request.WaitAsync(Timeout)).Dispose();

        AssertRequests(("second", "background", Fingerprint(second)));
    }

    /// <summary>
    ///     Unloaded settings read as their defaults, which would be a direct connection.
    /// </summary>
    [Test]
    public void AnAccountWithoutLoadedSettingsSendsNothing()
    {
        var id = Guid.Empty;
        Start(cfg => id = AddAccount(cfg, "account", StartProxy("account")));

        var request = new HttpRequestMessage(HttpMethod.Get, _auth.Url).ForAccount(id);

        Assert.ThrowsAsync<HttpRequestException>(() => _http.SendAsync(request));
        Assert.That(_auth.Requests, Is.Empty);
    }

    /// <summary>
    ///     Every account at once: token, proxy and fingerprint must belong together in each request, whichever account
    ///         is active, and the account whose proxy is down must be the only one missing.
    /// </summary>
    [Test]
    public async Task RefreshAllTokensKeepsAccountsApart([Values("first", "second", "direct", "down", null)] string? active)
    {
        var ids = new Dictionary<string, Guid>();
        Start(cfg =>
        {
            ids["first"] = AddAccount(cfg, "first", StartProxy("first"));
            // Little time left, so this one is refreshed rather than checked.
            ids["second"] = AddAccount(cfg, "second", StartProxy("second"), daysLeft: 1);
            ids["direct"] = AddAccount(cfg, "direct", profile: null);
            ids["down"] = AddAccount(cfg, "down", DeadProxy("down"));
        });
        if (active != null)
            _logins.SetActiveAccountById(ids[active]);

        await _logins.RefreshAllTokens();

        AssertRequests(
            ("first", "ping", Fingerprint(ids["first"])),
            ("second", "refresh", Fingerprint(ids["second"])),
            (Direct, "ping", Fingerprint(ids["direct"])));
        Assert.That(_auth.Requests.Where(request => request.Path == "ping").Select(request => (request.Via, request.Token)),
            Is.EquivalentTo(new[] { ("first", "first-token"), (Direct, "direct-token") }));
        Assert.That(Account(ids["down"]).Status, Is.EqualTo(AccountLoginStatus.Unsure), "Blocked isn't expired.");
    }

    /// <summary>
    ///     Looks at every step of a switch, as a download thread could at any moment.
    /// </summary>
    [Test]
    public async Task SwitchingAccountsNeverMixesTheirIdentities()
    {
        Guid first = Guid.Empty, second = Guid.Empty;
        SanabiProxyProfile firstProfile = StartProxy("first"), secondProfile = StartProxy("second");
        Start(cfg =>
        {
            first = AddAccount(cfg, "first", firstProfile);
            second = AddAccount(cfg, "second", secondProfile);
        });
        _logins.SetActiveAccountById(first);
        await _proxyManager.EnsureTrafficAllowedAsync(CancellationToken.None);

        var routes = new List<Task<SanabiLauncherRoute>>();
        void Probe() => routes.Add(_proxyManager.GetRouteAsync(accountId: null, CancellationToken.None).AsTask());
        _logins.PropertyChanged += (_, _) => Probe();
        _logins.BeforeActiveAccountUpdate += _ => Probe();
        _cfg.OnSpoofedFingerprintRegenerated += Probe;
        _logins.AfterActiveAccountUpdate += _ => Probe();
        _logins.SetActiveAccountById(second);

        var seen = (await Task.WhenAll(routes).WaitAsync(Timeout))
            .Select(route => (route.Proxy!.Port, route.Identity!.Fingerprint)).ToArray();
        Assert.That(seen, Has.Length.EqualTo(4));
        Assert.That(seen.Distinct(), Is.SubsetOf(new[]
        {
            (firstProfile.Launcher!.Port, (string?)Fingerprint(first)),
            (secondProfile.Launcher!.Port, Fingerprint(second)),
        }));
        Assert.That(seen[^1].Fingerprint, Is.EqualTo(Fingerprint(second)));
    }

    [Test]
    public async Task FingerprintSettingsApplyToTheNextRequest()
    {
        var id = Guid.Empty;
        Start(cfg => id = AddAccount(cfg, "account", StartProxy("account")));
        _logins.SetActiveAccountById(id);
        Assert.That(await SentFingerprintAsync(), Is.EqualTo(Fingerprint(id)));

        _cfg.SetAccountCVar(SanabiAccountCVars.SpoofingSeed, id, 42L);
        _cfg.RegenerateSpoofedFingerprint();
        Assert.That(await SentFingerprintAsync(), Is.EqualTo(Fingerprint(id)));

        _cfg.SetCVar(SanabiCVars.PassSpoofedFingerprint, false);
        Assert.That(await SentFingerprintAsync(), Is.EqualTo(_cfg.GetCVar(CVars.Fingerprint)));

        _cfg.SetCVar(SanabiCVars.PassFingerprint, false);
        Assert.That(await SentFingerprintAsync(), Is.Null);

        async Task<string?> SentFingerprintAsync()
            => (await _proxyManager.GetRouteAsync(accountId: null, CancellationToken.None)).Identity!.Fingerprint;
    }

    [Test]
    public async Task OnlyAFailureOfTheProfileInUseChecksItAgain()
    {
        Guid active = Guid.Empty, inactive = Guid.Empty;
        Start(cfg =>
        {
            active = AddAccount(cfg, "active", StartProxy("active"));
            inactive = AddAccount(cfg, "inactive", StartProxy("inactive"));
        });
        _logins.SetActiveAccountById(active);
        _logins.EnsureAuthServersLoaded(Account(inactive));
        var ownRoute = await _proxyManager.GetRouteAsync(accountId: null, CancellationToken.None);
        var otherRoute = await _proxyManager.GetRouteAsync(inactive, CancellationToken.None);
        await WaitForAsync(() => !_proxyManager.IsChecking);
        var checkedAt = _proxyManager.LastChecked;

        _proxyManager.ReportPossibleFailure(otherRoute);
        await Task.Delay(300);
        Assert.That(_proxyManager.LastChecked, Is.EqualTo(checkedAt));

        _proxyManager.ReportPossibleFailure(ownRoute);
        await WaitForAsync(() => _proxyManager.LastChecked != checkedAt);
    }

    [Test]
    public async Task LoggingInByNameUsesTheStoredAccountsProxyAndFingerprint([Values] bool twoFactor)
    {
        Guid other = Guid.Empty, stored = Guid.Empty;
        Start(cfg =>
        {
            // The same name on another auth server is somebody else.
            AddAccount(cfg, "Stored", StartProxy("elsewhere"), authServer: "https://elsewhere.invalid/");
            other = AddAccount(cfg, "other", StartProxy("other"));
            stored = AddAccount(cfg, "Stored", StartProxy("stored"));
        });
        _logins.SetActiveAccountById(other);
        _auth.LoginAnswer = stored;

        BaseLoginViewModel screen;
        if (twoFactor)
        {
            var server = new AuthServerInfo(new([_auth.Url]));
            var request = new AuthApi.AuthenticateRequest("sTORED", "pass", server)
            {
                StoredAccountId = _logins.FindStoredAccount("sTORED", server)!.UserId,
            };
            var twoFactorScreen = new AuthTfaViewModel(null!, request, _logins, _authApi, _cfg) { Code = "123456" };
            twoFactorScreen.ConfirmTfa();
            screen = twoFactorScreen;
        }
        else
        {
            screen = LogInByName("sTORED");
        }

        await WaitForAsync(() => !screen.Busy);
        Assert.That(_auth.Requests.Select(request => (request.Via, request.Path, request.Fingerprint)).Take(2), Is.EqualTo(new[]
        {
            ("stored", "authenticate", Fingerprint(stored)),
            ("stored", "logout", Fingerprint(stored)),
        }));
        Assert.That(_auth.Requests.Select(request => request.Via), Has.All.EqualTo("stored"));
    }

    [Test]
    public async Task LoggingInByNameToAnotherAuthServerIgnoresTheStoredAccount()
    {
        Guid other = Guid.Empty;
        Start(cfg =>
        {
            other = AddAccount(cfg, "other", StartProxy("other"));
            AddAccount(cfg, "stored", StartProxy("stored"), authServer: "https://elsewhere.invalid/");
        });
        _logins.SetActiveAccountById(other);
        _auth.LoginAnswer = Guid.NewGuid();

        var screen = LogInByName("stored");

        await WaitForAsync(() => !screen.Busy);
        Assert.That((_auth.Requests[0].Via, _auth.Requests[0].Fingerprint), Is.EqualTo(("other", Fingerprint(other))));
    }

    [Test]
    public void UnusableSavedAuthServersAreSkipped()
    {
        Start(cfg => AddAccount(cfg, "stored", StartProxy("stored"), authServer: $",|{_auth.Url}"));

        var account = _logins.FindStoredAccount("stored", new AuthServerInfo(new([_auth.Url])));

        Assert.That(account?.SupportedAuthServers!.Select(server => server.UrlSet.Urls.Single()), Is.EqualTo(new[] { _auth.Url }));
    }

    // HELPERS

    private LoginViewModel LogInByName(string name)
    {
        var screen = new LoginViewModel(null!, _authApi, _logins, _cfg)
        {
            EditingUsername = name,
            EditingPassword = "pass",
            EditingPrimaryAuthServer = _auth.Url,
        };
        screen.OnLogInButtonPressed();
        return screen;
    }

    /// <summary>
    ///     Saves the accounts and starts a launcher that has activated none of them, wired up like in Program.
    /// </summary>
    private void Start(Action<DataManager> addAccounts)
    {
        var setup = new DataManager();
        setup.Load();
        setup.SetCVar(SanabiCVars.PassSpoofedFingerprint, true);
        addAccounts(setup);
        setup.Close();

        _cfg = new DataManager();
        _cfg.Load();
        _proxyManager = new SanabiProxyManager(_cfg);
        _http = SanabiProxyHttp.CreateHttpClient(_proxyManager);
        _cfg.OnSpoofedFingerprintRegenerated += () =>
        {
            _http.DefaultRequestHeaders.Remove(ConfigConstants.LauncherFingerprintKey);
            _http.DefaultRequestHeaders.Add(ConfigConstants.LauncherFingerprintKey, _cfg.DynamicFingerprint.ToString());
        };
        _authApi = new AuthApi(_http, _cfg);
        _logins = new LoginManager(_cfg, _authApi);
        SanabiAuthManager.Initialize(_cfg);
        _logins.AfterActiveAccountUpdate += SanabiAuthManager.OnAccountUpdated;
        _proxyManager.Initialize(_logins);
        _logins.Initialise();
    }

    private Guid AddAccount(DataManager cfg, string name, SanabiProxyProfile? profile, int daysLeft = 30, string? authServer = null)
    {
        var id = Guid.NewGuid();
        cfg.AddLogin(new LoginInfo
        {
            UserId = id,
            Username = name,
            Token = new LoginToken(name + "-token", DateTimeOffset.UtcNow.AddDays(daysLeft)),
        });
        cfg.AssignAccountCVars([id], typeof(SanabiAccountCVars), overwrite: false);
        cfg.SetAccountCVar(SanabiAccountCVars.AuthServers, id, authServer ?? _auth.Url);

        if (profile != null)
        {
            var profiles = SanabiProxyProfilesCVar.Parse(cfg.GetCVar(SanabiCVars.ProxyProfiles));
            cfg.SetCVar(SanabiCVars.ProxyProfiles, SanabiProxyProfilesCVar.Serialize([.. profiles, profile]));
            cfg.SetAccountCVar(SanabiAccountCVars.ProxyProfile, id, profile.Id);
        }

        return id;
    }

    private SanabiProxyProfile StartProxy(string name)
    {
        var proxy = new FakeSocks5Server { OnTunnel = stream => _auth.ServeAsync(stream, via: name) };
        _proxies.Add(proxy);
        return Profile(name, proxy.Port);
    }

    private static SanabiProxyProfile DeadProxy(string name)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return Profile(name, ((IPEndPoint)listener.LocalEndpoint).Port);
    }

    private static SanabiProxyProfile Profile(string name, int port) => new()
    {
        Name = name,
        Launcher = new SanabiProxyEndpoint { Protocol = SanabiProxyProtocol.Socks5, Host = "127.0.0.1", Port = port },
    };

    /// <summary>
    ///     What MainWindowViewModel.TrySwitchToAccount does for an expired account.
    /// </summary>
    private void ShowLoginOf(Guid expired, Guid previouslyActive)
    {
        _logins.SetActiveAccountById(previouslyActive);
        ((LoginManager.ActiveLoginData)Account(expired)).SetStatus(AccountLoginStatus.Expired);
        _logins.SetActiveAccount(null);
        _auth.LoginAnswer = expired;
    }

    private ExpiredLoginViewModel ExpiredScreen(Guid id)
        => new(null!, _cfg, _authApi, _logins, Account(id)) { EditingPassword = "pass" };

    private LoggedInAccount Account(Guid id) => _logins.Logins.Lookup(id).Value;

    private string Fingerprint(Guid id)
        => DataManager.DeriveSpoofedFingerprint(unchecked((ulong)_cfg.GetAccountCVar(SanabiAccountCVars.SpoofingSeed, id))).ToString();

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var cancel = new CancellationTokenSource(Timeout);
        while (!condition())
            await Task.Delay(10, cancel.Token);
    }

    private void AssertRequests(params (string Via, string Path, string Fingerprint)[] expected)
        => Assert.That(_auth.Requests.Select(request => (request.Via, request.Path, request.Fingerprint)), Is.EquivalentTo(expected));

    /// <summary>
    ///     An auth server on loopback that keeps connections open and records which way each request came.
    /// </summary>
    private sealed class FakeAuthServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentQueue<Request> _requests = new();

        public FakeAuthServer()
        {
            _listener.Start();
            _ = AcceptLoopAsync();
        }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
        public Request[] Requests => _requests.ToArray();

        private async Task AcceptLoopAsync()
        {
            while (true)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync();
                    _ = ServeAsync(client.GetStream(), via: Direct);
                }
                catch (Exception)
                {
                    return;
                }
            }
        }

        public async Task ServeAsync(Stream stream, string via)
        {
            try
            {
                while (true)
                {
                    var head = await ReadHeadAsync(stream);
                    await SkipBodyAsync(stream, head);
                    var fingerprint = Regex.Match(head, $"^{ConfigConstants.LauncherFingerprintKey}: (.*)\r$", RegexOptions.Multiline);
                    var path = head.Split(' ')[1].Split('/')[^1];
                    var token = Regex.Match(head, "SS14Auth (.*)\r").Groups[1].Value;
                    _requests.Enqueue(new Request(via, path, fingerprint.Groups[1].Value, token));

                    var body = $$"""
                        {"token":"new","username":"name","userId":"{{LoginAnswer}}","newToken":"new","expireTime":"2100-01-01T00:00:00Z"}
                        """;
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n{body}"));
                }
            }
            catch (Exception)
            {
                // Closed.
            }
        }

        /// <summary>
        ///     Whose login an authentication request is answered with.
        /// </summary>
        public Guid LoginAnswer { get; set; }

        private static async Task<string> ReadHeadAsync(Stream stream)
        {
            var head = new StringBuilder();
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                head.Append((char)(await FakeSocks5Server.ReadAsync(stream, 1, CancellationToken.None))[0]);

            return head.ToString();
        }

        private static async Task SkipBodyAsync(Stream stream, string head)
        {
            if (Regex.Match(head, "Content-Length: (\\d+)") is { Success: true } length)
            {
                await FakeSocks5Server.ReadAsync(stream, int.Parse(length.Groups[1].Value), CancellationToken.None);
                return;
            }

            if (!head.Contains("Transfer-Encoding: chunked"))
                return;

            // The launcher's bodies are small: one chunk and the end.
            var body = new StringBuilder();
            while (!body.ToString().EndsWith("0\r\n\r\n", StringComparison.Ordinal))
                body.Append((char)(await FakeSocks5Server.ReadAsync(stream, 1, CancellationToken.None))[0]);
        }

        public void Dispose() => _listener.Dispose();

        public sealed record Request(string Via, string Path, string Fingerprint, string Token);
    }
}
