using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using DynamicData;
using ReactiveUI;
using Sanabi.Framework.Data;
using Sanabi.Framework.Game.Patches;
using Sanabi.Framework.Proxy;
using Serilog;
using Splat;
using SS14.Launcher.Api;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.EngineManager;
using SS14.Launcher.Models.Logins;
using SS14.Launcher.Models.SanabiCrash;
using SS14.Launcher.Models.SanabiProxy;
using SS14.Launcher.Utility;

namespace SS14.Launcher.Models;

/// <summary>
/// Responsible for actually launching the game.
/// Either by connecting to a game server, or by launching a local content bundle.
/// </summary>
public partial class Connector : ReactiveObject
{
    private readonly Updater _updater;
    private readonly DataManager _cfg;
    private readonly LoginManager _loginManager;
    private readonly IEngineManager _engineManager;
    private readonly SanabiProxyManager _proxyManager;

    private ConnectionStatus _status = ConnectionStatus.None;
    private bool _clientExitedBadly;
    private string? _crashReport;
    private readonly HttpClient _http;

    private TaskCompletionSource<PrivacyPolicyAcceptResult>? _acceptPrivacyPolicyTcs;
    private ServerPrivacyPolicyInfo? _serverPrivacyPolicyInfo;
    private bool _privacyPolicyDifferentVersion;

    public Connector()
    {
        _updater = Locator.Current.GetRequiredService<Updater>();
        _cfg = Locator.Current.GetRequiredService<DataManager>();
        _loginManager = Locator.Current.GetRequiredService<LoginManager>();
        _engineManager = Locator.Current.GetRequiredService<IEngineManager>();
        _proxyManager = Locator.Current.GetRequiredService<SanabiProxyManager>();
        _http = Locator.Current.GetRequiredService<HttpClient>();
    }

    public ConnectionStatus Status
    {
        get => _status;
        private set => this.RaiseAndSetIfChanged(ref _status, value);
    }

    public bool ClientExitedBadly
    {
        get => _clientExitedBadly;
        private set => this.RaiseAndSetIfChanged(ref _clientExitedBadly, value);
    }

    /// <summary>
    ///     The full report on a failed launch or crash, including anything the client sent over IPC
    ///         before exiting. Null if nothing went wrong.
    /// </summary>
    public string? CrashReport
    {
        get => _crashReport;
        private set => this.RaiseAndSetIfChanged(ref _crashReport, value);
    }

    public ServerPrivacyPolicyInfo? PrivacyPolicyInfo => _serverPrivacyPolicyInfo;
    public bool PrivacyPolicyDifferentVersion
    {
        get => _privacyPolicyDifferentVersion;
        private set => this.RaiseAndSetIfChanged(ref _privacyPolicyDifferentVersion, value);
    }

    public async void Connect(string address, CancellationToken cancel = default)
    {
        try
        {
            await ConnectInternalAsync(address, cancel);
        }
        catch (ConnectException e)
        {
            Log.Error(e, "Failed to connect: {status}", e.Status);
            Status = e.Status;
        }
        catch (OperationCanceledException e)
        {
            Log.Information(e, "Cancelled connect");
            Status = ConnectionStatus.Cancelled;
        }
        catch (Exception e)
        {
            // This is async void, an unhandled exception here would take down the whole launcher.
            Log.Error(e, "Unexpected exception while connecting");
            Status = ConnectionStatus.ConnectionFailed;
        }
        finally
        {
            Cleanup();
        }
    }

    public async void LaunchContentBundle(IStorageFile file, CancellationToken cancel = default)
    {
        Log.Information("Launching content bundle: {FileName}", file.Path);

        try
        {
            await LaunchContentBundleInternal(file, cancel);
        }
        catch (ConnectException e)
        {
            Log.Error(e, "Failed to launch: {status}", e.Status);
            Status = e.Status;
        }
        catch (OperationCanceledException e)
        {
            Log.Information(e, "Cancelled launch");
            Status = ConnectionStatus.Cancelled;
        }
        catch (Exception e)
        {
            Log.Error(e, "Unexpected exception while launching content bundle");
            Status = ConnectionStatus.ConnectionFailed;
        }
        finally
        {
            Cleanup();
        }
    }

    private async Task ConnectInternalAsync(string address, CancellationToken cancel)
    {
        Status = ConnectionStatus.Connecting;

        await EnsureProxyAllowedAsync(cancel);

        var (info, parsedAddr, infoAddr) = await GetServerInfoAsync(_http, address, cancel);

        await HandlePrivacyPolicyAsync(info, cancel);

        // Run update.
        Status = ConnectionStatus.Updating;

        // Must have been set when retrieving build info (inferred to be automatic zipping).
        if (info.BuildInformation == null)
        {
            Log.Error("Server {Address} sent no build information", parsedAddr);
            throw new ConnectException(ConnectionStatus.ConnectionFailed);
        }

        var installation = await RunUpdateAsync(info.BuildInformation, cancel);

        var connectAddress = GetConnectAddress(info, infoAddr);

        await LaunchClientWrap(installation, info, info.BuildInformation, connectAddress, parsedAddr, false, cancel);
    }

