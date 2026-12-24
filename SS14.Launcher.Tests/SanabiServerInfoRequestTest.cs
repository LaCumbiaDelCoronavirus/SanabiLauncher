#nullable enable
using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using SS14.Launcher.Models;

namespace SS14.Launcher.Tests;

/// <summary>
///     Connecting asks a server for its info once, whatever happens, like the vanilla launcher.
/// </summary>
[TestFixture]
public sealed class SanabiServerInfoRequestTest
{
    [TestCase(HttpStatusCode.ServiceUnavailable, "{}")]
    [TestCase(HttpStatusCode.NotFound, "{}")]
    [TestCase(HttpStatusCode.OK, "not json")]
    [TestCase(HttpStatusCode.OK, "null")]
    public void FailureIsNotRetried(HttpStatusCode code, string body)
    {
        var handler = new SanabiRecordingHttpHandler(_ => SanabiRecordingHttpHandler.Json(body, code));
        using var http = new HttpClient(handler);

        var error = Assert.ThrowsAsync<Connector.ConnectException>(
            () => Connector.GetServerInfoAsync(http, "ss14://server.invalid", CancellationToken.None));

        Assert.That(error!.Status, Is.EqualTo(Connector.ConnectionStatus.ConnectionFailed));
        AssertOneVanillaRequest(handler);
    }

    [Test]
    public async Task SuccessTakesOneRequest()
    {
        var handler = new SanabiRecordingHttpHandler(_ => SanabiRecordingHttpHandler.Json("""{"build": {"acz": true}}"""));
        using var http = new HttpClient(handler);

        var (info, _, _) = await Connector.GetServerInfoAsync(http, "ss14://server.invalid", CancellationToken.None);

        Assert.That(info.BuildInformation!.DownloadUrl, Is.EqualTo("http://server.invalid:1212/client.zip"));
        AssertOneVanillaRequest(handler);
    }

    [Test]
    public void SilentServerTimesOutAsFailedRequest()
    {
        var handler = CreateSilentServer();
        using var http = new HttpClient(handler);

        // Not a cancellation: that would tell the user they cancelled it themselves.
        Assert.ThrowsAsync<HttpRequestException>(() => SanabiServerInfoRequest.FetchAsync(
            http,
            new Uri("http://server.invalid:1212/info"),
            CancellationToken.None,
            timeout: TimeSpan.FromMilliseconds(50)));
        AssertOneVanillaRequest(handler);
    }

    [Test]
    public void CancellingIsNotAFailure()
    {
        using var http = new HttpClient(CreateSilentServer());
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        Assert.CatchAsync<OperationCanceledException>(
            () => Connector.GetServerInfoAsync(http, "ss14://server.invalid", cancel.Token));
    }

    private static SanabiRecordingHttpHandler CreateSilentServer()
    {
        return new SanabiRecordingHttpHandler(async (_, cancel) =>
        {
            await Task.Delay(Timeout.Infinite, cancel);
            throw new InvalidOperationException();
        });
    }

    private static void AssertOneVanillaRequest(SanabiRecordingHttpHandler handler)
    {
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        Assert.That(handler.Requests[0].Method, Is.EqualTo(HttpMethod.Get));
        Assert.That(handler.Requests[0].Uri.ToString(), Is.EqualTo("http://server.invalid:1212/info"));
        Assert.That(handler.Requests[0].Headers, Is.Empty);
    }
}
