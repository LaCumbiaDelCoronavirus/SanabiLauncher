using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.ReactiveUI;
using Microsoft.Win32;
using Serilog;
using Serilog.Formatting.Display;
using Serilog.Sinks.SystemConsole.Themes;
using Splat;
using SS14.Launcher.Api;
using SS14.Launcher.Localization;
using SS14.Launcher.Models;
using SS14.Launcher.Models.ContentManagement;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.ServerStatus;
using SS14.Launcher.Models.EngineManager;
using SS14.Launcher.Models.Logins;
using SS14.Launcher.Models.SanabiProxy;
using SS14.Launcher.Models.SanabiSandbox;
using SS14.Launcher.Utility;
using TerraFX.Interop.Windows;
using LogEventLevel = Serilog.Events.LogEventLevel;
using Sanabi.Framework.Data;

namespace SS14.Launcher;

internal static class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
#if DEBUG
        Console.OutputEncoding = Encoding.UTF8;
#endif

        if (SanabiSandboxHost.TryRun(args))
            return;

#if USE_SYSTEM_SQLITE
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
#endif
        var msgr = new LauncherMessaging();
        Locator.CurrentMutable.RegisterConstant(msgr);

        // Parse arguments as early as possible for launcher messaging reasons.
        string[] commands = { LauncherCommands.PingCommand };
        var commandSendAnyway = false;
        if (args.Length == 1)
        {
            // Check if this is a valid Uri, since that indicates re-invocation.
            if (Uri.TryCreate(args[0], UriKind.Absolute, out var result)
                && (result.Scheme == UriHelper.SchemeSs14 || result.Scheme == UriHelper.SchemeSs14s))
            {
                commands = new string[]
                    { LauncherCommands.BlankReasonCommand, LauncherCommands.ConstructConnectCommand(result) };
                // This ensures we queue up the connection even if we're starting the launcher now.
                commandSendAnyway = true;
            }
        }
        else if (args.Length >= 2)
        {
            if (args[0] == "--commands")
            {
                // Trying to send an arbitrary series of commands.
                // This is how the Loader is expected to communicate (and start the launcher if necessary).
                // Note that there are special "untrusted text" versions of the commands that should be used.
                commands = new string[args.Length - 1];
                for (var i = 0; i < commands.Length; i++)
                    commands[i] = args[i + 1];
                commandSendAnyway = true;
            }
        }

        // Note: This MUST occur before we do certain actions like:
        // + Open the launcher log file (and therefore wipe a user's existing launcher log)
        // + Initialize Avalonia (and therefore waste whatever time it takes to do that)
        // Therefore any messages you receive at this point will be Console.WriteLine-only!
        if (msgr.SendCommandsOrClaim(commands, commandSendAnyway))
            return;

        var logCfg = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Console(theme: AnsiConsoleTheme.Sixteen);

        Log.Logger = logCfg.CreateLogger();

        VcRedistCheck.Check();

        // At the same time as Avalonia connects to the windowing system, neither needs the other. BuildAvaloniaApp waits
        // for it before anything else runs. Not on a pool thread, those are wanted for the first requests.
        DataManager? cfg = null;
        var loading = Task.Factory.StartNew(() =>
        {
            cfg = LoadConfig();
            RegisterServices(cfg);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            BuildAvaloniaApp(loading).StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            // Only still running if Avalonia failed to start. If loading is what failed, that's being thrown already.
            ((IAsyncResult)loading).AsyncWaitHandle.WaitOne();

            // The config first, so that a failure to write it still gets logged.
            try
            {
                cfg?.Close();
            }
            finally
            {
                Log.CloseAndFlush();
            }
        }
    }

    private static DataManager LoadConfig()
    {
        LauncherPaths.CreateDirs();

        var cfg = new DataManager();
        cfg.Load();
        Locator.CurrentMutable.RegisterConstant(cfg);

        // Load() has created settings.db (tokens, fingerprint, HWID seed, proxy credentials). Lock the data
        // directories down to the current user before we write anything else, so nothing at rest is readable by
        // other local accounts. No-op on Windows (profile ACLs) and best-effort otherwise.
        SanabiDataProtection.Harden();

        CheckWindowsVersion();
        // Bad antivirus check disabled: I assume Avast/AVG fixed their shit.
        // CheckBadAntivirus();
        CheckWine(cfg);

        // The file sink is the forensic artifact: it persists for days and is what a user hands over for support.
        // Scrub it (user paths always; network/identity properties unless RedactLauncherLogs is turned off), while
        // the console sink keeps full detail for live debugging. The template matches Serilog's file default.
        const string fileOutputTemplate = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}";
        var scrubbedFileFormatter = new SanabiLogFileFormatter(
            new MessageTemplateTextFormatter(fileOutputTemplate, formatProvider: null),
            redactSensitiveValues: cfg.GetCVar(SanabiCVars.RedactLauncherLogs));

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Is(cfg.GetCVar(CVars.LogLauncherVerbose) ? LogEventLevel.Verbose : LogEventLevel.Debug)
            .WriteTo.Console(theme: AnsiConsoleTheme.Sixteen)
            .WriteTo.File(scrubbedFileFormatter, LauncherPaths.PathLauncherLog, rollingInterval: RollingInterval.Day, retainedFileCountLimit: 7, fileSizeLimitBytes: 100L * 1024 * 1024)
            .CreateLogger();

        LauncherDiagnostics.LogDiagnostics();

