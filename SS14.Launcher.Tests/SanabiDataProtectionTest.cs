#nullable enable
using System;
using System.IO;
using NUnit.Framework;
using SS14.Launcher;

namespace SS14.Launcher.Tests;

/// <summary>
///     The config DB holds auth tokens, the launcher fingerprint, the HWID seed and proxy credentials. On Unix the
///     data directory must be owner-only so another local account can't read those straight off disk.
/// </summary>
[TestFixture]
public sealed class SanabiDataProtectionTest
{
    private string _dir = default!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "sanabi-dataprot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* best-effort */ }
    }

    [Test]
    public void RestrictsDirectoryToOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("Unix file modes do not apply on Windows (profile ACLs handle this).");

        SanabiDataProtection.RestrictDirectory(_dir);

        Assert.That(File.GetUnixFileMode(_dir), Is.EqualTo(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
            "other users must not be able to read or traverse the data directory");
    }

    [Test]
    public void RestrictsFileToOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("Unix file modes do not apply on Windows (profile ACLs handle this).");

        var file = Path.Combine(_dir, "settings.db");
        File.WriteAllText(file, "secrets");

        SanabiDataProtection.RestrictFile(file);

        Assert.That(File.GetUnixFileMode(file), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite),
            "the config DB must not be readable by other users");
    }

    [Test]
    public void IsBestEffortOnMissingPaths()
    {
        // Must never throw on a path that isn't there — hardening runs at startup and may not block it.
        Assert.DoesNotThrow(() => SanabiDataProtection.RestrictDirectory(Path.Combine(_dir, "nope")));
        Assert.DoesNotThrow(() => SanabiDataProtection.RestrictFile(Path.Combine(_dir, "nope.db")));
    }
}
