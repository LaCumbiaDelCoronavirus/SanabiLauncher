using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using Serilog;
using SQLitePCL;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Utility;

namespace SS14.Launcher.Models.ContentManagement;

public sealed class ContentManager
{
    private readonly object _initializeLock = new();
    private Task? _initialization;

    /// <summary>
    /// Runs <see cref="Initialize"/> in the background, so that opening a big database on a slow disk doesn't keep the
    /// window from showing. Await it before using the database. If it failed, calling this again tries again.
    /// </summary>
    public Task EnsureInitializedAsync()
    {
        lock (_initializeLock)
        {
            if (_initialization is null or { IsFaulted: true })
                _initialization = Task.Run(InitializeAndLogFailure);

            return _initialization;
        }
    }

    private void InitializeAndLogFailure()
    {
        try
        {
            Initialize();
        }
        catch (Exception e)
        {
            Log.Error(e, "Unable to initialize the content DB");
            throw;
        }
    }

    public void Initialize()
    {
        using var con = OpenConnection();

        // I tried to set this from inside the migrations but didn't work, rip.
        // Anyways: enabling WAL mode here so that downloading new files doesn't lock up if your game is running.
        con.RunPlain("PRAGMA journal_mode=WAL");

        Log.Debug("Migrating content database...");

        var sw = Stopwatch.StartNew();
        var success = Migrator.Migrate(con, "SS14.Launcher.Models.ContentManagement.Migrations");
        if (!success)
            throw new Exception("Migrations failed!");

        Log.Debug("Did content DB migrations in {MigrationTime}", sw.Elapsed);
    }

    /// <summary>
    /// Clear ALL installed server content and try to truncate the DB.
    /// </summary>
    /// <remarks>
    /// Goes through the database so that it can be done while the launcher keeps running. A database too corrupt for
    /// that is deleted and created anew.
    /// </remarks>
    public Task<SanabiContentClearResult> ClearAll()
    {
        return Task.Run(async () =>
        {
            // Whether it worked doesn't matter: clearing is also how a broken database gets fixed.
            await EnsureInitializedAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            try
            {
                return DeleteAllContent();
            }
            catch (SqliteException e) when (IsCorrupt(e))
            {
                Log.Warning(e, "Content DB is corrupt, recreating it");
                return RecreateDatabase();
            }
            catch (Exception e)
            {
                Log.Error(e, "Error while truncating content DB!");
                return SanabiContentClearResult.Failed;
            }
        });
    }

    private static SanabiContentClearResult DeleteAllContent()
    {
        using var con = GetSqliteConnection();

        // Not deferred: no client may register itself between the check and the deletion.
        using var transact = con.BeginTransaction();

        if (GetRunningClientVersions(con).Count > 0)
        {
            // In case GetRunningClientVersions cleaned anything up.
            transact.Commit();
            return SanabiContentClearResult.ClientRunning;
        }

        con.Execute("DELETE FROM InterruptedDownload");
        con.Execute("DELETE FROM ContentVersion");
        con.Execute("DELETE FROM Content");
        transact.Commit();

        try
        {
            con.Execute("VACUUM");
        }
        catch (SqliteException e) when (!IsCorrupt(e))
        {
            // The content is gone either way, the file just stays big for now.
            Log.Warning(e, "Unable to shrink content DB after clearing it");
        }

        return SanabiContentClearResult.Cleared;
    }

    private static bool IsCorrupt(SqliteException e)
        => e.SqliteErrorCode is raw.SQLITE_CORRUPT or raw.SQLITE_NOTADB;

    /// <remarks>
    /// Only for a corrupt database. A game using it would have been found by <see cref="DeleteAllContent"/>, unless the
    /// list of running clients itself is unreadable.
    /// </remarks>
    private SanabiContentClearResult RecreateDatabase()
    {
        try
        {
            // The database last: a leftover journal must never be applied to the new one.
            File.Delete(LauncherPaths.PathContentDb + "-wal");
            File.Delete(LauncherPaths.PathContentDb + "-shm");
            File.Delete(LauncherPaths.PathContentDb);

            Initialize();
            return SanabiContentClearResult.Cleared;
        }
        catch (Exception e)
        {
            Log.Error(e, "Unable to recreate content DB!");
            return SanabiContentClearResult.Failed;
        }
    }