#if DEBUG
        Logger.Sink = new AvaloniaSeriLogger(new LoggerConfiguration()
            .MinimumLevel.Is(LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.Console(outputTemplate: "[{Area} {Level:u3}] {Message} ({SourceType} #{SourceHash})\n")
            .CreateLogger());
#endif

        return cfg;
    }

    private static unsafe void CheckWindowsVersion()
    {
        // 14393 is Windows 10 version 1607, minimum we currently support.
        if (!OperatingSystem.IsWindows() || Environment.OSVersion.Version.Build >= 14393)
            return;

        var text =
            "You are using an old version of Windows that is no longer supported by Space Station 14.\n\n" +
            "If anything breaks, DO NOT ASK FOR HELP OR SUPPORT.";

        var caption = "Unsupported Windows version";

        uint type = MB.MB_OK | MB.MB_ICONWARNING;

        if (Language.UserHasLanguage("ru"))
        {
            text = "Вы используете старую версию Windows которая больше не поддерживается Space Station 14.\n\n" +
                   "При возникновении ошибок НЕ БУДЕТ ОКАЗАНО НИКАКОЙ ПОДДЕРЖКИ.";

            caption = "Неподдерживаемая версия Windows";
        }

        Helpers.MessageBoxHelper(text, caption, type);
    }

    private static unsafe void CheckBadAntivirus()
    {
        // Avast Free Antivirus breaks the game due to their AMSI integration crashing the process. Awesome!
        // Oh hey back here again, turns out AVG is just the same product as Avast with different paint.
        if (!OperatingSystem.IsWindows())
            return;

        var badPrograms =
            new Dictionary<string, (string shortName, string longName)>(StringComparer.InvariantCultureIgnoreCase)
            {
                // @formatter:off
                {"AvastSvc", ("Avast", "Avast Free Antivirus")},
                {"AVGSvc",   ("AVG",   "AVG Antivirus")},
                // @formatter:on
            };

        var badFound = Process.GetProcesses()
            .Select(x => x.ProcessName)
            .FirstOrDefault(x => badPrograms.ContainsKey(x));

        if (badFound == null)
            return;

        var (shortName, longName) = badPrograms[badFound];

        var text = $"{longName} is detected on your system.\n\n{shortName} is known to cause the game to crash while loading. If the game fails to start, uninstall {shortName}.\n\nThis is {shortName}'s fault, do not ask us for help or support.";
        var caption = $"{longName} detected!";
        uint type = MB.MB_OK | MB.MB_ICONWARNING;

        Helpers.MessageBoxHelper(text, caption, type);
    }

    private static void CheckWine(DataManager dataManager)
    {
        if (!OperatingSystem.IsWindows())
            return;

        if (dataManager.GetCVar(CVars.WineWarningShown))
            return;

        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Wine", false);

        if (key != null)
        {
            Log.Debug("Wine detected");
            var text =
                $"You seem to be running the launcher under Wine.\n\nWe recommend you run the native Linux version instead.\n\nThis is the only time you will see this message.";
            var caption = $"Wine detected!";
            uint type = MB.MB_OK | MB.MB_ICONWARNING;

            Helpers.MessageBoxHelper(text, caption, type);
            dataManager.SetCVar(CVars.WineWarningShown, true);
        }
    }

    /// <summary>
    ///     Creates everything the UI and the first requests need. Runs before the app and its dispatcher exist.
    /// </summary>
    private static void RegisterServices(DataManager cfg)
    {
        // Before the HTTP client exists: every request it makes goes through the proxy gate.
        var proxyManager = new SanabiProxyManager(cfg);
        var http = SanabiProxyHttp.CreateHttpClient(proxyManager);
        // Match the upstream launcher's User-Agent. This header reaches game servers on /status, /info and
        // server-status requests before the game even connects, so the fork version must not appear here.
        http.DefaultRequestHeaders.UserAgent.Add(LauncherVersion.CreateUserAgentHeader());

        cfg.GetCVarEntry(SanabiCVars.PassFingerprint).PropertyChanged += (_, _) => OnCheckHeaders();
        cfg.GetCVarEntry(SanabiCVars.PassSpoofedFingerprint).PropertyChanged += (_, _) => OnCheckHeaders();
        cfg.OnSpoofedFingerprintRegenerated += OnCheckHeaders;
        OnCheckHeaders();

        void OnCheckHeaders()
        {
            // If we're still passing the fingerprint, we need to overwrite the current
            // default-header-fingerprint with the new one. However you cant do that without
            // removing it first for whatever reason. In either case, we have to remove it (first).
            http.DefaultRequestHeaders.Remove(ConfigConstants.LauncherFingerprintKey);

            if (cfg.GetCVar(SanabiCVars.PassFingerprint))
                http.DefaultRequestHeaders.Add(ConfigConstants.LauncherFingerprintKey, cfg.DynamicFingerprint.ToString());
        }

        Log.Debug("Launcher fingerprint resolved: {Fingerprint}", cfg.DynamicFingerprint);

        RegisterServices(cfg, proxyManager, http);
    }

    internal static void RegisterServices(DataManager cfg, SanabiProxyManager proxyManager, HttpClient http)
    {
        var locator = Locator.CurrentMutable;
        locator.RegisterConstant(http);

        var loc = new LocalizationManager(cfg);
        var authApi = new AuthApi(http, cfg);
        var hubApi = new HubApi(http);
        var launcherInfo = new LauncherInfoManager(http);

        var loginManager = new LoginManager(cfg, authApi);
        SanabiAuthManager.Initialize(cfg);
        loginManager.AfterActiveAccountUpdate += SanabiAuthManager.OnAccountUpdated;
        proxyManager.Initialize(loginManager);
        loginManager.Initialise();
        // Restore the active account now, before the UI starts any startup HTTP traffic, so the account's proxy
        // profile and spoofed fingerprint apply to every request from the very first one.
        loginManager.RestoreSelectedAccount();

        var engineManager = new EngineManagerDynamic();

        locator.RegisterConstant(loc);
        locator.RegisterConstant(new ContentManager());
        locator.RegisterConstant<IEngineManager>(engineManager);
        locator.RegisterConstant(new Updater());
        locator.RegisterConstant(authApi);
        locator.RegisterConstant(hubApi);
        locator.RegisterConstant(new ServerListCache());
        locator.RegisterConstant(loginManager);
        locator.RegisterConstant(proxyManager);
        locator.RegisterConstant(launcherInfo);
        locator.RegisterConstant(new SanabiUpstreamMimicry(http, cfg));

        CheckLauncherArchitecture(cfg, engineManager);
    }

    /// <param name="loading">Finished before the app is created or ReactiveUI is set up.</param>
    private static AppBuilder BuildAvaloniaApp(Task loading)
    {
        return AppBuilder.Configure(() => new App())
            .UsePlatformDetect()
            // Must stay in front of UseReactiveUI: these callbacks run in order, and the services use ReactiveUI too.
            .AfterPlatformServicesSetup(_ => loading.GetAwaiter().GetResult())
            .AfterPlatformServicesSetup(_ => SanabiFontFallbackCache.Install())
            .With(new FontManagerOptions
            {
                // Necessary workaround for #84 on Linux
                DefaultFamilyName = "avares://SS14.Launcher/Assets/Fonts/noto_sans/*.ttf#Noto Sans"
            })
            .UseReactiveUI();
    }

    private static void CheckLauncherArchitecture(DataManager cfg, EngineManagerDynamic engineManager)
    {
        var curArchitecture = RuntimeInformation.ProcessArchitecture;
        var previousArchitecture = (Architecture)cfg.GetCVar(CVars.CurrentArchitecture);
        if (previousArchitecture == curArchitecture)
            return;

        Log.Information(
            "CPU architecture has changed since last process run, clearing engine builds. Previously: {PreviousArchitecture}, now: {CurrentArchitecture}",
            previousArchitecture,
            curArchitecture);

        engineManager.ClearAllEngines();
        cfg.SetCVar(CVars.CurrentArchitecture, (int)curArchitecture);
        cfg.CommitConfig();
    }
}
