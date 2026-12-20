using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;
using SS14.Launcher.Utility;

namespace SS14.Launcher.Models.SanabiDownload;

/// <summary>
///     Shared by everything downloaded during one update: retries failed transfers, and tracks how fast data is coming
///         in and whether it stopped coming at all.
/// </summary>
public sealed class SanabiDownloadSession
{
    private static readonly TimeSpan SpeedWindow = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ReconnectingAfter = TimeSpan.FromSeconds(2);

    // Failures of this kind mean the server sent us garbage. Waiting doesn't help with that, so don't keep at it.
    private const int MaxCorruptAttempts = 3;

    private readonly Queue<(long Timestamp, long Bytes)> _speedSamples = new();

    private long _receivedBytes;
    private long _lastReceived = Stopwatch.GetTimestamp();
    private long _progress;
    private int _failing;

    /// <summary>
    ///     How long a transfer may keep failing without getting any further before the error is given to the user.
    ///         Long enough to sit out a VPN reconnecting or a router restarting.
    /// </summary>
    public TimeSpan GiveUpAfter { get; init; } = TimeSpan.FromMinutes(2);

    public int MinimumAttempts { get; init; } = 5;

    public TimeSpan InitialResponseTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan InitialStallTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan MaximumRetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     Something is being retried and nothing is coming in meanwhile.
    /// </summary>
    public bool IsReconnecting
        => Volatile.Read(ref _failing) > 0 &&
           Stopwatch.GetElapsedTime(Volatile.Read(ref _lastReceived)) > ReconnectingAfter;

    public void ReportReceived(int bytes)
    {
        Interlocked.Add(ref _receivedBytes, bytes);
        Volatile.Write(ref _lastReceived, Stopwatch.GetTimestamp());
    }

    /// <summary>
    ///     Extends the patience of everything in this session. Call <see cref="SanabiDownloadAttempt.ReportProgress"/>
    ///         instead.
    /// </summary>
    internal void ReportProgress() => Interlocked.Increment(ref _progress);

    /// <summary>
    ///     Average bytes per second over the last few seconds. Meant to be polled by a single caller.
    /// </summary>
    public long SampleSpeed()
    {
        var now = Stopwatch.GetTimestamp();
        var bytes = Interlocked.Read(ref _receivedBytes);

        _speedSamples.Enqueue((now, bytes));
        while (_speedSamples.Count > 2 && Stopwatch.GetElapsedTime(_speedSamples.Peek().Timestamp, now) > SpeedWindow)
            _speedSamples.Dequeue();

        var oldest = _speedSamples.Peek();
        var seconds = Stopwatch.GetElapsedTime(oldest.Timestamp, now).TotalSeconds;
        return seconds <= 0 ? 0 : (long)((bytes - oldest.Bytes) / seconds);
    }

    public Task RetryAsync(
        string description,
        Func<SanabiDownloadAttempt, Task> action,
        CancellationToken cancel,
        int alternatives = 1)
    {
        return RetryAsync<object?>(
            description,
            async attempt =>
            {
                await action(attempt).ConfigureAwait(false);
                return null;
            },
            cancel,
            alternatives: alternatives);
    }

