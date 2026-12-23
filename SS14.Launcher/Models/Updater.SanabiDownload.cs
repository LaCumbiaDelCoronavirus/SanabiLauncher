using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using ReactiveUI.Fody.Helpers;
using Sanabi.Framework.Data;
using Serilog;
using SpaceWizards.Sodium;
using SQLitePCL;
using SS14.Launcher.Models.ContentManagement;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.EngineManager;
using SS14.Launcher.Models.SanabiDownload;
using SS14.Launcher.Utility;

namespace SS14.Launcher.Models;

//
// Downloads server content, storing it as it comes in. Uses several connections at once, except for game servers.
//
// This runs *before* the transaction that installs a version. Upstream downloads inside that transaction, which loses
// everything if the launcher dies. Here blobs are committed every moment or so, referenced by an InterruptedDownload so
// they aren't culled. By the time the transaction runs it finds every blob already present.
//

public sealed partial class Updater
{
    internal const int PrioritisedConnections = 8;
    private const int NormalConnections = 3;

    // Asking for fewer files than this isn't worth a request of its own.
    private const int MinimumBatchFiles = 16;

    private const int MaximumQueuedBlobs = 256;
    private const long CommitAfterBytes = 32 * 1024 * 1024;
    private static readonly TimeSpan CommitAfter = TimeSpan.FromSeconds(1);

    // Nothing in a content build gets anywhere near this, so a bigger length means the stream is garbage.
    private const int MaximumBlobSize = 1024 * 1024 * 1024;

    private SanabiDownloadSession _session = new();
    private FetchedContentManifestData? _prefetchedManifest;
    private long? _prefetchInterruptedId;
    private volatile bool _hideEngineProgress;

    /// <summary>
    ///     The connection dropped in the middle of an update and we're trying to get it back.
    /// </summary>
    [Reactive] public bool IsReconnecting { get; private set; }

    /// <summary>
    ///     For tests.
    /// </summary>
    internal Updater(DataManager cfg, IEngineManager engineManager, HttpClient http, SanabiDownloadSession session)
    {
        _cfg = cfg;
        _engineManager = engineManager;
        _http = http;
        _session = session;
    }

    private int MaximumConnections
        => _cfg.GetCVar(SanabiCVars.PrioritiseDownloads) ? PrioritisedConnections : NormalConnections;

    /// <summary>
    ///     Runs an update with everything that has to surround it: priority over other traffic, and status reporting.
    /// </summary>
    internal async Task<T> SanabiRunDownloadsAsync<T>(Func<Task<T>> update)
    {
        _session = new SanabiDownloadSession();
        _prefetchedManifest = null;
        _prefetchInterruptedId = null;
        _hideEngineProgress = false;

        using var engineSession = (_engineManager as EngineManagerDynamic)?.UseDownloadSession(_session, MaximumConnections);
        using var priority = _cfg.GetCVar(SanabiCVars.PrioritiseDownloads) ? SanabiDownloadPriority.BeginDownload() : null;
        using var stopMonitor = new CancellationTokenSource();
        var monitor = MonitorSessionAsync(_session, stopMonitor.Token);

        try
        {
            SanabiFileDownloader.DeleteOld(
                LauncherPaths.SanabiDownloadsPath,
                TimeSpan.FromHours(_cfg.GetCVar(CVars.InterruptibleDownloadKeepHours)));

            return await update();
        }
        finally
        {
            await stopMonitor.CancelAsync();
            await monitor;
            IsReconnecting = false;
        }
    }