    private async Task HandlePrivacyPolicyAsync(ServerInfo info, CancellationToken cancel)
    {
        if (info.PrivacyPolicy == null)
        {
            // Server has no privacy policy configured, nothing to do.
            return;
        }

        var identifier = info.PrivacyPolicy.Identifier;
        var version = info.PrivacyPolicy.Version;

        if (_cfg.HasAcceptedPrivacyPolicy(identifier, out var acceptedVersion))
        {
            if (version == acceptedVersion)
            {
                Log.Debug(
                    "User has previously accepted privacy policy {Identifier} with version {Version}",
                    identifier,
                    acceptedVersion);

                // User has previously accepted privacy policy, update last connected time in DB at least.
                _cfg.UpdateConnectedToPrivacyPolicy(identifier);
                _cfg.CommitConfig();
                return;
            }
            else
            {
                Log.Debug("User previously accepted privacy policy but version has changed!");
                PrivacyPolicyDifferentVersion = true;
            }
        }

        // Ask user for privacy policy acceptance by waiting here.
        Log.Debug("Prompting user for privacy policy acceptance: {Identifer} version {Version}", identifier, version);
        _serverPrivacyPolicyInfo = info.PrivacyPolicy;
        _acceptPrivacyPolicyTcs = new TaskCompletionSource<PrivacyPolicyAcceptResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        Status = ConnectionStatus.AwaitingPrivacyPolicyAcceptance;
        var result = await _acceptPrivacyPolicyTcs.Task.WaitAsync(cancel);

        if (result == PrivacyPolicyAcceptResult.Accepted)
        {
            // Yippee they're ok with it.
            Log.Debug("User accepted privacy policy");
            _cfg.AcceptPrivacyPolicy(identifier, version);
            _cfg.CommitConfig();
            return;
        }

        // They're not ok with it. Just throw cancellation so the code cleans up I guess.
        // We could just have the connection screen treat "deny" as a cancellation op directly,
        // but that would make the logs less clear.
        Log.Information("User denied privacy policy, cancelling connection attempt!");
        throw new OperationCanceledException();
    }

    public void ConfirmPrivacyPolicy(PrivacyPolicyAcceptResult result)
    {
        if (_acceptPrivacyPolicyTcs == null)
        {
            Log.Error("_acceptPrivacyPolicyTcs is null???");
            return;
        }

        // A second click before the overlay closes must not throw.
        _acceptPrivacyPolicyTcs.TrySetResult(result);
    }

    private void Cleanup()
    {
        _serverPrivacyPolicyInfo = null;
        _acceptPrivacyPolicyTcs = null;
        PrivacyPolicyDifferentVersion = default;
    }

    private async Task LaunchContentBundleInternal(IStorageFile file, CancellationToken cancel)
    {
        await EnsureProxyAllowedAsync(cancel);

        Status = ConnectionStatus.Updating;

        ContentLaunchInfo installation;
        await using (var zipStream = await file.OpenReadAsync())
        {
            var zipHash = await Task.Run(() => Updater.HashFileSha256(zipStream), cancel);

            zipStream.Seek(0, SeekOrigin.Begin);

            using var zipFile = new ZipArchive(zipStream, ZipArchiveMode.Read);

            var metadataJson = zipFile.GetEntry("rt_content_bundle.json");
            if (metadataJson == null)
            {
                Log.Error("Zip file did not contain rt_content_bundle.json");
                throw new ConnectException(ConnectionStatus.NotAContentBundle);
            }

            ContentBundleMetadata? metadata;
            using (var metadataStream = metadataJson.Open())
            {
                metadata = JsonSerializer.Deserialize<ContentBundleMetadata>(metadataStream);
            }

            if (metadata == null)
            {
                Log.Error("rt_content_bundle.json deserialized as null");
                throw new ConnectException(ConnectionStatus.NotAContentBundle);
            }

            Log.Debug("Loaded metadata for content bundle, continuing with launch");

            //
            // Big comment time
            //
            // Originally, I wanted to implement content bundles by not touching the Content DB at all.
            // (At least, if you're not using a base build)
            // The loader would open the zip file directly and provide the engine with both files simultaneously.
            //
            // That all kinda fell apart when I realized that manifest.yml has to be interpreted by the launcher.
            // And then also stuff like dependent engine versions have to be tracked and all that.
            // So, instead we merge the provided content bundle into the Content DB and start the game as normal.
            //
            // I don't like this solution much, as content bundles for SS14 replays will be quite bug (150+ MB).
            // It's a lot of data that needs to get uselessly shoved between the Content DB.
            //
            // In the future, a "hybrid" mode may be best:
            // The launcher will create a new version in the Content DB that contains just the manifest.yml.
            // (or base build data overlaid if necessary)
            // The loader would still be in charge of transparently merging in the zip file at runtime.

            //
            // EXCEPT!
            // SS14 replays, the biggest files, don't have a manifest.yml! So that above comment is all for naught!
            // We only ingest into the ContentDB if there isn't a manifest.yml and there *is* a base build.
            // Why this set of requirements? ...because it's the least intrusive to make SS14 replays better.
            // Also, we need to actually be able to access the zip as a path to give it to the launcher.
            //
            if (zipFile.GetEntry("manifest.yml") is null
                && metadata.BaseBuild is not null
                && file.TryGetLocalPath() is { } localPath)
            {
                installation = await RunUpdateAsync(metadata.GetBaseBuildInformation(), cancel);
                installation = installation with { OverlayZip = localPath };
            }
            else
            {
                installation = await InstallContentBundleAsync(zipFile, zipHash, metadata, cancel);
            }

            if (metadata.ServerGC == true)
                installation = installation with { ServerGC = true };
        }

        Log.Debug("Launching client");

        // I originally wanted to pass through build info,
        // but then realized I'd need to pipe the entries in the SQLite DB ("AnonymousContentBundle") up and ehhhhhhhhhhhhhhhhhhhhhhhhhhhhhhh.
        await LaunchClientWrap(installation, null, null, null, null, true, cancel);
    }

