using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Serilog;

namespace SS14.Launcher.Models.SanabiDownload;

/// <summary>
///     Downloads a file over several connections at once, remembering on disk which parts it has so that a later attempt
///         (even after the launcher was killed) only fetches the rest. Servers without HTTP range support are handled by
///         downloading the plain way.
/// </summary>
/// <param name="directory">Where unfinished files are kept.</param>
/// <param name="singleRequest">Get the file with one ordinary request, like the vanilla launcher.</param>
internal sealed partial class SanabiFileDownloader(
    HttpClient http,
    SanabiDownloadSession session,
    string directory,
    int connections,
    bool singleRequest = false)
{
    private const int BufferSize = 128 * 1024;
    private const long FirstSegmentSize = 2 * 1024 * 1024;
    private const long MinimumSegmentSize = 1024 * 1024;

    private const string PartExtension = ".part";
    private const string JournalExtension = ".json";

    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(250);
    private const int ReportsPerJournalSave = 4;

    /// <summary>
    ///     Downloads to a file in the download directory and returns its path. The caller must move it away, or pass it to
    ///         <see cref="Discard"/>, once done with it; until then downloading it again finishes instantly.
    /// </summary>
    /// <param name="urls">Places to get the same file from, best first.</param>
    /// <param name="sha256">Hex hash the file must have, if known.</param>
    public async Task<string> DownloadAsync(
        IReadOnlyList<string> urls,
        string? sha256,
        Helpers.DownloadProgressCallback? progress,
        CancellationToken cancel)
    {
        Directory.CreateDirectory(directory);

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{urls[0]}\n{sha256}")))[..32];
        var path = Path.Combine(directory, key + PartExtension);

        // If splitting the file up ends badly, try once more as one plain download.
        var allowRanges = true;
        while (true)
        {
            var complete = await DownloadOnceAsync(path, urls, sha256, allowRanges, progress, cancel).ConfigureAwait(false);
            if (complete && (sha256 == null || await HasHashAsync(path, sha256, cancel).ConfigureAwait(false)))
                return path;

            Discard(path);

            if (!allowRanges)
                throw new UpdateException("Downloaded file is corrupt!");

            Log.Warning("Download of {Url} didn't work out, starting over as a single download", urls[0]);
            allowRanges = false;
        }
    }

    public static void Discard(string path)
    {
        File.Delete(path);
        File.Delete(GetJournalPath(path));
    }

    /// <summary>
    ///     Deletes unfinished downloads nobody touched for <paramref name="maximumAge"/>.
    /// </summary>
    public static void DeleteOld(string directory, TimeSpan maximumAge)
    {
        if (!Directory.Exists(directory))
            return;

        foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
        {
            if (DateTime.UtcNow - file.LastWriteTimeUtc < maximumAge)
                continue;

            try
            {
                file.Delete();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warning(e, "Couldn't delete old download {File}", file.Name);
            }
        }
    }

    /// <returns>False if the file has to be started over without ranges.</returns>
    private async Task<bool> DownloadOnceAsync(
        string path,
        IReadOnlyList<string> urls,
        string? sha256,
        bool allowRanges,
        Helpers.DownloadProgressCallback? progress,
        CancellationToken cancel)
    {
        // FileShare.None: if another launcher is downloading the same file, fail rather than corrupt each other.
        using var file = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, FileOptions.Asynchronous);

        if (singleRequest)
        {
            await DownloadInSingleRequestAsync(file, path, urls, sha256, progress, cancel).ConfigureAwait(false);
            return true;
        }

        if (!allowRanges)
        {
            await DownloadPlainAsync(file, urls, progress, cancel).ConfigureAwait(false);
            return true;
        }

        var journalPath = GetJournalPath(path);
        var parts = LoadJournal(journalPath, file, sha256);
        HttpResponseMessage? firstResponse = null;
        Segment? firstSegment = null;

        if (parts == null)
        {
            (firstResponse, parts) = await session.RetryAsync(
                $"starting download of {urls[0]}",
                attempt => ProbeAsync(attempt, urls),
                cancel,
                alternatives: urls.Count).ConfigureAwait(false);

            if (parts == null)
            {
                firstResponse?.Dispose();
                await DownloadPlainAsync(file, urls, progress, cancel).ConfigureAwait(false);
                return true;
            }

            WriteToDisk(() => RandomAccess.SetLength(file, parts.Length));
            firstSegment = parts.Take(FirstSegmentSize);
        }
        else
        {
            Log.Information("Resuming download of {Url}, {Remaining} of {Total} bytes to go", urls[0], parts.Remaining, parts.Length);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var reportStop = new CancellationTokenSource();
        var reporter = ReportAsync(parts, journalPath, progress, reportStop.Token);

        var workerCount = (int)Math.Clamp((parts.Remaining + MinimumSegmentSize - 1) / MinimumSegmentSize, 1, connections);
        parts.Workers = workerCount;

        Exception? error = null;
        var workers = Enumerable.Range(0, workerCount).Select(index => Task.Run(async () =>
        {
            try
            {
                await WorkAsync(
                    file,
                    parts,
                    urls,
                    useIfRange: sha256 == null,
                    index == 0 ? firstSegment : null,
                    index == 0 ? firstResponse : null,
                    stop.Token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // Only the first error is the real one, the others are from being stopped because of it.
                Interlocked.CompareExchange(ref error, e, null);
                await stop.CancelAsync().ConfigureAwait(false);
            }
        }, CancellationToken.None)).ToArray();

        await Task.WhenAll(workers).ConfigureAwait(false);
        await reportStop.CancelAsync().ConfigureAwait(false);
        await reporter.ConfigureAwait(false);
        SaveJournal(journalPath, parts);

        cancel.ThrowIfCancellationRequested();

        if (error is RangesUnusableException)
            return false;

        if (error != null)
            ExceptionDispatchInfo.Throw(error);

        progress?.Invoke(parts.Length, parts.Length);
        return parts.Remaining == 0;
    }

    /// <returns>Null parts if the server doesn't do ranges.</returns>
    private async Task<(HttpResponseMessage?, PartList?)> ProbeAsync(SanabiDownloadAttempt attempt, IReadOnlyList<string> urls)
    {
        var response = await SendAsync(attempt, urls, new RangeHeaderValue(0, FirstSegmentSize - 1), null).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange is { From: 0, Length: { } length })
            return (response, new PartList(length, GetStrongETag(response), [new Range(0, length)], connections));

        using (response)
        {
            if (response.StatusCode != HttpStatusCode.RequestedRangeNotSatisfiable)
                response.EnsureSuccessStatusCode();

            return (null, null);
        }
    }

    private async Task WorkAsync(
        SafeFileHandle file,
        PartList parts,
        IReadOnlyList<string> urls,
        bool useIfRange,
        Segment? segment,
        HttpResponseMessage? response,
        CancellationToken cancel)
    {
        using var firstResponse = response;

        segment ??= parts.TakeOrLeave();
        while (segment != null)
        {
            var current = segment;
            var retired = false;

            try
            {
                await session.RetryAsync($"downloading part of {urls[0]}", async attempt =>
                {
                    // The connection can still fail after the last byte was received.
                    if (current.Position >= current.End)
                        return;

                    // Already has a response open from finding out the file's size.
                    var available = Interlocked.Exchange(ref response, null);
                    using var received = available ?? await SendAsync(
                        attempt,
                        urls,
                        new RangeHeaderValue(current.Position, current.End - 1),
                        useIfRange ? parts.ETag : null).ConfigureAwait(false);

                    // Too many connections for this server's taste. Leave it to the others.
                    if (received.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable && parts.TryRetire(current))
                    {
                        retired = true;
                        return;
                    }

                    // A full response means the file changed since we got the other parts.
                    if (received.StatusCode is HttpStatusCode.OK or HttpStatusCode.RequestedRangeNotSatisfiable)
                        throw new RangesUnusableException();

                    received.EnsureSuccessStatusCode();

                    var range = received.Content.Headers.ContentRange;
                    if (range?.From != current.Position || range.Length != parts.Length)
                        throw new RangesUnusableException();

                    await using var body = await attempt.OpenBodyAsync(received).ConfigureAwait(false);
                    await CopySegmentAsync(attempt, body, file, current).ConfigureAwait(false);
                }, cancel, alternatives: urls.Count).ConfigureAwait(false);
            }
            finally
            {
                if (!retired)
                    parts.Release(current);
            }

            if (retired)
                return;

            segment = parts.TakeOrLeave();
        }
    }

    private static async Task CopySegmentAsync(SanabiDownloadAttempt attempt, Stream body, SafeFileHandle file, Segment segment)
    {
        var cancel = attempt.Cancel;
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (segment.Position < segment.End)
            {
                var wanted = (int)Math.Min(buffer.Length, segment.End - segment.Position);
                var read = await body.ReadAsync(buffer.AsMemory(0, wanted), cancel).ConfigureAwait(false);
                if (read == 0)
                    throw new EndOfStreamException("Connection closed before everything was sent");

                await WriteToDiskAsync(file, buffer.AsMemory(0, read), segment.Position).ConfigureAwait(false);

                // Only after writing, the journal must never claim bytes that aren't in the file.
                segment.Position += read;
                attempt.ReportProgress();
            }

            // Reading up to the end of the response lets the connection be reused.
            await body.ReadAtLeastAsync(buffer, 1, throwOnEndOfStream: false, cancel).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task DownloadPlainAsync(
        SafeFileHandle file,
        IReadOnlyList<string> urls,
        Helpers.DownloadProgressCallback? progress,
        CancellationToken cancel)
    {
        var furthest = 0L;

        await session.RetryAsync($"downloading {urls[0]}", async attempt =>
        {
            using var response = await SendAsync(attempt, urls, null, null).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength;
            await using var body = await attempt.OpenBodyAsync(response).ConfigureAwait(false);

            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                var position = 0L;
                var lastReport = 0L;
                int read;
                while ((read = await body.ReadAsync(buffer, attempt.Cancel).ConfigureAwait(false)) > 0)
                {
                    await WriteToDiskAsync(file, buffer.AsMemory(0, read), position).ConfigureAwait(false);
                    position += read;

                    // Re-downloading what we already had once doesn't count.
                    if (position > furthest)
                    {
                        furthest = position;
                        attempt.ReportProgress();
                    }

                    if (total != null && Environment.TickCount64 - lastReport >= ReportInterval.TotalMilliseconds)
                    {
                        lastReport = Environment.TickCount64;
                        progress?.Invoke(position, total.Value);
                    }
                }

                WriteToDisk(() => RandomAccess.SetLength(file, position));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }, cancel, alternatives: urls.Count).ConfigureAwait(false);
    }

    private Task<HttpResponseMessage> SendAsync(
        SanabiDownloadAttempt attempt,
        IReadOnlyList<string> urls,
        RangeHeaderValue? range,
        EntityTagHeaderValue? ifRange)
    {
        return attempt.SendAsync(async cancel =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, urls[attempt.Failures % urls.Count]);
            request.Headers.Range = range;
            if (ifRange != null)
                request.Headers.IfRange = new RangeConditionHeaderValue(ifRange);

            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
        });
    }

    private static EntityTagHeaderValue? GetStrongETag(HttpResponseMessage response)
        => response.Headers.ETag is { IsWeak: false } tag ? tag : null;

    private static async Task ReportAsync(
        PartList parts,
        string journalPath,
        Helpers.DownloadProgressCallback? progress,
        CancellationToken stop)
    {
        using var timer = new PeriodicTimer(ReportInterval);
        try
        {
            for (var tick = 0; ; tick++)
            {
                progress?.Invoke(parts.Length - parts.Remaining, parts.Length);

                if (tick % ReportsPerJournalSave == 0)
                    SaveJournal(journalPath, parts);

                await timer.WaitForNextTickAsync(stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task<bool> HasHashAsync(string path, string sha256, CancellationToken cancel)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
        var hash = await Task.Run(() => SHA256.HashData(file), cancel).ConfigureAwait(false);
        return Convert.ToHexString(hash).Equals(sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetJournalPath(string path) => Path.ChangeExtension(path, JournalExtension);

    private PartList? LoadJournal(string journalPath, SafeFileHandle file, string? sha256)
    {
        try
        {
            if (!File.Exists(journalPath))
                return null;

            var journal = JsonSerializer.Deserialize<Journal>(File.ReadAllText(journalPath));
            if (journal == null || journal.Length <= 0 || journal.Length != RandomAccess.GetLength(file))
                return null;

            if (journal.Missing.Any(range => range.Start < 0 || range.Start >= range.End || range.End > journal.Length))
                return null;

            // Without a hash to check at the end we need the server to vouch that it's still the same file, which it
            // only does if there's something left to ask for.
            if (sha256 == null && (journal.ETag == null || journal.Missing.Length == 0))
                return null;

            var tag = journal.ETag == null ? null : EntityTagHeaderValue.Parse(journal.ETag);
            return new PartList(journal.Length, tag, journal.Missing, connections);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException)
        {
            Log.Warning(e, "Can't resume download, starting over");
            return null;
        }
    }

    private static void SaveJournal(string journalPath, PartList parts)
    {
        try
        {
            // Replaced in one go, so getting killed halfway leaves the previous one.
            var temporaryPath = journalPath + ".new";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(new Journal(parts.Length, parts.ETag?.ToString(), parts.GetMissing())));
            File.Move(temporaryPath, journalPath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning(e, "Couldn't save download progress");
        }
    }

    private static async Task WriteToDiskAsync(SafeFileHandle file, ReadOnlyMemory<byte> data, long position)
    {
        try
        {
            await RandomAccess.WriteAsync(file, data, position, CancellationToken.None).ConfigureAwait(false);
        }
        catch (IOException e)
        {
            throw new SanabiDiskException(e);
        }
    }

    private static void WriteToDisk(Action write)
    {
        try
        {
            write();
        }
        catch (IOException e)
        {
            throw new SanabiDiskException(e);
        }
    }

    private sealed class RangesUnusableException : Exception;

    /// <param name="End">Exclusive.</param>
    private sealed record Range(long Start, long End);

    private sealed record Journal(long Length, string? ETag, Range[] Missing);

    private sealed class Segment(long start, long end)
    {
        private long _position = start;

        public long End { get; } = end;

        public long Position
        {
            get => Volatile.Read(ref _position);
            set => Volatile.Write(ref _position, value);
        }
    }

    /// <summary>
    ///     Hands out the missing parts of a file to workers.
    /// </summary>
    private sealed class PartList(long length, EntityTagHeaderValue? etag, IEnumerable<Range> missing, int connections)
    {
        private readonly Lock _lock = new();
        private readonly List<Range> _missing = missing.ToList();
        private readonly HashSet<Segment> _active = [];

        public long Length { get; } = length;
        public EntityTagHeaderValue? ETag { get; } = etag;

        /// <summary>Workers still looking for things to do. Set before starting them.</summary>
        public int Workers { get; set; }

        public long Remaining => GetMissing().Sum(range => range.End - range.Start);

        public Range[] GetMissing()
        {
            lock (_lock)
            {
                return _missing
                    .Concat(_active.Select(segment => new Range(segment.Position, segment.End)))
                    .Where(range => range.Start < range.End)
                    .OrderBy(range => range.Start)
                    .ToArray();
            }
        }

        /// <summary>
        ///     Takes something to download, or signs the calling worker off if there's nothing left.
        /// </summary>
        public Segment? TakeOrLeave()
        {
            lock (_lock)
            {
                if (_missing.Count == 0)
                {
                    Workers -= 1;
                    return null;
                }

                // Big pieces first, smaller ones towards the end so that all connections finish at about the same time.
                var total = _missing.Sum(range => range.End - range.Start);
                return Take(Math.Max(MinimumSegmentSize, total / (connections * 2)));
            }
        }

        public Segment Take(long size)
        {
            lock (_lock)
            {
                var range = _missing[0];
                var end = range.End - range.Start <= size ? range.End : range.Start + size;

                if (end == range.End)
                    _missing.RemoveAt(0);
                else
                    _missing[0] = range with { Start = end };

                var segment = new Segment(range.Start, end);
                _active.Add(segment);
                return segment;
            }
        }

        public void Release(Segment segment)
        {
            lock (_lock)
            {
                if (_active.Remove(segment) && segment.Position < segment.End)
                    _missing.Insert(0, new Range(segment.Position, segment.End));
            }
        }

        /// <summary>
        ///     Gives <paramref name="segment"/> back and signs the calling worker off, unless it's the last one.
        /// </summary>
        public bool TryRetire(Segment segment)
        {
            lock (_lock)
            {
                if (Workers <= 1)
                    return false;

                Workers -= 1;
                Release(segment);
                return true;
            }
        }
    }
}

/// <summary>
///     Writing a download to disk failed. Not an <see cref="IOException"/>, as those are taken for network trouble and
///         retried.
/// </summary>
public sealed class SanabiDiskException(IOException inner) : Exception(inner.Message, inner);
