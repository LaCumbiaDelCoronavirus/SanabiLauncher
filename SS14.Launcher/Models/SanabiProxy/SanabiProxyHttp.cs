using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Sanabi.Framework.Proxy;

namespace SS14.Launcher.Models.SanabiProxy;

/// <summary>
///     What the launcher's HTTP stack needs from the proxy feature. <see cref="SanabiProxyManager"/> is the real
///         one; tests substitute their own.
/// </summary>
public interface ISanabiProxyGate
{
    /// <summary>
    ///     Decides how a request travels, and returns once it may. Waits out an in-progress first health check.
    /// </summary>
    /// <param name="accountId">The account the request belongs to, or null for the profile in use.</param>
    /// <exception cref="SanabiProxyBlockedException">The profile isn't working, so nothing may connect.</exception>
    ValueTask<SanabiLauncherRoute> GetRouteAsync(Guid? accountId, CancellationToken cancel);

    /// <summary>
    ///     A proxied connection just failed in a way that suggests the proxy is down; re-check it now rather than
    ///         at the next scheduled check.
    /// </summary>
    /// <param name="route">How the failed request travelled. Not necessarily through the profile in use.</param>
    void ReportPossibleFailure(SanabiLauncherRoute route);

    /// <summary>
    ///     The route's proxy refused the login while opening a tunnel. Its health check can't see that, as it only
    ///         talks to the proxy's port.
    /// </summary>
    void ReportLoginRejected(SanabiLauncherRoute route, string reason);
}

/// <summary>
///     How one request travels. A snapshot, so switching profiles can't redirect a request already let through.
/// </summary>
/// <param name="Proxy">The proxy to use, or null to connect as if there were no proxy profiles.</param>
public sealed record SanabiLauncherRoute(SanabiProxyEndpoint? Proxy)
{
    /// <summary>
    ///     Replaces the identity the request was made with, or null to leave it.
    /// </summary>
    public SanabiRouteIdentity? Identity { get; init; }
}

/// <param name="Fingerprint">The launcher fingerprint to send, or null if none may be sent.</param>
public sealed record SanabiRouteIdentity(string? Fingerprint);

/// <summary>
///     Thrown instead of connecting while the active proxy profile isn't working. Derives from
///         <see cref="HttpRequestException"/> so every existing "request failed" path handles it unchanged.
/// </summary>
public sealed class SanabiProxyBlockedException : HttpRequestException
{
    public SanabiProxyBlockedException(string profileName, string? reason, Exception? inner = null)
        : base($"Connection blocked: proxy profile '{profileName}' is not working{(reason is { } ? $" ({reason})" : "")}.", inner)
    {
    }
}

public static class SanabiProxyHttp
{
    /// <summary>
    ///     Builds the launcher's shared <see cref="HttpClient"/>: the usual Happy Eyeballs handler, routed through
    ///         whichever launcher proxy <paramref name="gate"/> picks for each request, behind a guard that refuses
    ///         to send anything while that profile is down.
    /// </summary>
    public static HttpClient CreateHttpClient(ISanabiProxyGate gate)
        => new(CreateHandler(gate, CreateNetworkHandler));

    /// <summary>
    ///     Split out so tests can supply the handlers that would do the networking.
    /// </summary>
    public static HttpMessageHandler CreateHandler(
        ISanabiProxyGate gate,
        Func<SanabiProxyEndpoint?, HttpMessageHandler> createNetworkHandler)
        => new SanabiProxyGuardHandler(gate, createNetworkHandler);

    private static HttpMessageHandler CreateNetworkHandler(SanabiProxyEndpoint? proxy)
    {
        // With a proxy set, SocketsHttpHandler hands the proxy's address (not the target's) to its
        // ConnectCallback and then speaks the proxy protocol itself, so Happy Eyeballs keeps working.
        // Without one, it uses the system proxy, exactly as an unconfigured handler would.
        var handler = HappyEyeballsHttp.CreateHttpHandler();
        handler.UseProxy = true;
        handler.Proxy = proxy?.CreateWebProxy();
        return handler;
    }
}