    private async Task MonitorSessionAsync(SanabiDownloadSession session, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(stop))
            {
                IsReconnecting = session.IsReconnecting;

                // Nothing to show while e.g. writing to the database.
                var speed = session.SampleSpeed();
                Speed = speed > 0 ? speed : null;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    ///     Runs <paramref name="downloadContent"/> while already getting the engine in parallel: it usually comes from a
    ///         different server, so there's no reason to wait.
    /// </summary>
    private async Task<long> SanabiDownloadAlongsideEngineAsync(
        string engineVersion,
        Func<Task<long>> downloadContent,
        CancellationToken cancel)
    {
        using var engineCancel = CancellationTokenSource.CreateLinkedTokenSource(cancel);

        _hideEngineProgress = true;
        var engine = _engineManager.DownloadEngineIfNecessary(engineVersion, DownloadProgressCallback, engineCancel.Token);

        try
        {
            var versionId = await downloadContent();

            _hideEngineProgress = false;
            Status = UpdateStatus.DownloadingEngineVersion;
            await engine;
            Progress = null;

            return versionId;
        }
        catch
        {
            // Must be over before another update may start. What it got so far is kept on disk.
            await engineCancel.CancelAsync();
            await ((Task)engine).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            throw;
        }
    }

    private SanabiFileDownloader CreateContentZipDownloader(ServerBuildInformation buildInfo)
        => new(
            _http,
            _session,
            LauncherPaths.SanabiDownloadsPath,
            MaximumConnections,
            singleRequest: SanabiContentSource.ServesOwnZip(buildInfo));

    /// <summary>
    ///     Gets all content blobs of a build that aren't in the database yet. Does nothing for builds that can only be
    ///         downloaded as a zip. Must not be called inside a transaction.
    /// </summary>
    internal async Task SanabiPrefetchContentAsync(
        ServerBuildInformation buildInfo,
        SqliteConnection con,
        CancellationToken cancel)
    {
        if (string.IsNullOrEmpty(buildInfo.ManifestUrl)
            || string.IsNullOrEmpty(buildInfo.ManifestDownloadUrl)
            || string.IsNullOrEmpty(buildInfo.ManifestHash)
            || CheckExisting(con, buildInfo) != null)
        {
            return;
        }

        // In WAL mode this can't corrupt anything, a power cut may just lose the last commits.
        con.Execute("PRAGMA synchronous=NORMAL");

        Status = UpdateStatus.FetchingClientManifest;

        var manifest = await _session.RetryAsync(
            "fetching content manifest",
            attempt => ManifestFetchContentManifest(buildInfo, attempt),
            cancel);

        var toDownload = ManifestCalculateFilesToDownload(manifest, con, new Stopwatch());
        if (toDownload.Count > 0)
        {
            // Footprint: checking this while fetching the manifest would save a round trip, but vanilla sends OPTIONS only
            // after reading the manifest, and only if files are missing.
            await _session.RetryAsync("checking download protocol", attempt => attempt.SendAsync(async token =>
            {
                await CheckManifestDownloadServerProtocolVersions(buildInfo.ManifestDownloadUrl, token);
                return new HttpResponseMessage();
            }), cancel);

            Status = UpdateStatus.DownloadingClientUpdate;
            await DownloadBlobsAsync(buildInfo, con, manifest, toDownload, cancel);
            Progress = null;
        }

        _prefetchedManifest = manifest;
    }

    /// <summary>
    ///     Call right before committing the transaction that installed what was prefetched: the blobs are part of a real
    ///         version now and no longer need protecting.
    /// </summary>
    private void SanabiFinishPrefetch(SqliteConnection con)
    {
        if (_prefetchInterruptedId is { } id)
            con.Execute("DELETE FROM InterruptedDownload WHERE Id = @Id", new { Id = id });

        _prefetchInterruptedId = null;
    }

    private async Task DownloadBlobsAsync(
        ServerBuildInformation buildInfo,
        SqliteConnection con,
        FetchedContentManifestData manifest,
        List<int> toDownload,
        CancellationToken cancel)
    {
        // Footprint: gives up parallel downloads from game servers, which are slower for it. Vanilla sends them one request
        // for all missing files in ascending order. A single connection does the same, and never hangs up early as there is
        // nobody to take over its files. Further requests are only for what is still missing after a failure.
        var connections = SanabiContentSource.ServesOwnBlobs(buildInfo)
            ? 1
            : Math.Clamp((toDownload.Count + MinimumBatchFiles - 1) / MinimumBatchFiles, 1, MaximumConnections);

        Log.Debug(
            "Downloading {Count} missing blobs from {Url} over {Connections} connection(s)",
            toDownload.Count,
            buildInfo.ManifestDownloadUrl,
            connections);

        var interruptedId = con.ExecuteScalar<long>(
            "INSERT INTO InterruptedDownload (Added) VALUES (datetime('now')) RETURNING Id");
        _prefetchInterruptedId = interruptedId;

        var queue = new BatchQueue(toDownload, connections);
        var blobs = Channel.CreateBounded<DownloadedBlob>(new BoundedChannelOptions(MaximumQueuedBlobs) { SingleReader = true });

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        Exception? error = null;

        void Fail(Exception e)
        {
            // Only the first error is the real one, the others are from being stopped because of it.
            Interlocked.CompareExchange(ref error, e, null);
            stop.Cancel();
        }

        // Deliberately not cancelled: whatever was downloaded and verified still gets saved.
        var writer = Task.Run(async () =>
        {
            try
            {
                await StoreBlobsAsync(blobs.Reader, con, interruptedId, toDownload.Count);
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }, CancellationToken.None);

        await Task.WhenAll(Enumerable.Range(0, connections).Select(_ => Task.Run(async () =>
        {
            try
            {
                await DownloadBatchesAsync(buildInfo.ManifestDownloadUrl!, manifest, queue, blobs.Writer, stop.Token);
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }, CancellationToken.None)));

        blobs.Writer.Complete();
        await writer;

        cancel.ThrowIfCancellationRequested();
        if (error != null)
            ExceptionDispatchInfo.Throw(error);
    }

    private async Task DownloadBatchesAsync(
        string url,
        FetchedContentManifestData manifest,
        BatchQueue queue,
        ChannelWriter<DownloadedBlob> output,
        CancellationToken cancel)
    {
        using var compressContext = new ZStdCCtx();
        using var decompressContext = new ZStdDCtx();

        while (queue.TakeOrLeave() is { } batch)
        {
            var retired = false;

            await _session.RetryAsync("downloading content", async attempt =>
            {
                // After a failure, only ask for what we didn't get.
                var remaining = queue.GetRemaining(batch);

                // The connection can still fail after the last file was received.
                if (remaining.Length == 0)
                    return;

                using var response = await attempt.SendAsync(token => RequestBlobsAsync(url, remaining, token));

                // Too many connections for this server's taste. Leave it to the others.
                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    && queue.TryRetire(batch))
                {
                    retired = true;
                    return;
                }

                response.EnsureSuccessStatusCode();

                await using var stream = await OpenBlobStreamAsync(attempt, response);

                var flags = new byte[4];
                await stream.ReadExactlyAsync(flags, attempt.Cancel);
                var preCompressed = ((DownloadStreamHeaderFlags)BinaryPrimitives.ReadInt32LittleEndian(flags)
                                     & DownloadStreamHeaderFlags.PreCompressed) != 0;

                foreach (var index in remaining)
                {
                    var blob = await ReadBlobAsync(
                        stream,
                        manifest.Entries[index].Hash,
                        preCompressed,
                        compressContext,
                        decompressContext,
                        attempt.Cancel);

                    await output.WriteAsync(blob, attempt.Cancel);
                    attempt.ReportProgress();

                    // Somebody else is getting the rest. The server doesn't know, so this hangs up on it.
                    if (!queue.Advance(batch) && index != remaining[^1])
                        return;
                }

                // Reading up to the end of the response lets the connection be reused for the next batch.
                await stream.ReadAtLeastAsync(flags, flags.Length, throwOnEndOfStream: false, attempt.Cancel);
            }, cancel);

            if (retired)
                return;
        }
    }

    private async Task<HttpResponseMessage> RequestBlobsAsync(string url, int[] indices, CancellationToken cancel)
    {
        var body = new byte[indices.Length * 4];
        for (var i = 0; i < indices.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(i * 4, 4), indices[i]);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add("X-Robust-Download-Protocol", ManifestDownloadProtocolVersion.ToString(CultureInfo.InvariantCulture));
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("zstd"));
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
    }

    private static async Task<Stream> OpenBlobStreamAsync(SanabiDownloadAttempt attempt, HttpResponseMessage response)
    {
        var stream = await attempt.OpenBodyAsync(response);
        if (response.Content.Headers.ContentEncoding.Contains("zstd"))
            stream = new ZStdDecompressStream(stream);

        // Most files are tiny, don't go through all the layers for each one.
        return new BufferedStream(stream, 128 * 1024);
    }

    private static async Task<DownloadedBlob> ReadBlobAsync(
        Stream stream,
        byte[] expectedHash,
        bool preCompressed,
        ZStdCCtx compressContext,
        ZStdDCtx decompressContext,
        CancellationToken cancel)
    {
        var header = new byte[preCompressed ? 8 : 4];
        await stream.ReadExactlyAsync(header, cancel);

        var length = ReadLength(header);
        var compressedLength = preCompressed ? ReadLength(header.AsSpan(4)) : 0;

        // Not returned to the pool on failure. That's allowed, and failures are rare.
        var data = ArrayPool<byte>.Shared.Rent(length);
        byte[]? compressed = null;

        if (compressedLength > 0)
        {
            compressed = ArrayPool<byte>.Shared.Rent(compressedLength);
            await stream.ReadExactlyAsync(compressed.AsMemory(0, compressedLength), cancel);

            if (decompressContext.Decompress(data.AsSpan(0, length), compressed.AsSpan(0, compressedLength)) != length)
                throw new UpdateException("Compressed blob had incorrect decompressed size!");
        }
        else
        {
            await stream.ReadExactlyAsync(data.AsMemory(0, length), cancel);
        }

        VerifyHash(data.AsSpan(0, length), expectedHash);

        if (!preCompressed)
        {
            // The server left it to us to compress the file, to save space in the database.
            compressed = ArrayPool<byte>.Shared.Rent(ZStd.CompressBound(length));
            compressedLength = compressContext.Compress(compressed, data.AsSpan(0, length));

            if (compressedLength + CompressionSavingsThreshold >= length)
            {
                ArrayPool<byte>.Shared.Return(compressed);
                compressed = null;
            }
        }

        if (compressed == null)
            return new DownloadedBlob(expectedHash, length, ContentCompressionScheme.None, data, length);

        ArrayPool<byte>.Shared.Return(data);
        return new DownloadedBlob(expectedHash, length, ContentCompressionScheme.ZStd, compressed, compressedLength);
    }

    private static int ReadLength(ReadOnlySpan<byte> header)
    {
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 0 or > MaximumBlobSize)
            throw new UpdateException("Download stream is corrupt!");

        return length;
    }

