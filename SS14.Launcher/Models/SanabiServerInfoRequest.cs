using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SS14.Launcher.Models;

/// <summary>
///     Asks a game server for its connection info when the user connects to it.
/// </summary>
internal static class SanabiServerInfoRequest
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <param name="timeout">For the whole request, response body included.</param>
    /// <exception cref="HttpRequestException">Also thrown if the request timed out.</exception>
    public static async Task<ServerInfo> FetchAsync(
        HttpClient http,
        Uri address,
        CancellationToken cancel,
        TimeSpan? timeout = null)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeoutSource.CancelAfter(timeout ?? DefaultTimeout);

        try
        {
            // Footprint: a failed request is not retried, so one lost packet too many fails the connection attempt. Vanilla
            // sends exactly one, and a server would recognise us by the repeats. The user has to connect again.
            return await http.GetFromJsonAsync<ServerInfo>(address, timeoutSource.Token) ?? throw new InvalidDataException();
        }
        catch (OperationCanceledException e) when (!cancel.IsCancellationRequested)
        {
            throw new HttpRequestException("The server didn't respond in time", e);
        }
    }
}
