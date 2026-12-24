using System;

namespace SS14.Launcher.Models.SanabiDownload;

/// <summary>
///     Tells whether a build's content comes from the game server itself, which must see the same requests as from the
///         vanilla launcher, or from somewhere else.
/// </summary>
internal static class SanabiContentSource
{
    public static bool ServesOwnBlobs(ServerBuildInformation build)
        => build.Acz || IsServerHost(build, build.ManifestDownloadUrl) || HasPath(build.ManifestUrl, "/manifest.txt");

    public static bool ServesOwnZip(ServerBuildInformation build)
        => build.Acz || IsServerHost(build, build.DownloadUrl) || HasPath(build.DownloadUrl, "/client.zip");

    private static bool IsServerHost(ServerBuildInformation build, string? url)
        => build.ServerHost != null
           && Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && uri.Host.Equals(build.ServerHost, StringComparison.OrdinalIgnoreCase);

    // The paths game servers use. Content bundles and replays only have the URLs, not the server's address.
    private static bool HasPath(string? url, string path)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && uri.AbsolutePath.EndsWith(path, StringComparison.OrdinalIgnoreCase);
}
