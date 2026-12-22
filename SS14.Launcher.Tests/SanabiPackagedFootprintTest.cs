#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace SS14.Launcher.Tests;

/// <summary>
///     Static exposure measurement against the <b>in-process arbitrary-code</b> threat model.
/// </summary>
/// <remarks>
///     <para>
///         RobustToolbox has multiple published <b>Critical</b> content-sandbox-escape advisories: a malicious
///         server can run arbitrary code <em>inside the game process</em>, where Sanabi lives.
///         <c>AssemblyHidingManager</c> only blinds a <em>managed-reflection</em> adversary (and
///         <c>StealthProbe</c> only tests that surface). Arbitrary in-process code bypasses all of it with three
///         trivial, always-on moves that this fixture measures directly — the attacker's own
///         <c>ls</c>, <c>cat *.deps.json</c>, and <c>strings</c> over the loader's shipped output:
///         <list type="number">
///             <item><b>Files on disk</b> — fork DLLs/PDBs sitting next to <c>SS14.Loader.dll</c>.</item>
///             <item><b>deps.json manifest</b> — <c>SS14.Loader.deps.json</c> listing fork assemblies in plaintext.</item>
///             <item><b>Strings in the loader</b> — fork type/member names and literals inside the "vanilla-looking"
///                 <c>SS14.Loader.dll</c> itself.</item>
///         </list>
///     </para>
///     <para>
///         Each test is <b>acknowledge-or-fail</b> against the exposure as it stands today (see the
///         <c>Acknowledged*</c> sets). That makes this a measurement net for the hardening work: a <em>new</em>
///         leak fails immediately, and each hardening step that removes a leak <em>also</em> fails here (stale
///         acknowledgement) until its baseline entry is removed in the same change — so progress toward zero
///         exposure is enforced and self-documenting. The end state is every <c>Acknowledged*</c> set empty.
///     </para>
///     <para>
///         This inspects the real <c>SS14.Loader</c> build output (a dependency of this test project, so it is
///         always built first). If it can't be located the tests self-ignore rather than false-fail.
///     </para>
/// </remarks>
[TestFixture]
public sealed class SanabiPackagedFootprintTest
{
    // Fork tells in filenames / manifests / binaries. "0Harmony" and "MonoMod" are fork-only here: the loader has
    // no compile-time Harmony/MonoMod reference of its own (only Sanabi.Framework uses them).
    private static readonly Regex ForkToken = new(
        @"sanabi[a-z0-9_.]*|0?harmony[a-z0-9_.]*|monomod[a-z0-9_.]*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // -------- (1) files on disk, next to the loader --------
    // Empty: the fork and its Harmony dependency are embedded as masked resources (PackForkAssemblies), not shipped
    // as loose files. SanabiPackedAssemblyTest verifies the embedded resources decode and load.
    private static readonly IReadOnlySet<string> AcknowledgedForkFilesOnDisk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    // -------- (2) fork assemblies named in the loader's deps.json manifest (canonical, lowercased) --------
    // Empty: the fork reference is Private=false and Harmony is PrivateAssets=all / ExcludeAssets=runtime, so neither
    // appears in the loader's dependency manifest.
    private static readonly IReadOnlySet<string> AcknowledgedDepsJsonForkRefs = new HashSet<string>(StringComparer.Ordinal);

    // -------- (3) fork strings inside SS14.Loader.dll (ASCII + UTF-16LE), as-cased --------
    // Empty, in every config: code-level tells (member names + the assembly/type-name literals and the
    // HARMONY_DEBUG scrub-list entry) are assembled at runtime from XOR bytes, the embedded fork assemblies are
    // XOR-masked, and the loader ships no PDB (DebugType=none) so no dev path / repo name leaks either.
    private static readonly IReadOnlySet<string> AcknowledgedLoaderDllForkStrings = new HashSet<string>(StringComparer.Ordinal);

    [Test]
    public void ForkFilesOnDiskMatchAcknowledgedExposure() => ForEachLoaderDir((dir, config) =>
    {
        var forkFiles = Directory.GetFiles(dir)
            .Select(Path.GetFileName)
            .Where(name => name is not null && ForkToken.IsMatch(name))
            .Select(name => name!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.That(
            forkFiles,
            Is.EquivalentTo(AcknowledgedForkFilesOnDisk),
            Drift($"[{config}] (1) fork files on disk — an `ls` of the install", forkFiles, AcknowledgedForkFilesOnDisk,
                "Removing these (off-disk packing) is the goal; when a file is gone, delete its baseline entry."));
    });

    /// <summary>
    ///     The loader must ship NO PDB. A PDB (DebugType != none) leaks the dev checkout path, the repo name
    ///     "SanabiLauncher", a reference to "Sanabi.Framework.dll", and un-PathMapped linked-file source paths —
    ///     and it sits right next to the shipped loader for an in-process adversary to read.
    /// </summary>
    [Test]
    public void LoaderShipsNoPdb() => ForEachLoaderDir((dir, config) =>
        Assert.That(File.Exists(Path.Combine(dir, "SS14.Loader.pdb")), Is.False,
            $"[{config}] SS14.Loader.pdb must not exist (set DebugType=none); it leaks the dev path + fork refs."));

    [Test]
    public void LoaderDepsJsonForkReferencesMatchAcknowledgedExposure() => ForEachLoaderDir((dir, config) =>
    {
        var depsPath = Path.Combine(dir, "SS14.Loader.deps.json");
        if (!File.Exists(depsPath))
            return;

        var refs = ForkToken.Matches(File.ReadAllText(depsPath))
            .Select(m => Canonicalise(m.Value))
            .Where(t => t.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        Assert.That(
            refs,
            Is.EquivalentTo(AcknowledgedDepsJsonForkRefs),
            Drift($"[{config}] (2) fork assemblies named in SS14.Loader.deps.json", refs, AcknowledgedDepsJsonForkRefs,
                "A deps.json manifest is a plaintext fork roster; the goal is to keep the fork out of it entirely."));
    });

    [Test]
    public void LoaderDllForkStringsMatchAcknowledgedExposure() => ForEachLoaderDir((dir, config) =>
    {
        var found = ForkStringsIn(File.ReadAllBytes(Path.Combine(dir, "SS14.Loader.dll")));

        Assert.That(
            found,
            Is.EquivalentTo(AcknowledgedLoaderDllForkStrings),
            Drift($"[{config}] (3) fork strings inside SS14.Loader.dll", found, AcknowledgedLoaderDllForkStrings,
                "The loader is meant to look vanilla; build these names from fragments / rename the members so "
                + "`strings SS14.Loader.dll` finds nothing fork-shaped."));
    });

    // ---------------------------------------------------------------------------------------------------------

    /// <summary>
    ///     All fork tokens (sanabi / harmony / monomod) that appear as ASCII or UTF-16LE strings in
    ///     <paramref name="bytes"/>. Unlike before, this does NOT filter to just "sanabi": "0Harmony"/"MonoMod" in
    ///     the loader are fork tells too (the loader has no legitimate Harmony use of its own), and that filter
    ///     was hiding the real HARMONY_DEBUG leak.
    /// </summary>
    private static IReadOnlySet<string> ForkStringsIn(byte[] bytes)
    {
        var ascii = Encoding.Latin1.GetString(bytes);
        // Decode UTF-16LE at BOTH byte alignments: a string that starts at an odd file offset is missed by a
        // single whole-file decode from 0 (it gets split across 2-byte code units), the way `strings -e l` isn't.
        var utf16Even = Encoding.Unicode.GetString(bytes);
        var utf16Odd = bytes.Length > 1 ? Encoding.Unicode.GetString(bytes, 1, bytes.Length - 1) : "";

        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in new[] { ascii, utf16Even, utf16Odd })
            foreach (Match m in ForkToken.Matches(text))
                found.Add(m.Value);

        return found;
    }

    private static string Canonicalise(string token)
    {
        var lower = token.ToLowerInvariant().Trim('.');
        if (lower.StartsWith("sanabi.framework", StringComparison.Ordinal))
            return "sanabi.framework";
        if (lower.StartsWith("0harmony", StringComparison.Ordinal))
            return "0harmony";
        if (lower.StartsWith("monomod", StringComparison.Ordinal))
            return "monomod";
        return ""; // bare "harmony"/"sanabi" fragments: ignore, the specific forms above cover real refs
    }

    /// <summary>
    ///     Runs <paramref name="check"/> against EVERY built loader output (Debug and/or Release). Scanning both
    ///     means a plain Debug `dotnet test` can't pass vacuously while the shipped Release build leaks — each
    ///     config present is asserted. Ignores only if no loader build is found at all.
    /// </summary>
    private static void ForEachLoaderDir(Action<string, string> check)
    {
        var baseDir = AppContext.BaseDirectory;
        var parts = baseDir.Replace('\\', '/').TrimEnd('/').Split('/');
        var binIdx = Array.LastIndexOf(parts, "bin");
        var tfm = binIdx >= 0 && binIdx + 2 < parts.Length ? parts[binIdx + 2] : "net10.0";

        var root = new DirectoryInfo(baseDir);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "SS14.Loader", "bin")))
            root = root.Parent;

