#nullable enable
using System;
using NUnit.Framework;
using Sanabi.Framework.Data;
using Sanabi.Framework.Game.Patches;
using SS14.Launcher.Models.Data;

namespace SS14.Launcher.Tests;

/// <summary>
///     The game process never reads CVars; it only sees the <see cref="SanabiConfig"/> the launcher hands it over
///         IPC. <see cref="SanabiConfigExtensions.Configure"/> is the one place CVars become that config, so a
///         dropped or mis-wired mapping here silently disables a feature in-game with no compile error (the mapping
///         goes through <c>dynamic</c>). These tests pin every CVar -> property hop.
/// </summary>
[TestFixture]
public sealed class SanabiConfigMappingTest
{
    private static DataManager FreshData()
    {
        var data = new DataManager();
        data.InitializeCVars();
        return data;
    }

    [Test]
    public void PatchingDisabledMapsToNone()
    {
        var data = FreshData();
        data.SetCVar(SanabiCVars.PatchingEnabled, false);
        data.SetCVar(SanabiCVars.PatchingLevel, true); // level is ignored while patching is off

        Assert.That(new SanabiConfig().Configure(data).PatchRunLevel, Is.EqualTo(PatchRunLevel.None));
    }

    [Test]
    public void PatchingEnabledWithoutContentLevelMapsToEngineOnly()
    {
        var data = FreshData();
        data.SetCVar(SanabiCVars.PatchingEnabled, true);
        data.SetCVar(SanabiCVars.PatchingLevel, false);

        Assert.That(new SanabiConfig().Configure(data).PatchRunLevel, Is.EqualTo(PatchRunLevel.Engine));
    }

    [Test]
    public void PatchingEnabledWithContentLevelMapsToFull()
    {
        var data = FreshData();
        data.SetCVar(SanabiCVars.PatchingEnabled, true);
        data.SetCVar(SanabiCVars.PatchingLevel, true);

        Assert.That(new SanabiConfig().Configure(data).PatchRunLevel, Is.EqualTo(PatchRunLevel.Full));
    }

    [Test]
    public void BooleanTogglesArePassedThroughFaithfully()
    {
        var data = FreshData();
        data.SetCVar(SanabiCVars.HwidPatchEnabled, false);
        data.SetCVar(SanabiCVars.BetterFullscreenPatchEnabled, true);
        data.SetCVar(SanabiCVars.UserDataPatchEnabled, true);
        data.SetCVar(SanabiCVars.LoadInternalMods, true);
        data.SetCVar(SanabiCVars.LoadExternalMods, true);
        data.SetCVar(SanabiCVars.WaitForDebugger, true);

        var config = new SanabiConfig().Configure(data);

        Assert.Multiple(() =>
        {
            Assert.That(config.RunHwidPatch, Is.False, "HwidPatchEnabled -> RunHwidPatch");
            Assert.That(config.RunBetterFullscreenPatch, Is.True, "BetterFullscreenPatchEnabled -> RunBetterFullscreenPatch");
            Assert.That(config.RunUserDataPatch, Is.True, "UserDataPatchEnabled -> RunUserDataPatch");
            Assert.That(config.LoadInternalMods, Is.True, "LoadInternalMods -> LoadInternalMods");
            Assert.That(config.LoadExternalMods, Is.True, "LoadExternalMods -> LoadExternalMods");
            Assert.That(config.WaitForDebugger, Is.True, "WaitForDebugger -> WaitForDebugger");
        });
    }

    [Test]
    public void HwidSeedIsReinterpretedBitsOfTheSpoofingSeed()
    {
        var data = FreshData();
        // No active account, so Configure reads the SpoofingSeed default (1L); it is bit-reinterpreted to ulong.
        var expected = BitConverter.ToUInt64(BitConverter.GetBytes(SanabiAccountCVars.SpoofingSeed.DefaultValue), 0);

        Assert.That(new SanabiConfig().Configure(data).HwidPatchSeed, Is.EqualTo(expected));
    }

    [Test]
    public void EnabledExternalModsCVarIsParsedIntoTheList()
    {
        var data = FreshData();
        data.SetCVar(SanabiCVars.EnabledExternalMods, EnabledExternalModsCVar.Serialize(new[] { "Alpha", "Beta" }));

        Assert.That(new SanabiConfig().Configure(data).EnabledExternalMods, Is.EquivalentTo(new[] { "Alpha", "Beta" }));
    }

    // EnabledExternalModsCVar round-trips a string list through a single JSON string CVar (the config DB only
    // stores primitives), and must never crash the launcher on a corrupt/legacy value.

    [Test]
    public void EnabledExternalModsRoundTrips()
    {
        var names = new[] { "Mod One", "Mod/Two", "три" };
        var parsed = EnabledExternalModsCVar.Parse(EnabledExternalModsCVar.Serialize(names));

        Assert.That(parsed, Is.EqualTo(names));
    }

    [Test]
    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("not json")]
    [TestCase("{\"not\":\"an array\"}")]
    public void CorruptEnabledExternalModsMeansEmpty(string? raw)
    {
        Assert.That(EnabledExternalModsCVar.Parse(raw), Is.Empty);
    }
}
