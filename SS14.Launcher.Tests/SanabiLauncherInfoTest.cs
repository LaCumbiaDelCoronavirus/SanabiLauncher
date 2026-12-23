#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using SS14.Launcher.Models;
using static SS14.Launcher.Tests.SanabiRecordingHttpHandler;

namespace SS14.Launcher.Tests;

/// <summary>
///     Launcher info and the changelog image against failing, unusable, oversized and stalling responses.
/// </summary>
[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class SanabiLauncherInfoTest
{
    private static readonly Uri MediaUri = new("https://media.invalid/changelog.png");
    private static readonly TimeSpan LongStall = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan[] BothWaits = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];
    private const string GoodInfo = """{"allowedVersions":["x"]}""";

    public enum Trouble
    {
        ConnectionError,
        RequestTimeout,
        TooManyRequests,
        InternalServerError,
        ServiceUnavailable,
        DroppedMidBody,
    }

    [TestCase("null")]
    [TestCase("{}")]
    [TestCase("""{"messages":{}}""")]
    [TestCase("""{"messages":{},"allowedVersions":null}""")]
    [TestCase("not json")]
    public async Task UnusableLauncherInfoFallsBackToTheEmbeddedOne(string json)
    {
        var (manager, handler) = await Load(json);

        Assert.Multiple(() =>
        {
            Assert.That(manager.Model?.AllowedVersions, Is.EqualTo(new[] { "ERROR" }));
            Assert.That(handler.Requests, Has.Count.EqualTo(1));
        });
    }

    [TestCase("""{"allowedVersions":["x"]}""")]
    [TestCase("""{"messages":null,"allowedVersions":["x"]}""")]
    public async Task MissingMessagesAreEmpty(string json)
    {
        var (manager, _) = await Load(json);

        Assert.Multiple(() =>
        {
            Assert.That(manager.Model?.AllowedVersions, Is.EqualTo(new[] { "x" }));
            Assert.That(manager.Model?.Messages, Is.Empty);
            Assert.That(manager.GetRandomMessage(), Is.Null);
        });
    }

    [Test]
    public void ModelBeforeInitializeSaysItIsNotLoaded()
    {
        var manager = new LauncherInfoManager(new HttpClient());

        Assert.Throws<InvalidOperationException>(() => _ = manager.Model);
    }

    [Test]
    public async Task ImageIsDownloadedWithOneRequest()
    {
        var handler = Serving(new ByteArrayContent([1, 2, 3]));

        var image = await Download(handler, maxBytes: 3, LongStall);

        Assert.Multiple(() =>
        {
            Assert.That(image.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(image.Position, Is.Zero);
            Assert.That(handler.Requests, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task LauncherInfoRecoversOnALaterAttempt([Values] Trouble trouble)
    {
        var waits = new List<TimeSpan>();
        var attempts = 0;
        var handler = new SanabiRecordingHttpHandler(_ => ++attempts < 3 ? Fail(trouble) : Json(GoodInfo));

        var manager = await Load(handler, waits);

        Assert.Multiple(() =>
        {
            Assert.That(manager.Model?.AllowedVersions, Is.EqualTo(new[] { "x" }));
            Assert.That(handler.Requests, Has.Count.EqualTo(3));
            Assert.That(waits, Is.EqualTo(BothWaits));
        });
    }

    [Test]
    public async Task LauncherInfoGivesUpAfterThreeAttempts([Values] Trouble trouble)
    {
        var waits = new List<TimeSpan>();
        var handler = new SanabiRecordingHttpHandler(_ => Fail(trouble));

        var manager = await Load(handler, waits);

        Assert.Multiple(() =>
        {
            Assert.That(manager.Model?.AllowedVersions, Is.EqualTo(new[] { "ERROR" }));
            Assert.That(handler.Requests, Has.Count.EqualTo(3));
            Assert.That(waits, Is.EqualTo(BothWaits));
        });
    }

    [Test]
    public async Task LauncherInfoTimeoutIsPerAttempt()
    {
        var attempts = 0;
        var handler = new SanabiRecordingHttpHandler(async (_, cancel) =>
        {
            if (++attempts < 3)
                await Task.Delay(Timeout.Infinite, cancel);

            cancel.ThrowIfCancellationRequested();
            return Json(GoodInfo);
        });

        var manager = await Load(handler, [], TimeSpan.FromMilliseconds(500));

        Assert.Multiple(() =>
        {
            Assert.That(manager.Model?.AllowedVersions, Is.EqualTo(new[] { "x" }));
            Assert.That(handler.Requests, Has.Count.EqualTo(3));
        });
    }

    [TestCase(HttpStatusCode.Forbidden)]
    [TestCase(HttpStatusCode.NotFound)]
    public async Task LauncherInfoClientErrorIsFinal(HttpStatusCode code)
    {
        var handler = new SanabiRecordingHttpHandler(_ => Json(GoodInfo, code));

        var manager = await Load(handler, []);

        Assert.Multiple(() =>
        {
            Assert.That(manager.Model?.AllowedVersions, Is.EqualTo(new[] { "ERROR" }));
            Assert.That(handler.Requests, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task ImageRecoversOnALaterAttempt([Values] Trouble trouble)
    {
        var waits = new List<TimeSpan>();
        var attempts = 0;
        var handler = new SanabiRecordingHttpHandler(_ => ++attempts < 3
            ? Fail(trouble)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });

        var image = await Download(handler, maxBytes: 3, LongStall, waits);

        Assert.Multiple(() =>
        {
            // Nothing left over from the dropped attempts.
            Assert.That(image.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(handler.Requests, Has.Count.EqualTo(3));
            Assert.That(waits, Is.EqualTo(BothWaits));
        });
    }

    [Test]
    public void ImageGivesUpAfterThreeAttempts([Values] Trouble trouble)
    {
        var waits = new List<TimeSpan>();
        var handler = new SanabiRecordingHttpHandler(_ => Fail(trouble));

        Assert.CatchAsync(() => Download(handler, maxBytes: 10, LongStall, waits));
        Assert.Multiple(() =>
        {
            Assert.That(handler.Requests, Has.Count.EqualTo(3));
            Assert.That(waits, Is.EqualTo(BothWaits));
        });
    }

    [TestCase(HttpStatusCode.Forbidden)]
    [TestCase(HttpStatusCode.NotFound)]
    public void ImageClientErrorIsFinal(HttpStatusCode code)
    {
        var handler = new SanabiRecordingHttpHandler(_ => new HttpResponseMessage(code));

        Assert.ThrowsAsync<HttpRequestException>(() => Download(handler, maxBytes: 10, LongStall));
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public void ImageAnnouncedAsTooLargeIsNotRead()
    {
        var body = new StalledStream();
        var content = new StreamContent(body);
        content.Headers.ContentLength = 100;
        var handler = Serving(content);

        Assert.ThrowsAsync<InvalidDataException>(() => Download(handler, maxBytes: 10, LongStall));
        Assert.That(body.Reads, Is.Zero);
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public void ImageTooLargeWithoutAnnouncingItIsRejected()
    {
        // A stream that can't seek gives no Content-Length.
        var handler = Serving(new StreamContent(new UnseekableStream(new byte[11])));

        Assert.ThrowsAsync<InvalidDataException>(() => Download(handler, maxBytes: 10, LongStall));
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ImageThatStopsArrivingTimesOut()
    {
        var handler = new SanabiRecordingHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StalledStream()),
        });

        var download = Download(handler, maxBytes: 10, TimeSpan.FromMilliseconds(100));

        // Not WaitAsync: its TimeoutException would look like the one expected.
        Assert.That(await Task.WhenAny(download, Task.Delay(TimeSpan.FromSeconds(10))), Is.SameAs(download));
        Assert.ThrowsAsync<TimeoutException>(() => download);
        Assert.That(handler.Requests, Has.Count.EqualTo(3));
    }

    private static async Task<(LauncherInfoManager, SanabiRecordingHttpHandler)> Load(string json)
    {
        var handler = new SanabiRecordingHttpHandler(_ => Json(json));
        return (await Load(handler, []), handler);
    }

    private static async Task<LauncherInfoManager> Load(
        SanabiRecordingHttpHandler handler,
        List<TimeSpan> waits,
        TimeSpan? attemptTimeout = null)
    {
        var manager = new LauncherInfoManager(new HttpClient(handler), wait: Record(waits),
            attemptTimeout: attemptTimeout);
        manager.Initialize();
        await manager.LoadTask;

        return manager;
    }

    private static Func<TimeSpan, Task> Record(List<TimeSpan> waits) => wait =>
    {
        waits.Add(wait);
        return Task.CompletedTask;
    };

    private static HttpResponseMessage Fail(Trouble trouble) => trouble switch
    {
        Trouble.ConnectionError => throw new HttpRequestException("Unreachable."),
        // The body is good, only the status says otherwise.
        Trouble.RequestTimeout => Json(GoodInfo, HttpStatusCode.RequestTimeout),
        Trouble.TooManyRequests => Json(GoodInfo, HttpStatusCode.TooManyRequests),
        Trouble.InternalServerError => Json(GoodInfo, HttpStatusCode.InternalServerError),
        Trouble.ServiceUnavailable => Json(GoodInfo, HttpStatusCode.ServiceUnavailable),
        _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new DroppedStream()) },
    };

    private static SanabiRecordingHttpHandler Serving(HttpContent content)
        => new(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = content });

    private static Task<MemoryStream> Download(
        SanabiRecordingHttpHandler handler,
        int maxBytes,
        TimeSpan stall,
        List<TimeSpan>? waits = null)
        => SanabiChangelogMediaDownload.DownloadAsync(new HttpClient(handler), MediaUri, maxBytes, stall,
            wait: Record(waits ?? []));

    /// <summary>
    ///     A response body whose connection drops after the first two bytes.
    /// </summary>
    private sealed class DroppedStream : MemoryStream
    {
        private bool _delivered;

        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default)
        {
            if (_delivered)
                throw new IOException("The response ended prematurely.");

            _delivered = true;
            "{ "u8.CopyTo(buffer.Span);
            return ValueTask.FromResult(2);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancel)
            => ReadAsync(buffer.AsMemory(offset, count), cancel).AsTask();
    }

    private sealed class UnseekableStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    /// <summary>
    ///     A response body that never delivers anything.
    /// </summary>
    private sealed class StalledStream : MemoryStream
    {
        public int Reads { get; private set; }

        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default)
        {
            Reads++;
            await Task.Delay(Timeout.Infinite, cancel);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancel)
            => ReadAsync(buffer.AsMemory(offset, count), cancel).AsTask();
    }
}
