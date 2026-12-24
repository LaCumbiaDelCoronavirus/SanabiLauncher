#nullable enable
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Sanabi.Framework.Data;
using Sanabi.Framework.Proxy;
using SS14.Launcher.Api;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.SanabiProxy;
using SS14.Launcher.ViewModels.Login;

namespace SS14.Launcher.Tests;

// What the login screens say about an account's proxy, and a proxy that rejects its login.
public sealed partial class SanabiAccountRoutingTest
{
    private const string TunnelTarget = "https://target.invalid/";

    [Test]
    public void ALoginByEmailIsHintedWhereItCouldUseTheWrongIdentity(
        [Values] bool account,
        [Values] bool profile,
        [Values] bool spoofing)
    {
        Start(cfg =>
        {
            if (account)
                AddAccount(cfg, "stored", profile: null);
        });
        _cfg.SetCVar(SanabiCVars.PassSpoofedFingerprint, spoofing);
        if (profile)
            _proxyManager.AddProfile("unused");

        var screen = new LoginViewModel(null!, _authApi, _logins, _cfg);
        var raised = 0;
        screen.PropertyChanged += (_, e) => raised += e.PropertyName == nameof(screen.ShowEmailHint) ? 1 : 0;

        screen.EditingUsername = "user@example.invalid";
        Assert.That(screen.ShowEmailHint, Is.EqualTo(account && (profile || spoofing)));
        Assert.That(raised, Is.EqualTo(1));

        screen.EditingUsername = "user";
        Assert.That(screen.ShowEmailHint, Is.False);
    }

    [Test]
    public void LoginScreensNameTheStoredAccountTheyLogInTo()
    {
        var id = Guid.Empty;
        Start(cfg => id = AddAccount(cfg, "stored", profile: null));
        var server = new AuthServerInfo(new([_auth.Url]));
        var byName = new AuthApi.AuthenticateRequest("stored", "pass", server);

        Assert.Multiple(() =>
        {
            Assert.That(ExpiredScreen(id).LoginAccountId, Is.EqualTo(id));
            Assert.That(TwoFactorScreen(new AuthApi.AuthenticateRequest(id, "pass", server)).LoginAccountId, Is.EqualTo(id));
            Assert.That(TwoFactorScreen(byName with { StoredAccountId = id }).LoginAccountId, Is.EqualTo(id));
            Assert.That(TwoFactorScreen(byName).LoginAccountId, Is.Null);
            Assert.That(new LoginViewModel(null!, _authApi, _logins, _cfg).LoginAccountId, Is.Null);
        });

        AuthTfaViewModel TwoFactorScreen(AuthApi.AuthenticateRequest request) => new(null!, request, _logins, _authApi, _cfg);
    }

    [Test]
    public void AnAccountsOwnProfileIsLookedUpWithoutCheckingIt()
    {
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();

        Guid own = Guid.Empty, none = Guid.Empty, empty = Guid.Empty;
        Start(cfg =>
        {
            own = AddAccount(cfg, "own", Profile("own", ((IPEndPoint)proxy.LocalEndpoint).Port));
            none = AddAccount(cfg, "none", profile: null);
            empty = AddAccount(cfg, "empty", new SanabiProxyProfile { Name = "empty" });
        });

        Assert.That(_proxyManager.FindAccountProfile(own), Is.Null, "Its settings aren't loaded yet.");

        foreach (var id in new[] { own, none, empty })
            _logins.EnsureAuthServersLoaded(Account(id));

        Assert.Multiple(() =>
        {
            Assert.That(_proxyManager.FindAccountProfile(own)?.Name, Is.EqualTo("own"));
            Assert.That(_proxyManager.FindAccountProfile(none), Is.Null);
            Assert.That(_proxyManager.FindAccountProfile(empty), Is.Null);
            Assert.That(_proxyManager.FindAccountProfile(Guid.NewGuid()), Is.Null);
            Assert.That(proxy.Pending(), Is.False);
        });
    }

