#nullable enable
using System;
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
///     Launcher info and the changelog image against unusable, oversized and stalling responses.
/// </summary>
[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class SanabiLauncherInfoTest
{
    private static readonly Uri MediaUri = new("https://media.invalid/changelog.png");
    private static readonly TimeSpan LongStall = TimeSpan.FromSeconds(30);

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
    public void ImageAnnouncedAsTooLargeIsNotRead()
    {
        var body = new StalledStream();
        var content = new StreamContent(body);
        content.Headers.ContentLength = 100;

        Assert.ThrowsAsync<InvalidDataException>(() => Download(Serving(content), maxBytes: 10, LongStall));
        Assert.That(body.Reads, Is.Zero);
    }

    [Test]
    public void ImageTooLargeWithoutAnnouncingItIsRejected()
    {
        // A stream that can't seek gives no Content-Length.
        var content = new StreamContent(new UnseekableStream(new byte[11]));

        Assert.ThrowsAsync<InvalidDataException>(() => Download(Serving(content), maxBytes: 10, LongStall));
    }

    [Test]
    public async Task ImageThatStopsArrivingTimesOut()
    {
        var handler = Serving(new StreamContent(new StalledStream()));

        var download = Download(handler, maxBytes: 10, TimeSpan.FromMilliseconds(100));

        // Not WaitAsync: its TimeoutException would look like the one expected.
        Assert.That(await Task.WhenAny(download, Task.Delay(TimeSpan.FromSeconds(10))), Is.SameAs(download));
        Assert.ThrowsAsync<TimeoutException>(() => download);
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
    }

    private static async Task<(LauncherInfoManager, SanabiRecordingHttpHandler)> Load(string json)
    {
        var handler = new SanabiRecordingHttpHandler(_ => Json(json));
        var manager = new LauncherInfoManager(new HttpClient(handler));
        manager.Initialize();
        await manager.LoadTask;

        return (manager, handler);
    }

    private static SanabiRecordingHttpHandler Serving(HttpContent content)
        => new(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = content });

    private static Task<MemoryStream> Download(SanabiRecordingHttpHandler handler, int maxBytes, TimeSpan stall)
        => SanabiChangelogMediaDownload.DownloadAsync(new HttpClient(handler), MediaUri, maxBytes, stall);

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
