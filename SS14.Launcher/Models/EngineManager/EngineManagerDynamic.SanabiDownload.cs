using System;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using SS14.Launcher.Models.SanabiDownload;

namespace SS14.Launcher.Models.EngineManager;

public sealed partial class EngineManagerDynamic
{
    private SanabiDownloadSession _session = new();
    private int _downloadConnections = 1;
    private volatile bool _updateRunning;

    /// <summary>
    ///     Makes downloads from here on part of <paramref name="session"/>. Until the result is disposed, files in the
    ///         download directory are considered in use.
    /// </summary>
    public IDisposable UseDownloadSession(SanabiDownloadSession session, int connections)
    {
        _session = session;
        _downloadConnections = connections;
        _updateRunning = true;
        return Disposable.Create(() => _updateRunning = false);
    }

    private async Task<string> DownloadBuildAsync(
        string url,
        string? sha256,
        Helpers.DownloadProgressCallback? progress,
        CancellationToken cancel)
    {
        var downloader = new SanabiFileDownloader(_http, _session, LauncherPaths.SanabiDownloadsPath, _downloadConnections);

        return await Task.Run(
            () => downloader.DownloadAsync(ConfigConstants.GetRobustBuildMirrors(url), sha256, progress, cancel),
            CancellationToken.None);
    }
}
