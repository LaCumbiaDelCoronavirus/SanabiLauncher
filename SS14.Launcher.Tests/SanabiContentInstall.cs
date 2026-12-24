#nullable enable
using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.EngineManager;
using SS14.Launcher.Models.SanabiDownload;

namespace SS14.Launcher.Tests;

/// <summary>
///     Installs content of a <see cref="FakeDownloadServer"/> into a database of its own.
/// </summary>
internal static class SanabiContentInstall
{
    public static SqliteConnection OpenDb(string directory)
    {
        var con = new SqliteConnection($"Data Source={Path.Combine(directory, "content.db")};Mode=ReadWriteCreate;Pooling=False;Foreign Keys=True");
        con.Open();
        con.Execute("PRAGMA journal_mode=WAL");
        Assert.That(Migrator.Migrate(con, "SS14.Launcher.Models.ContentManagement.Migrations"));
        return con;
    }

    public static ServerBuildInformation GetBuild(FakeDownloadServer server)
    {
        return new ServerBuildInformation
        {
            ForkId = "test",
            Version = "1",
            EngineVersion = "1.0.0",
            ManifestUrl = server.Url + "manifest",
            ManifestDownloadUrl = server.Url + "download",
            ManifestHash = server.ManifestHash,
        };
    }

    public static Task<long> RunAsync(
        HttpClient http,
        SanabiDownloadSession session,
        ServerBuildInformation build,
        SqliteConnection con,
        CancellationToken cancel)
    {
        // Not Load(), that would open the user's real config database.
        var dataManager = new DataManager();
        dataManager.InitializeCVars();

        return new Updater(dataManager, new EngineManagerDynamic(dataManager, http), http, session)
            .TouchOrDownloadContentUpdateTransacted(
                build,
                con,
                new Lazy<Task<EngineModuleManifest>>(() => throw new InvalidOperationException()),
                cancel);
    }
}
