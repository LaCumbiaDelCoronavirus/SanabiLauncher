#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using Sanabi.Framework.Data;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.Logins;

namespace SS14.Launcher.Tests;

[TestFixture]
[NonParallelizable] // Every DataManager uses the same settings.db.
public sealed class SanabiConfigPersistenceTest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private string _writerDb = "";

    private static string SettingsDb => ConnectionString(Path.Combine(LauncherPaths.DirUserData, "settings.db"));

    private static string ConnectionString(string path) => $"Data Source={path};Mode=ReadWriteCreate";

    [SetUp]
    public void SetUp()
    {
        LauncherPaths.CreateDirs();
        SqliteConnection.ClearAllPools();
        File.Delete(Path.Combine(LauncherPaths.DirUserData, "settings.db"));

        var path = Path.Combine(SanabiTestDataDirectory.Path, "writer.db");
        File.Delete(path);
        _writerDb = ConnectionString(path);
        Execute(_writerDb, "CREATE TABLE Written (Seq INTEGER PRIMARY KEY AUTOINCREMENT, Value INTEGER)");
    }

    [Test]
    public async Task CloseReturnsOnlyOnceTheLastCommitIsOnDisk()
    {
        var cfg = LoadConfig();
        cfg.Close();

        var held = new HeldWriteLock(SettingsDb);
        cfg.SetCVar(SanabiCVars.LoggedOutProxyProfile, "committed");
        cfg.CommitConfig();
        var release = Task.Delay(500).ContinueWith(_ => held.Dispose());

        cfg.Close();

        Assert.That(ReadSetting(SanabiCVars.LoggedOutProxyProfile.Name), Is.EqualTo("committed"));
        await release;
    }

    [Test]
    public void ManyQuickCommitsAreWrittenInOrder()
    {
        var writer = new SanabiConfigWriter(_writerDb);

        using (new HeldWriteLock(_writerDb))
        {
            for (var i = 0; i < 200; i++)
            {
                writer.Enqueue(Insert(i));
                writer.Commit();
            }
        }

        Assert.That(writer.Flush(Timeout), Is.True);
        Assert.That(Written(), Is.EqualTo(Enumerable.Range(0, 200)));
    }

    [Test]
    public void FailedBatchIsRetriedBeforeLaterOnes()
    {
        var writer = new SanabiConfigWriter(_writerDb);
        var attempts = 0;

        writer.Enqueue(Insert(1));
        writer.Enqueue(_ =>
        {
            if (attempts++ == 0)
                throw new IOException("Once.");
        });
        writer.Commit();
        writer.Enqueue(Insert(2));

        Assert.That(writer.Flush(Timeout), Is.True);
        Assert.That(Written(), Is.EqualTo(new[] { 1, 2 }));
    }

    [Test]
    public void BadCommandIsDroppedWithoutBlockingTheOthers()
    {
        var writer = new SanabiConfigWriter(_writerDb);

        writer.Enqueue(Insert(1));
        writer.Enqueue(connection => connection.Execute("INSERT INTO Missing VALUES (1)"), key: "bad");
        writer.Enqueue(Insert(2));
        writer.Commit();
        writer.Enqueue(Insert(3));

        Assert.That(writer.Flush(Timeout), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(Written(), Is.EqualTo(new[] { 1, 2, 3 }));
            Assert.That(writer.HasPending("bad"), Is.False);
        });
    }

    [Test]
    public void CommandsFromManyThreadsAreAllWritten()
    {
        var writer = new SanabiConfigWriter(_writerDb);

        Parallel.For(0, 2000, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            writer.Enqueue(Insert(i));
            if (i % 100 == 0)
                writer.Commit();
        });

        Assert.That(writer.Flush(Timeout), Is.True);
        Assert.That(Written(), Is.EquivalentTo(Enumerable.Range(0, 2000)));
    }

    [Test]
    public void SwitchingAccountsBackAndForthWhileWritesAreSlowKeepsTheLastOne()
    {
        var (cfg, logins, first, second) = LoadTwoAccounts();
        cfg.SetAccountCVar(SanabiAccountCVars.ProxyProfile, first, "old");
        cfg.Close();

        using (new HeldWriteLock(SettingsDb))
        {
            cfg.SetAccountCVar(SanabiAccountCVars.ProxyProfile, first, "chosen");
            logins.SetActiveAccountById(second);
            logins.SetActiveAccountById(first);

            Assert.Multiple(() =>
            {
                Assert.That(cfg.SelectedLoginId, Is.EqualTo(first));
                Assert.That(cfg.GetAccountCVar(SanabiAccountCVars.ProxyProfile, first), Is.EqualTo("chosen"));
            });
        }

        cfg.Close();

        Assert.That(LoadConfig().SelectedLoginId, Is.EqualTo(first));
    }

    [Test]
    public void SwitchingAccountsKeepsAGlobalSettingThatIsNotWrittenYet()
    {
        var (cfg, logins, _, second) = LoadTwoAccounts();
        cfg.SetCVar(SanabiCVars.LoggedOutProxyProfile, "old");
        cfg.Close();

        using (new HeldWriteLock(SettingsDb))
        {
            cfg.SetCVar(SanabiCVars.LoggedOutProxyProfile, "new");
            logins.SetActiveAccountById(second);

            Assert.That(cfg.GetCVar(SanabiCVars.LoggedOutProxyProfile), Is.EqualTo("new"));
        }

        cfg.Close();
    }

    [Test]
    public void SettingAnAccountEntryWritesTheAccountsKey()
    {
        var (cfg, _, first, _) = LoadTwoAccounts();

        cfg.GetAccountCVarEntry(SanabiAccountCVars.ProxyProfile, first).Value = "chosen";
        cfg.CommitConfig();
        cfg.Close();

        var accountKey = DataManager.GetAccountCVarIdentifier(SanabiAccountCVars.ProxyProfile, first);
        Assert.Multiple(() =>
        {
            Assert.That(ReadSetting(accountKey), Is.EqualTo("chosen"));
            Assert.That(ReadSetting(SanabiAccountCVars.ProxyProfile.Name), Is.Null);
        });
    }

    private static DataManager LoadConfig()
    {
        var cfg = new DataManager();
        cfg.Load();
        return cfg;
    }

    /// <summary>
    ///     A config with two accounts, the first one active, loaded from a disk that agrees with it.
    /// </summary>
    private static (DataManager, LoginManager, Guid, Guid) LoadTwoAccounts()
    {
        var setup = LoadConfig();
        var first = AddAccount(setup, "first");
        var second = AddAccount(setup, "second");
        setup.SelectedLoginId = first;
        setup.Close();

        var cfg = LoadConfig();
        var logins = new LoginManager(cfg, null!);
        logins.Initialise();
        logins.RestoreSelectedAccount();
        cfg.Close();

        return (cfg, logins, first, second);
    }

    private static Guid AddAccount(DataManager cfg, string name)
    {
        var id = Guid.NewGuid();
        cfg.AddLogin(new LoginInfo
        {
            UserId = id,
            Username = name,
            Token = new LoginToken("token", DateTimeOffset.UtcNow.AddDays(30)),
        });
        return id;
    }

    private static Action<SqliteConnection> Insert(int value)
        => connection => connection.Execute("INSERT INTO Written (Value) VALUES (@value)", new { value });

    private List<int> Written()
    {
        using var connection = new SqliteConnection(_writerDb);
        return connection.Query<int>("SELECT Value FROM Written ORDER BY Seq").ToList();
    }

    private static string? ReadSetting(string key)
    {
        using var connection = new SqliteConnection(SettingsDb);
        return connection.QuerySingleOrDefault<string>("SELECT Value FROM Config WHERE Key = @key", new { key });
    }

    private static void Execute(string database, string sql)
    {
        using var connection = new SqliteConnection(database);
        connection.Execute(sql);
    }

    /// <summary>
    ///     Keeps every other connection from writing, but not from reading, until disposed.
    /// </summary>
    private sealed class HeldWriteLock : IDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly SqliteTransaction _transaction;

        public HeldWriteLock(string database)
        {
            _connection = new SqliteConnection(database);
            _connection.Open();
            _transaction = _connection.BeginTransaction();
        }

        public void Dispose()
        {
            _transaction.Dispose();
            _connection.Dispose();
        }
    }
}
