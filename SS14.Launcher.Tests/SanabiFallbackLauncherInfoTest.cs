#nullable enable
using System.Text.Json;
using NUnit.Framework;
using Sanabi.Framework.Data;
using SS14.Launcher.Models;

namespace SS14.Launcher.Tests;

/// <summary>
///     When the launcher-info endpoint is unreachable, the launcher parses the JSON embedded in
///         <see cref="SanabiGlobal.FallbackLauncherInfoData"/> instead (see
///         <see cref="LauncherInfoManager"/>). A typo there is invisible until a user is offline, so pin that the
///         embedded document still deserializes — with the exact options the launcher uses — into the shape the rest
///         of the launcher relies on.
/// </summary>
[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class SanabiFallbackLauncherInfoTest
{
    private static LauncherInfoManager.LauncherInfoModel Parse(string json)
        => JsonSerializer.Deserialize<LauncherInfoManager.LauncherInfoModel>(json, options: JsonSerializerOptions.Web)!;

    [Test]
    public void FallbackJsonDeserializesIntoAUsableModel()
    {
        var model = Parse(SanabiGlobal.FallbackLauncherInfoData);

        Assert.That(model, Is.Not.Null, "The embedded fallback must be valid JSON for the model.");
        Assert.Multiple(() =>
        {
            // messages + allowedVersions are the two required fields the launcher always reads.
            Assert.That(model.Messages, Is.Not.Null.And.Not.Empty);
            Assert.That(model.AllowedVersions, Is.Not.Null.And.Not.Empty);
            // The optional fields must resolve to safe, non-null values rather than blow up downstream.
            Assert.That(model.ChangelogEntries, Is.Not.Null);
            Assert.That(model.SafeChangelogMediaUrl, Is.Not.Null);
        });
    }

    [Test]
    public void FallbackMarksTheLauncherOutOfDate()
    {
        // The fallback intentionally lists a sentinel version so that, offline, no real build matches and the
        // out-of-date overlay shows rather than the launcher silently believing it is current.
        var model = Parse(SanabiGlobal.FallbackLauncherInfoData);

        Assert.That(model.AllowedVersions, Does.Not.Contain(LauncherVersion.Version?.ToString()),
            "The running version must not accidentally match the fallback's allowed set.");
    }

    [Test]
    public void BrokenJsonWouldFailToParse()
    {
        // Negative control: proves the parse above actually validates structure, so a green result means something.
        Assert.Throws<JsonException>(() => Parse("{ this is not valid json "));
    }
}