    private async Task LaunchClientWrap(
        ContentLaunchInfo launchInfo,
        ServerInfo? info = null,
        ServerBuildInformation? buildInfo = null,
        Uri? connectAddress = null,
        Uri? parsedAddr = null,
        bool contentBundle = false,
        CancellationToken cancel = default)
    {
        Status = ConnectionStatus.StartingClient;

        // Checked again: the update before this can take long enough for the proxy to have gone down.
        await EnsureProxyAllowedAsync(cancel);

        // Captured once, so the relay and the game's own HTTP proxy can't disagree if the user switches
        // profiles mid-launch.
        var gameProxy = _proxyManager.ActiveProfile?.Game;
        await using var relay = gameProxy != null && connectAddress != null
            ? await StartGameRelayAsync(gameProxy, connectAddress, cancel)
            : null;

        var serverAddress = connectAddress;
        if (relay != null)
        {
            // The game only ever learns the relay's loopback address, so it has no direct route to the server.
            connectAddress = new UriBuilder("udp", relay.LocalEndPoint.Address.ToString(), relay.LocalEndPoint.Port).Uri;
        }

        var account = _loginManager.ActiveAccount?.UserId;
        using var session = new ClientSession();
        if (serverAddress != null && ShouldSandbox(session))
            connectAddress = await session.RouteThroughSandboxAsync(serverAddress, parsedAddr, relay, cancel);

        var clientProc = await ConnectLaunchClient(launchInfo, info, buildInfo, connectAddress, parsedAddr, contentBundle, gameProxy, session);
        SanabiClientFailure? failure = null;
        Task finalizing;

        try
        {
            failure = await WatchClientAsync(clientProc, session, cancel);

            ClientFailure = failure;
            ClientExitedBadly = failure != null;
        }
        finally
        {
            // A crash report is only ever worth waiting on if the client actually failed; otherwise
            // there's nothing that could ever connect to the pipe. This runs even if cancelled above,
            // so a cancelled/killed launch never leaves the crash pipe server dangling and blocking
            // the next launch attempt.
            //
            // Deliberately offloaded via Task.Run, not just fire-and-forget: cancelling a pending
            // pipe-connection wait calls CancellationTokenSource.Cancel(), whose registered-callback
            // Dispose() runs *synchronously on the calling thread/context* and can block for a
            // moment on the OS actually tearing down the pending I/O. That must never delay the UI
            // from reflecting that the client has exited (e.g. on a normal, non-crashing quit, which
            // hits this path every time) - a plain `_ = FinalizeCrashReport(...)` would still run
            // that synchronous prefix inline before yielding.
            var engineVersion = launchInfo.ModuleInfo.SingleOrDefault(x => x.Module == "Robust").Version;
            finalizing = Task.Run(() => FinalizeCrashReport(session, failure, engineVersion));
        }

        Status = ConnectionStatus.ClientExited;

        if (session.SandboxedGame is { } sandboxedGame)
        {
            // The game may also have reported a crash and then closed normally.
            await finalizing;
            sandboxedGame.LauncherNeeded = failure != null || CrashReport != null ||
                                           await RedialFromSandboxAsync(session.Sandbox!, _loginManager, account);
        }
    }

