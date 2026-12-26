#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Dapper;
using SS14.Launcher.Models;
using SS14.Launcher.Models.SanabiDownload;

namespace SS14.Launcher.Tests;

/// <summary>
///     A game server hosting its own content must see the same download as from the vanilla launcher. Content from
///         elsewhere may be downloaded in parallel.
/// </summary>
[TestFixture]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class SanabiGameServerDownloadTest : IDisposable
{
    private const int BlobCount = 1500;
    private const int FileSize = 5 * 1024 * 1024;

    private readonly string _directory = Directory.CreateTempSubdirectory("sanabi-game-server-test").FullName;
    private readonly HttpClient _http = HappyEyeballsHttp.CreateHttpClient();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));

    private readonly SanabiDownloadSession _session = new()
    {
        MaximumRetryDelay = TimeSpan.FromMilliseconds(50),
        GiveUpAfter = TimeSpan.FromSeconds(1),
    };

    public void Dispose()
    {
        _http.Dispose();
        _timeout.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [TestCase(true, null)]
    [TestCase(false, "127.0.0.1")]
    public async Task GameServerGetsOneAscendingRequest(bool acz, string? serverHost)
    {
        var requests = await DownloadBlobsAsync(acz, serverHost, _ => Sabotage.None);

        Assert.That(requests, Has.Length.EqualTo(1));
        Assert.That(requests[0], Is.EqualTo(Enumerable.Range(0, BlobCount)));
    }

    [Test]
    public async Task GameServerIsAskedOnlyForTheRestAfterFailure()
    {
        // Request 0 is the manifest.
        var requests = await DownloadBlobsAsync(true, null, request => request == 1 ? Sabotage.CutOff : Sabotage.None);

        Assert.That(requests, Has.Length.EqualTo(2));
        Assert.That(requests[1], Has.Length.InRange(1, BlobCount - 1));
        Assert.That(requests[1], Is.EqualTo(Enumerable.Range(0, BlobCount).TakeLast(requests[1].Length)));
    }

    [Test]
    public async Task OtherHostsGetParallelAscendingRequests()
    {
        var requests = await DownloadBlobsAsync(false, "game.invalid", _ => Sabotage.None);

        Assert.That(requests, Has.Length.GreaterThan(1));
        foreach (var indices in requests)
        {
            Assert.That(indices, Is.Ordered.Ascending);
        }

        // Spread over the whole manifest, not one block of it each.
        Assert.That(requests[0][^1] - requests[0][0], Is.GreaterThan(BlobCount / 2));
    }

    [TestCase("http://game.invalid:1212/client.zip", "http://cdn.invalid/manifest", "http://cdn.invalid/download", false, true)]
    [TestCase("http://cdn.invalid/a.zip", "http://cdn.invalid/manifest", "http://GAME.invalid/x", true, false)]
    [TestCase("http://cdn.invalid/a.zip", "http://cdn.invalid/manifest", "http://cdn.invalid/download", false, false)]
    [TestCase(null, null, null, false, false)]
    public void SourceIsDecidedPerUrl(string? zip, string? manifest, string? blobs, bool ownBlobs, bool ownZip)
    {
        var build = new ServerBuildInformation
        {
            DownloadUrl = zip,
            ManifestUrl = manifest,
            ManifestDownloadUrl = blobs,
            ServerHost = "game.invalid",
        };

        Assert.That(SanabiContentSource.ServesOwnBlobs(build), Is.EqualTo(ownBlobs));
        Assert.That(SanabiContentSource.ServesOwnZip(build), Is.EqualTo(ownZip));
    }

    [Test]
    public void GameServerInContentBundleIsRecognised()
    {
        // Has no server address, only what the server's build information said when it was recorded.
        var build = new ServerBuildInformation
        {
            DownloadUrl = "http://game.invalid:1212/client.zip",
            ManifestUrl = "http://game.invalid:1212/manifest.txt",
            ManifestDownloadUrl = "http://game.invalid:1212/download",
        };

        Assert.That(SanabiContentSource.ServesOwnBlobs(build));
        Assert.That(SanabiContentSource.ServesOwnZip(build));
    }

    [Test]
    public async Task ConnectingRemembersTheServersHost()
    {
        var handler = new SanabiRecordingHttpHandler(_ => SanabiRecordingHttpHandler.Json("""{"build": {}}"""));
        using var http = new HttpClient(handler);

        var (info, _, _) = await Connector.GetServerInfoAsync(http, "ss14://game.invalid", _timeout.Token);

        Assert.That(info.BuildInformation!.ServerHost, Is.EqualTo("game.invalid"));
    }

    [Test]
    public async Task ZipTakesOnePlainRequest()
    {
        using var server = CreateZipServer();

        await DownloadZipAsync(server, _session, withHash: true, _timeout.Token);

        AssertRanges(server, [null]);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ZipContinuesAfterFailure(bool withHash)
    {
        using var server = CreateZipServer();
        server.Sabotage = request => request == 0 ? Sabotage.CutOff : Sabotage.None;

        await DownloadZipAsync(server, _session, withHash, _timeout.Token);

        AssertContinued(server);
    }

    [Test]
    public async Task ZipContinuesAfterRestart()
    {
        using var server = CreateZipServer();
        server.Sabotage = _ => Sabotage.CutOff;
        var impatient = new SanabiDownloadSession { MinimumAttempts = 1, GiveUpAfter = TimeSpan.Zero };
        Assert.ThrowsAsync<HttpRequestException>(() => DownloadZipAsync(server, impatient, withHash: true, _timeout.Token));

        server.Sabotage = _ => Sabotage.None;
        await DownloadZipAsync(server, _session, withHash: true, _timeout.Token);

        AssertContinued(server);
    }

    /// <summary>
    ///     The second request asked for what was missing. Windows drops what wasn't read yet when a connection breaks, so
    ///         that can be a bit more than the server didn't send.
    /// </summary>
    private static void AssertContinued(FakeDownloadServer server)
    {
        var ranges = server.Received.Select(request => request.Range).ToArray();
        Assert.That(ranges, Has.Length.EqualTo(2));
        Assert.That(ranges[0], Is.Null);
        Assert.That(ranges[1], Does.Match($"^bytes=[0-9]+-{FileSize - 1}$"));

        var start = int.Parse(ranges[1]!["bytes=".Length..].Split('-')[0]);
        Assert.That(start, Is.GreaterThan(0).And.LessThanOrEqualTo(FileSize / 2));
        if (!OperatingSystem.IsWindows())
            Assert.That(start, Is.EqualTo(FileSize / 2));
    }

    [Test]
    public async Task ChangedZipIsNotMixedWithOldPart()
    {
        using var server = CreateZipServer();
        server.Sabotage = request =>
        {
            if (request == 0)
                return Sabotage.CutOff;

            server.File = FakeDownloadServer.RandomBytes(FileSize).Reverse().ToArray();
            server.ETag = "\"new\"";
            return Sabotage.None;
        };

        await DownloadZipAsync(server, _session, withHash: false, _timeout.Token);

        Assert.That(server.Requests, Is.EqualTo(2));
    }

    [Test]
    public async Task ZipSurvivesServerWithoutRanges()
    {
        using var server = new FakeDownloadServer { File = FakeDownloadServer.RandomBytes(FileSize), SupportsRanges = false };
        server.Sabotage = request => request == 0 ? Sabotage.CutOff : Sabotage.None;

        await DownloadZipAsync(server, _session, withHash: true, _timeout.Token);

        Assert.That(server.Requests, Is.EqualTo(2));
    }

    /// <summary>
    ///     Installs through <see cref="Updater"/>, so this also proves the zip downloader is told about game servers.
    /// </summary>
    [Test]
    public async Task InstallingZipFromGameServerSendsNoRange()
    {
        using var server = new FakeDownloadServer { File = CreateZip() };
        using var con = SanabiContentInstall.OpenDb(_directory);

        await SanabiContentInstall.RunAsync(_http, _session, new ServerBuildInformation
        {
            ForkId = "test",
            Version = "1",
            EngineVersion = "1.0.0",
            DownloadUrl = server.Url + "content",
            ServerHost = "127.0.0.1",
        }, con, _timeout.Token);

        Assert.That(con.ExecuteScalar<int>("SELECT COUNT(*) FROM Content"), Is.EqualTo(1));
        AssertRanges(server, [null]);
    }

    private static byte[] CreateZip()
    {
        using var stream = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry("file.txt").Open();
            entry.Write("content"u8);
        }

        return stream.ToArray();
    }

    private static FakeDownloadServer CreateZipServer()
        => new() { File = FakeDownloadServer.RandomBytes(FileSize), ETag = "\"old\"" };

    private async Task DownloadZipAsync(FakeDownloadServer server, SanabiDownloadSession session, bool withHash, CancellationToken cancel)
    {
        var hash = withHash ? FakeDownloadServer.Sha256(server.File) : null;
        var path = await new SanabiFileDownloader(_http, session, _directory, connections: 4, singleRequest: true)
            .DownloadAsync([server.Url + "client.zip"], hash, null, cancel);

        Assert.That((await File.ReadAllBytesAsync(path)).AsSpan().SequenceEqual(server.File), "Wrong content");
    }

    private async Task<int[][]> DownloadBlobsAsync(bool acz, string? serverHost, Func<int, Sabotage> sabotage)
    {
        using var server = new FakeDownloadServer { Sabotage = sabotage };
        server.FillBlobs(BlobCount);
        using var con = SanabiContentInstall.OpenDb(_directory);
        var build = SanabiContentInstall.GetBuild(server);
        build.Acz = acz;
        build.ServerHost = serverHost;

        await SanabiContentInstall.RunAsync(_http, _session, build, con, _timeout.Token);

        Assert.That(con.ExecuteScalar<int>("SELECT COUNT(*) FROM Content"), Is.EqualTo(BlobCount));
        return server.Received.Where(request => request.Name == "POST /download").Select(request => request.Indices).ToArray();
    }

    private static void AssertRanges(FakeDownloadServer server, string?[] expected)
        => Assert.That(server.Received.Select(request => request.Range), Is.EqualTo(expected));
}
