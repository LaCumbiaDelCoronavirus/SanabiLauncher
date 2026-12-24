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
}