    /// <exception cref="ConnectException">The active proxy profile isn't working.</exception>
    private async Task EnsureProxyAllowedAsync(CancellationToken cancel)
    {
        try
        {
            await _proxyManager.EnsureTrafficAllowedAsync(cancel);
        }
        catch (SanabiProxyBlockedException e)
        {
            throw new ConnectException(ConnectionStatus.ProxyUnavailable, e);
        }
    }

    private async Task<SanabiSocks5UdpRelay> StartGameRelayAsync(SanabiProxyEndpoint gameProxy, Uri connectAddress, CancellationToken cancel)
    {
        var port = connectAddress.Port > 0 ? connectAddress.Port : Global.DefaultServerPort;

        try
        {
            var relay = await SanabiSocks5UdpRelay.StartAsync(gameProxy, connectAddress.IdnHost, port, cancel);
            relay.AssociationLost += _ => _proxyManager.ReportPossibleFailure(gameProxy);

            Log.Information("Game UDP to {Address} is relayed through {Proxy} via {Local}", connectAddress, gameProxy.DisplayString, relay.LocalEndPoint);
            return relay;
        }
        catch (SanabiProxyException e)
        {
            _proxyManager.ReportPossibleFailure(gameProxy);
            throw new ConnectException(ConnectionStatus.ProxyUnavailable, e);
        }
    }

    private async Task<Process?> ConnectLaunchClient(ContentLaunchInfo launchInfo,
        ServerInfo? info,
        ServerBuildInformation? serverBuildInformation,
        Uri? connectAddress,
        Uri? parsedAddr,
        bool contentBundle,
        SanabiProxyEndpoint? gameProxy,
        ClientSession session)
    {
        var cVars = new List<(string, string)>();

        if (info != null && info.AuthInformation.Mode != AuthMode.Disabled && _loginManager.ActiveAccount is { } account)
        {
            AccountLoginStatus accStatus;
            try
            {
                accStatus = await _loginManager.UpdateSingleAccountStatus(account);
            }
            catch (Exception e) when (e is AuthApiException or HttpRequestException or TaskCanceledException)
            {
                Log.Error(e, "Failed to update account status before launch");
                throw new ConnectException(ConnectionStatus.ConnectionFailed, e);
            }

            if (accStatus == AccountLoginStatus.Expired)
            {
                // LoginManager.ActiveAccountLoginExpired already sent the user to the re-login screen.
                Log.Error("Account login status is expired");
                throw new ConnectException(ConnectionStatus.LoginExpired);
            }

            cVars.Add(("ROBUST_AUTH_TOKEN", account.LoginInfo.Token.Token));
            cVars.Add(("ROBUST_AUTH_USERID", account.LoginInfo.UserId.ToString()));
            if (info.AuthInformation.PublicKey != null)
                cVars.Add(("ROBUST_AUTH_PUBKEY", info.AuthInformation.PublicKey));

            // Use the auth server the account actually authenticated against, if known.
            var authServer = account.SupportedAuthServers?.FirstOrDefault()?.UrlSet.GetMostSuccessfulUrl()
                             ?? ConfigConstants.AuthUrl.GetMostSuccessfulUrl();
            cVars.Add(("ROBUST_AUTH_SERVER", authServer));
        }

        try
        {
            var compatMode = (_cfg.GetCVar(CVars.CompatMode) && !OperatingSystem.IsMacOS()) || CheckForceCompatMode();

            var args = new List<string>
            {
                // Pass username to launched client.
                // We don't load username from client_config.toml when launched via launcher.
                "--username", _loginManager.ActiveAccount?.Username ?? ConfigConstants.FallbackUsername,

                // GLES2 forcing or using default fallback
                "--cvar", $"display.compat={compatMode}",

                // Tell game we are launcher
                "--cvar", "launch.launcher=true"
            };

            if (contentBundle)
            {
                args.Add("--cvar");
                args.Add("launch.content_bundle=true");
            }

            if (connectAddress != null)
            {
                // We are using the launcher. Don't show main menu etc..
                // Note: --launcher also implied --connect.
                // For this reason, content bundles do not set --launcher.
                args.Add("--launcher");

                args.Add("--connect-address");
                args.Add(connectAddress.ToString());
            }

            if (parsedAddr != null)
            {
                args.Add("--ss14-address");
                args.Add(parsedAddr.ToString());
            }

            // Pass build info to client. Initally added for replays, it is now used for connecting on modern robust CDN versions.
            // If engine_version or manifest_hash is null, the client WILL fail to connect.
            // serverBuildInformation is only null in case of content bundles which shouldn't try to connect to live servers anyways

            BuildCVar("download_url", serverBuildInformation?.DownloadUrl);
            BuildCVar("manifest_url", serverBuildInformation?.ManifestUrl);
            BuildCVar("manifest_download_url", serverBuildInformation?.ManifestDownloadUrl);
            BuildCVar("version", serverBuildInformation?.Version);
            BuildCVar("fork_id", serverBuildInformation?.ForkId);
            BuildCVar("hash", serverBuildInformation?.Hash);
            BuildCVar("manifest_hash", serverBuildInformation?.ManifestHash);
            BuildCVar("engine_version", serverBuildInformation?.EngineVersion);

            void BuildCVar(string name, string? value)
            {
                if (value == null)
                    return;

                args.Add("--cvar");
                args.Add($"build.{name}={value}");
            }

            // Launch client.
            _lastLaunch = new SanabiLaunchRequest(launchInfo, args, cVars, gameProxy, compatMode, contentBundle);
            return await LaunchClient(launchInfo, args, cVars, gameProxy, session);
        }
        catch (Exception e)
        {
            Log.Error(e, "Exception while starting client");
            session.StartException = e;
            return null;
        }
    }