/// <summary>
///     Refuses every request while its proxy profile isn't working, so a dead proxy can never mean
///         "connect directly instead", and sends the others through a handler of their own proxy and fingerprint.
///
///     .NET pools connections by proxy address but not by proxy login, and doesn't know about fingerprints. With one
///         handler for all, a request could travel over a connection opened for another account.
/// </summary>
internal sealed class SanabiProxyGuardHandler(
    ISanabiProxyGate gate,
    Func<SanabiProxyEndpoint?, HttpMessageHandler> createNetworkHandler) : HttpMessageHandler
{
    // Never evicted: one entry per proxy and fingerprint used since the start, and idle connections close by themselves.
    private readonly ConcurrentDictionary<PoolKey, Lazy<HttpMessageInvoker>> _pools = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var route = await gate.GetRouteAsync(SanabiAccountRequest.GetAccount(request), cancellationToken).ConfigureAwait(false);
        var pool = PreparePool(request, route);

        try
        {
            return await pool.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e) when (route.Proxy is { } proxy)
        {
            ReportProxyFailure(route, proxy, e);
            throw;
        }
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var route = gate.GetRouteAsync(SanabiAccountRequest.GetAccount(request), cancellationToken).AsTask().GetAwaiter().GetResult();
        var pool = PreparePool(request, route);

        try
        {
            return pool.Send(request, cancellationToken);
        }
        catch (HttpRequestException e) when (route.Proxy is { } proxy)
        {
            ReportProxyFailure(route, proxy, e);
            throw;
        }
    }

    /// <summary>
    ///     Applies the route's identity to the request and returns the connections it may use.
    /// </summary>
    private HttpMessageInvoker PreparePool(HttpRequestMessage request, SanabiLauncherRoute route)
    {
        ThrowIfTargetsResolvedLocally(route.Proxy);

        if (route.Identity is { } identity)
        {
            // HttpClient already added the one of the account active when the request was made.
            request.Headers.Remove(ConfigConstants.LauncherFingerprintKey);
            if (identity.Fingerprint is { } routeFingerprint)
                request.Headers.Add(ConfigConstants.LauncherFingerprintKey, routeFingerprint);
        }

        var fingerprint = request.Headers.TryGetValues(ConfigConstants.LauncherFingerprintKey, out var values)
            ? values.FirstOrDefault()
            : null;

        return _pools.GetOrAdd(
            PoolKey.Create(route.Proxy, fingerprint),
            _ => new Lazy<HttpMessageInvoker>(() => new HttpMessageInvoker(createNetworkHandler(route.Proxy)))).Value;
    }

    /// <summary>
    ///     The profile's check already fails for such a proxy; this holds even if that ever changes.
    /// </summary>
    private static void ThrowIfTargetsResolvedLocally(SanabiProxyEndpoint? proxy)
    {
        if (proxy is { ResolvesTargetsLocally: true })
            throw new SanabiProxyBlockedException(proxy.DisplayString, SanabiProxyEndpoint.ResolvesTargetsLocallyReason);
    }

    /// <summary>
    ///     Tells the gate about a failed proxied request if the proxy may be at fault.
    /// </summary>
    /// <exception cref="SanabiProxyBlockedException">The proxy refused the login.</exception>
    private void ReportProxyFailure(SanabiLauncherRoute route, SanabiProxyEndpoint proxy, HttpRequestException e)
    {
        // Only a 407 to the CONNECT counts, which .NET throws. A 407 *response* (plain http target) is left alone:
        // the target server may have sent it, so it could switch off the user's proxy.
        if (e is { HttpRequestError: HttpRequestError.ProxyTunnelError, StatusCode: HttpStatusCode.ProxyAuthenticationRequired })
        {
            var reason = proxy.HasCredentials
                ? "the proxy rejected the username or password"
                : "the proxy requires a username and password";
            gate.ReportLoginRejected(route, reason);
            throw new SanabiProxyBlockedException(proxy.DisplayString, reason, e);
        }

        if (e.HttpRequestError is HttpRequestError.ProxyTunnelError or HttpRequestError.ConnectionError)
            gate.ReportPossibleFailure(route);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var pool in _pools.Values)
                pool.Value.Dispose();
        }

        base.Dispose(disposing);
    }

    private readonly record struct PoolKey(
        SanabiProxyProtocol? Protocol,
        string? Host,
        int? Port,
        string? Username,
        string? Password,
        string? Fingerprint)
    {
        public static PoolKey Create(SanabiProxyEndpoint? proxy, string? fingerprint)
            => new(proxy?.Protocol, proxy?.Host, proxy?.Port, proxy?.Username, proxy?.Password, fingerprint);
    }
}
