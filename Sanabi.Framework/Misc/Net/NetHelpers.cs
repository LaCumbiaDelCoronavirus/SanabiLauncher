using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Sanabi.Framework.Misc.Net;

/// <summary>
///     Provides address parsing/resolution helpers.
/// </summary>
/// <remarks>
///     When resolving an IP address from a host via DNS, only the first IP address found
///         is used and cached.
///
///     All server-ping helpers (ICMP, TCP, UDP and HTTP) were REMOVED and are permanently disabled: the launcher
///         proactively probing game servers before connecting is a launcher-only detection vector. If a future
///         feature wants a round-trip time, it must come from normal traffic after connecting, never from a
///         launcher-side probe. Do not re-add ping helpers to this class.
/// </remarks>
// TODO: Find a better solution.
public static class NetHelpers
{
    private static readonly bool _ipv6Available = false;

    /// <summary>
    ///     First suitable IP for this.
    /// </summary>
    private static readonly ConcurrentDictionary<string, IPAddress> _cachedIps = new();

    /// <summary>
    ///     Cached set of hosts that have no available IPs that we can use.
    /// </summary>
    private static readonly ConcurrentBag<string> _unavailableHosts = new();

    static NetHelpers()
    {
        // Test if IPV6 is available.
        foreach (var netInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (netInterface.OperationalStatus != OperationalStatus.Up)
                continue;

            var properties = netInterface.GetIPProperties();
            foreach (var address in properties.UnicastAddresses)
            {
                if (address.Address.AddressFamily != AddressFamily.InterNetworkV6)
                    continue;

                _ipv6Available = true;
                break;
            }

        }

        SanabiLogger.LogInfo($"IPV6 Available: {(_ipv6Available ? "yes" : "no")}");
    }

    /// <summary>
    ///     Clears internal cached Hostname/IP-address pairs,
    ///         and cached set of hosts that have no available IP.
    /// </summary>
    public static void ClearCache()
    {
        _cachedIps.Clear();
        _unavailableHosts.Clear();
    }

    /// <summary>
    ///     Tries to return the IP of this host, and whether the attempt to retrieve the IP succeeded.
    ///         Fails catastrophically (not actually) if the IP is IPV4, but IPV6 isn't supported.
    /// </summary>
    /// <param name="forgiving">If true, will not cache the IP as unavailable if retrieving it failed, nor will it use the cache to early-exit.</param>
    public static async Task<IPAddress?> TryParseHostToIp(string host, bool forgiving = false)
    {
        if (IPAddress.TryParse(host, out var ip))
        {
            if (!_ipv6Available && ip.AddressFamily == AddressFamily.InterNetworkV6)
                return null;

            return ip;
        }

        if (!forgiving &&
            _unavailableHosts.Contains(host))
            return null;

        if (_cachedIps.TryGetValue(host, out var cachedIp))
            return cachedIp;

        // Try and get the first available IP and cache+return it

        IPAddress[]? ips = null;
        using (var linkedToken = new CancellationTokenSource(2500)) // timeout of 2.5sec
            ips = await Dns.GetHostAddressesAsync(host);

        if (ips == null)
            goto unavailable;

        foreach (var foundIp in ips)
        {
            if (!_ipv6Available && foundIp.AddressFamily == AddressFamily.InterNetworkV6)
                continue;

            _cachedIps[host] = foundIp;
            return foundIp;
        }

        // No available IPs; mark host as unavailable for further use.
    unavailable:
        if (!forgiving)
            _unavailableHosts.Add(host);

        return null;
    }
}