    [Test]
    public async Task ARejectedProxyLoginFailsTheProfileUntilCheckNow([Values] bool hasPassword)
    {
        var proxy = StartRefusingProxy(hasPassword ? "user" : "");
        await UseProfileAsync(proxy.Profile);
        var reason = hasPassword
            ? "the proxy rejected the username or password"
            : "the proxy requires a username and password";

        var thrown = Assert.ThrowsAsync<SanabiProxyBlockedException>(() => _http.GetAsync(TunnelTarget))!;

        Assert.That(thrown.Message, Is.EqualTo(
            $"Connection blocked: proxy profile '{proxy.Profile.Launcher!.DisplayString}' is not working ({reason})."));
        Assert.That(thrown.InnerException, Is.InstanceOf<HttpRequestException>());
        AssertRejected(reason);

        // The health check passes, as it only connects to the proxy. That must change nothing.
        await CheckAgainAsync(proxy.Profile);
        AssertRejected(reason);
        var sent = proxy.Requests.Count;
        Assert.ThrowsAsync<SanabiProxyBlockedException>(() => _http.GetAsync(TunnelTarget));
        Assert.That(proxy.Requests, Has.Count.EqualTo(sent));

        _proxyManager.Recheck();
        await WaitForAsync(() => _proxyManager.State == SanabiProxyState.Working);
        Assert.That(_proxyManager.LastError, Is.Null);
    }

    [Test]
    public async Task EditingTheProfileForgetsARejectedLogin()
    {
        var proxy = StartRefusingProxy("user");
        await UseProfileAsync(proxy.Profile);
        Assert.ThrowsAsync<SanabiProxyBlockedException>(() => _http.GetAsync(TunnelTarget));

        _proxyManager.UpdateProfile(proxy.Profile);

        await WaitForAsync(() => _proxyManager.State == SanabiProxyState.Working);
    }

    [Test]
    public async Task ACheckRunningWhenALoginIsRejectedCannotEndAsWorking()
    {
        var proxy = StartRefusingProxy("user");
        var gameProxy = new FakeSocks5Server();
        _proxies.Add(gameProxy);
        proxy.Profile.Game = new SanabiProxyEndpoint { Host = "127.0.0.1", Port = gameProxy.Port };
        await UseProfileAsync(proxy.Profile);

        var release = new TaskCompletionSource();
        gameProxy.Hold = release.Task;
        _proxyManager.ReportPossibleFailure(_proxyManager.ActiveProfile!.Launcher!);
        await WaitForAsync(() => _proxyManager.IsChecking);
        var checkedAt = _proxyManager.LastChecked;

        Assert.ThrowsAsync<SanabiProxyBlockedException>(() => _http.GetAsync(TunnelTarget));
        Assert.That(_proxyManager.IsChecking, Is.True, "The check has to outlast the rejection.");

        var seen = new ConcurrentQueue<SanabiProxyState>();
        _proxyManager.Changed += () => seen.Enqueue(_proxyManager.State);
        release.SetResult();
        await WaitForAsync(() => _proxyManager.LastChecked != checkedAt && !_proxyManager.IsChecking);

        Assert.That(seen, Is.Not.Empty.And.All.EqualTo(SanabiProxyState.Failed));
        AssertRejected("the proxy rejected the username or password");
    }

    [Test]
    public async Task ACheckThatFailsAfterARejectionShowsItsOwnReason()
    {
        var proxy = StartRefusingProxy("user");
        await UseProfileAsync(proxy.Profile);
        Assert.ThrowsAsync<SanabiProxyBlockedException>(() => _http.GetAsync(TunnelTarget));

        await proxy.DisposeAsync();
        await CheckAgainAsync(proxy.Profile);

        Assert.That(_proxyManager.LastError, Does.Contain("Couldn't reach proxy"));
    }