    private static void VerifyHash(ReadOnlySpan<byte> data, ReadOnlySpan<byte> expectedHash)
    {
        Span<byte> hash = stackalloc byte[256 / 8];
        CryptoGenericHashBlake2B.Hash(hash, data, ReadOnlySpan<byte>.Empty);
        if (!hash.SequenceEqual(expectedHash))
            throw new UpdateException("Hash mismatch while downloading!");
    }

    private async Task StoreBlobsAsync(
        ChannelReader<DownloadedBlob> blobs,
        SqliteConnection con,
        long interruptedId,
        int total)
    {
        var db = con.Handle!;

        // Another launcher may have downloaded the same blob meanwhile, in which case theirs is just as good.
        using var insertContent = db.Prepare("""
            INSERT INTO Content (Hash, Size, Compression, Data)
            VALUES (?, ?, ?, ?)
            ON CONFLICT (Hash) DO NOTHING
            """);
        using var insertInterrupted = db.Prepare("""
            INSERT OR IGNORE INTO InterruptedDownloadContent (InterruptedDownloadId, ContentId)
            SELECT ?, Id FROM Content WHERE Hash = ?
            """);

        var stored = 0;
        var uncommittedBytes = 0L;
        var transactionStart = 0L;
        SqliteTransaction? transaction = null;

        void Commit()
        {
            transaction?.Commit();
            transaction?.Dispose();
            transaction = null;
            uncommittedBytes = 0;
        }

        try
        {
            while (true)
            {
                if (!blobs.TryRead(out var blob))
                {
                    Progress = (stored, total, ProgressUnit.None);

                    var available = blobs.WaitToReadAsync().AsTask();
                    if (transaction != null && !available.IsCompleted)
                    {
                        var patience = CommitAfter - Stopwatch.GetElapsedTime(transactionStart);
                        if (patience > TimeSpan.Zero)
                            await Task.WhenAny(available, Task.Delay(patience));

                        if (!available.IsCompleted)
                            Commit();
                    }

                    if (!await available)
                        break;

                    continue;
                }

                if (transaction == null)
                {
                    transaction = con.BeginTransaction();
                    transactionStart = Stopwatch.GetTimestamp();
                }

                insertContent.BindBlob(db, 1, blob.Hash);
                insertContent.BindInt(db, 2, blob.Size);
                insertContent.BindInt(db, 3, (int)blob.Compression);

                // An empty span binds as NULL, which the column doesn't allow.
                if (blob.DataLength == 0)
                    SqliteException.ThrowExceptionForRC(raw.sqlite3_bind_zeroblob(insertContent, 4, 0), db);
                else
                    insertContent.BindBlob(db, 4, blob.Data.AsSpan(0, blob.DataLength));

                insertContent.Step(db);
                insertContent.Reset(db);

                insertInterrupted.BindInt64(db, 1, interruptedId);
                insertInterrupted.BindBlob(db, 2, blob.Hash);
                insertInterrupted.Step(db);
                insertInterrupted.Reset(db);

                ArrayPool<byte>.Shared.Return(blob.Data);

                stored += 1;
                uncommittedBytes += blob.DataLength;

                if (stored % 32 == 0)
                    Progress = (stored, total, ProgressUnit.None);

                if (uncommittedBytes >= CommitAfterBytes || Stopwatch.GetElapsedTime(transactionStart) >= CommitAfter)
                    Commit();
            }

            Commit();
        }
        finally
        {
            transaction?.Dispose();
        }
    }

