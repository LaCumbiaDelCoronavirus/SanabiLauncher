#nullable enable
using NUnit.Framework;
using Sanabi.Framework.Game.Patches;

namespace SS14.Launcher.Tests;

[TestFixture]
public sealed class PatchBehaviorTest
{
    [Test]
    public void RceTripwire_AllowsEchoCommandAndExistingAllowList()
    {
        Assert.Multiple(() =>
        {
            Assert.That(RceTripwirePatch.IgnoredCommands, Does.Contain("kssync"));
            Assert.That(RceTripwirePatch.IsCommandAllowed("kssync DEADBEEF"), Is.True);
            Assert.That(RceTripwirePatch.IsCommandAllowed("say hello"), Is.True);
            Assert.That(RceTripwirePatch.IsCommandAllowed("suicide"), Is.True);
            Assert.That(RceTripwirePatch.IsCommandAllowed("totally_unknown_command"), Is.False);
            Assert.That(RceTripwirePatch.IsCommandAllowed(null), Is.True);
        });
    }

    [Test]
    public void Bwoink_CanarySentinelCallIsAllowedButNormalSenderIsSuppressed()
    {
        var sentinel = new object();
        var normalSender = new object();
        BwoinkPatch.SetCanarySentinel(sentinel);

        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(BwoinkPatch.IsCanaryCall(sentinel), Is.True);
                Assert.That(BwoinkPatch.IsCanaryCall(normalSender), Is.False);
                Assert.That(BwoinkPatch.IsCanaryCall(null), Is.False);
            });
        }
        finally
        {
            BwoinkPatch.SetCanarySentinel(null);
        }
    }

    [Test]
    public void Bwoink_MissingSentinelFallsBackToSenderTypeFiltering()
    {
        BwoinkPatch.SetCanarySentinel(null);

        Assert.Multiple(() =>
        {
            Assert.That(BwoinkPatch.IsCanaryCall(new object()), Is.True);
            Assert.That(BwoinkPatch.IsCanaryCall(null), Is.False);
        });
    }
}