    private static Uri GetConnectAddress(ServerInfo info, Uri infoAddr)
    {
        if (string.IsNullOrEmpty(info.ConnectAddress))
        {
            // No connect address specified, use same address/port as base address.
            return new UriBuilder
            {
                Scheme = "udp",
                Host = infoAddr.Host,
                Port = infoAddr.Port
            }.Uri;
        }

        try
        {
            return new Uri(info.ConnectAddress);
        }
        catch (FormatException e)
        {
            Log.Error(e, "Failed to parse ConnectAddress");
            throw new ConnectException(ConnectionStatus.ConnectionFailed);
        }
    }

    private async Task<ContentLaunchInfo> RunUpdateAsync(ServerBuildInformation info, CancellationToken cancel)
    {
        var installation = await _updater.RunUpdateForLaunchAsync(info, cancel);
        if (installation == null)
        {
            throw new ConnectException(ConnectionStatus.UpdateError);
        }

        return installation;
    }

    private async Task<ContentLaunchInfo> InstallContentBundleAsync(
        ZipArchive archive,
        byte[] zipHash,
        ContentBundleMetadata metadata,
        CancellationToken cancel)
    {
        var installation = await _updater.InstallContentBundleForLaunchAsync(archive, zipHash, metadata, cancel);
        if (installation == null)
        {
            throw new ConnectException(ConnectionStatus.UpdateError);
        }

        return installation;
    }

    internal static async Task<(ServerInfo, Uri, Uri)> GetServerInfoAsync(HttpClient http, string address, CancellationToken cancel)
    {
        if (!UriHelper.TryParseSs14Uri(address, out var parsedAddress))
        {
            Log.Error("Invalid URI in GetServerInfoAsync: {Uri}", address);
            throw new ConnectException(ConnectionStatus.ConnectionFailed);
        }

        // Fetch server connect info.
        var infoAddr = UriHelper.GetServerInfoAddress(parsedAddress);

        try
        {
            var info = await SanabiServerInfoRequest.FetchAsync(http, infoAddr, cancel);
            if (info.BuildInformation is { } buildInfo && (buildInfo.Acz || string.IsNullOrEmpty(buildInfo.DownloadUrl)))
            {
                var acz = info.BuildInformation.Acz;
                var apiAddress = UriHelper.GetServerApiAddress(parsedAddress);

                // Infer download URL to be self-hosted client address if not supplied
                // (The server may  not know it's own address)
                info.BuildInformation.DownloadUrl = new Uri(apiAddress, "client.zip").ToString();

                if (acz)
                {
                    info.BuildInformation.ManifestUrl = new Uri(apiAddress, "manifest.txt").ToString();
                    info.BuildInformation.ManifestDownloadUrl = new Uri(apiAddress, "download").ToString();
                }
            }

            if (info.BuildInformation != null)
                info.BuildInformation.ServerHost = parsedAddress.Host;

            return (info, parsedAddress, infoAddr);
        }
        catch (Exception e) when (e is JsonException or HttpRequestException or InvalidDataException)
        {
            throw new ConnectException(ConnectionStatus.ConnectionFailed, e);
        }
    }

    public static InstalledEngineModule? GetInstalledModuleForEngineVersion(
        Version engineVersion,
        string moduleName,
        DataManager dataManager)
    {
        return dataManager.EngineModules
            .Where(m => m.Name == moduleName)
            .Select(m => new { Version = Version.Parse(m.Version), m })
            .Where(m => engineVersion >= m.Version)
            .MaxBy(m => m.Version)?.m;
    }

