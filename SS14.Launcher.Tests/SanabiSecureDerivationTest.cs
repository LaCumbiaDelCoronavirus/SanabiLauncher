#nullable enable
using System;
using System.Linq;
using NUnit.Framework;
using Sanabi.Framework.Misc;

namespace SS14.Launcher.Tests;

/// <summary>
///     <see cref="SecureDerivation"/> turns an account seed into the spoofed HWID and launcher fingerprint. It must
///         be deterministic for a seed, but cryptographically unrelated across seeds and across domains, so an
///         observer who sees one derived value can't predict the seed or any other derived value.
///     <see cref="LauncherNetworkIdentityTest"/> covers the end-to-end HWID/fingerprint separation; this pins the
///         primitive's own guarantees.
/// </summary>
[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class SanabiSecureDerivationTest
{
    private const ulong Seed = 0x0123_4567_89AB_CDEF;

    [Test]
    public void SameSeedAndDomainIsDeterministic()
    {
        var first = SecureDerivation.DeriveBytes(Seed, SecureDerivation.HwidDomain, 32);
        var second = SecureDerivation.DeriveBytes(Seed, SecureDerivation.HwidDomain, 32);

        Assert.That(second, Is.EqualTo(first));
    }

    [Test]
    public void DifferentDomainsAreUncorrelated()
    {
        // The HWID (sent after connecting) and the launcher fingerprint (sent in headers before connecting) are
        // derived from the SAME seed but different domains; they must not reveal each other.
        var hwid = SecureDerivation.DeriveBytes(Seed, SecureDerivation.HwidDomain, 32);
        var fingerprint = SecureDerivation.DeriveBytes(Seed, SecureDerivation.LauncherFingerprintDomain, 32);

        Assert.That(fingerprint, Is.Not.EqualTo(hwid));
        // An independent KDF output should collide on only a handful of bytes by chance, never wholesale.
        Assert.That(fingerprint.Where((b, i) => b == hwid[i]).Count(), Is.LessThan(10),
            "Different domains must not produce near-identical byte streams.");
    }

    [Test]
    public void DifferentSeedsAreUncorrelated()
    {
        var a = SecureDerivation.DeriveBytes(Seed, SecureDerivation.HwidDomain, 32);
        var b = SecureDerivation.DeriveBytes(Seed + 1, SecureDerivation.HwidDomain, 32);

        Assert.That(b, Is.Not.EqualTo(a));
        Assert.That(b.Where((x, i) => x == a[i]).Count(), Is.LessThan(10));
    }

    [Test]
    public void FillWritesExactlyTheDestinationLength()
    {
        // HKDF-SHA256 can emit up to 255*32 bytes; both a short and an over-one-block length must fill fully.
        foreach (var length in new[] { 1, 16, 32, 64 })
        {
            var bytes = SecureDerivation.DeriveBytes(Seed, SecureDerivation.HwidDomain, length);
            Assert.That(bytes, Has.Length.EqualTo(length));
            Assert.That(bytes, Is.Not.All.EqualTo((byte)0), $"length {length} should be filled with KDF output");
        }
    }

    [Test]
    public void NegativeLengthThrows()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SecureDerivation.DeriveBytes(Seed, SecureDerivation.HwidDomain, -1));
    }

    [Test]
    public void DeriveGuidSetsVersion4AndRfc4122VariantOverTheRawKdfOutput()
    {
        // DeriveGuid is just Fill(...) into 16 bytes plus the version/variant stamping; prove exactly that, which
        // sidesteps Guid's mixed-endian byte order while still pinning the masking logic.
        var raw = SecureDerivation.DeriveBytes(Seed, SecureDerivation.HwidDomain, 16);
        raw[6] = (byte)((raw[6] & 0x0F) | 0x40);
        raw[8] = (byte)((raw[8] & 0x3F) | 0x80);
        var expected = new Guid(raw);

        var guid = SecureDerivation.DeriveGuid(Seed, SecureDerivation.HwidDomain);

        Assert.That(guid, Is.EqualTo(expected));
        Assert.That(guid, Is.Not.EqualTo(Guid.Empty));
    }

    [Test]
    public void DeriveGuidIsDeterministicAndDomainSeparated()
    {
        var guid = SecureDerivation.DeriveGuid(Seed, SecureDerivation.HwidDomain);
        Assert.That(SecureDerivation.DeriveGuid(Seed, SecureDerivation.HwidDomain), Is.EqualTo(guid));
        Assert.That(SecureDerivation.DeriveGuid(Seed, SecureDerivation.LauncherFingerprintDomain),
            Is.Not.EqualTo(SecureDerivation.DeriveGuid(Seed, SecureDerivation.HwidDomain)));
    }
}
