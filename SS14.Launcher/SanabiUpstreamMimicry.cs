using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Serilog;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Utility;
using Sanabi.Framework.Data;

namespace SS14.Launcher;

/// <summary>
///     Makes the launcher's startup request pattern look like the vanilla upstream launcher's. Upstream fetches a
///         launcher <c>info.json</c> from <c>launcher-data.cdn.spacestation14.com</c> on startup; the fork fetches
///         its own equivalent from a different host instead, so to an on-path observer the fork is missing that one
///         vanilla request. This reissues it (and any other endpoint the fork diverges on), discarding the response
///         — the data is never used, the request existing is the whole point.
/// </summary>
/// <remarks>
///     Every other startup endpoint (auth, hub, the news feed, Robust build manifests) already targets the same
///         hosts as upstream, so this only has to cover the launcher-info divergence. Fire-and-forget, through the
///         shared proxy-gated <see cref="HttpClient"/> (so it obeys the proxy gate exactly like real traffic and
///         never leaks a direct connection), and completely best-effort: failures are swallowed. Gated by
///         <see cref="SanabiCVars.MimicUpstreamRequests"/> (on by default); turning it off is marginally more
///         private at the cost of a request pattern that no longer matches vanilla.
/// </remarks>
public sealed class SanabiUpstreamMimicry
{
    // Upstream's launcher-info URL with its fallback host, asked like upstream does. Deliberately upstream's host, not
    // the fork's — the fork's ConfigConstants no longer references launcher-data.cdn at all.
    public static readonly UrlFallbackSet[] UpstreamStartupRequests =
    [
        new([
            "https://launcher-data.cdn.spacestation14.com/info.json",
            "https://launcher-data.fallback.cdn.spacestation14.com/info.json",
        ]),
    ];

    private readonly HttpClient _httpClient;
    private readonly DataManager _cfg;

    public SanabiUpstreamMimicry(HttpClient httpClient, DataManager cfg)
    {
        _httpClient = httpClient;
        _cfg = cfg;
    }

    /// <summary>
    ///     Issue the mimic requests without blocking the caller. Call this at the same point in startup where the
    ///         fork loads its own launcher info, so the vanilla request lands in the same relative order it would
    ///         for upstream.
    /// </summary>
    /// <summary>Whether mimicry is currently enabled (reflects <see cref="SanabiCVars.MimicUpstreamRequests"/>).</summary>
    public bool Enabled => _cfg.GetCVar(SanabiCVars.MimicUpstreamRequests);

    public void FireStartupRequestsInBackground()
    {
        if (!Enabled)
            return;

        // Detached on purpose: a mimic request must never delay or fail real startup.
        _ = Task.Run(FireStartupRequestsAsync);
    }

    public async Task FireStartupRequestsAsync()
    {
        foreach (var urls in UpstreamStartupRequests)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var response = await urls.GetAsync(_httpClient, cts.Token).ConfigureAwait(false);

                // Read and drop the body so the transfer looks like upstream actually consuming info.json, not a
                // headers-only probe.
                _ = await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // Best-effort: the request existing on the wire is the goal, not its success. A blocked proxy gate
                // (SanabiProxyBlockedException) lands here too, which is correct — we never fall back to a direct hit.
                Log.Debug(e, "Upstream mimic request did not complete (this is harmless)");
            }
        }
    }
}