    private readonly record struct DownloadedBlob(
        byte[] Hash,
        int Size,
        ContentCompressionScheme Compression,
        byte[] Data,
        int DataLength);

    /// <summary>
    ///     Splits the files to download among connections.
    ///
    ///     We don't know how big files are, and they're very unevenly distributed: the manifest is sorted by path, so
    ///         all the music is in one place. So files are shuffled, every connection gets an equal share, and one that
    ///         runs out takes over half of what the slowest still has to do. That also means few requests, which matters
    ///         as servers can take half a second to start answering one.
    ///
    ///     Within a batch files are in ascending order, as in vanilla's requests.
    /// </summary>
    internal sealed class BatchQueue
    {
        private readonly Lock _lock = new();
        private readonly Stack<Batch> _waiting = new();
        private readonly List<Batch> _active = [];
        private int _workers;

        public BatchQueue(List<int> indices, int connections)
        {
            _workers = connections;

            var shuffled = indices.ToArray();
            Random.Shared.Shuffle(shuffled);

            for (var i = 0; i < connections; i++)
            {
                var start = (int)((long)shuffled.Length * i / connections);
                var end = (int)((long)shuffled.Length * (i + 1) / connections);
                if (start >= end)
                    continue;

                // Footprint: vanilla always asks for files in ascending order, so every request has to.
                var batch = shuffled[start..end];
                Array.Sort(batch);
                _waiting.Push(new Batch(batch));
            }
        }