    /// <summary>
    ///     Environment variables the launcher sets on a game process (or that a previous game process may have
    ///         inherited/been redialled with). They must be cleared before applying this launch's values: otherwise
    ///         a redial from an earlier run can leak stale auth/HWID/Harmony/module/module-path settings into the
    ///         next game, affecting whether HWID is sent and what the engine loads.
    /// </summary>
    private static readonly string[] PerLaunchEnvVars =
    [
        // Robust auth config.
        "ROBUST_AUTH_TOKEN",
        "ROBUST_AUTH_USERID",
        "ROBUST_AUTH_PUBKEY",
        "ROBUST_AUTH_SERVER",
        "ROBUST_AUTH_ALLOW_HWID",

        // Launcher/loader config.
        "SS14_LOADER_CONTENT_DB",
        "SS14_LOADER_CONTENT_VERSION",
        "SS14_LOADER_OVERLAY_ZIP",
        "SS14_DISABLE_SIGNING",
        "SS14_LAUNCHER_PATH",
        "SS14_LOG_CLIENT",
        "HARMONY_DEBUG",

        // CoreCLR test/diagnostic tracing (test launches set these).
        "COREHOST_TRACE",
        "COREHOST_TRACE_VERBOSITY",
        "COREHOST_TRACEFILE",

        // .NET config / performance tuning.
        "DOTNET_MULTILEVEL_LOOKUP",
        "DOTNET_TieredPGO",
        "DOTNET_TC_QuickJitForLoops",
        "DOTNET_ReadyToRun",
        "DOTNET_gcServer",
    ];

    private static void ClearPerLaunchEnvironment(ProcessStartInfo startInfo)
    {
        foreach (var name in PerLaunchEnvVars)
            startInfo.EnvironmentVariables.Remove(name);

        // Engine module paths are dynamic (ROBUST_MODULE_<NAME>), so clear them by prefix.
        foreach (var name in startInfo.EnvironmentVariables.Keys.Cast<string>()
                     .Where(name => name.StartsWith("ROBUST_MODULE_", StringComparison.OrdinalIgnoreCase))
                     .ToArray())
        {
            startInfo.EnvironmentVariables.Remove(name);
        }
    }

    private async Task<Process?> LaunchClient(
        ContentLaunchInfo launchInfo,
        IEnumerable<string> extraArgs,
        List<(string, string)> env,
        SanabiProxyEndpoint? gameProxy,
        ClientSession session,
        bool direct = false,
        PatchRunLevel? patchRunLevelOverride = null)
    {
        var pubKey = LauncherPaths.PathPublicKey;
        var engineVersion = launchInfo.ModuleInfo.Single(x => x.Module == "Robust").Version;
        var binPath = _engineManager.GetEnginePath(engineVersion);
        var sig = _engineManager.GetEngineSignature(engineVersion);

        // The updater should have made sure this exists, but it didn't. Grumble grumble...
        if (!File.Exists(binPath))
        {
            Log.Error("Engine archive for version {EngineVersion} is missing: {Path}", engineVersion, binPath);
            throw new FileNotFoundException("The engine archive is missing", binPath);
        }

        var startInfo = await GetLoaderStartInfo(direct);

        // Never inherit stale launcher-managed config from the parent/redial environment; only this launch's
        // values are allowed through (see PerLaunchEnvVars).
        ClearPerLaunchEnvironment(startInfo);

        session.ViaOpen = startInfo.FileName == "open";
        session.Route = session.ViaOpen ? "open" : "direct";

        EnsureExecutable(startInfo.FileName);

        startInfo.ArgumentList.Add(binPath);
        startInfo.ArgumentList.Add(sig);
        startInfo.ArgumentList.Add(pubKey);

        foreach (var (k, v) in env)
        {
            if (v != null)
                startInfo.EnvironmentVariables[k] = v;
        }

        if (_cfg.GetCVar(SanabiCVars.HarmonyDebug))
            EnvVar("HARMONY_DEBUG", "1");

        EnvVar("SS14_LOADER_CONTENT_DB", LauncherPaths.PathContentDb);
        EnvVar("SS14_LOADER_CONTENT_VERSION", launchInfo.Version.ToString());
        EnvVar("SS14_LOADER_OVERLAY_ZIP", launchInfo.OverlayZip);

        // Env vars for engine modules.
        {
            foreach (var (moduleName, moduleVersion) in launchInfo.ModuleInfo)
            {
                if (moduleName == "Robust")
                    continue;

                var modulePath = _engineManager.GetEngineModule(moduleName, moduleVersion);

                var envVar = $"ROBUST_MODULE_{moduleName.ToUpperInvariant().Replace('.', '_')}";
                EnvVar(envVar, modulePath);
            }
        }

        if (_cfg.GetCVar(CVars.DisableSigning))
            EnvVar("SS14_DISABLE_SIGNING", "true");

        EnvVar("SS14_LAUNCHER_PATH", Process.GetCurrentProcess().MainModule!.FileName);

        if (!_cfg.GetCVar(SanabiCVars.AllowHwid))
            startInfo.EnvironmentVariables["ROBUST_AUTH_ALLOW_HWID"] = "0";

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            EnvVar("SS14_LOG_CLIENT", LauncherPaths.PathClientMacLog);
        }

        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;