    /// <summary>
    /// Open a blob in a manifest version for reading.
    /// </summary>
    /// <returns>null if the file does not exist.</returns>
    public static Stream? OpenBlob(SqliteConnection con, long versionId, string fileName)
    {
        var (manifestRowId, manifestCompression) = con.QueryFirstOrDefault<(long id, ContentCompressionScheme compression)>(
            @"SELECT c.ROWID, c.Compression FROM ContentManifest cm, Content c
            WHERE Path = @FileName AND VersionId = @Version AND c.Id = cm.ContentId",
            new
            {
                Version = versionId,
                FileName = fileName
            });

        if (manifestRowId == 0)
            return null;

        var blob = new SqliteBlob(con, "Content", "Data", manifestRowId, readOnly: true);

        switch (manifestCompression)
        {
            case ContentCompressionScheme.None:
                return blob;

            case ContentCompressionScheme.Deflate:
                return new DeflateStream(blob, CompressionMode.Decompress);

            case ContentCompressionScheme.ZStd:
                return new ZStdDecompressStream(blob);

            default:
                throw new InvalidDataException("Unknown compression scheme in ContentDB!");
        }
    }

    public static SqliteConnection GetSqliteConnection()
    {
        SanabiDapperSetup.Ensure();
        return OpenConnection();
    }

    private static SqliteConnection OpenConnection()
    {
        var con = new SqliteConnection(GetContentDbConnectionString());
        con.Open();
        return con;
    }

    private static string GetContentDbConnectionString()
    {
        // Disable pooling: interactions with the content DB are relatively infrequent
        // This means that ALL connections get closed in most cases (between committing download and starting client)
        // Which in turn means that the WAL file gets truncated.
        // The WAL file can get quite large in some cases (100+ MB),
        // especially as some codebases keep growing,
        // so not keeping it around for any longer than necessary is good in my book.
        //
        // (also it means that hitting the "clear server content" button in settings IMMEDIATELY truncates the DB file
        // instead of waiting for the launcher to exit, at least if the client isn't running so it can checkpoint)
        return $"Data Source={LauncherPaths.PathContentDb};Mode=ReadWriteCreate;Pooling=False;Foreign Keys=True";
    }

    /// <summary>
    /// Get a list of content version IDs that are in use by running clients.
    /// </summary>
    /// <remarks>
    /// This method may make modifications to the DB to remove orphaned <c>RunningClient</c> entries.
    /// </remarks>
    internal static List<long> GetRunningClientVersions(SqliteConnection con)
    {
        var running = new List<long>();
        var toRemove = new List<int>();

        var dbRunning = con.Query<(int, string, long)>("SELECT ProcessId, MainModule, UsedVersion FROM RunningClient");

        foreach (var (pid, mainModule, usedVersion) in dbRunning)
        {
            if (IsProcessStillRunning(pid, mainModule))
                running.Add(usedVersion);
            else
                toRemove.Add(pid);
        }

        foreach (var pid in toRemove)
        {
            Log.Debug("Removing died client {Pid} from RunningClient", pid);

            con.Execute("DELETE FROM RunningClient WHERE ProcessId = @ProcessId", new
            {
                ProcessId = pid
            });
        }

        return running;
    }

    /// <summary>
    /// Whether the process that registered itself as a client is still alive. Errs on the side of "yes": if the process
    /// can't be inspected, deleting content from underneath it is the worse mistake.
    /// </summary>
    private static bool IsProcessStillRunning(int pid, string mainModule)
    {
        Process proc;
        try
        {
            proc = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            // Process doesn't exist.
            return false;
        }

        using (proc)
        {
            try
            {
                if (proc.HasExited)
                    return false;

                // Null if we're not allowed to look.
                var fileName = proc.MainModule?.FileName;
                return fileName == null || fileName == mainModule;
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                Log.Debug(e, "Unable to inspect process {Pid}", pid);
                return !HasExitedForSure(proc);
            }
        }
    }

    private static bool HasExitedForSure(Process proc)
    {
        try
        {
            return proc.HasExited;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }
}
