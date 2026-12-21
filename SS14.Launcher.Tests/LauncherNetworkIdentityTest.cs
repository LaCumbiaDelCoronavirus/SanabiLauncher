#nullable enable
using System;
using System.Linq;
using System.Net.Http.Headers;
using NUnit.Framework;
using Sanabi.Framework.Data;
using Sanabi.Framework.Misc;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.ServerStatus;

namespace SS14.Launcher.Tests;

/// <summary>
///     The launcher talks to game servers over HTTP (/status, /info) before the game connects. Those requests
///     must not identify the fork or hand out a fingerprint that is derived from the spoofed HWID.
/// </summary>
[TestFixture]
public sealed class LauncherNetworkIdentityTest
{
    [Test]
    public void UserAgentLooksLikeUpstreamLauncher()
    {
        var header = LauncherVersion.CreateUserAgentHeader();

        Assert.Multiple(() =>
        {
            Assert.That(header.Product?.Name, Is.EqualTo(LauncherVersion.Name));
            Assert.That(header.Product?.Version, Is.EqualTo("0.40.4.0"));
            Assert.That(header.ToString(), Is.EqualTo("SS14.Launcher/0.40.4.0"));
            Assert.That(header.ToString(), Does.Not.Contain(LauncherVersion.Version?.ToString() ?? string.Empty));
        });
    }

    [Test]
    public void SpoofedFingerprintIsDomainSeparatedFromHwidViaCryptoKdf()
    {
        const ulong seed = 0x0123_4567_89AB_CDEF;

        var fingerprint = DataManager.DeriveSpoofedFingerprint(seed).ToByteArray();
        var hwid = SecureDerivation.DeriveBytes(seed, SecureDerivation.HwidDomain, 32);

        Assert.Multiple(() =>
        {
            Assert.That(DataManager.DeriveSpoofedFingerprint(seed).ToByteArray(), Is.EqualTo(fingerprint), "same seed must stay deterministic");
            Assert.That(DataManager.DeriveSpoofedFingerprint(seed + 1).ToByteArray(), Is.Not.EqualTo(fingerprint));
            Assert.That(SecureDerivation.DeriveBytes(seed, SecureDerivation.HwidDomain, 32), Is.EqualTo(hwid), "HWID derivation must also stay deterministic");
            // The old implementation wrote the same PCG stream into both, so 14 of 16 bytes matched.
            Assert.That(fingerprint.Where((b, i) => b == hwid[i]).Count(), Is.LessThan(10));
        });
    }

    [Test]
    public void LoggedOutSpoofedFingerprintIsRandomPerLaunchAndStable()
    {
        var first = new DataManager();
        first.InitializeCVars();
        first.RegenerateSpoofedFingerprint();
        var firstValue = first.SpoofedFingerprint;

        first.RegenerateSpoofedFingerprint();
        Assert.That(first.SpoofedFingerprint, Is.EqualTo(firstValue), "must not change mid-session while logged out");

        var second = new DataManager();
        second.InitializeCVars();
        second.RegenerateSpoofedFingerprint();

        Assert.Multiple(() =>
        {
            Assert.That(Guid.TryParse(firstValue, out _), Is.True);
            Assert.That(second.SpoofedFingerprint, Is.Not.EqualTo(firstValue), "a fixed default-seed fingerprint would be shared by every logged-out user");
            Assert.That(firstValue, Is.Not.EqualTo(DataManager.DeriveSpoofedFingerprint(1).ToString()));
        });
    }

    [Test]
    public void ServerPingingIsPermanentlyDisabled()
    {
        // The feature (CVars, lazy flags and probe helpers) is gone, not merely defaulted off: launcher probes to
        // game servers before connecting are a detection vector.
        var cvarNames = typeof(SanabiCVars).GetFields().Select(f => f.Name).ToArray();
        var netHelperMethods = typeof(Sanabi.Framework.Misc.Net.NetHelpers).GetMethods().Select(m => m.Name).ToArray();

        var status = new ServerStatusData("127.0.0.1:1212");

        Assert.Multiple(() =>
        {
            Assert.That(cvarNames, Does.Not.Contain("PingServers"));
            Assert.That(cvarNames, Does.Not.Contain("RandomiseServerPingQueryDelay"));
            Assert.That(netHelperMethods, Has.None.StartsWith("TryPing"));
            Assert.That(typeof(ServerStatusData).GetMethods().Select(m => m.Name), Has.None.EqualTo("TryPing"));
            Assert.That(status.Ping, Is.Null);
            Assert.That(status.DisplayedPing, Does.Contain("permanently disabled"));
        });
    }
}
