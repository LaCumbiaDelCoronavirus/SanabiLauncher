using JetBrains.Annotations;
using SS14.Common.Data.CVars;

namespace Sanabi.Framework.Data;

/// <summary>
///     Contains definitions for all SanabiLauncher-specific configuration values.
/// </summary>
[UsedImplicitly]
public static partial class SanabiCVars
{
    /// <summary>
    ///     Include "SS14-Launcher-Fingerprint" and this launcher's fingerprint, in
    ///         DefaultRequestHeaders for *every* single HTTP query we make?
    ///
    ///     This may be a detection vector.
    /// </summary>
    public static readonly CVarDef<bool> PassFingerprint = CVarDef.Create("PassFingerprint", true);

    /// <summary>
    ///     Generates a random value for "SS14-Launcher-Fingerprint" to be used for the duration of every launch.
    ///         Original fingerprint is still saved and will be used when this CVar is turned
    ///         off.
    ///
    ///     Not passed if <see cref="PassFingerprint"/> is off.
    /// </summary>
    public static readonly CVarDef<bool> PassSpoofedFingerprint = CVarDef.Create("SpoofFingerprint", false);

    /// <summary>
    ///     Willingly (opt-in) send your (optionally spoofed) HWID to server?
    /// </summary>
    public static readonly CVarDef<bool> AllowHwid = CVarDef.Create("AllowHwid", true);

    /// <summary>
    ///     Run the game in a sandbox of the operating system, without access to the user's files or network? Only on
    ///         Linux. The game isn't started at all if that fails. See <c>SanabiGameSandbox</c> in the launcher.
    /// </summary>
    public static readonly CVarDef<bool> SandboxGame = CVarDef.Create("SandboxGame", false);

    /// <summary>
    ///     Should the launcher start on the login menu
    ///         (where no external API has yet been queried) or on the homepage
    ///         (where hub API is likely to be queried)? Turning this on can help against detection
    ///         if you know what you are doing.
    ///
    ///     This is intended to work like this regardless of if the launcher is starting
    ///         logged in or not.
    /// </summary>
    public static readonly CVarDef<bool> StartOnLoginMenu = CVarDef.Create("StartOnLoginMenu", false);

    /// <summary>
    ///     If true, disables transitioning images and homepage will be rendered in acrylic blur.
    /// </summary>
    public static readonly CVarDef<bool> FancyBackground = CVarDef.Create("FancyBackground", true); // Geg

    /// <summary>
    ///     If true, connecting to a server (and downloading its content) starts in the background, shown as a
    ///         banner above the header instead of the connecting overlay. The overlay still pops up whenever it
    ///         needs the user (errors, the privacy policy prompt).
    ///
    ///     Not exposed in the UI yet.
    /// </summary>
    public static readonly CVarDef<bool> ConnectInBackground = CVarDef.Create("ConnectInBackground", true);

    /// <summary>
    ///     Download over as many connections as is sensible, and hold back the launcher's other traffic meanwhile.
    ///         When off, downloads use fewer connections, leaving more bandwidth to everything else. Takes effect from
    ///         the next download.
    /// </summary>
    public static readonly CVarDef<bool> PrioritiseDownloads = CVarDef.Create("PrioritiseDownloads", true);

    /// <summary>
    ///     If false, "Refresh all account tokens" is disabled. It contacts the auth servers for every account at once,
    ///         which can link them to each other.
    /// </summary>
    public static readonly CVarDef<bool> AllowRefreshAllTokens = CVarDef.Create("AllowRefreshAllTokens", true);

    /// <summary>
    ///     In hub settings, do we use the hub(s) that the launcher uses
    ///         as default?
    ///
    ///     This setting exists so that you can willingly enable/disable
    ///         the default hub(s) and not need to remember it's URL,
    ///         opposed to outright removing the default hub and requiring
    ///         the user to have it manually listed as a hub.
    /// </summary>
    public static readonly CVarDef<bool> EnableStockHub = CVarDef.Create("EnableStockHub", true);

    /// <summary>
    ///     Ask the third-party hubs that come with the launcher for servers too? The vanilla launcher never contacts them.
    /// </summary>
    public static readonly CVarDef<bool> EnableCommunityHubs = CVarDef.Create("EnableCommunityHubs", false);

    /// <summary>
    ///     Scrub network/identity details (server + hub addresses, resolved hosts, the launcher fingerprint, login
    ///         identifiers) out of the persistent launcher log on disk — the file a user is most likely to hand to
    ///         someone for support. The user's home directory is always collapsed to <c>~</c> regardless of this
    ///         setting (that only strips the OS username and never hides a path's structure), so turning this off
    ///         restores addresses/fingerprints but still never leaks the username. Leave on unless you are debugging
    ///         a connection problem where the real addresses matter. Launcher-UI-process only; never sent to the game.
    /// </summary>
    public static readonly CVarDef<bool> RedactLauncherLogs = CVarDef.Create("RedactLauncherLogs", true);

    /// <summary>
    ///     Deliberately issue, at startup, the requests the vanilla upstream launcher issues but that the fork
    ///         otherwise would not (chiefly upstream's <c>launcher-data.cdn.spacestation14.com/info.json</c> — every
    ///         other endpoint already matches upstream). The responses are discarded; the point is purely that an
    ///         on-path observer can't flag the fork by a <i>missing</i> vanilla request. Goes through the shared
    ///         proxy-gated HttpClient like all other launcher traffic. Opt-out: turning this off is marginally more
    ///         private (one fewer request) but makes the launcher's request pattern diverge from vanilla.
    ///         Launcher-UI-process only.
    /// </summary>
    public static readonly CVarDef<bool> MimicUpstreamRequests = CVarDef.Create("MimicUpstreamRequests", true);

    /// <summary>
    ///     Set once the user has seen the first-launch privacy notice, so it is shown exactly once. Launcher-UI
    ///         state only; never sent to the game.
    /// </summary>
    public static readonly CVarDef<bool> PrivacyNoticeAcknowledged = CVarDef.Create("PrivacyNoticeAcknowledged", false);

    // Server-ping settings (PingServers / RandomiseServerPingQueryDelay) were PERMANENTLY REMOVED, not merely
    // disabled: launcher-side ICMP/probe traffic to game servers before connecting is a detection vector.
    // See SS14.Launcher.Models.ServerStatus.ServerStatusData for the full rationale. Do not add a toggle back.
}
