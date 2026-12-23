#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;
using Serilog;

namespace SS14.Launcher.Models;

/// <summary>
///     Retries a request to one of our own hosts after brief network trouble. Never use it for SS14 infrastructure
///         (hub, auth, game servers), where the extra requests would set the launcher apart from the vanilla one.
/// </summary>
internal static class SanabiRetry
{
    // One wait before each further attempt.
    private static readonly TimeSpan[] Waits = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];

    /// <summary>
    ///     Runs <paramref name="attempt"/> up to three times. A failure that another attempt can't fix, or the last
    ///         attempt's failure, is thrown to the caller.
    /// </summary>
    /// <param name="attempt">One complete attempt, with its own timeout and buffers.</param>
    /// <param name="wait">Waits between attempts, <see cref="Task.Delay(TimeSpan)"/> by default.</param>
    public static async Task<T> RunAsync<T>(Func<Task<T>> attempt, Func<TimeSpan, Task>? wait = null)
    {
        wait ??= Task.Delay;

        for (var failures = 0; ; failures++)
        {
            try
            {
                return await attempt().ConfigureAwait(false);
            }
            catch (Exception e) when (failures < Waits.Length && IsTransient(e))
            {
                Log.Warning(e, "Request failed, retrying in {Wait}", Waits[failures]);
                await wait(Waits[failures]).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransient(Exception e)
    {
        return e switch
        {
            HttpRequestException { StatusCode: { } status } =>
                status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500,
            // UrlFallbackSet wraps what its URLs threw. It's empty if they were all cancelled, by our own timeout.
            AggregateException aggregate => aggregate.InnerExceptions.All(IsTransient),
            HttpRequestException or IOException or SocketException or TimeoutException or OperationCanceledException => true,
            _ => false,
        };
    }
}