        // Performance tweaks
        EnvVar("DOTNET_TieredPGO", "1");
        EnvVar("DOTNET_ReadyToRun", "0");

        if (launchInfo.ServerGC)
            EnvVar("DOTNET_gcServer", "1");

        ConfigureMultiWindow(launchInfo, startInfo);

        // DON'T ENABLE THIS THE LOADER USES THE LAUNCHER .NET VERSION ALWAYS SO ROLLFORWARD SHOULDN'T BE SPECIFIED.
        // DON'T KEEP FORGETTING THAT ABOVE LINE LIKE I DID.
        // EnvVar("DOTNET_ROLL_FORWARD", "Major");
        EnvVar("DOTNET_MULTILEVEL_LOOKUP", "0");

        startInfo.UseShellExecute = false;
        startInfo.ArgumentList.AddRange(extraArgs);

        var commandBuilder = new StringBuilder();
        commandBuilder.Append(startInfo.FileName);

        for (var i = 0; i < startInfo.ArgumentList.Count; i++)
        {
            var arg = startInfo.ArgumentList[i];

            commandBuilder.Append($" [{i}] {arg}");
        }

        // On Linux the Steam Overlay conflicts with OpenTK/GLFW on X11 systems with dead keys
        // Unless someone finds a fix in Robust Toolbox, this is the most straightforward hotfix.
        // Changing the environment variable in the loader and thus robust toolbox does not work,
        // presumably because steam overlay injects before that.
        if (Environment.OSVersion.Platform == PlatformID.Unix)
        {
            EnvVar("XMODIFIERS", "@im=none");
        }

        Log.Debug("Launch command: {LaunchCommand}", commandBuilder.ToString());

        if (ShouldSandbox(session))
            gameProxy = await EnterSandboxAsync(startInfo, session, gameProxy);

        StartClientPipes(session, gameProxy, patchRunLevelOverride);

        var process = Process.Start(startInfo);

        if (process != null)
        {
            Log.Debug("Setting up manual-pipe logging for new client with PID {pid}.", process.Id);
            CaptureClientOutput(session, process);
            session.Sandbox?.RegisterClient(process, launchInfo.Version);
        }

        return process;

        void EnvVar(string envVar, string? value)
        {
            if (value != null)
                startInfo.EnvironmentVariables[envVar] = value;
            // Log.Debug("Env: {EnvVar} = {Value}", envVar, value);
        }
    }

    private static void ConfigureMultiWindow(ContentLaunchInfo launchInfo, ProcessStartInfo startInfo)
    {
        // Implemented in private repo for Steam.
    }

    private static void PipeLogOutput(Process process)
    {
        Log.Debug("Piping output for process {pid} straight to logs", process.Id);

        async void DoPipe(TextReader reader)
        {
            while (true)
            {
                var read = await reader.ReadLineAsync();

                if (read == null)
                {
                    Log.Debug("EOF, ending pipe logging for {pid}", process.Id);
                    return;
                }

                Log.Information("piped: {content}", read);
            }
        }

        DoPipe(process.StandardError);
        DoPipe(process.StandardOutput);
    }

    /// <summary>
    ///     Makes sure the file has the user-execute bit on non-Windows platforms,
    ///         as zips built on Windows may have lost it.
    /// </summary>
    private static void EnsureExecutable(string path)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path))
            return;

        try
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & UnixFileMode.UserExecute) == 0)
                File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute);
        }
        catch (Exception e)
        {
            Log.Warning(e, "Failed to ensure execute permission on {Path}", path);
        }
    }

