#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using Sanabi.Framework.Game.Managers;
using SS14.Launcher.Models.SanabiCrash;

namespace SS14.Launcher.Tests;

/// <summary>
///     Footprint-parity tripwire for the surfaces a <em>local</em> observer sees — someone with access to the
///     user's own machine, not an on-path network observer. Two surfaces:
///     <list type="bullet">
///         <item><b>IPC pipe names</b> — the named pipes the launcher↔game bridge opens. Any process running as
///             the same user can enumerate pipe names, so a fork-specific name is a local tell.</item>
///         <item><b>Data-at-rest footprint</b> — the files and directories the fork writes under the launcher's
///             data directory. Anyone who can read the profile (the user, root, same-user malware, a forensic
///             image) sees them.</item>
///     </list>
///     Same philosophy as <see cref="SanabiVanillaParityTest"/>: differences from vanilla are unavoidable, but
///     each must be <em>deliberate</em> — enumerated, acknowledged, and (for the on-disk surface) confined — so a
///     new one can't appear unnoticed.
/// </summary>
/// <remarks>
///     <para>
///         <b>Known tell, intentionally acknowledged:</b> both the fork's pipe names and its on-disk subtree embed
///         the literal <c>sanabi</c>. That is a real local fingerprint. It is acknowledged rather than asserted
///         away because the threat model here is local filesystem/IPC access to the user's <em>own</em> profile —
///         which the data-at-rest hardening (<c>SanabiDataProtection</c>, 0700 on the data dir) already restricts
///         to that user — not a network/server observer, who never sees either. Neutralising the names (so even a
///         same-user process can't tell) is a worthwhile hardening, but it's a coordinated launcher+game protocol
///         change; these tests pin the current surface so that change is a conscious, reviewed one.
///     </para>
///     <para>
///         The fork's actual surface is read reflectively from <see cref="IpcManager"/> and
///         <see cref="LauncherPaths"/>, so a new pipe constant or path field automatically widens what the test
///         sees and trips the acknowledgement check until a human classifies it. Baselines are transcribed from
///         <c>upstream/master</c> (<c>SS14.Launcher/ConfigConstants.cs</c>, <c>SS14.Launcher/LauncherPaths.cs</c>),
///         cited inline — the upstream tree is not compiled in.
///     </para>
///     <para>
///         Note the test harness repoints <see cref="LauncherPaths"/> at a temp directory via
///         <c>SS14_LAUNCHER_APPDATA_NAME</c> (see <see cref="SanabiTestDataDirectory"/>), so the absolute data-dir
///         path is not the real one here. The assertions below therefore lean on env-independent facts: the shared
///         directory/file <em>name</em> constants, and containment of the fork subtree relative to
///         <see cref="LauncherPaths.DirUserData"/>.
///     </para>
/// </remarks>
[TestFixture]
public sealed class SanabiFootprintParityTest
{
    // =========================================================================================================
    // IPC pipe surface
    // =========================================================================================================

