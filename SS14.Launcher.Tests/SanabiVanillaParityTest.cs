#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using SS14.Launcher.Utility;

namespace SS14.Launcher.Tests;

/// <summary>
///     Footprint-parity tripwire for the launcher process.
/// </summary>
/// <remarks>
///     <para>
///         Everything a privacy fork does is, by definition, a difference from vanilla
///         <c>space-wizards/SS14.Launcher</c>, and every difference an on-path observer or a game server can
///         observe is a way to tell the fork apart from a stock launcher. This fixture does not try to make the
///         fork identical to vanilla (it can't be); it makes every <em>network-visible</em> difference
///         <em>deliberate</em> — enumerated, categorised, and acknowledged — so a new one can't sneak in
///         unnoticed in a future change or upstream merge.
///     </para>
///     <para>
///         Differences come in exactly three shapes, and this fixture pins all three:
///         <list type="bullet">
///             <item><b>Additive</b> — a host the fork contacts that vanilla never would (a brand-new tell).</item>
///             <item><b>Negative</b> — a host vanilla always contacts that the fork no longer does (the
///                 <em>absence</em> of an expected request is itself a tell).</item>
///             <item><b>Mutating</b> — vanilla and the fork both contact "the same" endpoint, but the fork
///                 swaps the host/value (e.g. launcher-info moved off <c>launcher-data.cdn</c>). A mutation shows
///                 up in the host-set maths as one negative + one additive; the auto-fired ones must be masked by
///                 <see cref="SanabiUpstreamMimicry"/> reissuing the vanilla request.</item>
///         </list>
///     </para>
///     <para>
///         The fork's actual host surface is read <em>reflectively</em> from the live
///         <see cref="ConfigConstants"/>, so adding any new URL constant automatically widens the surface the test
///         sees — and trips the acknowledgement check until a human classifies the new host. The vanilla baseline
///         is transcribed from <c>upstream/master:SS14.Launcher/ConfigConstants.cs</c> (the only copy of upstream
///         we have — the engine/upstream tree is not compiled in), cited inline.
///     </para>
///     <para>
///         Identity-header parity (User-Agent, spoofed fingerprint, permanently-removed server pinging) lives in
///         <see cref="LauncherNetworkIdentityTest"/>; this fixture adds the one identity constant that file does
///         not cover — the fingerprint <em>header name</em> — and otherwise sticks to the host surface.
///     </para>
/// </remarks>
[TestFixture]
public sealed class SanabiVanillaParityTest
{
    // ---------------------------------------------------------------------------------------------------------
    // The vanilla baseline: every host the stock launcher's ConfigConstants can contact.
    // Source of truth: upstream/master:SS14.Launcher/ConfigConstants.cs (space-wizards/SS14.Launcher).
    // Keep this in sync when merging from upstream — a host that changes here is an upstream change, and a host
    // that changes in the fork is a fork change; the test can't tell which, only that they drifted apart.
    // ---------------------------------------------------------------------------------------------------------
    private static readonly IReadOnlySet<string> VanillaHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "auth.spacestation14.com",                          // AuthUrl
        "auth.fallback.spacestation14.com",                 // AuthUrl fallback
        "hub.spacestation14.com",                           // DefaultHubUrls
        "hub.fallback.spacestation14.com",                  // DefaultHubUrls fallback
        "discord.ss14.io",                                  // DiscordUrl
        "account.spacestation14.com",                       // Account* URLs
        "spacestation14.com",                               // WebsiteUrl / DownloadUrl / NewsFeedUrl
        "docs.spacestation14.com",                          // TranslateUrl
        "robust-builds.cdn.spacestation14.com",             // RobustBuilds*
        "robust-builds.fallback.cdn.spacestation14.com",    // RobustBuilds* fallback
        "launcher-data.cdn.spacestation14.com",             // UrlLauncherInfo + UrlAssetsBase
        "launcher-data.fallback.cdn.spacestation14.com",    // UrlLauncherInfo + UrlAssetsBase fallback
    };

    // ---------------------------------------------------------------------------------------------------------
    // Acknowledged divergences. Every host in (fork - vanilla) must appear in AcknowledgedAdditive, and every
    // host in (vanilla - fork) in AcknowledgedNegative. The value documents WHY and (for mutations) its partner.
    // These are exact-match sets: a stale entry (a host we no longer diverge on) fails just as loudly as a new,
    // unclassified one — so the acknowledgement list can't rot into a rubber stamp.
    // ---------------------------------------------------------------------------------------------------------
    private static readonly IReadOnlyDictionary<string, string> AcknowledgedAdditive =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // Additive, opt-in: community mirror hubs (ConfigConstants.MirrorHubUrls). Only contacted when the
            // user enables the stock hub (SanabiCVars.EnableStockHub -> HubSettingsViewModel.EnabledDefaultHubs);
            // not automatic startup traffic.
            ["hub.simplestation.org"] = "opt-in mirror hub (EnableStockHub)",
            ["hub.singularity14.co.uk"] = "opt-in mirror hub (EnableStockHub)",
            ["cdn.spacestationmultiverse.com"] = "opt-in mirror hub (EnableStockHub)",

            // Mutating (auto, startup): launcher-info moved off launcher-data.cdn to a game-infra host so the
            // fetch blends with ordinary game traffic. The vanilla request is reissued by SanabiUpstreamMimicry,
            // asked for below in AutoStartupMutationsAreReissuedByMimicry.
            ["game.klovnstation.org"] = "mutating/auto: launcher-info host (<- launcher-data.cdn.spacestation14.com); mimicry reissues vanilla",

            // Mutating (user-click only): fork identity links. Fire on an explicit click, never at startup, so
            // they are not a passive/on-path startup tell.
            ["discord.gg"] = "mutating/user-click: fork Discord invite (<- discord.ss14.io)",
            ["www.youtube.com"] = "mutating/user-click: fork 'website' link (<- spacestation14.com)",
            ["github.com"] = "mutating/user-click: fork downloads/releases link (<- spacestation14.com/about/nightlies)",
        };

    private static readonly IReadOnlyDictionary<string, string> AcknowledgedNegative =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // Mutating counterpart of discord.gg (user-click).
            ["discord.ss14.io"] = "mutating/user-click: replaced by discord.gg",

            // Mutating (auto) counterpart of game.klovnstation.org, plus UrlAssetsBase dropped (the fork does not
            // use launcher-data assets). The vanilla launcher-info request is reissued by the mimic.
            ["launcher-data.cdn.spacestation14.com"] = "mutating/auto: launcher-info moved to game.klovnstation.org (+ assets base dropped); mimicry reissues vanilla",

            // Negative: the fork's launcher-info is a single host with no launcher-data fallback, so the fallback
            // host is never contacted either.
            ["launcher-data.fallback.cdn.spacestation14.com"] = "negative: no launcher-data fallback (single-host launcher-info)",
        };

    /// <summary>
    ///     Mutating host-swaps that happen automatically during startup (so an on-path observer sees them without
    ///     any user action). Each must be masked by <see cref="SanabiUpstreamMimicry"/> reissuing the vanilla host.
    ///     Key = the vanilla host that goes missing; value = the fork host that replaces it.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> AutoStartupMutations =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["launcher-data.cdn.spacestation14.com"] = "game.klovnstation.org",
        };

    // ---------------------------------------------------------------------------------------------------------

    private static bool OverridesActive =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SS14_LAUNCHER_OVERRIDE_AUTH"))
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SS14_LAUNCHER_OVERRIDE_LAUNCHER_INFO"));

    [Test]
    public void ReflectionActuallySeesTheConfigHostSurface()
    {
        // Guards against the parity tests passing vacuously: if the extractor returned nothing, (fork - vanilla)
        // would be empty and (vanilla - fork) would be everything — so a broken extractor already trips the two
        // tests below, but assert the happy path explicitly so the failure reads clearly.
        var hosts = SanabiHosts();

        Assert.Multiple(() =>
        {
            Assert.That(hosts, Does.Contain("auth.spacestation14.com"),
                "the reflective extractor should see UrlFallbackSet hosts");
            Assert.That(hosts, Does.Contain("hub.simplestation.org"),
                "the reflective extractor should see Uri[] hosts (MirrorHubUrls)");
            Assert.That(hosts.Count, Is.GreaterThan(8), "the fork clearly declares more than a handful of hosts");
        });
    }

    [Test]
    public void NoUnacknowledgedAdditiveHosts()
    {
        if (OverridesActive)
            Assert.Ignore("A SS14_LAUNCHER_OVERRIDE_* env var is set; host surface is not the default.");

        var additive = SanabiHostDiff.Additive(VanillaHosts, SanabiHosts());

        // Exact match in both directions: an unclassified new host AND a stale acknowledgement both fail.
        Assert.That(
            additive,
            Is.EquivalentTo(AcknowledgedAdditive.Keys),
            BuildDrift("ADDITIVE", "hosts the fork contacts that vanilla does not", additive, AcknowledgedAdditive));
    }

    [Test]
    public void NoUnacknowledgedNegativeHosts()
    {
        if (OverridesActive)
            Assert.Ignore("A SS14_LAUNCHER_OVERRIDE_* env var is set; host surface is not the default.");

        var negative = SanabiHostDiff.Negative(VanillaHosts, SanabiHosts());

        Assert.That(
            negative,
            Is.EquivalentTo(AcknowledgedNegative.Keys),
            BuildDrift("NEGATIVE", "hosts vanilla contacts that the fork no longer does", negative, AcknowledgedNegative));
    }

    [Test]
    public void AutoStartupMutationsAreReissuedByMimicry()
    {
        // A mutation that fires at startup leaves a vanilla host un-contacted (negative) and a fork host contacted
        // (additive). On its own that's a tell in both directions; the mimic masks it by reissuing the vanilla
        // request. This ties every auto mutation to the exact mimic that hides it, so removing the mimic entry
        // (or adding a new un-masked auto mutation) fails here.
        var mimicHosts = SanabiUpstreamMimicry.UpstreamStartupRequests
            .Select(u => new Uri(u).Host)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var additive = SanabiHostDiff.Additive(VanillaHosts, SanabiHosts());
        var negative = SanabiHostDiff.Negative(VanillaHosts, SanabiHosts());

        Assert.Multiple(() =>
        {
            foreach (var (vanillaHost, forkHost) in AutoStartupMutations)
            {
                Assert.That(negative, Does.Contain(vanillaHost),
                    $"the vanilla host '{vanillaHost}' should read as a negative divergence (the fork stopped contacting it)");
                Assert.That(additive, Does.Contain(forkHost),
                    $"the fork host '{forkHost}' should read as an additive divergence (the fork's replacement)");
                Assert.That(mimicHosts, Does.Contain(vanillaHost),
                    $"SanabiUpstreamMimicry must reissue the vanilla host '{vanillaHost}' so the swap isn't observable on the wire");
            }
        });
    }

    [Test]
    public void FingerprintHeaderNameMatchesVanillaExactly()
    {
        // The launcher sends its fingerprint under this header on every request. Renaming it (or casing it
        // differently) is a pure mutating tell to any server, independent of whether the value is spoofed —
        // LauncherNetworkIdentityTest covers the value/UA, this covers the name.
        Assert.That(ConfigConstants.LauncherFingerprintKey, Is.EqualTo("SS14-Launcher-Fingerprint"));
    }

    /// <summary>
    ///     Negative control for the whole fixture: the diff maths it relies on must actually report planted
    ///     additive and negative differences. If <see cref="SanabiHostDiff"/> ever degraded into a no-op (or got
    ///     the direction backwards), every parity test above would pass by asserting emptiness against emptiness —
    ///     this test goes red instead, proving the detector can see a difference at all.
    /// </summary>
    [Test]
    public void DiffDetectsPlantedDifferences()
    {
        var baseline = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "a.example", "b.example" };
        var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "a.example", "c.example" };

        Assert.Multiple(() =>
        {
            Assert.That(SanabiHostDiff.Additive(baseline, actual), Is.EquivalentTo(new[] { "c.example" }),
                "an added host must surface as additive");
            Assert.That(SanabiHostDiff.Negative(baseline, actual), Is.EquivalentTo(new[] { "b.example" }),
                "a removed host must surface as negative");
            Assert.That(SanabiHostDiff.Additive(baseline, baseline), Is.Empty, "identical sets have no additive drift");
            Assert.That(SanabiHostDiff.Negative(baseline, baseline), Is.Empty, "identical sets have no negative drift");
        });
    }

    // ---------------------------------------------------------------------------------------------------------
    // Reflective host extraction from the live ConfigConstants. Pulls hosts out of every public static field
    // whose value is (or contains) an absolute http(s) URL: string, Uri, UrlFallbackSet, and arrays/collections
    // of those. Anything else (timeouts, pipe names, the fingerprint header name) yields no host.
    // ---------------------------------------------------------------------------------------------------------
    private static IReadOnlySet<string> SanabiHosts()
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var field in typeof(ConfigConstants).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            foreach (var host in ExtractHosts(field.GetValue(null)))
                hosts.Add(host);
        }

        return hosts;
    }

    private static IEnumerable<string> ExtractHosts(object? value)
    {
        switch (value)
        {
            case null:
                yield break;

            case string s:
                if (TryGetHost(s, out var stringHost))
                    yield return stringHost;
                break;

            case Uri uri:
                if (uri.IsAbsoluteUri)
                    yield return uri.Host;
                break;

            case UrlFallbackSet set:
                foreach (var url in set.Urls)
                    if (TryGetHost(url, out var setHost))
                        yield return setHost;
                break;

            // Uri[], UrlFallbackSet[], string[], ImmutableArray<string>, ... — recurse into each element.
            // Matched after `string` (which is itself IEnumerable<char>) so strings never land here.
            case IEnumerable enumerable:
                foreach (var item in enumerable)
                    foreach (var host in ExtractHosts(item))
                        yield return host;
                break;
        }
    }

    private static bool TryGetHost(string candidate, out string host)
    {
        host = string.Empty;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return false;

        host = uri.Host;
        return true;
    }

    private static string BuildDrift(
        string axis,
        string meaning,
        IReadOnlySet<string> actual,
        IReadOnlyDictionary<string, string> acknowledged)
    {
        var unacknowledged = actual.Where(h => !acknowledged.ContainsKey(h)).ToArray();
        var stale = acknowledged.Keys.Where(h => !actual.Contains(h)).ToArray();

        return $"{axis} host drift ({meaning}).\n"
            + $"  Unacknowledged (present now, not classified): {Join(unacknowledged)}\n"
            + $"  Stale acknowledgements (classified, no longer present): {Join(stale)}\n"
            + "If a difference is intentional, add it to the Acknowledged* map with a reason; if it's a mistake, "
            + "remove the host. An auto-startup mutation also needs a SanabiUpstreamMimicry entry.";

        static string Join(IEnumerable<string> items)
        {
            var list = items.ToArray();
            return list.Length == 0 ? "(none)" : string.Join(", ", list);
        }
    }
}

/// <summary>
///     Pure set-difference maths for host parity, kept test-local (it's an audit concern, not product behaviour)
///     and exercised directly by the negative control so it can never silently become a no-op.
/// </summary>
internal static class SanabiHostDiff
{
    /// <summary>Hosts in <paramref name="actual"/> but not <paramref name="baseline"/> — the fork's additions.</summary>
    public static IReadOnlySet<string> Additive(IReadOnlySet<string> baseline, IReadOnlySet<string> actual)
        => Except(actual, baseline);

    /// <summary>Hosts in <paramref name="baseline"/> but not <paramref name="actual"/> — the fork's removals.</summary>
    public static IReadOnlySet<string> Negative(IReadOnlySet<string> baseline, IReadOnlySet<string> actual)
        => Except(baseline, actual);

    private static IReadOnlySet<string> Except(IEnumerable<string> from, IReadOnlySet<string> remove)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in from)
            if (!remove.Contains(item))
                result.Add(item);
        return result;
    }
}
