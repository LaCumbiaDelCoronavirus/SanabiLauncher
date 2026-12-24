using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Serilog;

namespace SS14.Launcher.Models.Data;

/// <summary>
///     Writes queued database commands on one background worker. Every <see cref="Commit"/> makes a batch of what was
///         queued, written in one transaction; batches are written strictly in order. A batch that fails stays at the
///         front and is tried again on the next <see cref="Commit"/> or <see cref="Flush"/>.
/// </summary>
internal sealed class SanabiConfigWriter(string connectionString)
{
    // After failing this often, a batch is written command by command, to find a permanently bad one.
    private const int FailuresBeforeIsolating = 2;

    // Failures in a row, without anything getting written, after which Flush gives up.
    private const int FlushAttempts = 4;

    private static readonly TimeSpan FlushRetryDelay = TimeSpan.FromMilliseconds(100);

    private readonly object _lock = new();
    private readonly Queue<Batch> _batches = new();
    private List<Command> _uncommitted = [];
    private Task<bool> _worker = Task.FromResult(true);
    private bool _working;

    /// <param name="run">Runs inside the batch's transaction. May run again if the batch fails.</param>
    /// <param name="key">What the command writes, for <see cref="HasPending"/>.</param>
    public void Enqueue(Action<SqliteConnection> run, string? key = null)
    {
        lock (_lock)
        {
            _uncommitted.Add(new Command(run, key));
        }
    }

    /// <summary>
    ///     Discards everything not committed yet.
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            _uncommitted.Clear();
        }
    }

    /// <summary>
    ///     Whether a command with this key is queued or being written, so the database may be behind.
    /// </summary>
    public bool HasPending(string key)
    {
        lock (_lock)
        {
            return Unwritten().Any(command => command.Key == key);
        }
    }

    /// <summary>
    ///     Hands everything queued so far to the background worker. Returns at once and never throws.
    /// </summary>
    public void Commit() => StartWorker();

    /// <summary>
    ///     Commits and blocks until everything is written. Safe on the UI thread: the worker never needs the caller's
    ///         synchronization context.
    /// </summary>
    /// <returns>False if something was still unwritten when it gave up.</returns>
    public bool Flush(TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        var failures = 0;
        var previouslyLeft = int.MaxValue;

        while (true)
        {
            var worker = StartWorker();
            var remaining = timeout - clock.Elapsed;
            if (remaining <= TimeSpan.Zero || !worker.Wait(remaining))
                break;

            var left = CountUnwritten();
            if (left == 0)
                return true;

            if (left < previouslyLeft)
                failures = 0;
            previouslyLeft = left;

            if (worker.Result)
                continue;

            if (++failures >= FlushAttempts)
                break;

            Thread.Sleep(FlushRetryDelay);
        }

        var lost = CountUnwritten();
        if (lost == 0)
            return true;

        Log.Error("Could not write the config to disk, {LostCommandCount} commands are unwritten", lost);
        return false;
    }

    private Task<bool> StartWorker()
    {
        lock (_lock)
        {
            if (_uncommitted.Count > 0)
            {
                Log.Debug("Committing config to disk, running {DbCommandCount} commands", _uncommitted.Count);
                _batches.Enqueue(new Batch(_uncommitted));
                _uncommitted = [];
            }

            if (!_working && _batches.Count > 0)
            {
                _working = true;
                _worker = Task.Run(WriteBatches);
            }

            return _worker;
        }
    }

    // Callers hold _lock.
    private IEnumerable<Command> Unwritten()
        => _batches.SelectMany(batch => batch.Commands).Concat(_uncommitted);

    private int CountUnwritten()
    {
        lock (_lock)
        {
            return Unwritten().Count();
        }
    }

    private bool WriteBatches()
    {
        while (true)
        {
            Batch? batch;
            lock (_lock)
            {
                if (!_batches.TryPeek(out batch))
                {
                    _working = false;
                    return true;
                }
            }

            try
            {
                if (batch.Failures < FailuresBeforeIsolating)
                    Write(batch.Commands);
                else
                    WriteOneByOne(batch);
            }
            catch (Exception e)
            {
                Log.Error(e, "Failed to write the config to disk, will try again");
                lock (_lock)
                {
                    batch.Failures++;
                    _working = false;
                }

                return false;
            }

            lock (_lock)
            {
                _batches.Dequeue();
            }
        }
    }

    private void WriteOneByOne(Batch batch)
    {
        while (batch.Commands.Count > 0)
        {
            try
            {
                Write([batch.Commands[0]]);
            }
            catch (SqliteException e) when (IsCommandAtFault(e))
            {
                Log.Error(e, "Dropping a config write that can never succeed");
            }

            lock (_lock)
            {
                batch.Commands.RemoveAt(0);
            }
        }
    }

    private void Write(IReadOnlyList<Command> commands)
    {
        SanabiDapperSetup.Ensure();

        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var transaction = connection.BeginTransaction();

        foreach (var command in commands)
        {
            command.Run(connection);
        }

        var clock = Stopwatch.StartNew();
        transaction.Commit();
        Log.Debug("Commit took: {CommitElapsed}", clock.Elapsed);
    }

    // Errors about the database or the machine say nothing about the command: dropping it for those would lose settings.
    private static bool IsCommandAtFault(SqliteException exception)
        => exception.SqliteErrorCode switch
        {
            SQLitePCL.raw.SQLITE_BUSY or SQLitePCL.raw.SQLITE_LOCKED => false,
            SQLitePCL.raw.SQLITE_PERM or SQLitePCL.raw.SQLITE_READONLY or SQLitePCL.raw.SQLITE_CANTOPEN => false,
            SQLitePCL.raw.SQLITE_IOERR or SQLitePCL.raw.SQLITE_FULL or SQLitePCL.raw.SQLITE_NOMEM => false,
            SQLitePCL.raw.SQLITE_CORRUPT or SQLitePCL.raw.SQLITE_NOTADB or SQLitePCL.raw.SQLITE_PROTOCOL => false,
            _ => true,
        };

    private sealed record Command(Action<SqliteConnection> Run, string? Key);

    private sealed class Batch(List<Command> commands)
    {
        public List<Command> Commands { get; } = commands;
        public int Failures { get; set; }
    }
}