    // The only fixed pipe-name constant on IpcManager is the bootstrap config pipe; it is deliberately neutral
    // (no fork marker), because an in-process content-sandbox-escape adversary can enumerate the pipe namespace.
    // The crash and lifeline pipes are per-launch random names (asserted neutral below), carried in SanabiConfig.
    private static readonly IReadOnlySet<string> AcknowledgedFixedPipeNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "ss14launcherbridge",
    };

    [Test]
    public void FixedIpcPipeNamesCarryNoForkMarkerAndAreAcknowledged()
    {
        // Reflectively pick up every public string constant on IpcManager (the fixed pipe names). A new one trips
        // this until it's classified; a removed one trips it as a stale acknowledgement.
        var actual = typeof(IpcManager)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(string))
            .Select(f => (string)f.GetValue(null)!)
            .ToHashSet(StringComparer.Ordinal);

        Assert.That(actual, Is.Not.Empty, "the reflective extractor should see IpcManager's pipe-name constants");

        foreach (var name in actual)
            Assert.That(name, Does.Not.Contain("sanabi").IgnoreCase,
                $"fixed pipe name '{name}' must not embed the fork marker — it is enumerable from inside the game process");

        Assert.That(
            actual,
            Is.EquivalentTo(AcknowledgedFixedPipeNames),
            "Fixed IPC pipe-name drift. Classify a new neutral pipe in AcknowledgedFixedPipeNames, or remove a "
            + "stale entry.\n"
            + $"  actual:       {string.Join(", ", actual.OrderBy(x => x))}\n"
            + $"  acknowledged: {string.Join(", ", AcknowledgedFixedPipeNames.OrderBy(x => x))}");
    }

    [Test]
    public void VanillaCommandPipeNameIsUnchanged()
    {
        // The one pipe the fork shares with vanilla. Renaming/recasing it is a pure mutating difference to any
        // other SS14 tool on the machine that speaks this pipe. Source: upstream ConfigConstants.cs.
        Assert.That(ConfigConstants.LauncherCommandsNamedPipeName, Is.EqualTo("SS14.Launcher.CommandPipe"));
    }

    [Test]
    public void LifelinePipeNameCarriesNoForkMarkerAndIsUniquePerLaunch()
    {
        // The per-launch lifeline pipe (SanabiClientLifeline) is a bare random GUID: no fork marker (the game
        // holds it open all session, so /proc/self/fd enumeration must find nothing fork-shaped), and unique so
        // two concurrent launches can't answer for each other.
        using var first = new SanabiClientLifeline();
        using var second = new SanabiClientLifeline();

        Assert.Multiple(() =>
        {
            Assert.That(first.PipeName, Does.Not.Contain("sanabi").IgnoreCase, "lifeline name must not carry a fork marker");
            Assert.That(first.PipeName, Does.Match("^[0-9a-f]{32}$"), "a bare 32-hex-char random GUID");
            Assert.That(second.PipeName, Is.Not.EqualTo(first.PipeName), "each launch gets a fresh lifeline pipe name");
        });
    }

    // =========================================================================================================
    // Data-at-rest surface
    // =========================================================================================================

    // Vanilla LauncherPaths public field names. Source: upstream/master:SS14.Launcher/LauncherPaths.cs.
    // A field the fork has that isn't here is a fork addition; one here the fork lacks is a fork removal.
    private static readonly IReadOnlySet<string> VanillaPathFieldNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "AppDataPath",
        "EngineInstallationsDirName", "EngineModulesDirName", "ServerContentDirName", "LogsDirName",
        "LauncherLogName", "ClientMacLogName", "ClientStdoutLogName", "ClientStderrLogName",
        "DirLauncherInstall", "DirUserData", "DirLocalData",
        "DirEngineInstallations", "DirModuleInstallations", "DirServerContent", "DirLogs",
        "PathLauncherLog", "PathClientMacLog", "PathClientStdoutLog", "PathClientStderrLog",
        "PathPublicKey", "PathContentDb", "PathOverrideAssetsDb",
    };

    private static readonly IReadOnlyDictionary<string, string> AcknowledgedAdditivePathFields =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // Everything the fork adds lives under one subtree, "sanabi/", whose name embeds the fork (local tell),
            // and which SanabiDataProtection restricts to the owning user. Containment is enforced below.
            ["SanabiDirPath"] = "additive: fork subtree root 'sanabi/' (mods, downloads, IL dumps)",
            ["SanabiModsPath"] = "additive: external user mods",
            ["SanabiExtractedModZipsPath"] = "additive: extracted mod zips",
            ["SanabiModDataPath"] = "additive: per-mod persisted data",
            ["SanabiDownloadsPath"] = "additive: resumable download partials/journal",
            ["SanabiIlParentPath"] = "additive: alias of SanabiDirPath (IL dump parent)",
            ["SanabiIlPath"] = "additive: il_dump.txt (diagnostics)",
        };

    private static readonly IReadOnlyDictionary<string, string> AcknowledgedNegativePathFields =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PathOverrideAssetsDb"] = "negative: fork does not use upstream's override_assets.db",
        };

    [Test]
    public void SharedDataDirectoryNamesBlendInWithVanilla()
    {
        // The INSIDE of the data directory must look exactly like a vanilla install: same dir and file names, so a
        // casual listing of the data folder doesn't out the fork. These are plain name constants (env-independent,
        // unlike the absolute paths the harness repoints). Values: upstream/master:LauncherPaths.cs.
        Assert.Multiple(() =>
        {
            Assert.That(LauncherPaths.EngineInstallationsDirName, Is.EqualTo("engines"));
            Assert.That(LauncherPaths.EngineModulesDirName, Is.EqualTo("modules"));
            Assert.That(LauncherPaths.ServerContentDirName, Is.EqualTo("server content"));
            Assert.That(LauncherPaths.LogsDirName, Is.EqualTo("logs"));
            Assert.That(LauncherPaths.LauncherLogName, Is.EqualTo("launcher-.log"));
            Assert.That(LauncherPaths.ClientMacLogName, Is.EqualTo("client.mac.log"));
            Assert.That(LauncherPaths.ClientStdoutLogName, Is.EqualTo("client.stdout.log"));
            Assert.That(LauncherPaths.ClientStderrLogName, Is.EqualTo("client.stderr.log"));
            Assert.That(Path.GetFileName(LauncherPaths.PathPublicKey), Is.EqualTo("signing_key"));
            Assert.That(Path.GetFileName(LauncherPaths.PathContentDb), Is.EqualTo("content.db"));
            // AppDataPath (parent "Space Station 14", default leaf "launcher" — both matching vanilla) can't be
            // asserted here: the harness sets SS14_LAUNCHER_APPDATA_NAME to an absolute temp path, so Path.Combine
            // discards the "Space Station 14" parent. The source literal is the blend-in guarantee off the harness.
        });
    }

    [Test]
    public void ForkOnlyPathFieldsAreExactlyAcknowledged()
    {
        var forkOnly = PathFieldNames().Where(n => !VanillaPathFieldNames.Contains(n)).ToHashSet(StringComparer.Ordinal);
        var dropped = VanillaPathFieldNames.Where(n => !PathFieldNames().Contains(n)).ToHashSet(StringComparer.Ordinal);

        Assert.Multiple(() =>
        {
            Assert.That(
                forkOnly,
                Is.EquivalentTo(AcknowledgedAdditivePathFields.Keys),
                "Additive on-disk path drift. Classify a new LauncherPaths field in AcknowledgedAdditivePathFields, "
                + "or remove a stale entry.\n"
                + $"  fork-only:    {string.Join(", ", forkOnly.OrderBy(x => x))}\n"
                + $"  acknowledged: {string.Join(", ", AcknowledgedAdditivePathFields.Keys.OrderBy(x => x))}");

            Assert.That(
                dropped,
                Is.EquivalentTo(AcknowledgedNegativePathFields.Keys),
                "Negative on-disk path drift (vanilla field the fork no longer declares). Classify in "
                + "AcknowledgedNegativePathFields, or restore the field.\n"
                + $"  dropped:      {string.Join(", ", dropped.OrderBy(x => x))}\n"
                + $"  acknowledged: {string.Join(", ", AcknowledgedNegativePathFields.Keys.OrderBy(x => x))}");
        });
    }

    [Test]
    public void EveryForkAddedPathIsConfinedToTheSanabiSubtree()
    {
        // The real guarantee: the fork's entire extra footprint lives under one subtree (LauncherPaths.SanabiDirPath,
        // itself under DirUserData). A fork path scattered elsewhere in the data dir — e.g. a seed file dropped
        // straight into DirUserData — would both widen the tell surface and sidestep the subtree's 0700 hardening.
        var root = LauncherPaths.SanabiDirPath;
        var fields = typeof(LauncherPaths).GetFields(BindingFlags.Public | BindingFlags.Static);

        Assert.Multiple(() =>
        {
            Assert.That(IsConfined(root, LauncherPaths.DirUserData), Is.True,
                "the fork subtree root must itself live under the user data directory");

            foreach (var name in AcknowledgedAdditivePathFields.Keys)
            {
                var value = (string)fields.Single(f => f.Name == name).GetValue(null)!;
                Assert.That(IsConfined(value, root), Is.True,
                    $"fork path '{name}' ({value}) must be confined to the sanabi subtree ({root})");
            }
        });
    }

    /// <summary>
    ///     Negative control for the containment check that <see cref="EveryForkAddedPathIsConfinedToTheSanabiSubtree"/>
    ///     relies on: it must reject a path that escapes the root (a sibling, the parent, or a prefix-collision
    ///     neighbour). If <see cref="IsConfined"/> degraded into "always true", the real test would pass blind — this
    ///     goes red instead.
    /// </summary>
    [Test]
    public void ConfinementRejectsPathsThatEscapeTheRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "footprint-root");

        Assert.Multiple(() =>
        {
            Assert.That(IsConfined(Path.Combine(root, "mods", "a.dll"), root), Is.True, "a child is confined");
            Assert.That(IsConfined(root, root), Is.True, "the root itself is confined");
            Assert.That(IsConfined(Path.Combine(Path.GetTempPath(), "seed.db"), root), Is.False, "a sibling escapes");
            Assert.That(IsConfined(Path.GetTempPath(), root), Is.False, "the parent escapes");
            // Prefix-collision: "footprint-root-evil" starts with the root string but is NOT inside it.
            Assert.That(IsConfined(root + "-evil", root), Is.False, "a prefix-collision neighbour escapes");
        });
    }

    // ---------------------------------------------------------------------------------------------------------

    private static IReadOnlySet<string> PathFieldNames()
        => typeof(LauncherPaths)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(string))
            .Select(f => f.Name)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>True iff <paramref name="path"/> is <paramref name="root"/> itself or lives inside it.</summary>
    private static bool IsConfined(string path, string root)
    {
        var fullPath = Path.GetFullPath(path);
        var fullRoot = Path.GetFullPath(root);

        if (string.Equals(fullPath, fullRoot, StringComparison.Ordinal))
            return true;

        // Compare against root + separator so "root-evil" doesn't count as inside "root".
        var rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        return fullPath.StartsWith(rootWithSep, StringComparison.Ordinal);
    }
}
