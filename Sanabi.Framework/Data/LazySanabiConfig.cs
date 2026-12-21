namespace Sanabi.Framework.Data;

/// <summary>
///     Lazy way of transferring data in same process.
/// </summary>
public static class LazySanabiConfig
{
    // For launcher process
    // Server-ping flags were permanently removed with the ping feature: the launcher must never probe game
    // servers before connecting (see ServerStatusData). Do not re-add them here.

    /// <summary>
    ///     Whether a proxy profile is in use. The display-only host DNS lookup can't go through a proxy, so it is
    ///         skipped while this is set rather than reveal the real address to the server. (Server pings are
    ///         permanently disabled regardless of proxy state.)
    /// </summary>
    public static volatile bool ProxyActive;

    // For loader/game process
    public static string RobustClientExecutable = string.Empty;
}