#pragma warning disable 162
    private static async Task<ProcessStartInfo> GetLoaderStartInfo(bool direct = false)
    {
        string basePath;

#if FULL_RELEASE
            const bool release = true;
#else
        const bool release = false;
#endif

        if (release)
        {
            basePath = LauncherPaths.DirLauncherInstall;
            if (OperatingSystem.IsMacOS())
                basePath = Path.Combine(basePath, "..", "..");
            else
                basePath = Path.Combine(basePath, "loader");
        }
        else
        {
#if RELEASE
            const string buildConfiguration = "Release";
#else
            const string buildConfiguration = "Debug";
#endif
            basePath = Path.GetFullPath(Path.Combine(
                LauncherPaths.DirLauncherInstall,
                "..", "..", "..", "..",
                "SS14.Loader", "bin", buildConfiguration, "net10.0"));
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || RuntimeInformation.IsOSPlatform(OSPlatform.FreeBSD))
        {
            return new ProcessStartInfo
            {
                FileName = Path.Combine(basePath, "SS14.Loader")
            };
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return new ProcessStartInfo
            {
                FileName = Path.Combine(basePath, "SS14.Loader.exe"),
            };
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            if (release)
            {
                var appPath = Path.GetFullPath(Path.Combine(basePath, "Space Station 14.app"));
                Log.Debug("Using app bundle: {appPath}", appPath);

                Log.Debug("Clearing quarantine on loader.");

                // Clear the quarantine attribute off the loader to avoid any funny business with failing to start it.
                // This seemed to ONLY BE A PROBLEM if the quarantined file in question
                // is inside a secured location like ~/Desktop is now on Catalina.
                // Fucking stupid since we can clearly just work around it like this...
                // Thank you, Blaisorblade on Ask Different
                // https://apple.stackexchange.com/questions/105155/denied-file-read-access-on-file-i-own-and-have-full-r-w-permissions-on
                var xattr = Process.Start(new ProcessStartInfo
                {
                    FileName = "xattr",
                    // Recursive, as it's the files inside that macOS actually checks.
                    ArgumentList = { "-d", "-r", "com.apple.quarantine", appPath },
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                });

                PipeLogOutput(xattr!);

                await xattr.WaitForExitAsync();

                EnsureExecutable(Path.Combine(appPath, "Contents", "MacOS", "SS14"));

                if (direct)
                    return GetMacDirectStartInfo(appPath);

                // -n: without it, a client that's still running gets focused instead, and this launch's
                // arguments and environment are silently dropped.
                var startInfo = new ProcessStartInfo
                {
                    FileName = "open",
                    ArgumentList = { "-n", appPath }
                };

                if (RuntimeInformation.OSArchitecture != Architecture.X64)
                {
                    // Intel macs may be running unsupported macOS versions without open --arch.
                    // So don't add it. It's not necessary anyways.

                    // Versions before Sonoma also don't have it.
                    // If you're on one of those... uhh.. Why are you running an outdated OS?
                    // But don't add --arch so that people on an outdated OS can still use native Apple Silicon.
                    if (OperatingSystem.IsMacOSVersionAtLeast(14))
                    {
                        startInfo.ArgumentList.Add("--arch");
                        startInfo.ArgumentList.Add(
                            RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x86_64");
                    }
                }

                startInfo.ArgumentList.Add("--args");

                return startInfo;
            }
            else
            {
                return new ProcessStartInfo
                {
                    FileName = Path.Combine(basePath, "SS14.Loader"),
                };
            }
        }

        throw new NotSupportedException("Unsupported platform.");
    }
#pragma warning restore 162

    public enum ConnectionStatus
    {
        None,
        Updating,
        UpdateError,
        Connecting,
        AwaitingPrivacyPolicyAcceptance,
        ConnectionFailed,
        StartingClient,
        ClientRunning,
        ClientExited,
        Cancelled,
        NotAContentBundle,
        ProxyUnavailable,
        LoginExpired
    }

    internal sealed class ConnectException : Exception
    {
        public ConnectionStatus Status { get; }

        public ConnectException(ConnectionStatus status)
        {
            Status = status;
        }

        public ConnectException(ConnectionStatus status, Exception inner)
            : base($"Failed to connect: {status}", inner)
        {
            Status = status;
        }
    }
}

public sealed record ContentBundleMetadata(
    [property: JsonPropertyName("server_gc")]
    bool? ServerGC,
    [property: JsonPropertyName("engine_version")]
    string EngineVersion,
    [property: JsonPropertyName("base_build")]
    ContentBundleBaseBuild? BaseBuild
)
{
    public ServerBuildInformation GetBaseBuildInformation()
    {
        if (BaseBuild == null)
            throw new InvalidOperationException("Metadata must have base build!");

        return new ServerBuildInformation
        {
            DownloadUrl = BaseBuild.DownloadUrl,
            ManifestUrl = BaseBuild.ManifestUrl,
            ManifestDownloadUrl = BaseBuild.ManifestDownloadUrl,
            EngineVersion = EngineVersion,
            Version = BaseBuild.Version,
            ForkId = BaseBuild.ForkId,
            Hash = BaseBuild.Hash,
            ManifestHash = BaseBuild.ManifestHash,
            Acz = false
        };
    }
}

public sealed record ContentBundleBaseBuild(
    [property: JsonPropertyName("fork_id")] string ForkId,
    [property: JsonPropertyName("version")] string Version,
    // Old zip-download system.
    [property: JsonPropertyName("download_url")] string? DownloadUrl,
    [property: JsonPropertyName("hash")] string? Hash,
    // Newer manifest download system.
    [property: JsonPropertyName("manifest_download_url")] string? ManifestDownloadUrl,
    [property: JsonPropertyName("manifest_url")] string? ManifestUrl,
    [property: JsonPropertyName("manifest_hash")] string? ManifestHash
);

public enum PrivacyPolicyAcceptResult
{
    Denied,
    Accepted,
}