        /// <summary>
        ///     Takes files to download, or signs the calling worker off if there are none left.
        /// </summary>
        public Batch? TakeOrLeave()
        {
            lock (_lock)
            {
                if (!_waiting.TryPop(out var batch))
                    batch = Steal();

                if (batch == null)
                    _workers -= 1;
                else
                    _active.Add(batch);

                return batch;
            }
        }

        /// <summary>
        ///     Files of a batch that its worker still has to download, starting with the one it's at.
        /// </summary>
        public int[] GetRemaining(Batch batch)
        {
            lock (_lock)
                return batch.Indices[batch.Next..batch.End];
        }

        /// <summary>
        ///     Marks the file a worker was at as done.
        /// </summary>
        /// <returns>Whether there's another one after it.</returns>
        public bool Advance(Batch batch)
        {
            lock (_lock)
            {
                batch.Next += 1;
                if (batch.Next < batch.End)
                    return true;

                _active.Remove(batch);
                return false;
            }
        }

        /// <summary>
        ///     Gives <paramref name="batch"/> back and signs the calling worker off, unless it's the last one.
        /// </summary>
        public bool TryRetire(Batch batch)
        {
            lock (_lock)
            {
                if (_workers <= 1)
                    return false;

                _workers -= 1;
                _active.Remove(batch);
                _waiting.Push(batch);
                return true;
            }
        }

        private Batch? Steal()
        {
            var victim = _active.MaxBy(batch => batch.End - batch.Next);
            if (victim == null || victim.End - victim.Next < MinimumBatchFiles * 2)
                return null;

            // From the end, its worker is going through it from the start.
            var middle = victim.Next + (victim.End - victim.Next + 1) / 2;
            var stolen = new Batch(victim.Indices[middle..victim.End]);
            victim.End = middle;
            return stolen;
        }

        public sealed class Batch(int[] indices)
        {
            public int[] Indices { get; } = indices;
            public int Next;
            public int End = indices.Length;
        }
    }
}
