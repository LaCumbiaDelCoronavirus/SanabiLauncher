namespace SS14.Loader;

/// <summary>
///     The fork assembly/type names the loader resolves by reflection, held as XOR-encoded bytes and decoded at
///     runtime so SS14.Loader.dll carries no fork-shaped plaintext string. A <c>char[]</c> would be stored as a
///     verbatim UTF-16 blob in <c>.data</c> (defeating the point); XOR-encoded bytes are not the plaintext, so a
///     <c>strings</c>/memory scan of the "vanilla" loader finds nothing.
///
///     This file is compiled into BOTH SS14.Loader and the test project (linked), so
///     <c>SanabiLoaderNameObfuscationTest</c> validates the exact same code the loader runs — a typo here would
///     otherwise make the loader fail to resolve the fork and silently run the game vanilla, every patch dropped.
///     The byte arrays are machine-generated (XOR 0x5A over the ASCII name); the plaintext is in the comment.
/// </summary>
internal static class ForkNaming
{
    private const byte Key = 0x5A;

    // "Sanabi.Framework.dll"
    private static readonly byte[] AssemblyFileNameBytes =
        [0x09, 0x3B, 0x34, 0x3B, 0x38, 0x33, 0x74, 0x1C, 0x28, 0x3B, 0x37, 0x3F, 0x2D, 0x35, 0x28, 0x31, 0x74, 0x3E, 0x36, 0x36];

    // "Sanabi.Framework.Bootstrap.SanabiLoaderEntry"
    private static readonly byte[] EntryTypeNameBytes =
        [0x09, 0x3B, 0x34, 0x3B, 0x38, 0x33, 0x74, 0x1C, 0x28, 0x3B, 0x37, 0x3F, 0x2D, 0x35, 0x28, 0x31, 0x74,
         0x18, 0x35, 0x35, 0x2E, 0x29, 0x2E, 0x28, 0x3B, 0x2A, 0x74,
         0x09, 0x3B, 0x34, 0x3B, 0x38, 0x33, 0x16, 0x35, 0x3B, 0x3E, 0x3F, 0x28, 0x1F, 0x34, 0x2E, 0x28, 0x23];

    // "HARMONY_DEBUG" — an env var the loader scrubs on redial. Kept out of the loader's string table for the same
    // reason as the assembly names: "HARMONY" in a "vanilla" loader is a patching-tool tell. (The member names here
    // are deliberately neutral too — a member literally named *Harmony* would re-leak the word into metadata.)
    private static readonly byte[] RedialScrubEnvNameBytes =
        [0x12, 0x1B, 0x08, 0x17, 0x15, 0x14, 0x03, 0x05, 0x1E, 0x1F, 0x18, 0x0F, 0x1D];

    // "0Harmony" — the fork's patching dependency's own assembly name, matched against AssemblyName.Name when
    // resolving it on demand (see Program's on-demand dependency resolver). Same reasoning as above: a literal
    // "0Harmony" string would be a patching-tool tell in an otherwise vanilla-looking loader, and
    // SanabiPackagedFootprintTest asserts the loader's string table carries none — and that includes MEMBER NAMES,
    // so this one is deliberately not called anything with "Harmony" in it either.
    private static readonly byte[] DependencyAssemblyNameBytes =
        [0x6A, 0x12, 0x3B, 0x28, 0x37, 0x35, 0x34, 0x23];

    internal static string AssemblyFileName() => Decode(AssemblyFileNameBytes);

    internal static string EntryTypeName() => Decode(EntryTypeNameBytes);

    internal static string RedialScrubEnvName() => Decode(RedialScrubEnvNameBytes);

    internal static string DependencyAssemblyName() => Decode(DependencyAssemblyNameBytes);

    private static string Decode(byte[] encoded)
    {
        var chars = new char[encoded.Length];
        for (var i = 0; i < encoded.Length; i++)
            chars[i] = (char)(encoded[i] ^ Key);
        return new string(chars);
    }
}
