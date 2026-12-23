#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using NUnit.Framework;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.EngineManager;
using SS14.Launcher.Models.SanabiDownload;

namespace SS14.Launcher.Tests;

/// <summary>
///     Requests around a download are the vanilla launcher's: same ones, same order, nothing conditional.
/// </summary>
[TestFixture]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class SanabiDownloadProtocolTest : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("sanabi-protocol-test").FullName;
    private readonly HttpClient _http = HappyEyeballsHttp.CreateHttpClient();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));

    private readonly SanabiDownloadSession _session = new()
    {
        MaximumRetryDelay = TimeSpan.FromMilliseconds(50),
        GiveUpAfter = TimeSpan.Zero,
        MinimumAttempts = 1,
    };

    public void Dispose()
    {
        _http.Dispose();
        _timeout.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public async Task ProtocolIsCheckedAfterManifestAndOnlyIfFilesAreMissing()
    {
        using var server = new FakeDownloadServer();
        server.FillBlobs(10);
        using var con = SanabiContentInstall.OpenDb(_directory);
        var build = SanabiContentInstall.GetBuild(server);

        await SanabiContentInstall.RunAsync(_http, _session, build, con, _timeout.Token);
        Assert.That(server.Received.Select(request => request.Name), Is.EqualTo(new[] { "GET /manifest", "OPTIONS /download", "POST /download" }));

        // A new version made only of files that are already there.
        con.Execute("DELETE FROM ContentVersion");
        server.Received.Clear();

        await SanabiContentInstall.RunAsync(_http, _session, build, con, _timeout.Token);
        Assert.That(server.Received.Select(request => request.Name), Is.EqualTo(new[] { "GET /manifest" }));
    }

    [Test]
    public void ProtocolIsNotCheckedIfManifestFails()
    {
        using var server = new FakeDownloadServer { Sabotage = _ => Sabotage.Unavailable };
        server.FillBlobs(10);
        using var con = SanabiContentInstall.OpenDb(_directory);

        Assert.ThrowsAsync<HttpRequestException>(() => SanabiContentInstall.RunAsync(
            _http, _session, SanabiContentInstall.GetBuild(server), con, _timeout.Token));

        Assert.That(server.Received.Select(request => request.Name), Is.All.EqualTo("GET /manifest"));
    }

    [Test]
    public async Task ManifestsAreRequestedUnconditionally()
    {
        var handler = new SanabiRecordingHttpHandler(_ =>
        {
            var response = SanabiRecordingHttpHandler.Json("""{"modules": {}}""");
            response.Headers.ETag = new EntityTagHeaderValue("\"tag\"");
            return response;
        });
        using var http = new HttpClient(handler);
        var dataManager = new DataManager();
        dataManager.InitializeCVars();

        // A new manager each time, like after restarting the launcher.
        await new EngineManagerDynamic(dataManager, http).GetEngineModuleManifest(_timeout.Token);
        await new EngineManagerDynamic(dataManager, http).GetEngineModuleManifest(_timeout.Token);

        Assert.That(handler.Requests, Has.Count.EqualTo(2));
        Assert.That(handler.Requests.Select(request => request.Headers), Is.All.Empty);
    }
}
