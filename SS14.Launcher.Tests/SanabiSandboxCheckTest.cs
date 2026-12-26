#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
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

    [TestCase("--unshare-net")]
    [TestCase("--disable-userns")]
    public void BlockedByTheSystem(string option)
    {
        // Trying it with fewer options than the game's sandbox has would miss this.
        Install("bubblewrap 0.13.1", $$"""
            for argument; do
                [ "$argument" = {{option}} ] && { echo 'bwrap: Permission denied' >&2; exit 1; }
            done
            exit 0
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
        => Assert.That(SanabiSandboxCheck.FindFixCommand(SanabiSandboxProblem.BubblewrapMissing, osRelease), Is.EqualTo(expected));

    [TestCase("ID=ubuntu\nID_LIKE=debian", "sudo apt install cage")]
    [TestCase("ID=gentoo", null)]
    [TestCase("ID=\"rocky\"\nID_LIKE=\"rhel centos fedora\"", null)]
    public void InstallCommandForCage(string osRelease, string? expected)
        => Assert.That(SanabiSandboxCheck.FindFixCommand(SanabiSandboxProblem.CageMissing, osRelease), Is.EqualTo(expected));

    [TestCase("ID=ubuntu\nID_LIKE=debian", true)]
    [TestCase("ID=linuxmint\nID_LIKE=\"ubuntu debian\"", true)]
    [TestCase("ID=debian", false)]
    public void AllowsBubblewrapInAppArmor(string osRelease, bool expected)
    {
        var command = SanabiSandboxCheck.FindFixCommand(SanabiSandboxProblem.BlockedByAppArmor, osRelease);
        Assert.That(command, expected ? Does.Contain("bwrap-userns-restrict") : Is.Null);
    }

    [Test]
    public void NoCommandForOtherProblems()
        => Assert.That(SanabiSandboxCheck.FindFixCommand(SanabiSandboxProblem.Blocked, "ID=ubuntu"), Is.Null);

    [Test]
    [NonParallelizable] // Changes the environment.
    public void NeedsCageOnX11()
    {
        var before = Environment.GetEnvironmentVariable("DISPLAY");
        try
        {
            Environment.SetEnvironmentVariable("DISPLAY", ":99");
            var problem = Assert.Throws<SanabiSandboxException>(() => SanabiSandboxCheck.FindCage([_directory]))!;
            Assert.That(problem.Problem, Is.EqualTo(SanabiSandboxProblem.CageMissing));

            File.WriteAllText(Path.Combine(_directory, "cage"), "");
            Assert.That(SanabiSandboxCheck.FindCage([_directory]), Is.EqualTo(Path.Combine(_directory, "cage")));

            Environment.SetEnvironmentVariable("DISPLAY", null);
            problem = Assert.Throws<SanabiSandboxException>(() => SanabiSandboxCheck.FindCage([_directory]))!;
            Assert.That(problem.Problem, Is.EqualTo(SanabiSandboxProblem.Other));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DISPLAY", before);
        }
    }

    [Test]
    public void KeyboardLayoutOfX11()
    {
        var layout = SanabiNestedDisplay.ParseKeyboardLayout("evdev\0pc105\0us,ru\0,phonetic\0grp:alt_shift_toggle\0"u8.ToArray());
        Assert.That(layout, Is.EquivalentTo(new Dictionary<string, string>
        {
            ["XKB_DEFAULT_RULES"] = "evdev",
            ["XKB_DEFAULT_MODEL"] = "pc105",
            ["XKB_DEFAULT_LAYOUT"] = "us,ru",
            ["XKB_DEFAULT_VARIANT"] = ",phonetic",
            ["XKB_DEFAULT_OPTIONS"] = "grp:alt_shift_toggle",
        }));
    }

    [TestCase("")]
    [TestCase("evdev\0pc105")]
    [TestCase("evdev\0pc105\0\0\0\0")]
    public void NoKeyboardLayout(string property)
        => Assert.That(SanabiNestedDisplay.ParseKeyboardLayout(Encoding.UTF8.GetBytes(property)), Is.Empty);

    private SanabiSandboxException FindProblem()
        => Assert.ThrowsAsync<SanabiSandboxException>(() => SanabiSandboxCheck.FindBubblewrapAsync([_directory]))!;

    private void Install(string version, string script)
    {
        var path = Path.Combine(_directory, "bwrap");
        File.WriteAllText(path, $"#!/bin/sh\n[ \"$1\" = --version ] && {{ echo '{version}'; exit 0; }}\n{script}\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
