#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using SS14.Launcher.Controls;
using SS14.Launcher.Models.ContentManagement;
using SS14.Launcher.Models.Data;

namespace SS14.Launcher.Tests;

/// <summary>
///     Shortcuts that make the launcher open faster and stay idle afterwards.
/// </summary>
[TestFixture]
[NonParallelizable] // Works on the content.db of the test data directory, and measures time.
public sealed class SanabiStartupTest
{
    [Test]
    public void NoRunningLauncherMeansNoWaiting()
    {
        var name = "sanabi-test-" + Guid.NewGuid().ToString("N")[..12]; // macOS only allows short ones.
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut);
        var elapsed = Stopwatch.StartNew();

        Assert.That(() => SanabiPipeProbe.Connect(client, name, timeoutMilliseconds: 5000),
            Throws.InstanceOf<TimeoutException>().Or.InstanceOf<IOException>());

        Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
    }

    [Test]
    public void EveryMigrationWrittenInCodeIsListed()
    {
        var existing = typeof(Migrator).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && type.IsAssignableTo(typeof(Migrator.IMigrationScript))
                && type.Name.StartsWith("Script", StringComparison.Ordinal));

        Assert.That(Migrator.CodeScripts, Is.EquivalentTo(existing));
    }

    [Test]
    public async Task ABrokenContentDatabaseIsReportedAndTriedAgain()
    {
        LauncherPaths.CreateDirs();
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            File.Delete(LauncherPaths.PathContentDb + suffix);

        await File.WriteAllTextAsync(LauncherPaths.PathContentDb, new string('x', 5000));
        var contentManager = new ContentManager();
        Assert.That(async () => await contentManager.EnsureInitializedAsync(), Throws.InstanceOf<SqliteException>());

        SqliteConnection.ClearAllPools();
        File.Delete(LauncherPaths.PathContentDb);
        await contentManager.EnsureInitializedAsync();

        using var connection = ContentManager.GetSqliteConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM ContentVersion";
        Assert.That(command.ExecuteScalar(), Is.Zero);
    }

    [Test]
    public void TheRoundTimerNeverSpins([Values(-90, 0, 1, 59, 60, 61, 3600)] int secondsAgo)
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var now = start.AddSeconds(secondsAgo);

        var wait = TimerTextCell.GetTimeUntilNextMinute(start, now);

        Assert.Multiple(() =>
        {
            Assert.That(wait, Is.InRange(TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(61)));
            Assert.That((now + wait).Second, Is.Zero, "The minute hasn't passed yet, or long ago");
        });
    }
}
