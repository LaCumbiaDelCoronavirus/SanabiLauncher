#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using NUnit.Framework;

namespace SS14.Launcher.Tests;

/// <summary>
///     Pins the fix for the RobustToolbox 297.0.5+ anti-Harmony tripwire (see SanabiLoaderEntry.InstallPatches):
///     a patching-disabled run must never load 0Harmony into the game process at all, since the engine's own
///     static constructor crashes the whole process if it ever sees an assembly literally named "0Harmony".
/// </summary>
/// <remarks>
///     SS14.Loader resolves 0Harmony lazily, only once something actually references a HarmonyLib type. That by
///     itself isn't enough: a fully-optimized JIT is free to inline InstallPatches' small callees (and resolve
///     their Harmony references) straight into its caller even on a path that never executes it. NoInlining is
///     what stops that — so this test pins the attribute being present, rather than reproducing the JIT behaviour
///     itself (which needs a specific runtime environment, e.g. DOTNET_TieredCompilation=0, to manifest).
/// </remarks>
[TestFixture]
public sealed class SanabiHarmonyLoadTimingTest
{
    [Test]
    public void InstallPatchesCannotBeInlinedIntoItsCaller()
    {
        var frameworkDll = LocateSanabiFrameworkDllOrIgnore();

        var alc = new AssemblyLoadContext("harmony-load-timing-test", isCollectible: true);
        try
        {
            var framework = alc.LoadFromAssemblyPath(frameworkDll);
            var entry = framework.GetType("Sanabi.Framework.Bootstrap.SanabiLoaderEntry", throwOnError: true)!;
            var method = entry.GetMethod("InstallPatches", BindingFlags.NonPublic | BindingFlags.Static);

            Assert.That(method, Is.Not.Null,
                "InstallPatches must exist as the NoInlining-guarded body of the patching-enabled branch " +
                "in InstallEngineHooks — if it was renamed or inlined back into InstallEngineHooks, update this test.");

            // A sabotage run (dropping NoInlining) reproduces the original bug under DOTNET_TieredCompilation=0:
            // the fix is this attribute, so pin it directly rather than only its symptom.
            Assert.That(method!.GetMethodImplementationFlags().HasFlag(MethodImplAttributes.NoInlining), Is.True,
                "InstallPatches lost its [MethodImpl(MethodImplOptions.NoInlining)] — without it, a fully-" +
                "optimized JIT can resolve its Harmony references (and so load 0Harmony) while compiling " +
                "InstallEngineHooks, even on a patching-disabled run that never calls it.");
        }
        finally
        {
            alc.Unload();
        }
    }

    private static string LocateSanabiFrameworkDllOrIgnore()
    {
        var baseDir = AppContext.BaseDirectory;
        var parts = baseDir.Replace('\\', '/').TrimEnd('/').Split('/');
        var binIdx = Array.LastIndexOf(parts, "bin");
        if (binIdx < 0 || binIdx + 2 >= parts.Length)
            Assert.Ignore($"Could not parse config/tfm out of base dir '{baseDir}'.");

        var config = parts[binIdx + 1];
        var tfm = parts[binIdx + 2];

        var dir = new DirectoryInfo(baseDir);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "Sanabi.Framework", "bin", config, tfm, "Sanabi.Framework.dll");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        Assert.Ignore($"Could not locate Sanabi.Framework.dll for config '{config}'/tfm '{tfm}' above '{baseDir}'.");
        return null!; // unreachable
    }
}
