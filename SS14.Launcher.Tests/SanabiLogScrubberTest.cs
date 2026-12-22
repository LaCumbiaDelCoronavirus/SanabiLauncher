#nullable enable
using System;
using System.IO;
using NUnit.Framework;
using Serilog.Events;
using Serilog.Formatting.Display;
using Serilog.Parsing;
using SS14.Launcher;

namespace SS14.Launcher.Tests;

/// <summary>
///     The persistent launcher log is the file a user hands to someone for support, so it must not leak the OS
///         username (via home paths) nor, by default, the servers/fingerprint that identify the user. These assert
///         the scrubbing a shared log actually gets, while leaving message/exception text intact for debugging.
/// </summary>
[TestFixture]
public sealed class SanabiLogScrubberTest
{
    private static readonly MessageTemplateParser Parser = new();

    private static string Format(LogEvent logEvent, bool redactSensitiveValues)
    {
        var formatter = new SanabiLogFileFormatter(
            new MessageTemplateTextFormatter("{Message:lj}{Exception}", formatProvider: null),
            redactSensitiveValues: redactSensitiveValues);

        var writer = new StringWriter();
        formatter.Format(logEvent, writer);
        return writer.ToString();
    }

    private static LogEvent Event(string template, params LogEventProperty[] properties)
    {
        return new LogEvent(
            DateTimeOffset.UnixEpoch,
            LogEventLevel.Information,
            exception: null,
            Parser.Parse(template),
            properties);
    }

    [Test]
    public void CollapsesHomeDirectoryToTilde()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assume.That(home, Is.Not.Empty, "test host has no home directory to collapse");

        var scrubbed = SanabiLogScrubber.CollapseUserPaths($"opened {home}/logs/launcher.log fine");

        Assert.Multiple(() =>
        {
            Assert.That(scrubbed, Does.Contain("~/logs/launcher.log").IgnoreCase);
            Assert.That(scrubbed, Does.Not.Contain(home), "the home prefix (and thus the OS username) must be gone");
        });
    }

    [Test]
    public void KeepsPathsOutsideHomeIntact()
    {
        // A read-only mount or other out-of-home path may itself be the problem, so it must survive verbatim.
        const string outside = "/mnt/readonly/ss14/data";
        Assert.That(SanabiLogScrubber.CollapseUserPaths($"cannot write {outside}"), Does.Contain(outside));
    }

    [Test]
    public void RedactsSensitivePropertyValuesButKeepsTheMessage()
    {
        var logEvent = Event(
            "Game UDP to {Address} relayed through {Proxy}",
            new LogEventProperty("Address", new ScalarValue("ss14.evil-server.example:1212")),
            new LogEventProperty("Proxy", new ScalarValue("socks5://10.0.0.9:1080")));

        var rendered = Format(logEvent, redactSensitiveValues: true);

        Assert.Multiple(() =>
        {
            Assert.That(rendered, Does.Not.Contain("ss14.evil-server.example"), "server address must be redacted");
            Assert.That(rendered, Does.Not.Contain("10.0.0.9"), "proxy host must be redacted");
            Assert.That(rendered, Does.Contain(SanabiLogScrubber.RedactionMarker));
            // The diagnostic (that a relay was set up at all) survives.
            Assert.That(rendered, Does.Contain("Game UDP to"));
            Assert.That(rendered, Does.Contain("relayed through"));
        });
    }

    [Test]
    public void LeavesNonSensitivePropertiesAlone()
    {
        // A {Path} naming a mod file is exactly the kind of diagnostic that must stay (its home part is collapsed
        // separately). Redaction is by property *name*, so a non-sensitive name is never masked.
        var logEvent = Event(
            "Loading mod {Path}",
            new LogEventProperty("Path", new ScalarValue("/mnt/mods/EvilMod.dll")));

        Assert.That(Format(logEvent, redactSensitiveValues: true), Does.Contain("/mnt/mods/EvilMod.dll"));
    }

    /// <summary>
    ///     Negative control: with redaction off, the sensitive value comes back. This is what proves the green test
    ///         above is actually the formatter removing the address, not the test host never having it.
    /// </summary>
    [Test]
    public void DoesNotRedactWhenDisabled()
    {
        var logEvent = Event(
            "Game UDP to {Address}",
            new LogEventProperty("Address", new ScalarValue("ss14.evil-server.example:1212")));

        var rendered = Format(logEvent, redactSensitiveValues: false);

        Assert.Multiple(() =>
        {
            Assert.That(rendered, Does.Contain("ss14.evil-server.example:1212"));
            Assert.That(rendered, Does.Not.Contain(SanabiLogScrubber.RedactionMarker));
        });
    }
}
