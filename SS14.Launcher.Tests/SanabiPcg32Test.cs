#nullable enable
using System;
using NUnit.Framework;
using Sanabi.Framework.Misc;

namespace SS14.Launcher.Tests;

/// <summary>
///     <see cref="Pcg32"/> is the legacy non-cryptographic PRNG (identity derivation moved to
///         <see cref="SecureDerivation"/>). It is still public API, so pin its documented determinism: the same
///         (seed, sequence) must always replay the same stream, and distinct seeds must diverge.
/// </summary>
[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class SanabiPcg32Test
{
    [Test]
    public void SameSeedReplaysTheSameStream()
    {
        var a = new Pcg32(seed: 42);
        var b = new Pcg32(seed: 42);

        for (var i = 0; i < 16; i++)
            Assert.That(b.NextUInt(), Is.EqualTo(a.NextUInt()), $"draw {i} must match for an identical seed");
    }

    [Test]
    public void DifferentSeedsDiverge()
    {
        var a = new Pcg32(seed: 1);
        var b = new Pcg32(seed: 2);

        var differed = false;
        for (var i = 0; i < 8; i++)
            differed |= a.NextUInt() != b.NextUInt();

        Assert.That(differed, Is.True, "two different seeds must not produce an identical stream");
    }

    [Test]
    public void NextBytesFillsTheWholeSpan()
    {
        var pcg = new Pcg32(seed: 7);
        // 10 is not a multiple of 4, exercising the tail branch of NextBytes.
        Span<byte> buffer = stackalloc byte[10];
        pcg.NextBytes(buffer);

        // Determinism: a second generator with the same seed fills identically.
        var pcg2 = new Pcg32(seed: 7);
        Span<byte> buffer2 = stackalloc byte[10];
        pcg2.NextBytes(buffer2);

        Assert.That(buffer.SequenceEqual(buffer2), Is.True);
    }

    [Test]
    public void NextGuidIsDeterministicAndNonEmpty()
    {
        // Note: NextGuid stamps the version/variant nibbles on the raw span before new Guid(bytes), whose
        // mixed-endian read means the result is not a semantically v4 GUID per Guid.Version. We pin only what
        // callers actually depend on: a stable, non-empty GUID per seed.
        var guid = new Pcg32(seed: 99).NextGuid();

        Assert.That(new Pcg32(seed: 99).NextGuid(), Is.EqualTo(guid), "same seed must yield the same GUID");
        Assert.That(guid, Is.Not.EqualTo(Guid.Empty));
    }

    [Test]
    public void NextUIntWithMaxStaysInRange()
    {
        var pcg = new Pcg32(seed: 123);
        for (var i = 0; i < 100; i++)
            Assert.That(pcg.NextUInt(10u), Is.LessThan(10u));
    }
}
