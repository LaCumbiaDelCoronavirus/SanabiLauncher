using System.Diagnostics;
using HarmonyLib;
using Sanabi.Framework.Game.Managers;
using Sanabi.Framework.Data;
using Sanabi.Framework.Misc;
using Sanabi.Framework.Patching;

namespace Sanabi.Framework.Game.Patches;

/// <summary>
///     TOC to entry team, be advised, suspects have dug in and may have planted traps on the premises.
///
///     This patch disables Remote Command Execution.
/// </summary>
public static class RceTripwirePatch
{
    /// <summary>
    ///     Commands still allowed for RCE.
    /// </summary>
    public static readonly List<string> IgnoredCommands = ["observe", "joingame", "mapping", "toggleready", "suicide", "ghostroles", "deadmin", "readmin", "say", "whisper", "me", "ghost", "ooc", "looc", "adminremarks", "forcemap", "kssync"];

    [PatchEntry(PatchRunLevel.Engine)]
    [StackTraceHidden]
    public static void Patch()
    {
        if (!SanabiConfig.ProcessConfig.LoadInternalMods)
            return;

        if (!ReflectionManager.TryGetTypeByQualifiedName("Robust.Client.Console.ClientConsoleHost", out var consoleHostType) ||
            PatchHelpers.GetMethod(consoleHostType, "RemoteExecuteCommand") is not { } remoteExecuteCommand)
        {
            SanabiLogger.LogWarn("RceTripwirePatch: couldn't resolve ClientConsoleHost.RemoteExecuteCommand, skipping patch!");
            return;
        }

        PatchHelpers.PatchMethod(
            remoteExecuteCommand,
            Prefix,
            HarmonyPatchType.Prefix
        );
    }

    /// <summary>
    ///     Pure allow-list check used by the prefix and unit tests.
    /// </summary>
    public static bool IsCommandAllowed(string? command)
    {
        if (command is null)
            return true;

        foreach (var ignoredCommand in IgnoredCommands)
        {
            if (command.StartsWith(ignoredCommand, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    [StackTraceHidden]
    private static bool Prefix(dynamic? session, string command)
    {
        if (session == null)
            return true;

        return IsCommandAllowed(command);
    }
}
