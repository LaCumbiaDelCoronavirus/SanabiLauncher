namespace SS14.Loader;

/// <summary>
///     Trivial reversible obfuscation for the fork assemblies embedded in the loader. The fork DLLs are embedded
///     (not shipped as loose files or listed in deps.json) so an on-disk <c>ls</c>/<c>deps.json</c> scan can't see
///     them, and they are XOR-masked so a <c>strings</c>/memory scan of the loader can't read their metadata (an
///     embedded plaintext assembly would otherwise put "Sanabi.Framework", Harmony type names, etc. straight into
///     the loader's resource section).
///
///     This is obfuscation, not cryptography: the key lives in the loader, so an adversary who dumps the loader can
///     reverse it. That's the acknowledged ceiling against in-process arbitrary code (it can also just scan the
///     decoded bytes in memory once loaded). The point is to defeat the cheap, high-signal static scans.
///
///     Compiled into both SS14.Loader and the test project, so the build-time encode and the runtime decode share
///     one implementation and are covered by SanabiPackedAssemblyTest.
/// </summary>
internal static class PackCrypto
{
    // Repeating-key XOR mask. Must match the build-time encode step in SS14.Loader.csproj.
    private static readonly byte[] Mask =
        [0x5A, 0xA5, 0x3C, 0xC3, 0x17, 0x71, 0x8E, 0xE8, 0x2D, 0xD2, 0x4B, 0xB4, 0x69, 0x96, 0x0F, 0xF0];

    /// <summary>XOR-transform <paramref name="data"/> in place and return it. Its own inverse.</summary>
    public static byte[] Transform(byte[] data)
    {
        for (var i = 0; i < data.Length; i++)
            data[i] ^= Mask[i % Mask.Length];
        return data;
    }
}
