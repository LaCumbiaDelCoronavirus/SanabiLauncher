using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.ReactiveUI;
using Avalonia.Threading;
using NUnit.Framework;
using Sanabi.Framework.Data;
using Splat;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.Logins;
using SS14.Launcher.Models.SanabiProxy;
using SS14.Launcher.Tests;
using SS14.Launcher.UiTests;
using SS14.Launcher.Utility;
using SS14.Launcher.ViewModels;
using SS14.Launcher.ViewModels.MainWindowTabs;
using SS14.Launcher.Views;

[assembly: AvaloniaTestApplication(typeof(SanabiUiTestApp))]
[assembly: NonParallelizable]

namespace SS14.Launcher.UiTests;

/// <summary>
///     Runs the launcher's real UI and services, without a display and against answers made up by the test.
///         No request leaves the process.
/// </summary>
public static class SanabiUiTestApp
{
    public const string UpstreamInfoHost = "launcher-data.cdn.spacestation14.com";

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure(() => new App())
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .With(new FontManagerOptions
            {
                DefaultFamilyName = "avares://SS14.Launcher/Assets/Fonts/noto_sans/*.ttf#Noto Sans",
            })
            .AfterPlatformServicesSetup(_ => SanabiFontFallbackCache.Install())
            .UseReactiveUI();

    /// <summary>
    ///     Opens the main window the way a normal start does.
    /// </summary>
    public static (MainWindow Window, MainWindowViewModel ViewModel) Start(SanabiRecordingHttpHandler handler,
        IEnumerable<string>? favorites = null, bool fancyBackground = true)
    {
        LauncherPaths.CreateDirs();

        // Never loaded, so nothing is read from or written to disk.
        var settings = new DataManager();
        settings.InitializeCVars();
        settings.SetCVar(CVars.Fingerprint, Guid.NewGuid().ToString());
        settings.SetCVar(SanabiCVars.PrivacyNoticeAcknowledged, true);
        settings.SetCVar(CVars.HasDismissedEarlyAccessWarning, true);
        settings.SetCVar(SanabiCVars.FancyBackground, fancyBackground);
        foreach (var address in favorites ?? [])
            settings.AddFavoriteServer(new FavoriteServer(address, address));

        var locator = Locator.CurrentMutable;
        locator.RegisterConstant(settings);
        locator.RegisterConstant(new LauncherMessaging($"sanabi-ui-test-{Guid.NewGuid():N}"));
        Program.RegisterServices(settings, new SanabiProxyManager(settings), new HttpClient(handler));

        // Once per process otherwise.
        typeof(MainWindowViewModel).GetField("_didStartingInit", BindingFlags.Static | BindingFlags.NonPublic)!
            .SetValue(null, false);

        var window = App.OpenMainWindow();
        return (window, App.MainWindowViewModel!);
    }

    /// <summary>
    ///     Makes a made-up account the active one.
    /// </summary>
    public static void LogIn(AccountLoginStatus status = AccountLoginStatus.Available)
    {
        var id = Guid.NewGuid();
        Locator.Current.GetRequiredService<DataManager>().AddLogin(new LoginInfo
        {
            UserId = id,
            Username = "stored",
            Token = new LoginToken("token", DateTimeOffset.UtcNow.AddDays(30)),
        });

        var logins = Locator.Current.GetRequiredService<LoginManager>();
        var account = (LoginManager.ActiveLoginData)logins.Logins.Lookup(id).Value;
        account.SupportedAuthServers = [new AuthServerInfo(ConfigConstants.AuthUrl)]; // Or they'd be read from the disk.
        account.SetStatus(status);
        // SetActiveAccount would load the account's settings from the disk.
        typeof(LoginManager).GetProperty(nameof(LoginManager.ActiveAccount))!.SetValue(logins, account);
    }

    public static async Task<ServerListTabViewModel> OpenServersTab(MainWindowViewModel viewModel)
    {
        viewModel.SelectTabServers();
        await WaitFor(() => viewModel.ServersTab.SearchedServers.Count != 0);
        Dispatcher.UIThread.RunJobs();
        return viewModel.ServersTab;
    }

    public static async Task WaitFor(Func<bool> condition)
    {
        var waited = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.That(waited.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)), "Timed out waiting");
            await Task.Delay(10);
        }
    }

    /// <summary>
    ///     What a hub answers: servers with fewer and fewer players, so they are listed in order.
    /// </summary>
    public static HttpResponseMessage ServerList(int count, string prefix = "server")
        => SanabiRecordingHttpHandler.Json("[" + string.Join(",", Enumerable.Range(0, count).Select(i =>
            $$$"""
              {"address":"ss14://{{{prefix}}}{{{i}}}.invalid","statusData":{"name":"{{{prefix}}} {{{i}}} [EN]","players":{{{(count - i) * 10}}},
              "soft_max_players":{{{count * 10}}},"round_start_time":"2026-01-01T00:00:00Z","tags":["lang:en","rp:low"],"run_level":1}}
              """)) + "]");

    /// <summary>
    ///     A reasonable answer to everything the launcher asks for.
    /// </summary>
    public static HttpResponseMessage Answer(HttpRequestMessage request, int servers = 3)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/api/servers", StringComparison.Ordinal))
            return ServerList(servers);

        if (path.EndsWith("/api/servers/info", StringComparison.Ordinal) || path.EndsWith("/info", StringComparison.Ordinal))
        {
            return SanabiRecordingHttpHandler.Json("""
                {"desc":"Description","links":[{"name":"One","icon":"web","url":"https://1.invalid"},
                {"name":"Two","icon":"wiki","url":"https://2.invalid"},{"name":"Three","icon":"discord","url":"https://3.invalid"}]}
                """);
        }

        if (path.EndsWith("/status", StringComparison.Ordinal))
            return SanabiRecordingHttpHandler.Json("""{"name":"Favorite","players":1,"soft_max_players":2}""");

        if (path.EndsWith(".json", StringComparison.Ordinal))
            return SanabiRecordingHttpHandler.Json($$"""{"messages":{},"allowedVersions":["{{ConfigConstants.CurrentLauncherVersion}}"]}""");

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }
}
