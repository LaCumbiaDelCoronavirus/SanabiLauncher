#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SS14.Launcher.Tests;

/// <summary>
///     Answers requests from a delegate and records them, so tests can assert exactly what the launcher sends.
///         No request leaves the process.
/// </summary>
public sealed class SanabiRecordingHttpHandler(
    Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    private readonly ConcurrentQueue<Request> _requests = new();

    /// <summary>
    ///     Every request so far, oldest first.
    /// </summary>
    public IReadOnlyList<Request> Requests => _requests.ToArray();

    public SanabiRecordingHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : this((request, _) => Task.FromResult(respond(request)))
    {
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK)
        => new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(", ", h.Value),
            StringComparer.OrdinalIgnoreCase);
        _requests.Enqueue(new Request(request.Method, request.RequestUri!, headers));

        return respond(request, cancel);
    }

    public sealed record Request(HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers);
}
