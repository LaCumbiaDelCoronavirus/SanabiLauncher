namespace Sanabi.Framework.Data;

/// <summary>
///     Global variables for Sanabi-exclusive content
/// </summary>
public static class SanabiGlobal
{
    // Server-ping constants (attempt counts and intervals) were REMOVED along with the ping feature. The
    // launcher must never ping or probe game servers before connecting: those probes are a launcher-only
    // detection vector (see SS14.Launcher.Models.ServerStatus.ServerStatusData). Do not re-add them.

    // Do not indent
    public const string FallbackLauncherInfoData = """
{
  "messages": {
    "en-US": [
      "rnd_krik2.ogg [your launcher didn't load properly btw]"
    ]
  },
  "allowedVersions": [
    "ERROR"
  ],
  "changelog": [],
  "changelogMediaUrl": ""
}
""";

    /// <summary>
    ///     Where proxy health probes open their test tunnel to. The auth server, since the launcher talks to it
    ///         anyway; the probe only connects and never sends anything through.
    /// </summary>
    public const string ProxyProbeHost = "auth.spacestation14.com";

    public const int ProxyProbePort = 443;

    /// <summary>
    ///     How long one proxy probe may take before the proxy counts as not working.
    /// </summary>
    public static readonly TimeSpan ProxyProbeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     How often a working proxy profile is re-probed.
    /// </summary>
    public static readonly TimeSpan ProxyHealthyRecheckInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    ///     How often a failing proxy profile is re-probed, i.e. how quickly connections unblock once it recovers.
    /// </summary>
    public static readonly TimeSpan ProxyFailedRecheckInterval = TimeSpan.FromSeconds(5);
}
