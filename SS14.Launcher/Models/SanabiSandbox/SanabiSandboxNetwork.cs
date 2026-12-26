using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sanabi.Framework.Proxy;
using Serilog;

namespace SS14.Launcher.Models.SanabiSandbox;

/// <summary>
///     Where the sandboxed game may connect to. Everything else is refused.
/// </summary>
/// <param name="GameServer">Gets the game's UDP. Null if the game isn't joining a server.</param>
/// <param name="TcpHosts">Hosts the game may open TCP connections to.</param>
/// <param name="Proxy">What TCP goes through, or null to connect directly. UDP has its own relay, see
///     <see cref="SanabiSocks5UdpRelay"/>; <paramref name="GameServer"/> is that relay then.</param>
internal sealed record SanabiSandboxRoutes(
    SanabiSandboxDestination? GameServer,
    IReadOnlyList<SanabiSandboxDestination> TcpHosts,
    SanabiProxyEndpoint? Proxy);

/// <param name="Port">Null for any port.</param>
/// <param name="AllowPrivate">Whether it may be on this computer or the local network. Never true just because a server
///     said so: it could name the user's router, or have its host name point there.</param>
internal sealed record SanabiSandboxDestination(string Host, int? Port, bool AllowPrivate)
{
    public bool Matches(string host, int port)
        => (Port == null || Port == port) &&
           string.Equals(Host.Trim('[', ']'), host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
///     The launcher's end of the sandboxed game's network. The game has none of its own: what it sends to its loopback
///         interface arrives here over Unix sockets (see <see cref="SanabiSandboxHost"/>), and this decides whether it
///         goes any further.
/// </summary>
internal sealed class SanabiSandboxNetwork : IDisposable
{
    public const string UdpSocketName = "udp.sock";
    public const string TcpSocketName = "tcp.sock";

    private const int MaxTcpConnections = 32;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);

    // Nobody can own these on the internet.
    private static readonly string[] LocalSuffixes = [".local", ".lan", ".localhost", ".home.arpa", ".internal"];

    /// <summary>
    ///     The game could fill the disk with failed connections otherwise.
    /// </summary>
    private const int MaxLoggedFailures = 50;
    private int _failures;

    private readonly SanabiSandboxRoutes _routes;
    private readonly Socket _udpListener;
    private readonly Socket _tcpListener;
    private readonly Socket? _server;
    private readonly SemaphoreSlim _tcpSlots = new(MaxTcpConnections);
    private readonly CancellationTokenSource _cancelSource = new();

    private SanabiSandboxNetwork(string directory, SanabiSandboxRoutes routes, Socket? server)
    {
        _routes = routes;
        _server = server;
        _udpListener = Listen(Path.Combine(directory, UdpSocketName));
        _tcpListener = Listen(Path.Combine(directory, TcpSocketName));

        var cancel = _cancelSource.Token;
        _ = Task.Run(() => RunUdpAsync(cancel), CancellationToken.None);
        _ = Task.Run(() => RunTcpAsync(cancel), CancellationToken.None);
    }

    /// <exception cref="SanabiSandboxException">The game server can't be reached from the sandbox.</exception>
    public static async Task<SanabiSandboxNetwork> StartAsync(string directory, SanabiSandboxRoutes routes, CancellationToken cancel)
    {
        // Whatever connects in the end, a proxy included, isn't asked to go there.
        foreach (var host in routes.TcpHosts)
        {
            if (IPAddress.TryParse(host.Host.Trim('[', ']'), out var literal))
                EnsureAllowed(host, literal);
            else if (!host.AllowPrivate && IsLocalName(host.Host))
                throw IsLocal(host, host.Host);
        }

        Socket? server = null;
        if (routes.GameServer is { Port: { } port } destination)
        {
            // Footprint: vanilla's engine tries IPv6 and IPv4 at once and keeps what answers first. Which one that is
            // can't be told from outside the game's encrypted handshake, so this takes IPv4 where there is a choice. The
            // name is looked up once, as in vanilla.
            var addresses = await ResolveAsync(destination, cancel);
            var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses[0];

            // TODO: Take the kind of address that the launcher's own request for the server's info ended up using. Where IPv4
            // is the worse route, the game lags more than without the sandbox. Don't send anything new to find out.

            // Connected, so that nobody else's datagrams are accepted.
            server = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            await server.ConnectAsync(new IPEndPoint(address, port), cancel);
        }

        try
        {
            return new SanabiSandboxNetwork(directory, routes, server);
        }
        catch
        {
            server?.Dispose();
            throw;
        }
    }

    private static Socket Listen(string path)
    {
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(16);
        return listener;
    }

    private async Task RunUdpAsync(CancellationToken cancel)
    {
        try
        {
            // The host connects even without a game server, as this is also how it notices that the launcher is gone.
            using var connection = await _udpListener.AcceptAsync(cancel);
            await using var stream = new NetworkStream(connection);

            if (_server == null)
            {
                await Task.Delay(Timeout.Infinite, cancel);
                return;
            }

            // TODO: Measure this in the running launcher while it's busy, e.g. loading the server list. With a server on the
            // same computer and nothing else to do, the whole way through the sandbox adds 0.1 to 0.2 ms per direction. If
            // the launcher holds packets up, let SanabiSandboxHost have the socket, as it does for sound.
            await SanabiSandboxDatagrams.RunAsync(stream, _server, peer: null, cancel);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            if (!cancel.IsCancellationRequested)
                Log.Debug(e, "Sandboxed game's UDP ended");
        }
    }

    private async Task RunTcpAsync(CancellationToken cancel)
    {
        try
        {
            while (true)
            {
                await _tcpSlots.WaitAsync(cancel);
                var connection = await _tcpListener.AcceptAsync(cancel);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await using var stream = new NetworkStream(connection, ownsSocket: true);
                        await ServeTcpAsync(stream, cancel);
                    }
                    catch (Exception e) when (e is OperationCanceledException or IOException or SocketException
                                                  or ObjectDisposedException or SanabiProxyException)
                    {
                        if (ShouldLogFailure())
                            Log.Debug(e, "Sandboxed game's TCP connection ended");
                    }
                    finally
                    {
                        _tcpSlots.Release();
                    }
                }, CancellationToken.None);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            if (!cancel.IsCancellationRequested)
                Log.Warning(e, "Sandboxed game can't open TCP connections anymore");
        }
    }

    /// <summary>
    ///     The server side of SOCKS5 (RFC 1928), as .NET's HTTP client in the game can use that for everything.
    /// </summary>
    private async Task ServeTcpAsync(Stream game, CancellationToken cancel)
    {
        const byte version = 5, connect = 1, succeeded = 0, notAllowed = 2, hostUnreachable = 4;

        using var handshakeCancel = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        handshakeCancel.CancelAfter(ConnectTimeout);

        var head = new byte[4];
        await game.ReadExactlyAsync(head.AsMemory(0, 2), handshakeCancel.Token);
        if (head[0] != version)
            return;

        await game.ReadExactlyAsync(new byte[head[1]], handshakeCancel.Token);
        await game.WriteAsync(new byte[] { version, 0 }, handshakeCancel.Token);

        await game.ReadExactlyAsync(head, handshakeCancel.Token);
        if (head[0] != version)
            return;

        string host;
        switch (head[3])
        {
            case SanabiProxyClient.AddressTypeIpv4:
            case SanabiProxyClient.AddressTypeIpv6:
                var address = new byte[head[3] == SanabiProxyClient.AddressTypeIpv4 ? 4 : 16];
                await game.ReadExactlyAsync(address, handshakeCancel.Token);
                host = new IPAddress(address).ToString();
                break;
            case SanabiProxyClient.AddressTypeDomain:
                var length = new byte[1];
                await game.ReadExactlyAsync(length, handshakeCancel.Token);
                var name = new byte[length[0]];
                await game.ReadExactlyAsync(name, handshakeCancel.Token);
                // It ends up in the log, where it must not look like another line.
                host = string.Concat(Encoding.ASCII.GetString(name).Select(letter => char.IsControl(letter) ? '?' : letter));
                break;
            default:
                return;
        }

        var portBytes = new byte[2];
        await game.ReadExactlyAsync(portBytes, handshakeCancel.Token);
        var port = BinaryPrimitives.ReadUInt16BigEndian(portBytes);

        var destination = _routes.TcpHosts.FirstOrDefault(d => d.Matches(host, port));
        if (head[1] != connect || destination == null)
        {
            if (ShouldLogFailure())
                Log.Warning("Sandboxed game was refused a connection to {Host}:{Port}", host, port);

            await ReplyAsync(notAllowed);
            return;
        }

        Stream target;
        try
        {
            target = await ConnectAsync(destination, port, handshakeCancel.Token);
        }
        catch (Exception e) when (e is SocketException or AggregateException or SanabiSandboxException or SanabiProxyException
                                      || (e is OperationCanceledException && !cancel.IsCancellationRequested))
        {
            if (ShouldLogFailure())
                Log.Warning(e, "Couldn't connect the sandboxed game to {Host}:{Port}", host, port);

            await ReplyAsync(e is SanabiSandboxException ? notAllowed : hostUnreachable);
            return;
        }

        await using (target)
        {
            await ReplyAsync(succeeded);
            await SanabiSandboxStreams.PumpAsync(game, target, cancel);
        }

        ValueTask ReplyAsync(byte result)
            => game.WriteAsync(new byte[] { version, result, 0, SanabiProxyClient.AddressTypeIpv4, 0, 0, 0, 0, 0, 0 }, cancel);
    }

    private bool ShouldLogFailure()
    {
        var count = Interlocked.Increment(ref _failures);
        if (count == MaxLoggedFailures)
            Log.Warning("Not logging the sandboxed game's failed connections anymore");

        return count < MaxLoggedFailures;
    }

    private async Task<Stream> ConnectAsync(SanabiSandboxDestination destination, int port, CancellationToken cancel)
    {
        if (_routes.Proxy is { } proxy)
        {
            // The proxy looks the name up, as looking it up here would tell the network about it. So if the proxy itself is
            // on this computer or the local network, connects from there and allows that, a name could lead there too.
            // TODO: Close that gap. SOCKS5 doesn't say which address the proxy connected to, and refusing all proxies on this
            // computer would also refuse Tor and many VPN programs.
            // No fallback to a direct connection.
            return await SanabiProxyClient.Socks5ConnectAsync(proxy, destination.Host.Trim('[', ']'), port, cancel);
        }

        var addresses = await ResolveAsync(destination, cancel);
        var socket = await HappyEyeballsHttp.SanabiConnectAsync(addresses, port, cancel);
        return new NetworkStream(socket, ownsSocket: true);
    }

    /// <summary>
    ///     The addresses are checked and then used as they are, so a name can't resolve to something else in between.
    /// </summary>
    private static async Task<IPAddress[]> ResolveAsync(SanabiSandboxDestination destination, CancellationToken cancel)
    {
        var host = destination.Host.Trim('[', ']');
        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, cancel);
        }
        catch (SocketException e)
        {
            throw new SanabiSandboxException($"Couldn't look up {host}.", e);
        }

        if (addresses.Length == 0)
            throw new SanabiSandboxException($"{host} has no address.");

        foreach (var address in addresses)
            EnsureAllowed(destination, address);

        return addresses;
    }

    /// <exception cref="SanabiSandboxException">It isn't.</exception>
    internal static void EnsureAllowed(SanabiSandboxDestination destination, IPAddress address)
    {
        if (!destination.AllowPrivate && (!IsPublic(address) || IsOwn(address, GetOwnAddresses())))
            throw IsLocal(destination, address.ToString());
    }

    /// <summary>
    ///     Whether two names are for the same computer. Looks them up, so only use this for ones on the local network.
    /// </summary>
    public static async Task<bool> IsSameComputerAsync(string first, string second, CancellationToken cancel)
    {
        try
        {
            var firstAddresses = await Dns.GetHostAddressesAsync(first.Trim('[', ']'), cancel);
            var secondAddresses = await Dns.GetHostAddressesAsync(second.Trim('[', ']'), cancel);
            return firstAddresses.Intersect(secondAddresses).Any() ||
                   (firstAddresses.All(IPAddress.IsLoopback) && secondAddresses.All(IPAddress.IsLoopback));
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static SanabiSandboxException IsLocal(SanabiSandboxDestination destination, string address)
        => new($"{destination.Host} is {address}, which is on this computer or the local network. The sandboxed game may only go there if you connect to that address yourself.");

    private static IEnumerable<IPAddress> GetOwnAddresses()
        => NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(networkInterface => networkInterface.GetIPProperties().UnicastAddresses)
            .Select(information => information.Address);

    /// <summary>
    ///     Whether a public address is this computer's, or that of a neighbour. The server knows where the user connects
    ///         from, so it could name that. This doesn't know the router's own IPv4 address: a server that names it can
    ///         reach what the router offers there to its own network, which with some routers is their settings page.
    /// </summary>
    internal static bool IsOwn(IPAddress address, IEnumerable<IPAddress> ownAddresses)
    {
        // TODO: Find out the router's address too, by asking the router (UPnP or NAT-PMP). Don't ask a website for it: that
        // would be a request that vanilla doesn't make.

        const int ipv6NetworkLength = 8; // In bytes. Local networks have at least that many addresses to themselves.

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        var bytes = address.GetAddressBytes();
        var compared = address.AddressFamily == AddressFamily.InterNetworkV6 ? ipv6NetworkLength : bytes.Length;
        return ownAddresses.Any(own => own.AddressFamily == address.AddressFamily &&
                                       own.GetAddressBytes().AsSpan(0, compared).SequenceEqual(bytes.AsSpan(0, compared)));
    }

    /// <summary>
    ///     Whether <paramref name="host"/> itself says that it's on this computer or the local network.
    /// </summary>
    public static bool IsLocalName(string host)
    {
        // A dot at the end changes nothing.
        host = host.Trim('[', ']').TrimEnd('.');
        if (IPAddress.TryParse(host, out var address))
            return !IsPublic(address);

        return !host.Contains('.') || LocalSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] switch
            {
                0 or 10 or 127 => false,
                100 => bytes[1] is < 64 or > 127, // Carrier-grade NAT, also used by VPNs like Tailscale.
                169 => bytes[1] != 254,
                172 => bytes[1] is < 16 or > 31,
                192 => (bytes[1], bytes[2]) is not ((168, _) or (0, 0)),
                198 => bytes[1] is not (18 or 19),
                >= 224 => false,
                _ => true,
            };
        }

        // Global unicast is 2000::/3. 6to4 (2002::/16) and NAT64 (64:ff9b::/96, outside of it) embed an IPv4 address.
        if ((bytes[0] & 0xE0) == 0x20)
            return !(bytes[0] == 0x20 && bytes[1] == 0x02) || IsPublic(new IPAddress(bytes.AsSpan(2, 4)));

        return bytes.AsSpan(0, 12).SequenceEqual(new byte[] { 0, 0x64, 0xFF, 0x9B, 0, 0, 0, 0, 0, 0, 0, 0 })
               && IsPublic(new IPAddress(bytes.AsSpan(12, 4)));
    }

    public void Dispose()
    {
        _cancelSource.Cancel();
        _udpListener.Dispose();
        _tcpListener.Dispose();
        _server?.Dispose();
    }
}