        if (root is null)
            Assert.Ignore($"Could not locate SS14.Loader/bin above '{baseDir}'.");

        var any = false;
        Assert.Multiple(() =>
        {
            foreach (var config in new[] { "Debug", "Release" })
            {
                var dir = Path.Combine(root!.FullName, "SS14.Loader", "bin", config, tfm);
                if (!File.Exists(Path.Combine(dir, "SS14.Loader.dll")))
                    continue;
                any = true;
                check(dir, config);
            }
        });

        if (!any)
            Assert.Ignore($"No built SS14.Loader.dll found under SS14.Loader/bin/*/{tfm}.");
    }

    private static string Drift(string what, IReadOnlySet<string> actual, IReadOnlySet<string> acknowledged, string hint)
    {
        var unexpected = actual.Where(x => !acknowledged.Contains(x)).ToArray();
        var fixedOrGone = acknowledged.Where(x => !actual.Contains(x)).ToArray();
        return $"Exposure drift in {what}.\n"
            + $"  NEW, unacknowledged (a regression — the fork got MORE detectable): {Join(unexpected)}\n"
            + $"  Gone (a win — remove these from the baseline in this change): {Join(fixedOrGone)}\n"
            + $"  {hint}";

        static string Join(IEnumerable<string> xs)
        {
            var a = xs.OrderBy(x => x).ToArray();
            return a.Length == 0 ? "(none)" : string.Join(", ", a);
        }
    }
}
