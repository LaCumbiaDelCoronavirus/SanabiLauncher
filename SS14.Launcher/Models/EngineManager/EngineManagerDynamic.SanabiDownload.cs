using System;
using System.Threading;
using System.Threading.Tasks;
using SS14.Launcher.Models.SanabiDownload;

namespace SS14.Launcher.Models.EngineManager;

public sealed partial class EngineManagerDynamic
{
    private SanabiDownloadSession _session = new();
    private int _downloadConnections = 1;

    /// <summary>
    ///     Makes downloads from here on part of <paramref name="session"/>.
    /// </summary>
    public void UseDownloadSession(SanabiDownloadSession session, int connections)
    {
        _session = session;
        _downloadConnections = connections;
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