    /// <summary>
    ///     Runs <paramref name="action"/> until it works, waiting longer after each failure (but retrying right away if
    ///         the network changes).
    /// </summary>
    /// <param name="alternatives">
    ///     How many different servers the action picks from using <see cref="SanabiDownloadAttempt.Failures"/>. An error
    ///         that isn't worth retrying is still retried until each has been tried.
    /// </param>
    public async Task<T> RetryAsync<T>(
        string description,
        Func<SanabiDownloadAttempt, Task<T>> action,
        CancellationToken cancel,
        int alternatives = 1)
    {
        var failures = 0;
        var markedFailing = false;

        // Our own progress means the server works for us, so failures start counting anew. Progress of others only means
        // the network is up: worth being patient for, but it says nothing about what we're asking for.
        var ownProgress = new StrongBox<long>();
        var lastOwnProgress = 0L;
        var lastSessionProgress = Interlocked.Read(ref _progress);
        var stuckSince = 0L;

        try
        {
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                var networkChanged = SanabiNetworkWatcher.WhenChanged;

                try
                {
                    return await action(new SanabiDownloadAttempt(this, failures, cancel, ownProgress)).ConfigureAwait(false);
                }
                catch (Exception e) when (!cancel.IsCancellationRequested)
                {
                    if (!markedFailing)
                    {
                        markedFailing = true;
                        Interlocked.Increment(ref _failing);
                    }

                    var sessionProgress = Interlocked.Read(ref _progress);
                    if (failures == 0 || sessionProgress != lastSessionProgress)
                    {
                        stuckSince = Stopwatch.GetTimestamp();
                        lastSessionProgress = sessionProgress;
                    }

                    var currentOwnProgress = Interlocked.Read(ref ownProgress.Value);
                    if (currentOwnProgress != lastOwnProgress)
                    {
                        failures = 0;
                        lastOwnProgress = currentOwnProgress;
                    }

                    failures += 1;

                    var giveUp = Classify(e) switch
                    {
                        FailureKind.Permanent => failures >= alternatives,
                        FailureKind.Corrupt => failures >= Math.Max(MaxCorruptAttempts, alternatives),
                        _ => failures >= MinimumAttempts && Stopwatch.GetElapsedTime(stuckSince) >= GiveUpAfter,
                    };

                    if (giveUp)
                    {
                        Log.Error(e, "Giving up on {Description} after {Failures} failure(s)", description, failures);

                        // Callers know what to do with a failed request, but not with every exception one can cause.
                        if (e is IOException or SocketException or TimeoutException or OperationCanceledException or AggregateException)
                            throw new HttpRequestException(e.Message, e);

                        throw;
                    }

                    var delay = GetRetryDelay(failures);
                    Log.Warning("Failed {Description} ({Error}), retrying in {Delay} ms", description, e.Message, (int)delay.TotalMilliseconds);

                    // Network changes come in bursts, so even then wait for a moment.
                    var minimumDelay = TimeSpan.FromMilliseconds(Math.Min(250, delay.TotalMilliseconds));
                    await Task.Delay(minimumDelay, cancel).ConfigureAwait(false);
                    await Task.WhenAny(Task.Delay(delay - minimumDelay, cancel), networkChanged).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (markedFailing)
                Interlocked.Decrement(ref _failing);
        }
    }

    /// <summary>
    ///     Fetches JSON, starting with a different one of the URLs after each failure.
    /// </summary>
    /// <param name="cacheName">
    ///     If given, keeps a copy on disk under this name and only downloads the data again if the server says it changed.
    ///         The server is always asked, so this never returns outdated data.
    /// </param>
    public Task<T> GetJsonAsync<T>(HttpClient http, UrlFallbackSet urls, CancellationToken cancel, string? cacheName = null)
        where T : notnull
    {
        var cache = cacheName == null
            ? null
            : new SanabiHttpCache(Path.Combine(LauncherPaths.SanabiDownloadsPath, $"{cacheName}.cache"));

        return RetryAsync($"fetching {urls.Urls[0]}", async attempt =>
        {
            var skip = attempt.Failures % urls.Urls.Length;
            var rotated = new UrlFallbackSet([..urls.Urls.Skip(skip), ..urls.Urls.Take(skip)]);

            // Not used again after a failure, in case the cache is what's broken.
            var cached = attempt.Failures == 0 ? cache?.Load() : null;

            using var response = await attempt.SendAsync(token => rotated.SendAsync(http, url =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (cached != null)
                    request.Headers.IfNoneMatch.Add(cached.ETag);

                return request;
            }, token)).ConfigureAwait(false);

            if (cached != null && response.StatusCode == HttpStatusCode.NotModified)
                return Parse(cached.Body);

            response.EnsureSuccessStatusCode();

            await using var stream = await attempt.OpenBodyAsync(response).ConfigureAwait(false);
            using var body = new MemoryStream();
            await stream.CopyToAsync(body, attempt.Cancel).ConfigureAwait(false);

            var bytes = body.ToArray();
            var result = Parse(bytes);
            if (response.Headers.ETag is { } tag)
                cache?.Save(tag, bytes);

            return result;
        }, cancel, alternatives: urls.Urls.Length);

        static T Parse(byte[] json)
            => JsonSerializer.Deserialize<T>(json, Helpers.JsonWebOptions) ?? throw new InvalidDataException("Server sent null instead of data");
    }

