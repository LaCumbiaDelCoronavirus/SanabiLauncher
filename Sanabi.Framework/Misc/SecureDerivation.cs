using System;
using System.Security.Cryptography;
using System.Text;

namespace Sanabi.Framework.Misc;

/// <summary>
///     Domain-separated, deterministic derivation of spoofed identity bytes from an account seed.
/// </summary>
/// <remarks>
///     Uses HKDF-SHA256 rather than a non-cryptographic PRNG (the old <see cref="Pcg32"/> path). The spoofed HWID
///         is sent to the game server after connecting and the spoofed launcher fingerprint is sent in HTTP
///         headers before connecting; both must be stable for the same seed, but cryptographically unrelated to
///         each other and to the seed so an observer cannot predict or correlate them. The seed itself must come
///         from <see cref="RandomNumberGenerator"/> when generated.
/// </remarks>
public static class SecureDerivation
{
    public const string HwidDomain = "sanabi.hwid.v1";
    public const string LauncherFingerprintDomain = "sanabi.launcher-fingerprint.v1";

    private static ReadOnlySpan<byte> Salt => "sanabi.framework.derive.v1"u8;

    public static void Fill(ulong seed, string domain, Span<byte> destination)
    {
        Span<byte> seedBytes = stackalloc byte[sizeof(ulong)];
        BitConverter.TryWriteBytes(seedBytes, seed);

        var info = Encoding.UTF8.GetBytes(domain);
        HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            seedBytes,
            destination,
            salt: Salt,
            info: info);
    }

    public static byte[] DeriveBytes(ulong seed, string domain, int length)
    {
        if (length < 0)
            throw new ArgumentOutOfRangeException(nameof(length));

        var result = new byte[length];
        Fill(seed, domain, result);
        return result;
    }

    public static Guid DeriveGuid(ulong seed, string domain)
    {
        Span<byte> bytes = stackalloc byte[16];
        Fill(seed, domain, bytes);

        // Set version (4) and RFC 4122 variant so the result is a normal-looking GUID.
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);

        return new Guid(bytes);
    }
}
