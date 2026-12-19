using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace SS14.Launcher.Models.SanabiDownload;

/// <summary>
///     Copes with the network changing under the launcher, which in practice means a VPN going up or down.
///
///     When that happens nothing tells the existing TCP connections: they sit in the pool looking healthy and every
///         request sent on one hangs. So each connection the launcher opens is tracked here, and the ones whose local
///         address no longer exists are closed right away. Also remembers DNS answers (the VPN's DNS server tends to
///         vanish along with it) and addresses that accepted a connection but never sent a byte.
/// </summary>
internal static class SanabiNetworkWatcher
{
    private static readonly TimeSpan DnsPatience = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SilentAddressPenalty = TimeSpan.FromMinutes(5);

    private static readonly ConcurrentDictionary<TrackedConnection, byte> Connections = new();
    private static readonly ConcurrentDictionary<string, IPAddress[]> LastGoodAddresses = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<IPAddress, long> SilentAddresses = new();

    private static TaskCompletionSource _changed = NewSignal();

    static SanabiNetworkWatcher()
    {
        try
        {
            NetworkChange.NetworkAddressChanged += (_, _) => OnNetworkChanged();
        }
        catch (Exception e)
        {
            // Only costs us speed of recovery; stall timeouts still catch everything.
            Log.Warning(e, "Can't watch for network changes on this system");
        }
    }

    /// <summary>
    ///     Completes the next time the machine's network addresses change.
    /// </summary>
    public static Task WhenChanged => Volatile.Read(ref _changed).Task;

    /// <summary>
    ///     Wraps a freshly connected socket in a stream that is closed if its local address disappears.
    /// </summary>
    public static NetworkStream Track(Socket socket)
    {
        EnableKeepAlive(socket);

        var connection = new TrackedConnection(socket);
        Connections.TryAdd(connection, 0);
        return connection;
    }

    /// <summary>
    ///     Resolves <paramref name="host"/>, falling back to the last answer it gave if DNS is failing or hanging.
    /// </summary>
    public static async Task<IPAddress[]> ResolveAsync(
        string host,
        Func<string, CancellationToken, Task<IPAddress[]>> resolver,
        CancellationToken cancel)
    {
        var lookup = resolver(host, cancel);
        if (!LastGoodAddresses.TryGetValue(host, out var remembered))
            return Remember(host, await lookup.ConfigureAwait(false));

        try
        {
            var addresses = await lookup.WaitAsync(DnsPatience, cancel).ConfigureAwait(false);
            if (addresses.Length > 0)
                return Remember(host, addresses);
        }
        catch (Exception e) when (e is SocketException or TimeoutException)
        {
            Log.Warning("DNS lookup of {Host} failed ({Error}), using its last known addresses", host, e.Message);
        }

        return remembered;
    }

    /// <summary>
    ///     Moves addresses that recently accepted a connection and then stayed silent to the back, keeping the order
    ///         otherwise. Happy Eyeballs alone can't see those, since connecting to them succeeds.
    /// </summary>
    public static IPAddress[] PreferResponsive(IPAddress[] addresses)
    {
        return addresses.OrderBy(address => IsSilent(address) ? 1 : 0).ToArray();
    }

    internal static void ReportSilent(IPAddress address)
        => SilentAddresses[address] = Environment.TickCount64 + (long)SilentAddressPenalty.TotalMilliseconds;

    private static bool IsSilent(IPAddress address)
        => SilentAddresses.TryGetValue(address, out var until) && until > Environment.TickCount64;

    private static IPAddress[] Remember(string host, IPAddress[] addresses)
    {
        if (addresses.Length > 0)
            LastGoodAddresses[host] = addresses;

        return addresses;
    }

    private static void OnNetworkChanged()
    {
        try
        {
            CloseOrphanedConnections(GetLocalAddresses());
        }
        catch (Exception e)
        {
            Log.Warning(e, "Failed to check connections after a network change");
        }

        // A different network means a different route, so old verdicts no longer apply.
        SilentAddresses.Clear();
        Interlocked.Exchange(ref _changed, NewSignal()).TrySetResult();
    }

    /// <summary>
    ///     Closes every tracked connection that isn't bound to one of <paramref name="localAddresses"/>.
    /// </summary>
    internal static void CloseOrphanedConnections(IReadOnlySet<string> localAddresses)
    {
        var closed = 0;
        foreach (var connection in Connections.Keys)
        {
            if (connection.LocalAddress is not { } local || IPAddress.IsLoopback(local) || localAddresses.Contains(ToKey(local)))
                continue;

            connection.Dispose();
            closed += 1;
        }

        if (closed > 0)
            Log.Information("Network changed: closed {Count} connection(s) whose local address is gone", closed);
    }

    private static HashSet<string> GetLocalAddresses()
    {
        return NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(networkInterface => networkInterface.GetIPProperties().UnicastAddresses)
            .Select(information => ToKey(information.Address))
            .ToHashSet();
    }

    // Ignores the IPv6 scope and the IPv4-in-IPv6 form, either of which would make the same address compare unequal.
    private static string ToKey(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        return Convert.ToHexString(address.GetAddressBytes());
    }

    private static void EnableKeepAlive(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch (SocketException)
        {
            // Not supported everywhere, and only an optimization.
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class TrackedConnection : NetworkStream
    {
        private readonly IPAddress? _remoteAddress;
        private bool _everReceived;

        public IPAddress? LocalAddress { get; }

        public TrackedConnection(Socket socket) : base(socket, ownsSocket: true)
        {
            LocalAddress = (socket.LocalEndPoint as IPEndPoint)?.Address;
            _remoteAddress = (socket.RemoteEndPoint as IPEndPoint)?.Address;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read > 0)
                _everReceived = true;

            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (Connections.TryRemove(this, out _) && !_everReceived && _remoteAddress is { } remoteAddress)
                ReportSilent(remoteAddress);

            base.Dispose(disposing);
        }
    }
}
