#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using SS14.Launcher.Models;
using SS14.Launcher.Models.ContentManagement;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.EngineManager;
using SS14.Launcher.Models.SanabiDownload;
using SS14.Launcher.Utility;

namespace SS14.Launcher.Tests;

/// <summary>
///     Downloads must survive bad connections, and never fetch again what they already have.
/// </summary>
[TestFixture]
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class SanabiDownloadTest : IDisposable
{
    private const int FileSize = 20 * 1024 * 1024;
    private const int BlobCount = 1500;

    private readonly string _directory = Directory.CreateTempSubdirectory("sanabi-download-test").FullName;
    private readonly HttpClient _http = HappyEyeballsHttp.CreateHttpClient();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));

    private readonly SanabiDownloadSession _session = new()
    {
        InitialStallTimeout = TimeSpan.FromMilliseconds(400),
        InitialResponseTimeout = TimeSpan.FromSeconds(2),
        MaximumRetryDelay = TimeSpan.FromMilliseconds(50),
        GiveUpAfter = TimeSpan.FromSeconds(1),
    };

    public void Dispose()
    {
        _http.Dispose();
        _timeout.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [TestCase(Sabotage.None)]
    [TestCase(Sabotage.CutOff)]
    [TestCase(Sabotage.Stall)]
    [TestCase(Sabotage.Unavailable)]
    [TestCase(Sabotage.Unfinished)]
    public async Task FileSurvivesBadConnection(Sabotage sabotage)
    {
        using var server = new FakeDownloadServer { File = FakeDownloadServer.RandomBytes(FileSize) };
        server.Sabotage = request => request % 3 == 0 ? sabotage : Sabotage.None;

        var path = await DownloadFileAsync(server, FakeDownloadServer.Sha256(server.File));

        Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(server.File));
        Assert.That(server.Ranges.Count(range => range != null), Is.GreaterThan(4), "Wasn't split up");

        // Some of what's in flight when a connection dies is lost, but it must never start over.
        Assert.That(server.BytesSent, Is.LessThan(FileSize * 1.3));
    }

    [TestCase(Sabotage.None)]
    [TestCase(Sabotage.CutOff)]
    public async Task FileWorksWithoutRangeSupport(Sabotage sabotage)
    {
        using var server = new FakeDownloadServer { File = FakeDownloadServer.RandomBytes(FileSize), SupportsRanges = false };
        server.Sabotage = request => request == 1 ? sabotage : Sabotage.None;

        var path = await DownloadFileAsync(server, null);

        Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(server.File));
    }

    [Test]
    public async Task FileResumesAfterRestart()
    {
        using var server = new FakeDownloadServer { File = FakeDownloadServer.RandomBytes(FileSize) };
        var hash = FakeDownloadServer.Sha256(server.File);

        // Get part of the way, then lose the connection for good.
        server.Sabotage = request => request < 8 ? Sabotage.None : Sabotage.Unavailable;
        Assert.ThrowsAsync<HttpRequestException>(() => DownloadFileAsync(server, hash));

        var sentBefore = server.BytesSent;
        Assert.That(sentBefore, Is.InRange(FileSize / 10, FileSize - 1));

        server.Sabotage = _ => Sabotage.None;
        var path = await DownloadFileAsync(server, hash);

        Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(server.File));
        Assert.That(server.BytesSent, Is.EqualTo(FileSize), "Downloaded something twice");
    }

    [Test]
    public async Task FileThatChangedIsNotMixedWithOldParts()
    {
        using var server = new FakeDownloadServer { File = FakeDownloadServer.RandomBytes(FileSize), ETag = "\"old\"" };

        server.Sabotage = request => request < 8 ? Sabotage.None : Sabotage.Unavailable;
        Assert.ThrowsAsync<HttpRequestException>(() => DownloadFileAsync(server, null));

        server.Sabotage = _ => Sabotage.None;
        server.File = server.File.Reverse().ToArray();
        server.ETag = "\"new\"";
        var path = await DownloadFileAsync(server, null);

        Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(server.File));
    }

    [Test]
    public async Task CorruptFileIsDownloadedAgain()
    {
        using var server = new FakeDownloadServer { File = FakeDownloadServer.RandomBytes(FileSize) };
        server.Sabotage = request => request == 2 ? Sabotage.Corrupt : Sabotage.None;

        var path = await DownloadFileAsync(server, FakeDownloadServer.Sha256(server.File));

        Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(server.File));
    }

    [Test]
    public void FileWithWrongHashIsRefused()
    {
        using var server = new FakeDownloadServer { File = FakeDownloadServer.RandomBytes(1000) };

        Assert.ThrowsAsync<UpdateException>(() => DownloadFileAsync(server, FakeDownloadServer.Sha256([1])));
        Assert.That(Directory.GetFiles(_directory), Is.Empty);
    }

    [Test]
    public async Task FileFallsBackToMirror()
    {
        using var mirror = new FakeDownloadServer { File = FakeDownloadServer.RandomBytes(FileSize) };

        // Nothing listens on port 1.
        var path = await new SanabiFileDownloader(_http, _session, _directory, 4).DownloadAsync(
            ["http://127.0.0.1:1/file", mirror.Url + "file"], FakeDownloadServer.Sha256(mirror.File), null, _timeout.Token);

        Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(mirror.File));
    }

    [TestCase(Sabotage.None, true)]
    [TestCase(Sabotage.None, false)]
    [TestCase(Sabotage.CutOff, true)]
    [TestCase(Sabotage.CutOff, false)]
    [TestCase(Sabotage.Stall, true)]
    [TestCase(Sabotage.Corrupt, true)]
    [TestCase(Sabotage.Unavailable, true)]
    [TestCase(Sabotage.Unfinished, true)]
    public async Task ContentSurvivesBadConnection(Sabotage sabotage, bool preCompressed)
    {
        using var server = new FakeDownloadServer { PreCompressed = preCompressed };
        server.FillBlobs(BlobCount);
        server.Sabotage = request => request % 3 == 1 ? sabotage : Sabotage.None;

        using var con = OpenContentDb();
        var version = await InstallContentAsync(server, con, _timeout.Token);

        AssertInstalled(server, con, version);
    }

    [Test]
    public void IdleConnectionTakesOverWorkExactlyOnce()
    {
        var queue = new Updater.BatchQueue(Enumerable.Range(0, 1000).ToList(), connections: 2);
        var downloaded = new List<int>();

        // The first connection never gets anywhere, until the second has done all it can.
        var slow = queue.TakeOrLeave()!;
        while (queue.TakeOrLeave() is { } batch)
        {
            Drain(batch);
        }

        Assert.That(downloaded, Has.Count.GreaterThan(900), "Didn't take over");
        Drain(slow);
        Assert.That(queue.TakeOrLeave(), Is.Null);
        Assert.That(downloaded, Is.EquivalentTo(Enumerable.Range(0, 1000)));

        void Drain(Updater.BatchQueue.Batch batch)
        {
            do
            {
                downloaded.Add(queue.GetRemaining(batch)[0]);
            } while (queue.Advance(batch));
        }
    }

    [Test]
    public async Task InterruptedContentIsKept()
    {
        using var server = new FakeDownloadServer();
        server.FillBlobs(BlobCount);

        using var con = OpenContentDb();
        server.Sabotage = request => request < 5 ? Sabotage.None : Sabotage.Unavailable;
        Assert.ThrowsAsync<HttpRequestException>(() => InstallContentAsync(server, con, _timeout.Token));

        var kept = con.ExecuteScalar<int>("SELECT COUNT(*) FROM Content");
        Assert.That(kept, Is.InRange(100, BlobCount - 1));
        Assert.That(con.ExecuteScalar<int>("SELECT COUNT(*) FROM InterruptedDownloadContent"), Is.EqualTo(kept), "Would be culled");

        server.Sabotage = _ => Sabotage.None;
        var sentBefore = server.BytesSent;
        var version = await InstallContentAsync(server, con, _timeout.Token);

        AssertInstalled(server, con, version);
        Assert.That(server.BytesSent - sentBefore, Is.LessThan(server.Blobs.Sum(blob => blob.Length)));
    }

    [Test]
    public async Task ContentIsCommittedWhileStillDownloading()
    {
        using var server = new FakeDownloadServer();
        server.FillBlobs(BlobCount);

        // The session is too patient to ever give up here, like during a long outage.
        server.Sabotage = request => request < 5 ? Sabotage.None : Sabotage.Unavailable;
        using var con = OpenContentDb();
        using var cancel = new CancellationTokenSource();
        var install = InstallContentAsync(server, con, cancel.Token, new SanabiDownloadSession());

        // What another process sees is also what would be left if the launcher was killed at this point.
        using var observer = OpenContentDb();
        while (observer.ExecuteScalar<int>("SELECT COUNT(*) FROM InterruptedDownloadContent") < 100)
        {
            Assert.That(install.IsCompleted, Is.False);
            await Task.Delay(50, _timeout.Token);
        }

        await cancel.CancelAsync();
        Assert.CatchAsync<OperationCanceledException>(() => install);
    }

    [Test]
    public async Task StalledReadTimesOut()
    {
        using var server = new FakeDownloadServer { File = FakeDownloadServer.RandomBytes(1000) };
        server.Sabotage = _ => Sabotage.Stall;

        using var response = await _http.GetAsync(server.Url + "file", HttpCompletionOption.ResponseHeadersRead);
        await using var body = await new SanabiDownloadAttempt(_session, 0, _timeout.Token).OpenBodyAsync(response);

        Assert.ThrowsAsync<TimeoutException>(() => body.CopyToAsync(Stream.Null));
    }

    [Test]
    public void GivesUpRightAwayWhenRetryingIsPointless()
    {
        var attempts = 0;
        Assert.ThrowsAsync<HttpRequestException>(() => _session.RetryAsync("test", _ =>
        {
            attempts += 1;
            throw new HttpRequestException("gone", null, HttpStatusCode.NotFound);
        }, _timeout.Token));

        Assert.That(attempts, Is.EqualTo(1));
    }

    [Test]
    public async Task GivesUpOnCorruptDataWhileOthersProgress()
    {
        var attempts = 0;
        await using var others = new BackgroundProgress(_session);

        Assert.ThrowsAsync<InvalidDataException>(() => _session.RetryAsync("test", _ =>
        {
            attempts += 1;
            throw new InvalidDataException("garbage");
        }, _timeout.Token));

        Assert.That(attempts, Is.EqualTo(3));
    }

    [Test]
    public async Task ReturnsToMainServerWhileOthersProgress()
    {
        var failures = new List<int>();
        await using var others = new BackgroundProgress(_session);

        // The main server fails once, the alternative always.
        await _session.RetryAsync("test", attempt =>
        {
            failures.Add(attempt.Failures);
            return failures.Count == 1 || attempt.Failures % 2 == 1
                ? throw new HttpRequestException("unavailable", null, HttpStatusCode.ServiceUnavailable)
                : Task.CompletedTask;
        }, _timeout.Token, alternatives: 2);

        Assert.That(failures, Is.EqualTo(new[] { 0, 1, 2 }));
    }

    [Test]
    public async Task StaysPatientWhileOthersProgress()
    {
        var start = Stopwatch.GetTimestamp();
        await using var others = new BackgroundProgress(_session);

        await _session.RetryAsync("test", _ => Stopwatch.GetElapsedTime(start) < _session.GiveUpAfter * 2
            ? throw new IOException("connection lost")
            : Task.CompletedTask, _timeout.Token);
    }

    [Test]
    public async Task OwnProgressForgetsFailures()
    {
        var failures = new List<int>();

        await _session.RetryAsync("test", attempt =>
        {
            failures.Add(attempt.Failures);
            if (failures.Count == 6)
                return Task.CompletedTask;

            // Every second try gets a bit further.
            if (failures.Count % 2 == 0)
                attempt.ReportProgress();

            throw new InvalidDataException("garbage");
        }, _timeout.Token);

        Assert.That(failures, Is.EqualTo(new[] { 0, 1, 1, 2, 1, 2 }));
    }

    [Test]
    [NonParallelizable]
    public async Task ClearingEnginesLeavesRunningDownloadAlone()
    {
        // ClearAllEngines deletes for real, make sure it can't be the user's files.
        Assert.That(LauncherPaths.DirUserData, Is.EqualTo(SanabiTestDataDirectory.Path));
        LauncherPaths.CreateDirs();

        var dataManager = new DataManager();
        dataManager.Load();
        var engineManager = new EngineManagerDynamic(dataManager, _http);
        var updater = new Updater(dataManager, engineManager, _http, _session);

        using var server = new FakeDownloadServer { File = FakeDownloadServer.RandomBytes(FileSize) };
        var downloaded = await updater.SanabiRunDownloadsAsync(async () =>
        {
            var cleared = false;
            var path = await new SanabiFileDownloader(_http, _session, LauncherPaths.SanabiDownloadsPath, connections: 4)
                .DownloadAsync([server.Url + "file"], FakeDownloadServer.Sha256(server.File), (_, _) =>
                {
                    if (cleared)
                        return;

                    cleared = true;
                    engineManager.ClearAllEngines();
                }, _timeout.Token);

            Assert.That(cleared, "The download reported nothing, so this tested nothing");
            return path;
        });

        Assert.That(await File.ReadAllBytesAsync(downloaded), Is.EqualTo(server.File));

        engineManager.ClearAllEngines();
        Assert.That(File.Exists(downloaded), Is.False, "Not cleared even though nothing was running");
    }

    /// <summary>
    ///     Stands in for other connections of the same session that work fine.
    /// </summary>
    private sealed class BackgroundProgress : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _task;

        public BackgroundProgress(SanabiDownloadSession session)
        {
            session.ReportProgress();
            _task = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    session.ReportProgress();
                    await Task.Delay(1);
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _task;
            _stop.Dispose();
        }
    }

    [Test]
    public async Task DnsFailureFallsBackToLastKnownAddress()
    {
        const string host = "dns-test.invalid";
        IPAddress[] addresses = [IPAddress.Parse("192.0.2.1")];
        Func<string, CancellationToken, Task<IPAddress[]>> broken = (_, _) => throw new SocketException((int)SocketError.HostNotFound);
        Func<string, CancellationToken, Task<IPAddress[]>> brokenAsync = async (name, cancel) =>
        {
            await Task.Yield();
            return await broken(name, cancel);
        };

        Assert.ThrowsAsync<SocketException>(() => SanabiNetworkWatcher.ResolveAsync(host, brokenAsync, _timeout.Token));

        await SanabiNetworkWatcher.ResolveAsync(host, (_, _) => Task.FromResult(addresses), _timeout.Token);
        Assert.That(await SanabiNetworkWatcher.ResolveAsync(host, brokenAsync, _timeout.Token), Is.EqualTo(addresses));
    }

    [Test]
    public async Task ConnectionIsClosedWhenItsLocalAddressDisappears()
    {
        // Loopback is exempt, so this needs a real address, which a sandbox may not have.
        var local = (await Dns.GetHostAddressesAsync(Dns.GetHostName()))
            .Concat(System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(networkInterface => networkInterface.GetIPProperties().UnicastAddresses)
                .Select(information => information.Address))
            .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address));
        if (local == null)
            Assert.Ignore("No network");

        using var listener = new TcpListener(local!, 0);
        listener.Start();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(listener.LocalEndpoint, _timeout.Token);
        await using var stream = SanabiNetworkWatcher.Track(socket);
        var read = stream.ReadAsync(new byte[1], _timeout.Token).AsTask();

        SanabiNetworkWatcher.CloseOrphanedConnections(new HashSet<string> { Convert.ToHexString(local!.GetAddressBytes()) });
        await Task.Delay(50);
        Assert.That(read.IsCompleted, Is.False, "Closed a working connection");

        SanabiNetworkWatcher.CloseOrphanedConnections(new HashSet<string>());
        // Closing the socket ends the pending read with an exception or as the end of the stream, whichever is noticed
        // first. Downloads treat an early end as a failure too.
        try
        {
            Assert.That(await read, Is.Zero);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
        }

        Assert.That(_timeout.IsCancellationRequested, Is.False, "Closing the connection didn't end the read");
    }

    [Test]
    public void SilentAddressIsTriedLast()
    {
        var silent = IPAddress.Parse("192.0.2.10");
        var fine = IPAddress.Parse("192.0.2.11");

        Assert.That(SanabiNetworkWatcher.PreferResponsive([silent, fine]), Is.EqualTo(new[] { silent, fine }));
        SanabiNetworkWatcher.ReportSilent(silent);
        Assert.That(SanabiNetworkWatcher.PreferResponsive([silent, fine]), Is.EqualTo(new[] { fine, silent }));
    }

    [Test]
    [NonParallelizable]
    public async Task PriorityHoldsBackOtherTraffic()
    {
        Assert.That(await SanabiDownloadPriority.EnterBackgroundRequestAsync(), Is.Null);

        var download = SanabiDownloadPriority.BeginDownload();
        var idle = SanabiDownloadPriority.WaitUntilIdleAsync();
        var first = await SanabiDownloadPriority.EnterBackgroundRequestAsync();
        var second = SanabiDownloadPriority.EnterBackgroundRequestAsync();
        var third = SanabiDownloadPriority.EnterBackgroundRequestAsync();

        await Task.Delay(50);
        Assert.That(first, Is.Not.Null);
        Assert.That(idle.IsCompleted || second.IsCompleted || third.IsCompleted, Is.False);

        first!.Dispose();
        using (await second.WaitAsync(_timeout.Token))
        {
            Assert.That(third.IsCompleted, Is.False);

            download.Dispose();
            await idle.WaitAsync(_timeout.Token);
            Assert.That(await third.WaitAsync(_timeout.Token), Is.Null);
        }
    }

    [Test]
    public async Task HttpCacheSurvivesRoundTripAndGarbage()
    {
        var path = Path.Combine(_directory, "cache", "test.cache");
        var cache = new SanabiHttpCache(path);
        Assert.That(cache.Load(), Is.Null);

        var tag = System.Net.Http.Headers.EntityTagHeaderValue.Parse("W/\"abc\"");
        cache.Save(tag, "{\n}"u8.ToArray());
        Assert.That(cache.Load()!.ETag, Is.EqualTo(tag));
        Assert.That(cache.Load()!.Body, Is.EqualTo("{\n}"u8.ToArray()));

        await File.WriteAllTextAsync(path, "garbage");
        Assert.That(cache.Load(), Is.Null);
    }

    private Task<string> DownloadFileAsync(FakeDownloadServer server, string? hash)
    {
        return new SanabiFileDownloader(_http, _session, _directory, connections: 4)
            .DownloadAsync([server.Url + "file"], hash, null, _timeout.Token);
    }

    private SqliteConnection OpenContentDb()
    {
        var con = new SqliteConnection($"Data Source={Path.Combine(_directory, "content.db")};Mode=ReadWriteCreate;Pooling=False;Foreign Keys=True");
        con.Open();
        con.Execute("PRAGMA journal_mode=WAL");
        Assert.That(Migrator.Migrate(con, "SS14.Launcher.Models.ContentManagement.Migrations"));
        return con;
    }

    private Task<long> InstallContentAsync(
        FakeDownloadServer server,
        SqliteConnection con,
        CancellationToken cancel,
        SanabiDownloadSession? session = null)
    {
        // Not Load(), that would open the user's real config database.
        var dataManager = new DataManager();
        dataManager.InitializeCVars();

        var updater = new Updater(dataManager, new EngineManagerDynamic(dataManager, _http), _http, session ?? _session);
        var buildInfo = new ServerBuildInformation
        {
            ForkId = "test",
            Version = "1",
            EngineVersion = "1.0.0",
            ManifestUrl = server.Url + "manifest",
            ManifestDownloadUrl = server.Url + "download",
            ManifestHash = server.ManifestHash,
        };

        return updater.TouchOrDownloadContentUpdateTransacted(
            buildInfo,
            con,
            new Lazy<Task<EngineModuleManifest>>(() => throw new InvalidOperationException()),
            cancel);
    }

    private static void AssertInstalled(FakeDownloadServer server, SqliteConnection con, long version)
    {
        for (var i = 0; i < server.Blobs.Count; i++)
        {
            using var blob = ContentManager.OpenBlob(con, version, $"Files/{i:D6}");
            var content = new MemoryStream();
            blob!.CopyTo(content);
            if (!content.ToArray().AsSpan().SequenceEqual(server.Blobs[i]))
                Assert.Fail($"File {i} has wrong content");
        }

        Assert.That(con.ExecuteScalar<int>("SELECT COUNT(*) FROM Content"), Is.EqualTo(server.Blobs.Count));
        Assert.That(con.ExecuteScalar<int>("SELECT COUNT(*) FROM PRAGMA_foreign_key_check"), Is.Zero);
    }
}