    [Test]
    public async Task AnotherAccountsRejectedLoginLeavesTheProfileInUseAlone()
    {
        var refusing = StartRefusingProxy("user");
        Guid active = Guid.Empty, other = Guid.Empty;
        Start(cfg =>
        {
            active = AddAccount(cfg, "active", StartProxy("active"));
            other = AddAccount(cfg, "other", refusing.Profile);
        });
        _logins.SetActiveAccountById(active);
        _logins.EnsureAuthServersLoaded(Account(other));
        await _proxyManager.EnsureTrafficAllowedAsync(CancellationToken.None);

        // Twice: with no session to remember it, the next request tries again.
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, TunnelTarget).ForAccount(other);
            Assert.ThrowsAsync<SanabiProxyBlockedException>(() => _http.SendAsync(request));
        }

        // Each time without the login, then with it.
        Assert.That(refusing.Requests, Has.Count.EqualTo(4));
        Assert.That(_proxyManager.State, Is.EqualTo(SanabiProxyState.Working));
        Assert.That(_proxyManager.LastError, Is.Null);
    }

    /// <summary>
    ///     The target server may have sent it, so it must not switch off the user's proxy.
    /// </summary>
    [Test]
    public async Task A407ResponseChangesNothing()
    {
        var proxy = StartRefusingProxy("user");
        await UseProfileAsync(proxy.Profile);

        using var response = await _http.GetAsync("http://target.invalid/");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ProxyAuthenticationRequired));
        Assert.That(_proxyManager.State, Is.EqualTo(SanabiProxyState.Working));
        Assert.That(_proxyManager.LastError, Is.Null);
    }

    /// <summary>
    ///     Makes it the profile in use and waits for its first check.
    /// </summary>
    private async Task UseProfileAsync(SanabiProxyProfile profile)
    {
        var id = Guid.Empty;
        Start(cfg => id = AddAccount(cfg, "account", profile));
        _logins.SetActiveAccountById(id);
        await _proxyManager.EnsureTrafficAllowedAsync(CancellationToken.None);
        await WaitForAsync(() => !_proxyManager.IsChecking);
    }

    /// <summary>
    ///     Runs the health check of the profile in use, without forgetting anything as "Check now" does.
    /// </summary>
    private async Task CheckAgainAsync(SanabiProxyProfile profile)
    {
        var checkedAt = _proxyManager.LastChecked;
        Assert.That(_proxyManager.ActiveProfile!.Id, Is.EqualTo(profile.Id));
        _proxyManager.ReportPossibleFailure(_proxyManager.ActiveProfile.Launcher!);
        await WaitForAsync(() => _proxyManager.LastChecked != checkedAt && !_proxyManager.IsChecking);
    }

    private void AssertRejected(string reason)
    {
        Assert.That(_proxyManager.State, Is.EqualTo(SanabiProxyState.Failed));
        Assert.That(_proxyManager.LastError, Is.EqualTo($"Launcher proxy: {reason}"));
    }

    private RefusingHttpProxy StartRefusingProxy(string username)
    {
        var proxy = new RefusingHttpProxy(username);
        _proxies.Add(proxy);
        return proxy;
    }

    /// <summary>
    ///     An HTTP proxy on loopback that answers everything with 407, a <c>CONNECT</c> as much as a plain request.
    /// </summary>
    private sealed class RefusingHttpProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public RefusingHttpProxy(string username)
        {
            _listener.Start();
            Profile = new SanabiProxyProfile
            {
                Name = "refusing",
                Launcher = new SanabiProxyEndpoint
                {
                    Protocol = SanabiProxyProtocol.Http,
                    Host = "127.0.0.1",
                    Port = ((IPEndPoint)_listener.LocalEndpoint).Port,
                    Username = username,
                    Password = username.Length == 0 ? "" : "hunter2",
                },
            };
            _ = AcceptLoopAsync();
        }

        public SanabiProxyProfile Profile { get; }
        public ConcurrentQueue<string> Requests { get; } = new();

        private async Task AcceptLoopAsync()
        {
            while (true)
            {
                try
                {
                    _ = ServeAsync(await _listener.AcceptTcpClientAsync());
                }
                catch (Exception)
                {
                    return;
                }
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    while (true)
                    {
                        var head = new StringBuilder();
                        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                            head.Append((char)(await FakeSocks5Server.ReadAsync(stream, 1, CancellationToken.None))[0]);

                        Requests.Enqueue(head.ToString().Split("\r\n")[0]);
                        await stream.WriteAsync(
                            "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"test\"\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
                    }
                }
                catch (Exception)
                {
                    // Closed.
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            _listener.Stop();
            return ValueTask.CompletedTask;
        }
    }
}
