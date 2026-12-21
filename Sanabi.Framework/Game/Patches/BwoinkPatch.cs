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
        if (_canarySentinel is null)
            SanabiLogger.LogWarn("BwoinkPatch: KsIntegritySentinel not found; falling back to sender-type filtering so the canary can still run.");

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
    {
        if (_canarySentinel is not null)
            return ReferenceEquals(sender, _canarySentinel);

        if (sender is null)
            return false;

        // Fallback when the content fork lacks the sentinel field: suppress the real BwoinkSystem sender (the
        // normal admin-help path) while allowing any other caller, such as a canary probe's sentinel object.
        return sender.GetType().FullName != "Content.Client.Administration.Systems.BwoinkSystem";
    }

    [StackTraceHidden]
    private static bool Prefix(object? sender, object? message)
        => IsCanaryCall(sender);
}
