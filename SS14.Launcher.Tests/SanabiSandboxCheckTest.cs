#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using NUnit.Framework;
using SS14.Launcher.Models.SanabiSandbox;

namespace SS14.Launcher.Tests;

/// <summary>
///     What the settings say about systems that can't run the sandbox, with a script in place of bubblewrap.
/// </summary>
[TestFixture]
[Platform("Linux")]
public sealed class SanabiSandboxCheckTest
{
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("sandbox-check").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public void Missing() => Assert.That(FindProblem().Problem, Is.EqualTo(SanabiSandboxProblem.BubblewrapMissing));

    [TestCase("bubblewrap 0.7.9")]
    [TestCase("bubblewrap 0.6.1")]
    [TestCase("something else")]
    public void Outdated(string version)
    {
        Install(version, "exit 0");
        Assert.That(FindProblem().Problem, Is.EqualTo(SanabiSandboxProblem.BubblewrapOutdated));
    }

    [TestCase("bubblewrap 0.8.0")]
    [TestCase("bubblewrap 0.13.1")]
    public async Task Works(string version)
    {
        Install(version, "exit 0");
        Assert.That(await SanabiSandboxCheck.FindBubblewrapAsync([_directory]), Is.EqualTo(Path.Combine(_directory, "bwrap")));
    }

    [Test]
    public void OnlyTheInnerSandboxIsBlocked()
    {
        // Like AppArmor's rules for bubblewrap: what it starts can't create another sandbox.
        Install("bubblewrap 0.13.1", """
            [ -n "$INSIDE" ] && { echo 'bwrap: Permission denied' >&2; exit 1; }
            while [ "$1" != -- ]; do [ $# -gt 0 ] || exit 0; shift; done
            shift
            INSIDE=1 exec "$@"
            """);

        var problem = FindProblem();
        Assert.That(problem.Problem, Is.AnyOf(SanabiSandboxProblem.Blocked, SanabiSandboxProblem.BlockedByAppArmor));
        Assert.That(problem.Message, Does.Contain("bwrap: Permission denied"));
    }

    [TestCase("ID=ubuntu\nID_LIKE=debian", "sudo apt install bubblewrap")]
    [TestCase("NAME=\"Linux Mint\"\nID=linuxmint\nID_LIKE=\"ubuntu debian\"", "sudo apt install bubblewrap")]
    [TestCase("ID=fedora", "sudo dnf install bubblewrap")]
    [TestCase("ID=\"rocky\"\nID_LIKE=\"rhel centos fedora\"", "sudo dnf install bubblewrap")]
    [TestCase("ID=cachyos\nID_LIKE=arch", "sudo pacman -S bubblewrap")]
    [TestCase("ID=\"opensuse-tumbleweed\"\nID_LIKE=\"opensuse suse\"", "sudo zypper install bubblewrap")]
    [TestCase("ID=steamos\nID_LIKE=arch", null)]
    [TestCase("ID=nixos", null)]
    [TestCase("ID=unknown", null)]
    [TestCase("", null)]
    public void InstallCommand(string osRelease, string? expected)
        => Assert.That(SanabiSandboxCheck.FindInstallCommand(osRelease), Is.EqualTo(expected));

    private SanabiSandboxException FindProblem()
        => Assert.ThrowsAsync<SanabiSandboxException>(() => SanabiSandboxCheck.FindBubblewrapAsync([_directory]))!;

    private void Install(string version, string script)
    {
        var path = Path.Combine(_directory, "bwrap");
        File.WriteAllText(path, $"#!/bin/sh\n[ \"$1\" = --version ] && {{ echo '{version}'; exit 0; }}\n{script}\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
