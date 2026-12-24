using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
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
using SS14.Launcher.Models.SanabiProxy;

namespace SS14.Launcher.Tests;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class SanabiProxyTest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static SanabiProxyEndpoint Endpoint(SanabiProxyProtocol protocol, int port, string username = "", string password = "")
        => new() { Protocol = protocol, Host = "127.0.0.1", Port = port, Username = username, Password = password };

    // PROBES

    [Test]
    public async Task ProbeSucceedsThroughSocks5WithCredentials()
    {
        await using var proxy = new FakeSocks5Server { RequiredUsername = "user", RequiredPassword = "hunter2" };

        var error = await SanabiProxyProbe.ProbeEndpointAsync(
            Endpoint(SanabiProxyProtocol.Socks5, proxy.Port, "user", "hunter2"), requireUdp: true, CancellationToken.None);

        Assert.That(error, Is.Null);
        Assert.That(proxy.ConnectTargets, Is.Empty, "The probe must not make the proxy connect anywhere.");
    }

    [Test]
    public async Task ProbeFailsWithWrongSocks5Password()
    {
        await using var proxy = new FakeSocks5Server { RequiredUsername = "user", RequiredPassword = "hunter2" };

        var error = await SanabiProxyProbe.ProbeEndpointAsync(
            Endpoint(SanabiProxyProtocol.Socks5, proxy.Port, "user", "wrong"), requireUdp: false, CancellationToken.None);

        Assert.That(error, Does.Contain("rejected the username/password"));
    }

    [Test]
    public async Task ProbeFailsWhenGameProxyCantCarryUdp()
    {
        await using var proxy = new FakeSocks5Server { SupportsUdp = false };
        var endpoint = Endpoint(SanabiProxyProtocol.Socks5, proxy.Port);

        // Negative control: the same proxy passes when UDP isn't asked for, so the failure below is about UDP.
        Assert.That(await SanabiProxyProbe.ProbeEndpointAsync(endpoint, requireUdp: false, CancellationToken.None), Is.Null);

        var error = await SanabiProxyProbe.ProbeEndpointAsync(endpoint, requireUdp: true, CancellationToken.None);
        Assert.That(error, Does.Contain("command not supported"));
    }

    [Test]
    public async Task ProbeRefusesDomainBoundAddressForUdpWithoutLeakingDns()
    {
        await using var proxy = new FakeSocks5Server { ReplyBoundDomain = "proxy-reply.invalid" };

        var error = await SanabiProxyProbe.ProbeEndpointAsync(
            Endpoint(SanabiProxyProtocol.Socks5, proxy.Port), requireUdp: true, CancellationToken.None);

        Assert.That(error, Does.Contain("refusing local DNS resolution"));
    }

    /// <summary>
    ///     For everything but SOCKS5 the probe is a bare connection: no CONNECT, so no target.
    /// </summary>
    [Test]
    [TestCase(SanabiProxyProtocol.Http)]
    [TestCase(SanabiProxyProtocol.Socks4a)]
    public async Task ProbeSendsNothingToProxiesWithoutAHandshake(SanabiProxyProtocol protocol)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var received = ReceiveAllAsync(listener);

        var error = await SanabiProxyProbe.ProbeEndpointAsync(
            Endpoint(protocol, ((IPEndPoint)listener.LocalEndpoint).Port, "user", "hunter2"),
            requireUdp: false,
            CancellationToken.None);

        Assert.That(error, Is.Null);
        Assert.That(await received.WaitAsync(Timeout), Is.Empty);
    }

    [Test]
    public async Task ProbeOfAnHttpsProxyNeedsTls()
    {
        // Accepts the connection, but doesn't speak TLS.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var answer = AnswerWithGarbageAsync(listener);

        var error = await SanabiProxyProbe.ProbeEndpointAsync(
            Endpoint(SanabiProxyProtocol.Https, ((IPEndPoint)listener.LocalEndpoint).Port),
            requireUdp: false,
            CancellationToken.None);
        await answer.WaitAsync(Timeout);

        Assert.That(error, Does.Contain("TLS handshake"));
    }

    /// <summary>
    ///     .NET resolves target names itself for plain SOCKS4. The profile must fail its check, and a request must be
    ///         refused before the handler even connects to the proxy. SOCKS4a is the control.
    /// </summary>
    [Test]
    public async Task PlainSocks4IsRefusedForLauncherHttp()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var socks4 = Endpoint(SanabiProxyProtocol.Socks4, port);
        var socks4a = Endpoint(SanabiProxyProtocol.Socks4a, port);

        Assert.That(await SanabiProxyProbe.ProbeAsync(new SanabiProxyProfile { Launcher = socks4 }, CancellationToken.None),
            Does.Contain("use SOCKS4a or SOCKS5"));
        Assert.That(listener.Pending(), Is.False);

        using var http = SanabiProxyHttp.CreateHttpClient(new StubGate { LauncherProxy = socks4 });
        var ex = Assert.ThrowsAsync<SanabiProxyBlockedException>(() => http.GetAsync("http://127.0.0.1:9/"));
        Assert.That(ex!.Message, Does.Contain("use SOCKS4a or SOCKS5"));
        Assert.That(listener.Pending(), Is.False, "The refused request reached the proxy.");

        Assert.That(await SanabiProxyProbe.ProbeAsync(new SanabiProxyProfile { Launcher = socks4a }, CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task ProbeFailsWhenProxyIsUnreachable()
    {
        // Bound but not listening, so connections are refused and no other test can take the port meanwhile.
        using var unreachable = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        unreachable.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)unreachable.LocalEndPoint!).Port;

        var error = await SanabiProxyProbe.ProbeEndpointAsync(Endpoint(SanabiProxyProtocol.Socks5, port), requireUdp: false, CancellationToken.None);

        Assert.That(error, Does.Contain("Couldn't reach proxy"));
    }

    // UDP RELAY

    [Test]
    public async Task RelayCarriesGameUdpBothWays()
    {
        await using var proxy = new FakeSocks5Server();
        using var server = new UdpEchoServer();

        await using var relay = await SanabiSocks5UdpRelay.StartAsync(
            Endpoint(SanabiProxyProtocol.Socks5, proxy.Port), "127.0.0.1", server.EndPoint.Port, CancellationToken.None);

        using var game = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));

        Assert.That(await SendAndReceiveAsync(game, relay.LocalEndPoint, "hello"), Is.EqualTo("hello"));
        Assert.That(proxy.UdpDestinations, Does.Contain($"127.0.0.1:{server.EndPoint.Port}"));
        Assert.That(relay.LocalEndPoint.Address, Is.EqualTo(IPAddress.Loopback), "The game must only ever be given a loopback address.");
    }

    [Test]
    public async Task RelaySendsHostnamesForTheProxyToResolve()
    {
        await using var proxy = new FakeSocks5Server();
        using var server = new UdpEchoServer();

        await using var relay = await SanabiSocks5UdpRelay.StartAsync(
            Endpoint(SanabiProxyProtocol.Socks5, proxy.Port), "game.example.test", server.EndPoint.Port, CancellationToken.None);

        using var game = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));

        Assert.That(await SendAndReceiveAsync(game, relay.LocalEndPoint, "hi"), Is.EqualTo("hi"));
        Assert.That(proxy.UdpDestinations, Does.Contain($"game.example.test:{server.EndPoint.Port}"));
    }

    /// <summary>
    ///     Fail-closed: once the proxy drops the association, not a single datagram may go out until a new one
    ///         is up. The same send succeeding before the drop and after recovery is the control.
    /// </summary>
    [Test]
    public async Task RelayStopsSendingWhileAssociationIsDown()
    {
        await using var proxy = new FakeSocks5Server();
        using var server = new UdpEchoServer();

        await using var relay = await SanabiSocks5UdpRelay.StartAsync(
            Endpoint(SanabiProxyProtocol.Socks5, proxy.Port), "127.0.0.1", server.EndPoint.Port, CancellationToken.None);

        var lost = new TaskCompletionSource();
        var restored = new TaskCompletionSource();
        relay.AssociationLost += _ => lost.TrySetResult();
        relay.AssociationRestored += () => restored.TrySetResult();

        using var game = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        Assert.That(await SendAndReceiveAsync(game, relay.LocalEndPoint, "before"), Is.EqualTo("before"));

        proxy.RefuseUdpAssociations = true;
        proxy.DropUdpAssociations();
        await lost.Task.WaitAsync(Timeout);

        var sentBefore = proxy.ClientDatagramsReceived;
        await game.SendAsync("during"u8.ToArray(), relay.LocalEndPoint);
        await Task.Delay(300);

        Assert.That(proxy.ClientDatagramsReceived, Is.EqualTo(sentBefore), "A datagram left the relay with no association.");
        Assert.That(relay.IsAssociated, Is.False);

        proxy.RefuseUdpAssociations = false;
        await restored.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(await SendAndReceiveAsync(game, relay.LocalEndPoint, "after"), Is.EqualTo("after"));
    }

    [Test]
    public void UdpHeaderRoundTrips()
    {
        var header = SanabiProxyClient.BuildUdpHeader("10.1.2.3", 1212);
        var datagram = header.Concat("payload"u8.ToArray()).ToArray();

        Assert.That(header, Is.EqualTo(new byte[] { 0, 0, 0, 1, 10, 1, 2, 3, 0x04, 0xBC }));
        Assert.That(SanabiProxyClient.ParseUdpHeader(datagram), Is.EqualTo(header.Length));

        // Fragments (FRAG != 0) aren't reassembled; they must be dropped, not passed on as garbage.
        datagram[2] = 1;
        Assert.That(SanabiProxyClient.ParseUdpHeader(datagram), Is.EqualTo(-1));
    }

    // LAUNCHER HTTP

    /// <summary>
    ///     The real thing: the launcher's handler stack, through a SOCKS5 proxy that needs credentials. Proves
    ///         the per-request proxy lookup and the dynamic credentials work with SocketsHttpHandler.
    /// </summary>
    [Test]
    public async Task LauncherHttpGoesThroughSocks5Proxy()
    {
        await using var proxy = new FakeSocks5Server
        {
            RequiredUsername = "user",
            RequiredPassword = "hunter2",
            OnTunnel = ServeOkAsync,
        };

        var gate = new StubGate { LauncherProxy = Endpoint(SanabiProxyProtocol.Socks5, proxy.Port, "user", "hunter2") };
        using var http = SanabiProxyHttp.CreateHttpClient(gate);

        var body = await http.GetStringAsync("http://sanabi-proxy-test.invalid/status");

        Assert.That(body, Is.EqualTo("ok"));
        Assert.That(proxy.ConnectTargets, Does.Contain("sanabi-proxy-test.invalid:80"),
            "The hostname should reach the proxy unresolved (no local DNS).");
    }

    [Test]
    public async Task GuardBlocksEveryRequestWhileProfileIsDown()
    {
        var inner = new CountingHandler();
        var gate = new StubGate { Blocked = true };
        using var http = new HttpClient(SanabiProxyHttp.CreateHandler(gate, _ => inner));

        Assert.ThrowsAsync<SanabiProxyBlockedException>(() => http.GetAsync("http://example.invalid/"));
        Assert.That(inner.Calls, Is.Zero, "A blocked request reached the network handler.");
    }

    /// <summary>
    ///     Negative control for the test above: with the gate open, the same request does reach the inner handler,
    ///         so "zero calls" there means the guard stopped it, not that the stub can't be reached.
    /// </summary>
    [Test]
    public async Task GuardPassesRequestsWhenAllowed()
    {
        var inner = new CountingHandler();
        using var http = new HttpClient(SanabiProxyHttp.CreateHandler(new StubGate(), _ => inner));

        await http.GetAsync("http://example.invalid/");

        Assert.That(inner.Calls, Is.EqualTo(1));
    }

    /// <summary>
    ///     Switching profiles takes effect on the next request, and no connection is used for two proxy logins,
    ///         even at the same address.
    /// </summary>
    [Test]
    public async Task EachProxyLoginGetsConnectionsOfItsOwn()
    {
        var created = new ConcurrentQueue<string?>();
        var gate = new StubGate();
        using var http = new HttpClient(SanabiProxyHttp.CreateHandler(gate, proxy =>
        {
            created.Enqueue(proxy?.Username);
            return new CountingHandler();
        }));

        foreach (var username in new[] { "a", "b", "a", null })
        {
            gate.LauncherProxy = username == null ? null : Endpoint(SanabiProxyProtocol.Socks5, 1080, username, "pass");
            await http.GetAsync("http://example.invalid/");
        }

        Assert.That(created, Is.EqualTo(new[] { "a", "b", null }));
    }

    // PROFILES

    [Test]
    public void ProfilesRoundTripThroughTheCVar()
    {
        var profile = new SanabiProxyProfile
        {
            Name = "Test",
            Launcher = Endpoint(SanabiProxyProtocol.Https, 443, "user", "hunter2"),
            Game = Endpoint(SanabiProxyProtocol.Socks5, 1080),
        };

        var parsed = SanabiProxyProfilesCVar.Parse(SanabiProxyProfilesCVar.Serialize([profile])).Single();

        Assert.That(parsed.Id, Is.EqualTo(profile.Id));
        Assert.That(parsed.Launcher!.Protocol, Is.EqualTo(SanabiProxyProtocol.Https));
        Assert.That(parsed.Launcher.Password, Is.EqualTo("hunter2"));
        Assert.That(parsed.Game!.Port, Is.EqualTo(1080));
        Assert.That(SanabiProxyProfilesCVar.Serialize([profile]), Does.Contain("\"Socks5\""), "Protocols should be stored by name.");
    }

    [Test]
    [TestCase("")]
    [TestCase("not json")]
    [TestCase("{\"oops\": 1}")]
    public void CorruptProfilesCVarMeansNoProfiles(string raw)
    {
        Assert.That(SanabiProxyProfilesCVar.Parse(raw), Is.Empty);
    }

    [Test]
    public void GameProxyMustBeSocks5()
    {
        var profile = new SanabiProxyProfile { Name = "Test", Game = Endpoint(SanabiProxyProtocol.Http, 3128) };

        Assert.That(profile.IsValid(out var error), Is.False);
        Assert.That(error, Is.EqualTo(SanabiProxyValidationError.NoUdp));

        // The same endpoint is fine for the launcher.
        profile = new SanabiProxyProfile { Name = "Test", Launcher = Endpoint(SanabiProxyProtocol.Http, 3128) };
        Assert.That(profile.IsValid(out _), Is.True);
    }

    // HELPERS

    private static async Task<byte[]> ReceiveAllAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync();
        using var received = new MemoryStream();
        await client.GetStream().CopyToAsync(received);
        return received.ToArray();
    }

    private static async Task AnswerWithGarbageAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        await stream.ReadAtLeastAsync(new byte[1024], 1);
        await stream.WriteAsync("HTTP/1.1 400 Bad Request\r\n\r\n"u8.ToArray());
    }

    private static async Task<string> SendAndReceiveAsync(UdpClient client, IPEndPoint target, string message)
    {
        await client.SendAsync(Encoding.UTF8.GetBytes(message), target);

        using var cancel = new CancellationTokenSource(Timeout);
        var reply = await client.ReceiveAsync(cancel.Token);

        Assert.That(reply.RemoteEndPoint, Is.EqualTo(target), "Replies must appear to come from the relay's local endpoint.");
        return Encoding.UTF8.GetString(reply.Buffer);
    }

    private static async Task ServeOkAsync(Stream tunnel)
    {
        // Read the request headers, then answer.
        var request = new StringBuilder();
        var one = new byte[1];
        while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            await tunnel.ReadExactlyAsync(one);
            request.Append((char)one[0]);
        }

        await tunnel.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray());
        await tunnel.FlushAsync();
    }

    private sealed class UdpEchoServer : IDisposable
    {
        private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource _cancel = new();

        public UdpEchoServer()
        {
            _ = Task.Run(async () =>
            {
                while (!_cancel.IsCancellationRequested)
                {
                    try
                    {
                        var received = await _udp.ReceiveAsync(_cancel.Token);
                        await _udp.SendAsync(received.Buffer, received.RemoteEndPoint, _cancel.Token);
                    }
                    catch (Exception)
                    {
                        return;
                    }
                }
            });
        }

        public IPEndPoint EndPoint => (IPEndPoint)_udp.Client.LocalEndPoint!;

        public void Dispose()
        {
            _cancel.Cancel();
            _udp.Dispose();
        }
    }

    [Test]
    public void AFailedRequestReportsTheRouteItTook()
    {
        var gate = new StubGate
        {
            LauncherProxy = new SanabiProxyEndpoint { Protocol = SanabiProxyProtocol.Socks5, Host = "127.0.0.1", Port = 1 },
        };
        var broken = new SanabiRecordingHttpHandler(_ => throw new HttpRequestException(HttpRequestError.ConnectionError));
        using var http = new HttpClient(SanabiProxyHttp.CreateHandler(gate, _ => broken));

        Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("http://server.invalid/"));

        Assert.That(gate.Failures.Select(route => route.Proxy), Is.EqualTo(new[] { gate.LauncherProxy }));
    }

    private sealed class StubGate : ISanabiProxyGate
    {
        public List<SanabiLauncherRoute> Failures { get; } = [];
        public SanabiProxyEndpoint? LauncherProxy { get; set; }
        public bool Blocked { get; init; }

        public ValueTask<SanabiLauncherRoute> GetRouteAsync(Guid? accountId, CancellationToken cancel)
            => Blocked
                ? ValueTask.FromException<SanabiLauncherRoute>(new SanabiProxyBlockedException("Test", "down"))
                : ValueTask.FromResult(new SanabiLauncherRoute(LauncherProxy));

        public void ReportPossibleFailure(SanabiLauncherRoute route) => Failures.Add(route);
        public void ReportLoginRejected(SanabiLauncherRoute route, string reason) => Assert.Fail(reason);
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
