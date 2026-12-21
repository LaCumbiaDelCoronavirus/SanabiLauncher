using Serilog;

namespace SS14.Launcher;

/// <summary>
///     Permanently disabled HTTP diagnostics stub.
/// </summary>
/// <remarks>
///     The old self-test created its own standalone <c>HttpClient</c>/<c>Socket</c> instances and sent extra
///         requests to hardcoded hosts whenever auth had a network error. That bypassed the launcher proxy gate
///         (leaking direct connections while a proxy profile was active/failed) and omitted the launcher's fixed
///         identity headers. Never re-enable a standalone network path here; all launcher traffic must go through
///         <c>SanabiProxyHttp.CreateHttpClient</c>.
/// </remarks>
internal static class HttpSelfTest
{
    public static void StartSelfTest()
    {
        Log.Warning("HTTP self-test is permanently disabled: it used standalone clients that bypassed the proxy gate and launcher identity headers.");
    }
}
