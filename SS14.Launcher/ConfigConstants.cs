using System;
using System.Linq;
using SS14.Launcher.Utility;

namespace SS14.Launcher;

public static class ConfigConstants
{
    public const string CurrentLauncherVersion = "v2.21.22";
    public static readonly bool DoVersionCheck = true;

    // Refresh login tokens if they're within <this much> of expiry.
    public static readonly TimeSpan TokenRefreshThreshold = TimeSpan.FromDays(15);

    // If the user leaves the launcher running for absolute ages, this is how often we'll update his login tokens.
    public static readonly TimeSpan TokenRefreshInterval = TimeSpan.FromDays(7);

    // The amount of time before a server is considered timed out for status checks.
    public static readonly TimeSpan ServerStatusTimeout = TimeSpan.FromSeconds(5);

    // Check the command queue this often.
    public static readonly TimeSpan CommandQueueCheckInterval = TimeSpan.FromSeconds(1);

    public const string LauncherFingerprintKey = "SS14-Launcher-Fingerprint";

    public const string LauncherCommandsNamedPipeName = "SS14.Launcher.CommandPipe";
    // Amount of time to wait before the launcher decides to ignore named pipes entirely to keep the rest of the launcher functional.
    public const int LauncherCommandsNamedPipeTimeout = 150;
    // Amount of time to wait to let a redialling client properly die
    public const int LauncherCommandsRedialWaitTimeout = 1000;

    private static readonly UrlFallbackSetStats StatsHubInfra = new(2);

    /// <summary>
    ///     DEFAULT auth URL
    /// </summary>
    public static readonly UrlFallbackSet AuthUrl = new(["https://auth.spacestation14.com/", "https://auth.fallback.spacestation14.com/"], StatsHubInfra);

    /// <summary>
    ///     Base wizden hub URL(s).
    /// </summary>
    public static readonly UrlFallbackSet[] DefaultHubUrls = [new(["https://hub.spacestation14.com/", "https://hub.fallback.spacestation14.com/"], StatsHubInfra)];

    /// <summary>
    ///     The main address of each of <see cref="DefaultHubUrls"/>, which identifies the hub everywhere else.
    /// </summary>
    public static readonly Uri[] OfficialHubUrls = [..DefaultHubUrls.Select(hub => new Uri(hub.Urls[0]))];

    /// <summary>
    ///     Third-party hubs. Off by default, see <see cref="Models.ServerStatus.SanabiBuiltInHubs"/>.
    /// </summary>
    public static readonly Uri[] CommunityHubUrls =
    [
        new("https://hub.simplestation.org/"),
        new("https://hub.singularity14.co.uk/"),
        new("https://cdn.spacestationmultiverse.com/hub/"),
    ];

    public const string DiscordUrl = "https://discord.gg/JgRv8UxC7w/";
    public const string AccountBaseUrl = "https://account.spacestation14.com/Identity/Account/";
    public const string AccountManagementUrl = $"{AccountBaseUrl}Manage";
    public const string AccountRegisterUrl = $"{AccountBaseUrl}Register";
    public const string AccountResendConfirmationUrl = $"{AccountBaseUrl}ResendEmailConfirmation";
    public const string AccountForgotPasswordUrl = $"{AccountBaseUrl}ForgotPassword";
    public const string WebsiteUrl = "https://www.youtube.com/channel/UCwB76KkLHF8Na3MhUeWyPgw";
    public const string DownloadUrl = "https://github.com/LaCumbiaDelCoronavirus/SanabiLauncher/releases/";
    public const string NewsFeedUrl = "https://spacestation14.com/post/index.xml";
    public const string TranslateUrl = "https://docs.spacestation14.com/en/general-development/contributing-translations.html";

    private static readonly UrlFallbackSet RobustBuildsBaseUrl = new([
        "https://robust-builds.cdn.spacestation14.com/",
        "https://robust-builds.fallback.cdn.spacestation14.com/"
    ]);

    public static readonly UrlFallbackSet RobustBuildsManifest = RobustBuildsBaseUrl + "manifest.json";
    public static readonly UrlFallbackSet RobustModulesManifest = RobustBuildsBaseUrl + "modules.json";

    // How long to keep cached copies of Robust manifests.
    // TODO: Take this from Cache-Control header responses instead.
    public static readonly TimeSpan RobustManifestCacheTime = TimeSpan.FromMinutes(15);

    // Fetched once at startup, mirroring upstream's own launcher-info fetch (upstream hits
    //     central.spacestation14.io). Self-hosted on a game-infrastructure domain so the request blends with
    //     ordinary launcher traffic instead of standing out (the way a pastebin.com hit would) to an on-path
    //     observer, and it always goes through the shared proxy-gated HttpClient. Overridable via
    //     SS14_LAUNCHER_OVERRIDE_LAUNCHER_INFO (see GetLauncherInfoUrl) for anyone who wants to point it at their
    //     own mirror.
    public static readonly UrlFallbackSet UrlLauncherInfo = GetLauncherInfoUrl();

    private static UrlFallbackSet GetLauncherInfoUrl()
    {
        var envOverride = Environment.GetEnvironmentVariable("SS14_LAUNCHER_OVERRIDE_LAUNCHER_INFO");
        if (!string.IsNullOrEmpty(envOverride))
            return new UrlFallbackSet([envOverride]);

        return new UrlFallbackSet(["https://game.klovnstation.org/sanabi/launcher-info.json"]);
    }

    /// <summary>
    ///     The manifests only name the main CDN, but the fallback one has the same files.
    /// </summary>
    public static string[] GetRobustBuildMirrors(string url)
    {
        var baseUrl = RobustBuildsBaseUrl.Urls.FirstOrDefault(url.StartsWith);
        if (baseUrl == null)
            return [url];

        return [url, ..RobustBuildsBaseUrl.Urls.Where(other => other != baseUrl).Select(other => other + url[baseUrl.Length..])];
    }

    public const string FallbackUsername = "CombatBot";

    static ConfigConstants()
    {
        var envVarAuthUrl = Environment.GetEnvironmentVariable("SS14_LAUNCHER_OVERRIDE_AUTH");
        if (!string.IsNullOrEmpty(envVarAuthUrl))
            AuthUrl = new UrlFallbackSet([envVarAuthUrl]);
    }
}
