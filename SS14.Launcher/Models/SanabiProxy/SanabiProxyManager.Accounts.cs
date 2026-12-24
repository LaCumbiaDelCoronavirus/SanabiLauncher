using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Sanabi.Framework.Data;
using Sanabi.Framework.Proxy;
using SS14.Launcher.Models.Data;

namespace SS14.Launcher.Models.SanabiProxy;

// Requests that belong to one account (see SanabiAccountRequest), whether or not it is the active one.
public sealed partial class SanabiProxyManager
{
    public async ValueTask<SanabiLauncherRoute> GetRouteAsync(Guid? accountId, CancellationToken cancel)
    {
        if (accountId is not { } userId)
        {
            var inUse = await WaitForUsableIdentityAsync(cancel).ConfigureAwait(false);
            return CreateRoute(inUse.Session?.Profile.Launcher, inUse.Fingerprint);
        }

        // Decided up front: changing the account's selection later doesn't redirect this request.
        var (profileId, fingerprint) = ReadAccountIdentity(userId);

        // Like for the active account, no profile (or a deleted one) means a direct connection.
        if (FindProfile(profileId) is not { HasAnyProxy: true } profile)
            return CreateRoute(null, fingerprint);

        await EnsureProfileWorksAsync(profile, cancel).ConfigureAwait(false);

        // The verdict was about the settings as they were. Never read a profile deleted meanwhile as "direct".
        if (!ReferenceEquals(FindProfile(profileId), profile))
            throw new SanabiProxyBlockedException(profile.Name, "it was changed during the check");

        return CreateRoute(profile.Launcher, fingerprint);
    }

    /// <summary>
    ///     The profile with proxies that requests of <paramref name="userId"/> go through, or null for none. Only reads:
    ///         nothing is checked, and settings that aren't loaded count as none.
    /// </summary>
    public SanabiProxyProfile? FindAccountProfile(Guid userId)
        => FindProfile(_cfg.GetAccountCVarOrDefault(SanabiAccountCVars.ProxyProfile, userId)) is { HasAnyProxy: true } profile
            ? profile
            : null;

    private static SanabiLauncherRoute CreateRoute(SanabiProxyEndpoint? proxy, string? fingerprint)
        => new(proxy) { Identity = new SanabiRouteIdentity(fingerprint) };

    private string? ReadFingerprintInUse()
        => _cfg.GetCVar(SanabiCVars.PassFingerprint) ? _cfg.DynamicFingerprint.ToString() : null;

    /// <exception cref="HttpRequestException">
    ///     The account's settings aren't loaded. Their defaults would mean a direct connection.
    /// </exception>
    private (string ProfileId, string? Fingerprint) ReadAccountIdentity(Guid userId)
    {
        try
        {
            return (_cfg.GetAccountCVar(SanabiAccountCVars.ProxyProfile, userId), ReadAccountFingerprint(userId));
        }
        catch (KeyNotFoundException e)
        {
            throw new HttpRequestException("Connection blocked: the account's settings are not loaded.", e);
        }
    }

    private string? ReadAccountFingerprint(Guid userId)
    {
        if (!_cfg.GetCVar(SanabiCVars.PassFingerprint))
            return null;

        // Not the fingerprint in use: that is the active account's if spoofing was only just turned on.
        if (!_cfg.GetCVar(SanabiCVars.PassSpoofedFingerprint))
            return Guid.Parse(_cfg.GetCVar(CVars.Fingerprint)).ToString();

        // The default seed is the same for everyone, so its fingerprint must never be sent.
        if (_cfg.GetAccountCVar(SanabiAccountCVars.ShouldRegenerateSeed, userId))
            throw new HttpRequestException("Connection blocked: the account has no fingerprint yet.");

        var seed = unchecked((ulong)_cfg.GetAccountCVar(SanabiAccountCVars.SpoofingSeed, userId));
        return DataManager.DeriveSpoofedFingerprint(seed).ToString();
    }

    /// <summary>
    ///     Uses the running monitor's verdict if <paramref name="profile"/> is the one in use, otherwise checks it now.
    /// </summary>
    /// <exception cref="SanabiProxyBlockedException">The profile isn't working.</exception>
    private async Task EnsureProfileWorksAsync(SanabiProxyProfile profile, CancellationToken cancel)
    {
        if (SessionInUse is { } session && ReferenceEquals(session.Profile, profile))
        {
            await WaitForFirstVerdictAsync(session, cancel).ConfigureAwait(false);

            // A session stopped meanwhile has no verdict to go by.
            if (ReferenceEquals(session, SessionInUse))
            {
                session.ThrowIfNotWorking();
                return;
            }
        }

        if (await CheckProfileAsync(profile, cancel).ConfigureAwait(false) is { } error)
            throw new SanabiProxyBlockedException(profile.Name, error);
    }
}
