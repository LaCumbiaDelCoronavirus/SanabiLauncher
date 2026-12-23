using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using SS14.Launcher;
using SS14.Launcher.Models;
using SS14.Launcher.Models.ContentManagement;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.EngineManager;
using SS14.Launcher.Models.SanabiDownload;
using SS14.Launcher.Utility;

// Times a full first-time download of a real server (content + engine, not extra engine modules), the way the launcher
// did it before SanabiDownload existed and the way it does it now.
//
// "Before" isn't a simulation: upstream's single-connection content download is still in Updater, it just never finds
// anything left to do anymore. Here it is called directly, followed by the engine download as it used to be.
//
// Each download is stopped after --seconds (default 30). If that cuts any of them short, the speedup is estimated from how
// much each stored per second instead of from how long they took.
//
// Usage: dotnet run -c Release --project SS14.Launcher.DownloadBenchmark -- [ss14:// address] [--runs N] [--seconds N]

var address = args.FirstOrDefault(arg => arg.StartsWith("ss14")) ?? "ss14://104.243.34.95:1212";
var runs = GetOption("--runs", 1);
var limit = TimeSpan.FromSeconds(GetOption("--seconds", 30));

// Must be set before anything touches LauncherPaths, so that the real launcher's data is left alone.
// An absolute path replaces the whole default one.
var directory = Directory.CreateTempSubdirectory("sanabi-download-benchmark").FullName;
Environment.SetEnvironmentVariable("SS14_LAUNCHER_APPDATA_NAME", directory);

try
{
    if (LauncherPaths.DirUserData != directory)
        throw new InvalidOperationException("Would have used the real launcher's data directory");

    var buildInfo = await FetchBuildInfoAsync(address);
    Console.WriteLine($"Server: {address} ({buildInfo.ForkId}), engine {buildInfo.EngineVersion}");

    var before = new List<Result>();
    var after = new List<Result>();

    for (var run = 0; run < runs; run++)
    {
        // Whoever goes second profits from the CDN's caches being warm. On the first run that's the old way, so any
        // error is in its favour; after that they take turns.
        if (run % 2 == 0)
        {
            after.Add(await MeasureAsync("after", buildInfo, limit, DownloadNewWayAsync));
            before.Add(await MeasureAsync("before", buildInfo, limit, DownloadOldWayAsync));
        }
        else
        {
            before.Add(await MeasureAsync("before", buildInfo, limit, DownloadOldWayAsync));
            after.Add(await MeasureAsync("after", buildInfo, limit, DownloadNewWayAsync));
        }
    }

    Console.WriteLine();
    if (before.Concat(after).All(result => result.Finished))
    {
        var beforeSeconds = Median(before, result => result.Time.TotalSeconds);
        var afterSeconds = Median(after, result => result.Time.TotalSeconds);
        Console.WriteLine($"Before: {beforeSeconds:F1} s, after: {afterSeconds:F1} s");
        Console.WriteLine($"Speedup: {beforeSeconds / afterSeconds:F2}x");
    }
    else if (before.Any(result => result.Bytes == 0) || after.Any(result => result.Bytes == 0))
    {
        Console.WriteLine("Can't tell the speedup: a download was stopped before it completed a single file. Use a longer --seconds.");
    }
    else
    {
        var speedup = Median(after, result => result.BytesPerSecond) / Median(before, result => result.BytesPerSecond);
        Console.WriteLine($"Speedup: about {speedup:F2}x (estimated from throughput, not every download finished within {limit.TotalSeconds} s)");
    }

    Console.WriteLine($"Median of {runs} run(s). Depends a lot on your connection and the server.");
}
finally
{
    Directory.Delete(directory, recursive: true);
}

return;

int GetOption(string name, int defaultValue)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 ? int.Parse(args[index + 1]) : defaultValue;
}

static double Median(List<Result> results, Func<Result, double> selector)
{
    var sorted = results.Select(selector).Order().ToArray();
    return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
}

static HttpClient CreateHttpClient()
{
    var http = HappyEyeballsHttp.CreateHttpClient();
    http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SS14.Launcher.DownloadBenchmark", "1.0"));
    return http;
}

static async Task<ServerBuildInformation> FetchBuildInfoAsync(string address)
{
    if (!UriHelper.TryParseSs14Uri(address, out var uri))
        throw new ArgumentException($"Not a server address: {address}");

    using var http = CreateHttpClient();
    var info = await http.GetFromJsonAsync<ServerInfo>(UriHelper.GetServerInfoAddress(uri));
    var build = info?.BuildInformation ?? throw new InvalidDataException("Server has no build information");

    build.ServerHost = uri.Host;

    // Same as Connector does for servers that host their own content.
    if (build.Acz)
    {
        var api = UriHelper.GetServerApiAddress(uri);
        build.ManifestUrl = new Uri(api, "manifest.txt").ToString();
        build.ManifestDownloadUrl = new Uri(api, "download").ToString();
    }

    if (string.IsNullOrEmpty(build.ManifestUrl) || string.IsNullOrEmpty(build.ManifestDownloadUrl))
        throw new NotSupportedException("Server only offers a zip download, pick another one");

    return build;
}

