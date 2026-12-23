#nullable enable
using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using SS14.Launcher.Models.SanabiDownload;

namespace SS14.Launcher.Models;

/// <summary>
///     Fetches the image below the changelog into memory. Its URL comes from the launcher info, so neither its size
///         nor the server's behaviour can be taken on trust.
/// </summary>
internal static class SanabiChangelogMediaDownload
{
    public const int MaxBytes = 16 * 1024 * 1024;

    public static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     Downloads the image, trying again after network trouble (see <see cref="SanabiRetry"/>).
    /// </summary>
    /// <exception cref="InvalidDataException">The image is larger than <paramref name="maxBytes"/>.</exception>
    /// <exception cref="TimeoutException">The server stopped sending, on the last attempt too.</exception>
    public static Task<MemoryStream> DownloadAsync(
        HttpClient http,
        Uri uri,
        int maxBytes,
        TimeSpan stallTimeout,
        Func<TimeSpan, Task>? wait = null)
    {
        return SanabiRetry.RunAsync(() => AttemptAsync(http, uri, maxBytes, stallTimeout), wait: wait);
    }

    private static async Task<MemoryStream> AttemptAsync(HttpClient http, Uri uri, int maxBytes, TimeSpan stallTimeout)
    {
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength > maxBytes)
            throw new InvalidDataException("Changelog media is too large.");

        var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        await using var guarded = new SanabiStallGuardStream(body, stallTimeout, _ => { });

        return await ReadCappedAsync(guarded, maxBytes).ConfigureAwait(false);
    }

    private static async Task<MemoryStream> ReadCappedAsync(Stream source, int maxBytes)
    {
        var result = new MemoryStream();
        var buffer = new byte[81920];
        int read;

        while ((read = await source.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            if (result.Length + read > maxBytes)
                throw new InvalidDataException("Changelog media is too large.");

            result.Write(buffer, 0, read);
        }

        result.Position = 0;
        return result;
    }
}
