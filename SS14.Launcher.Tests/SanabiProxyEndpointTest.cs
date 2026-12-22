#nullable enable
using System;
using NUnit.Framework;
using Sanabi.Framework.Proxy;

namespace SS14.Launcher.Tests;

/// <summary>
///     Field-level guarantees of <see cref="SanabiProxyEndpoint"/>: validation (the UI gate that stops a malformed
///         proxy being saved), URI/credential construction, and host matching for credential lookup. Proxy routing
///         is fail-closed, so a validation hole or a credential handed to the wrong host is a leak, not a nuisance.
///     <see cref="SanabiProxyTest"/> covers live probing and profile round-tripping; this stays in-memory.
/// </summary>
[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class SanabiProxyEndpointTest
{
    private static SanabiProxyEndpoint Endpoint(
        SanabiProxyProtocol protocol = SanabiProxyProtocol.Socks5,
        string host = "proxy.example",
        int port = 1080,
        string username = "",
        string password = "")
        => new() { Protocol = protocol, Host = host, Port = port, Username = username, Password = password };

    [Test]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("has space")]
    [TestCase("has/slash")]
    [TestCase("user@host")]
    public void RejectsBadHost(string host)
    {
        Assert.That(Endpoint(host: host).IsValid(requireUdp: false, out var error), Is.False);
        Assert.That(error, Is.EqualTo(SanabiProxyValidationError.BadHost));
    }

    [Test]
    [TestCase(0)]
    [TestCase(-1)]
    [TestCase(65536)]
    public void RejectsBadPort(int port)
    {
        Assert.That(Endpoint(port: port).IsValid(requireUdp: false, out var error), Is.False);
        Assert.That(error, Is.EqualTo(SanabiProxyValidationError.BadPort));
    }

    [Test]
    public void RejectsOverlongCredentials()
    {
        // SOCKS5 length-prefixes each credential with a single byte, so >255 UTF-8 bytes can't be sent.
        var endpoint = Endpoint(username: new string('a', 256));
        Assert.That(endpoint.IsValid(requireUdp: false, out var error), Is.False);
        Assert.That(error, Is.EqualTo(SanabiProxyValidationError.CredentialsTooLong));
    }

    [Test]
    public void AcceptsAWellFormedEndpoint()
    {
        Assert.That(Endpoint(username: "user", password: "pw").IsValid(requireUdp: true, out var error), Is.True);
        Assert.That(error, Is.EqualTo(SanabiProxyValidationError.None));
    }

    [Test]
    public void OnlySocks5CarriesUdp()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Endpoint(SanabiProxyProtocol.Socks5).SupportsUdp, Is.True);
            Assert.That(Endpoint(SanabiProxyProtocol.Socks4a).SupportsUdp, Is.False);
            Assert.That(Endpoint(SanabiProxyProtocol.Http).SupportsUdp, Is.False);
        });

        // requireUdp rejects a non-SOCKS5 endpoint specifically with NoUdp.
        Assert.That(Endpoint(SanabiProxyProtocol.Http, port: 3128).IsValid(requireUdp: true, out var error), Is.False);
        Assert.That(error, Is.EqualTo(SanabiProxyValidationError.NoUdp));
    }

    [Test]
    [TestCase(SanabiProxyProtocol.Http, "http")]
    [TestCase(SanabiProxyProtocol.Https, "https")]
    [TestCase(SanabiProxyProtocol.Socks4, "socks4")]
    [TestCase(SanabiProxyProtocol.Socks4a, "socks4a")]
    [TestCase(SanabiProxyProtocol.Socks5, "socks5")]
    public void SchemeAndUriTrackTheProtocol(SanabiProxyProtocol protocol, string scheme)
    {
        var endpoint = Endpoint(protocol, host: "127.0.0.1", port: 9050);

        Assert.That(endpoint.Scheme, Is.EqualTo(scheme));
        Assert.That(endpoint.DisplayString, Is.EqualTo($"{scheme}://127.0.0.1:9050"));
        Assert.That(endpoint.ToUri(), Is.EqualTo(new Uri($"{scheme}://127.0.0.1:9050")));
    }

    [Test]
    public void Ipv6HostIsBracketedInTheUri()
    {
        var endpoint = Endpoint(host: "::1", port: 1080);
        Assert.That(endpoint.DisplayString, Is.EqualTo("socks5://[::1]:1080"));
        Assert.That(endpoint.ToUri().Host, Is.EqualTo("[::1]"));
    }

    [Test]
    public void CredentialsAreOptionalAndFlagged()
    {
        Assert.That(Endpoint().HasCredentials, Is.False);
        Assert.That(Endpoint().GetCredential(), Is.Null);

        var withCreds = Endpoint(username: "user", password: "pw");
        Assert.That(withCreds.HasCredentials, Is.True);
        Assert.That(withCreds.GetCredential()!.UserName, Is.EqualTo("user"));
        Assert.That(withCreds.GetCredential()!.Password, Is.EqualTo("pw"));
    }

    [Test]
    public void WebProxyNeverBypassesLocalAndCarriesCredentials()
    {
        var proxy = Endpoint(username: "user", password: "pw").CreateWebProxy();

        Assert.That(proxy.BypassProxyOnLocal, Is.False, "A launcher proxy that bypassed localhost would leak local traffic.");
        Assert.That(proxy.Credentials, Is.Not.Null);
    }

    [Test]
    public void MatchesByHostAndPortOnly()
    {
        var endpoint = Endpoint(host: "proxy.example", port: 1080);

        Assert.Multiple(() =>
        {
            Assert.That(endpoint.Matches(new Uri("socks5://proxy.example:1080")), Is.True);
            Assert.That(endpoint.Matches(new Uri("socks5://PROXY.EXAMPLE:1080")), Is.True, "Host match is case-insensitive.");
            Assert.That(endpoint.Matches(new Uri("socks5://proxy.example:9999")), Is.False, "Different port must not match.");
            Assert.That(endpoint.Matches(new Uri("socks5://other.example:1080")), Is.False, "Different host must not match.");
        });
    }

    [Test]
    public void CloneIsIndependent()
    {
        var original = Endpoint(username: "user");
        var clone = original.Clone();
        clone.Username = "changed";

        Assert.That(original.Username, Is.EqualTo("user"), "Mutating a clone must not touch the original.");
    }
}