static async Task<Result> MeasureAsync(
    string name,
    ServerBuildInformation buildInfo,
    TimeSpan limit,
    Func<ServerBuildInformation, HttpClient, SqliteConnection, CancellationToken, Task<Stored>> download)
{
    // Like a fresh install each time.
    Directory.Delete(LauncherPaths.DirUserData, recursive: true);
    LauncherPaths.CreateDirs();
    new ContentManager().Initialize();

    using var http = CreateHttpClient();
    using var con = ContentManager.GetSqliteConnection();
    using var cancel = new CancellationTokenSource(limit);

    var stopwatch = Stopwatch.StartNew();
    var stored = await download(buildInfo, http, con, cancel.Token);
    var result = new Result(stopwatch.Elapsed, stored.Bytes, stored.Finished);

    if (stored.Finished && (stored.Files == 0 || Directory.GetFiles(LauncherPaths.DirEngineInstallations).Length != 1))
        throw new InvalidOperationException("Download didn't actually download everything");

    var note = stored.Finished ? "" : " (stopped early)";
    Console.WriteLine($"{name,-6} {result.Time.TotalSeconds,6:F1} s   {stored.Files} files, {Helpers.FormatBytes(stored.Bytes)} stored, {Helpers.FormatBytes((long)result.BytesPerSecond)}/s{note}");
    return result;
}

static Stored CountStored(SqliteConnection con, bool finished)
{
    return new Stored(
        con.ExecuteScalar<long>("SELECT COUNT(*) FROM Content"),
        con.ExecuteScalar<long>("SELECT COALESCE(SUM(length(Data)), 0) FROM Content"),
        finished);
}

static async Task<Stored> DownloadNewWayAsync(ServerBuildInformation buildInfo, HttpClient http, SqliteConnection con, CancellationToken cancel)
{
    var config = CreateConfig();
    var session = new SanabiDownloadSession();
    var engineManager = new EngineManagerDynamic(config, http);
    using var engineSession = engineManager.UseDownloadSession(session, Updater.PrioritisedConnections);
    var updater = new Updater(config, engineManager, http, session);

    // Updater.SanabiDownloadAlongsideEngineAsync, minus the parts that need a UI.
    var engine = engineManager.DownloadEngineIfNecessary(buildInfo.EngineVersion, cancel: cancel);
    var content = Task.Run(() => updater.TouchOrDownloadContentUpdateTransacted(buildInfo, con, GetModules(engineManager), cancel));

    try
    {
        await Task.WhenAll(engine, content);
        return CountStored(con, finished: true);
    }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested)
    {
        return CountStored(con, finished: false);
    }
}

static async Task<Stored> DownloadOldWayAsync(ServerBuildInformation buildInfo, HttpClient http, SqliteConnection con, CancellationToken cancel)
{
    var config = CreateConfig();
    var engineManager = new EngineManagerDynamic(config, http);
    var updater = new Updater(config, engineManager, http, new SanabiDownloadSession());

    // The part of TouchOrDownloadContentUpdateTransacted that comes after prefetching. Private, as only this needs it.
    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
    var state = Activator.CreateInstance(typeof(Updater).GetNestedType("TransactedDownloadState", BindingFlags.NonPublic)!, nonPublic: true);
    var method = typeof(Updater).GetMethod("TouchOrDownloadContentUpdate", flags)!;

    using var transaction = con.BeginTransaction();
    try
    {
        await Task.Run(() => (Task<long>)method.Invoke(updater, [buildInfo, con, GetModules(engineManager), state, cancel])!, CancellationToken.None);
        transaction.Commit();

        // The old code fetched this manifest too, so it belongs in the measurement.
        var url = await GetEngineUrlAsync(http, buildInfo.EngineVersion);
        await using var file = File.Create(Path.Combine(LauncherPaths.DirEngineInstallations, "engine.zip"), 4096, FileOptions.Asynchronous);
        await http.DownloadToStream(url, file, cancel: cancel);
        return CountStored(con, finished: true);
    }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested)
    {
        // Before the transaction is rolled back.
        return CountStored(con, finished: false);
    }
}

static async Task<string> GetEngineUrlAsync(HttpClient http, string version)
{
    var manifest = await ConfigConstants.RobustBuildsManifest.GetFromJsonAsync<Dictionary<string, EngineVersion>>(http);
    var engine = manifest![version];
    while (engine.Redirect != null)
    {
        engine = manifest[engine.Redirect];
    }

    return engine.Platforms[RidUtility.FindBestRid(engine.Platforms.Keys)!].Url;
}

static Lazy<Task<EngineModuleManifest>> GetModules(IEngineManager engineManager) => new(() => engineManager.GetEngineModuleManifest());

// Opens the config database in the temporary directory, not the user's.
static DataManager CreateConfig()
{
    var config = new DataManager();
    config.Load();
    return config;
}

internal sealed record Result(TimeSpan Time, long Bytes, bool Finished)
{
    public double BytesPerSecond => Bytes / Time.TotalSeconds;
}

internal sealed record Stored(long Files, long Bytes, bool Finished);

internal sealed record EngineVersion(string? Redirect, Dictionary<string, EnginePlatform> Platforms);

internal sealed record EnginePlatform(string Url);
