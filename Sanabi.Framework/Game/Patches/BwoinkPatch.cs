using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using Sanabi.Framework.Game.Managers;
using Sanabi.Framework.Data;
using Sanabi.Framework.Misc;
using Sanabi.Framework.Patching;

namespace Sanabi.Framework.Game.Patches;

/// <summary>
///     Disables pop-up from bwoink.
/// </summary>
public static class BwoinkPatch
{
    /// <summary>
    ///     Sentinel object the content integrity canary passes as the sender to test that ReceivedBwoink's body
    ///         still runs its first line. Resolved from the content type at patch time (null on a fork without it).
    /// </summary>
    private static object? _canarySentinel;

    /// <summary>
    ///     Sets the canary sentinel (used by the patch and by unit tests).
    /// </summary>
    public static void SetCanarySentinel(object? sentinel) => _canarySentinel = sentinel;

    [PatchEntry(PatchRunLevel.Content)]
    [StackTraceHidden]
    public static void Patch()
    {
        if (!SanabiConfig.ProcessConfig.LoadInternalMods)
            return;

        // Forks may have moved or renamed this, so skip rather than throw
        if (!ReflectionManager.TryGetTypeByQualifiedName("Content.Client.UserInterface.Systems.Bwoink.AHelpUIController", out var ahelpType) ||
            PatchHelpers.GetMethod(ahelpType, "ReceivedBwoink") is not { } receivedBwoink)
        {
            SanabiLogger.LogWarn("BwoinkPatch: couldn't resolve AHelpUIController.ReceivedBwoink, skipping patch!");
            return;
        }

        _canarySentinel = ahelpType.GetField("KsIntegritySentinel", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null);

        PatchHelpers.PatchMethod(
            receivedBwoink,
            Prefix,
            HarmonyPatchType.Prefix
        );
    }

    /// <summary>
    ///     Whether a call is the integrity canary's self-call, which must run its (early-returning) body so the
    ///         canary's first line executes.
    /// </summary>
    public static bool IsCanaryCall(object? sender)
        => _canarySentinel is not null && ReferenceEquals(sender, _canarySentinel);

    [StackTraceHidden]
    private static bool Prefix(object? sender, object? message)
        => IsCanaryCall(sender);
}
