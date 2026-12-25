#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using NUnit.Framework;
using SS14.Loader;

namespace SS14.Launcher.Tests;

/// <summary>
///     End-to-end verification of the loader's off-disk fork packing (the closest check possible without launching
///     the game).
/// </summary>
/// <remarks>
///     The fork and its Harmony dependency are embedded in SS14.Loader.dll as XOR-masked resources (pk0 = fork,
///     pk1 = Harmony) and loaded from memory at runtime, so no fork file is on disk, in deps.json, or file-mapped.
///     This test reads the <b>actual embedded resources from the built loader PE</b> (no execution — so the loader's
///     module initializer never runs), de-masks them with the same <see cref="PackCrypto"/> the loader uses, and
///     loads them into a throwaway context exactly as the loader does (Harmony first, then the fork), proving:
///     the mask key matches, the bytes are intact, and the fork entry type resolves with its dependency present.
///     A break here means the shipped loader would fail to load the fork and silently run the game vanilla.
/// </remarks>
[TestFixture]
public sealed class SanabiPackedAssemblyTest
{
    [Test]
    public void EmbeddedResourcesDecodeToTheForkAndItsDependency()
    {
        var loaderDll = LocateLoaderDllOrIgnore();

        var rawPk0 = ReadEmbeddedResource(loaderDll, "pk0");
        var rawPk1 = ReadEmbeddedResource(loaderDll, "pk1");
        var pk0 = PackCrypto.Transform((byte[])rawPk0.Clone()); // the fork
        var pk1 = PackCrypto.Transform((byte[])rawPk1.Clone()); // 0Harmony

        Assert.Multiple(() =>
        {
            // The masking must actually obscure: the stored bytes are NOT a PE (otherwise `strings` of the loader
            // would read the fork's metadata straight out of the resource).
            Assert.That(IsPeImage(rawPk0), Is.False, "pk0 stored bytes must be masked (not a raw PE)");
            Assert.That(IsPeImage(rawPk1), Is.False, "pk1 stored bytes must be masked (not a raw PE)");

            Assert.That(IsPeImage(pk0), Is.True, "pk0 should de-mask to a PE image (MZ header)");
            Assert.That(IsPeImage(pk1), Is.True, "pk1 should de-mask to a PE image (MZ header)");
        });

        // Load into a collectible context, dependency first then the fork. The real loader instead resolves the
        // dependency lazily, on demand, only once something actually references it (see Program.ResolveDependencyOnDemand) —
        // but loading it up front here is fine, since this test only checks that the two decode and resolve against
        // each other correctly, not when the loader chooses to load them.
        var alc = new AssemblyLoadContext("packed-assembly-test", isCollectible: true);
        try
        {
            var harmony = alc.LoadFromStream(new MemoryStream(pk1));
            var fork = alc.LoadFromStream(new MemoryStream(pk0));

            Assert.Multiple(() =>
            {
                Assert.That(harmony.GetName().Name, Is.EqualTo("0Harmony"));
                Assert.That(fork.GetName().Name, Is.EqualTo("Sanabi.Framework"));

                // The exact lookup the loader performs. Resolving it touches the fork's Harmony references, so this
                // also proves the dependency load order works.
                var entry = fork.GetType("Sanabi.Framework.Bootstrap.SanabiLoaderEntry", throwOnError: false);
                Assert.That(entry, Is.Not.Null, "the fork's bootstrap entry type must resolve from the decoded assembly");
                Assert.That(entry!.GetMethod("InstallEngineHooks"), Is.Not.Null);
                Assert.That(entry.GetMethod("ReportCrash"), Is.Not.Null);
            });
        }
        finally
        {
            alc.Unload();
        }
    }

    private static bool IsPeImage(byte[] bytes) => bytes.Length > 1 && bytes[0] == (byte)'M' && bytes[1] == (byte)'Z';

    /// <summary>Extract one embedded manifest resource's raw bytes straight from the PE, without loading/executing it.</summary>
    private static byte[] ReadEmbeddedResource(string assemblyPath, string resourceName)
    {
        using var pe = new PEReader(File.OpenRead(assemblyPath));
        var md = pe.GetMetadataReader();
        var resourcesRva = pe.PEHeaders.CorHeader!.ResourcesDirectory.RelativeVirtualAddress;

        foreach (var handle in md.ManifestResources)
        {
            var resource = md.GetManifestResource(handle);
            if (!md.GetString(resource.Name).Equals(resourceName, StringComparison.Ordinal))
                continue;

            // Embedded resources live in the CLI resources directory: a 4-byte little-endian length then the bytes.
            var sectionData = pe.GetSectionData(resourcesRva + (int)resource.Offset);
            var reader = sectionData.GetReader();
            var length = reader.ReadInt32();
            return reader.ReadBytes(length);
        }

        Assert.Fail($"Embedded resource '{resourceName}' not found in {assemblyPath}. Did PackForkAssemblies run?");
        return null!; // unreachable
    }

    private static string LocateLoaderDllOrIgnore()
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
            var candidate = Path.Combine(dir.FullName, "SS14.Loader", "bin", config, tfm, "SS14.Loader.dll");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        Assert.Ignore($"Could not locate SS14.Loader.dll for config '{config}'/tfm '{tfm}' above '{baseDir}'.");
        return null!; // unreachable
    }
}