    private TimeSpan GetRetryDelay(int failures)
    {
        var exponential = 250 * Math.Pow(2, Math.Min(failures - 1, 10));

        // Jitter, so parallel connections that died together don't all come back at the same instant.
        var milliseconds = Math.Min(exponential, MaximumRetryDelay.TotalMilliseconds) * (0.8 + Random.Shared.NextDouble() * 0.4);
        return TimeSpan.FromMilliseconds(milliseconds);
    }

    private static FailureKind Classify(Exception e)
    {
        return e switch
        {
            HttpRequestException { StatusCode: { } status } => IsTemporary(status) ? FailureKind.Transient : FailureKind.Permanent,
            AggregateException aggregate => aggregate.InnerExceptions.Count == 0
                ? FailureKind.Transient
                : aggregate.InnerExceptions.Min(Classify),
            HttpRequestException or IOException or SocketException or TimeoutException or OperationCanceledException => FailureKind.Transient,
            UpdateException or InvalidDataException or JsonException or ZStdException => FailureKind.Corrupt,
            _ => FailureKind.Permanent,
        };
    }

    private static bool IsTemporary(HttpStatusCode status)
    {
        return status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
               (int)status >= 500 && status != HttpStatusCode.NotImplemented;
    }

    // Ordered by how much retrying helps.
    private enum FailureKind
    {
        Transient,
        Corrupt,
        Permanent,
    }
}

/// <summary>
///     One try of something run through <see cref="SanabiDownloadSession.RetryAsync{T}"/>. Timeouts start short, so a dead
///         connection is noticed quickly, and double with each failure in case the server or link is merely slow.
/// </summary>
/// <param name="OwnProgress">Counts progress of the operation this is a try of, if it's being retried.</param>
public readonly record struct SanabiDownloadAttempt(
    SanabiDownloadSession Session,
    int Failures,
    CancellationToken Cancel,
    StrongBox<long>? OwnProgress = null)
{
    private static readonly TimeSpan MaximumTimeout = TimeSpan.FromSeconds(100);

    public TimeSpan ResponseTimeout => Scale(Session.InitialResponseTimeout);
    public TimeSpan StallTimeout => Scale(Session.InitialStallTimeout);

    /// <summary>
    ///     Call when data was received that won't have to be downloaded again. Failures before that are forgotten.
    /// </summary>
    public void ReportProgress()
    {
        if (OwnProgress != null)
            Interlocked.Increment(ref OwnProgress.Value);

        Session.ReportProgress();
    }

    /// <summary>
    ///     Sends a request, throwing <see cref="TimeoutException"/> if no response starts in time.
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(Func<CancellationToken, Task<HttpResponseMessage>> send)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        timeout.CancelAfter(ResponseTimeout);

        try
        {
            return await send(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (!Cancel.IsCancellationRequested)
        {
            throw new TimeoutException("The server didn't respond in time", e);
        }
    }

    /// <summary>
    ///     Opens a response body such that reading throws <see cref="TimeoutException"/> if data stops coming in.
    /// </summary>
    public async Task<Stream> OpenBodyAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStreamAsync(Cancel).ConfigureAwait(false);
        return new SanabiStallGuardStream(body, StallTimeout, Session.ReportReceived);
    }

    private TimeSpan Scale(TimeSpan initial)
    {
        var scaled = initial * Math.Pow(2, Math.Min(Failures, 10));
        return scaled < MaximumTimeout ? scaled : MaximumTimeout;
    }
}
