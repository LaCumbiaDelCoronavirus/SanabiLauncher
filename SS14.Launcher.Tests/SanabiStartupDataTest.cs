#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Utility;

namespace SS14.Launcher.Tests;

/// <summary>
///     What the launcher reads from its settings database when it opens.
/// </summary>
[TestFixture]
[NonParallelizable] // Every DataManager uses the same settings.db.
public sealed class SanabiStartupDataTest
{
    private static readonly Guid Account = new("6e2b5b2e-52cc-4a5c-8f0b-0f2f0a3f7e11");

    private static string DbPath => Path.Combine(LauncherPaths.DirUserData, "settings.db");

    [SetUp]
    public void SetUp()
    {
        LauncherPaths.CreateDirs();
        SqliteConnection.ClearAllPools();
        File.Delete(DbPath);

        // Creates the tables.
        var settings = new DataManager();
        settings.Load();
        settings.Close();
    }

    [Test]
    public void EverythingInAnExistingDatabaseIsLoaded()
    {
        using (var connection = new SqliteConnection($"Data Source={DbPath}"))
        {
            connection.Open();
            connection.Execute(
                $"""
                 INSERT INTO Login VALUES ('{Account}', 'Name', 'token', '2030-01-02 03:04:05.678+00:00');
                 INSERT INTO FavoriteServer (Address, Name, RaiseTime) VALUES
                    ('ss14://named.invalid', 'Named', '2026-05-06 07:08:09+02:00'), ('ss14://unnamed.invalid', NULL, NULL);
                 INSERT INTO EngineInstallation VALUES ('1.2.3', 'signature');
                 INSERT INTO EngineModule VALUES ('Robust.Client.WebView', '4.5');
                 INSERT INTO ServerFilter VALUES (1, 'en');
                 INSERT INTO Hub VALUES ('https://hub.invalid/', 3);
                 INSERT INTO AcceptedPrivacyPolicy VALUES ('policy', '7', '2026-01-01 00:00:00', '2026-01-01 00:00:00');
                 INSERT OR REPLACE INTO Config VALUES ('{CVars.Language.Name}', 'ru'), ('{CVars.LogLauncherVerbose.Name}', 1),
                    ('{CVars.SelectedLogin.Name}', NULL), ('from another version', 'x');
                 """);
        }

        var settings = new DataManager();
        settings.Load();

        var login = settings.Logins.Lookup(Account).Value;
        var named = settings.FavoriteServers.Lookup("ss14://named.invalid").Value;
        var unnamed = settings.FavoriteServers.Lookup("ss14://unnamed.invalid").Value;
        Assert.Multiple(() =>
        {
            Assert.That(login.Username, Is.EqualTo("Name"));
            Assert.That(login.Token.Token, Is.EqualTo("token"));
            Assert.That(login.Token.ExpireTime,
                Is.EqualTo(new DateTimeOffset(2030, 1, 2, 3, 4, 5, 678, TimeSpan.Zero)));
            Assert.That(named.Name, Is.EqualTo("Named"));
            Assert.That(named.RaiseTime, Is.EqualTo(new DateTimeOffset(2026, 5, 6, 7, 8, 9, TimeSpan.FromHours(2))));
            Assert.That(unnamed.Name, Is.Null);
            Assert.That(unnamed.RaiseTime, Is.EqualTo(default(DateTimeOffset)));
            Assert.That(settings.EngineInstallations.Lookup("1.2.3").Value.Signature, Is.EqualTo("signature"));
            Assert.That(settings.EngineModules.Single(),
                Is.EqualTo(new InstalledEngineModule("Robust.Client.WebView", "4.5")));
            Assert.That(settings.Filters, Does.Contain(new ServerFilter((ServerFilterCategory)1, "en")));
            Assert.That(settings.Hubs.Single(), Is.EqualTo(new Hub(new Uri("https://hub.invalid/"), 3)));
            Assert.That(settings.HasAcceptedPrivacyPolicy("policy", out var version), Is.True);
            Assert.That(version, Is.EqualTo("7"));
            Assert.That(settings.GetCVar(CVars.Language), Is.EqualTo("ru"));
            Assert.That(settings.GetCVar(CVars.LogLauncherVerbose), Is.True);
        });
    }
}
