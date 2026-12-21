using System;
using System.Net.Http.Headers;

namespace SS14.Launcher;

public static class LauncherVersion
{
    public const string Name = "SS14.Launcher";

    /// <summary>
    ///     The version the upstream space-wizards launcher reports over the network. This must match
    ///         <c>&lt;Version&gt;</c> in upstream's <c>Launcher.props</c> (and our loaded/loader assembly stamp),
    ///         never the fork's own <see cref="Version"/>: HTTP requests go to game servers before the game
    ///         connects, so the User-Agent is an easy fork tell otherwise.
    /// </summary>
    public static readonly Version PublicVersion = new(0, 40, 4, 0);

    /// <summary>
    ///     The fork's own version. Used for UI/update checks/local diagnostics, never sent to game servers.
    /// </summary>
    public static Version? Version => typeof(LauncherVersion).Assembly.GetName().Version;

    public static ProductInfoHeaderValue CreateUserAgentHeader()
        => new(Name, PublicVersion.ToString());
}
