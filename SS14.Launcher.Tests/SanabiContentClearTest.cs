#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using SS14.Launcher.Models.ContentManagement;

namespace SS14.Launcher.Tests;

[TestFixture]
[NonParallelizable] // Works on the content.db of the test data directory.
public sealed class SanabiContentClearTest
{
    private readonly ContentManager _contentManager = new();

    [SetUp]
    public void SetUp()
    {
        LauncherPaths.CreateDirs();
        File.Delete(LauncherPaths.PathContentDb + "-wal");
        File.Delete(LauncherPaths.PathContentDb + "-shm");
        File.Delete(LauncherPaths.PathContentDb);
        _contentManager.Initialize();
        Execute(
            """
            INSERT INTO ContentVersion (Id, Hash, ForkId, ForkVersion, LastUsed)
            VALUES (1, zeroblob(32), 'test', '1', datetime('now'))
            """);
    }

    [Test]
    public async Task RemovesContent()
    {
        Assert.That(await _contentManager.ClearAll(), Is.EqualTo(SanabiContentClearResult.Cleared));
        Assert.That(Versions(), Is.Zero);
    }

    [Test]
    public async Task LeavesContentOfARunningClientAlone()
    {
        using var self = Process.GetCurrentProcess();
        AddClient(self.Id, self.MainModule!.FileName);

        Assert.That(await _contentManager.ClearAll(), Is.EqualTo(SanabiContentClearResult.ClientRunning));
        Assert.That(Versions(), Is.EqualTo(1));
    }

    [Test]
    public async Task ForgetsDeadClients()
    {
        // Above the largest process ID any supported OS hands out.
        AddClient(int.MaxValue, "gone");

        Assert.That(await _contentManager.ClearAll(), Is.EqualTo(SanabiContentClearResult.Cleared));
        Assert.That(Versions(), Is.Zero);
    }

    [Test]
    [Platform("Linux")]
    public async Task TreatsAClientItCannotInspectAsRunning()
    {
        Assume.That(Environment.IsPrivilegedProcess, Is.False, "Root may inspect everything");

        // init belongs to root.
        AddClient(1, "unknowable");

        Assert.That(await _contentManager.ClearAll(), Is.EqualTo(SanabiContentClearResult.ClientRunning));
        Assert.That(Versions(), Is.EqualTo(1));
    }

    [Test]
    public async Task ReportsFailure()
    {
        Execute("CREATE TRIGGER Refuse BEFORE DELETE ON ContentVersion BEGIN SELECT RAISE(ABORT, 'refused'); END");

        Assert.That(await _contentManager.ClearAll(), Is.EqualTo(SanabiContentClearResult.Failed));
        Assert.That(Versions(), Is.EqualTo(1));
    }

    [Test]
    public async Task RecreatesACorruptDatabase()
    {
        await File.WriteAllTextAsync(LauncherPaths.PathContentDb, new string('x', 8192));

        Assert.That(await _contentManager.ClearAll(), Is.EqualTo(SanabiContentClearResult.Cleared));
        Assert.That(Versions(), Is.Zero);
    }

    private static void AddClient(int processId, string mainModule)
    {
        Execute(
            "INSERT INTO RunningClient (ProcessId, MainModule, UsedVersion) VALUES (@processId, @mainModule, 1)",
            new { processId, mainModule });
    }

    private static void Execute(string sql, object? parameters = null)
    {
        using var con = ContentManager.GetSqliteConnection();
        con.Execute(sql, parameters);
    }

    private static int Versions()
    {
        using var con = ContentManager.GetSqliteConnection();
        return con.ExecuteScalar<int>("SELECT COUNT(*) FROM ContentVersion");
    }
}
