#nullable enable
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using Sanabi.Framework.Data;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.ServerStatus;

namespace SS14.Launcher.Tests;

/// <summary>
///     Third-party hubs are only contacted by users who asked for it.
/// </summary>
[TestFixture]
[NonParallelizable] // Uses settings.db.
public sealed class SanabiBuiltInHubsTest
{
    private const string Official = "hub.spacestation14.com";

    private static readonly string[] Community =
        ["hub.simplestation.org", "hub.singularity14.co.uk", "cdn.spacestationmultiverse.com"];

    private DataManager _dataManager = null!;

    [SetUp]
    public void LoadFreshSettings()
    {
        LauncherPaths.CreateDirs();
        SqliteConnection.ClearAllPools();
        File.Delete(Path.Combine(LauncherPaths.DirUserData, "settings.db"));

        _dataManager = new DataManager();
        _dataManager.Load();
    }

    [TearDown]
    public void CloseSettings() => _dataManager.Close();

    [Test]
    public void OnlyTheOfficialHubIsAskedByDefault()
    {
        Assert.That(GetHosts(), Is.EqualTo(new[] { Official }));
    }

    [Test]
    public void EachSettingControlsOnlyItsOwnHubs()
    {
        _dataManager.SetCVar(SanabiCVars.EnableCommunityHubs, true);
        Assert.That(GetHosts(), Is.EqualTo(Community.Append(Official)));

        _dataManager.SetCVar(SanabiCVars.EnableStockHub, false);
        Assert.That(GetHosts(), Is.EqualTo(Community));

        _dataManager.SetCVar(SanabiCVars.EnableCommunityHubs, false);
        Assert.That(GetHosts(), Is.Empty);
    }

    private string[] GetHosts()
        => SanabiBuiltInHubs.GetEnabled(_dataManager).Select(hub => hub.Host).ToArray();
}
