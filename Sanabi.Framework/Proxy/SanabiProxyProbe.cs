using Sanabi.Framework.Data;

namespace Sanabi.Framework.Proxy;

/// <summary>
///     Health checks for proxy profiles. A probe only talks to the proxy itself: it connects and logs in (and, for
///         the game proxy, opens a UDP association), then hangs up.
///
///     Footprint: the probe never asks the proxy to connect anywhere, so it can't tell whether targets are
///         reachable. Repeated empty connections to an SS14 service are something the vanilla launcher never
///         makes. Don't add a target.
/// </summary>
public static class SanabiProxyProbe
{
    /// <summary>
    ///     Probes every proxy in <paramref name="profile"/>.
    /// </summary>
    /// <returns>Null if all of them work, otherwise a short English description of the first failure.</returns>
    public static async Task<string?> ProbeAsync(SanabiProxyProfile profile, CancellationToken cancel)
    {
        if (profile.Launcher is { ResolvesTargetsLocally: true })
            return $"Launcher proxy: {SanabiProxyEndpoint.ResolvesTargetsLocallyReason}";

        if (profile.Launcher is { } launcher &&
            await ProbeEndpointAsync(launcher, requireUdp: false, cancel).ConfigureAwait(false) is { } launcherError)
        {
            return $"Launcher proxy: {launcherError}";
        }

        if (profile.Game is { } game &&
            await ProbeEndpointAsync(game, requireUdp: true, cancel).ConfigureAwait(false) is { } gameError)
        {
            return $"Game proxy: {gameError}";
        }

        return null;
    }

    /// <returns>Null if the endpoint works, otherwise why not.</returns>
    public static async Task<string?> ProbeEndpointAsync(SanabiProxyEndpoint endpoint, bool requireUdp, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(SanabiGlobal.ProxyProbeTimeout);

        try
        {
            // The association includes the login, so one connection is enough.
            if (requireUdp)
                await (await SanabiProxyClient.Socks5UdpAssociateAsync(endpoint, timeout.Token).ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
            else
                await SanabiProxyClient.CheckAsync(endpoint, timeout.Token).ConfigureAwait(false);

            return null;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return $"timed out after {SanabiGlobal.ProxyProbeTimeout.TotalSeconds:0}s";
        }
        catch (SanabiProxyException e)
        {
            return e.Message;
        }
        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException)
        {
            return e.Message;
        }
    }
}
