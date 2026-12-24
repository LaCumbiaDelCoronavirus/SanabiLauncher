using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using Sanabi.Framework.Data;
using Sanabi.Framework.Proxy;
using Splat;
using SS14.Launcher.Localization;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.Logins;
using SS14.Launcher.Models.SanabiProxy;
using SS14.Launcher.Tests;
using SS14.Launcher.Utility;
using SS14.Launcher.ViewModels.Login;
using SS14.Launcher.Views;
using static SS14.Launcher.UiTests.SanabiUiTestApp;

namespace SS14.Launcher.UiTests;

/// <summary>
///     What the login screens show about the proxy an account uses.
/// </summary>
[TestFixture]
public sealed class SanabiLoginScreenTest
{
    [AvaloniaTest]
    public void TheBannerFollowsTheLoginScreen()
    {
        var (window, viewModel) = Start(new SanabiRecordingHttpHandler(request => Answer(request)));
        var proxies = Locator.Current.GetRequiredService<SanabiProxyManager>();
        var profile = proxies.AddProfile("in use");
        profile.Launcher = new SanabiProxyEndpoint { Host = "127.0.0.1", Port = 9 };
        proxies.UpdateProfile(profile);
        proxies.SelectProfile(profile.Id);
        var account = AddAccount();

        Assert.That(BannerShows(window, "proxy-banner-profile", ("name", "in use")), Is.True);

        viewModel.SetLoginMenuShowing(true);
        viewModel.LoginViewModel.SwitchToExpiredLogin(account);
        Assert.That(BannerShows(window, "proxy-banner-login-direct"), Is.True, "The account has no profile.");

        viewModel.LoginViewModel.SwitchToLogin();
        Assert.That(BannerShows(window, "proxy-banner-login-direct"), Is.False);

        viewModel.LoginViewModel.SwitchToExpiredLogin(account);
        viewModel.SetLoginMenuShowing(false);
        Assert.That(BannerShows(window, "proxy-banner-profile", ("name", "in use")), Is.True);

        proxies.RemoveProfile(profile.Id);
        window.Close();
    }

    [AvaloniaTest]
    public void TypingAnEmailShowsTheHint()
    {
        var (window, viewModel) = Start(new SanabiRecordingHttpHandler(request => Answer(request)));
        Locator.Current.GetRequiredService<DataManager>().SetCVar(SanabiCVars.PassSpoofedFingerprint, true);
        AddAccount();
        viewModel.SetLoginMenuShowing(true);
        var screen = (LoginViewModel)viewModel.LoginViewModel.Screen;

        screen.EditingUsername = "user";
        Assert.That(Shows(window, "login-login-email-hint"), Is.False);

        screen.EditingUsername = "user@example.invalid";
        Assert.That(Shows(window, "login-login-email-hint"), Is.True);
        window.Close();
    }

    private static LoggedInAccount AddAccount()
    {
        var id = Guid.NewGuid();
        Locator.Current.GetRequiredService<DataManager>().AddLogin(new LoginInfo
        {
            UserId = id,
            Username = "stored",
            Token = new LoginToken("token", DateTimeOffset.UtcNow.AddDays(30)),
        });

        var account = Locator.Current.GetRequiredService<LoginManager>().Logins.Lookup(id).Value;
        account.SupportedAuthServers = [new AuthServerInfo(ConfigConstants.AuthUrl)]; // Or they'd be read from the disk.
        return account;
    }

    private static bool BannerShows(Window window, string key, params (string, object)[] args)
    {
        Update(window);
        return ShowsText(window.GetVisualDescendants().OfType<SanabiProxyBannerView>().Single(), key, args);
    }

    private static bool Shows(Window window, string key)
    {
        Update(window);
        return ShowsText(window, key);
    }

    private static void Update(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static bool ShowsText(Control within, string key, params (string, object)[] args)
    {
        var text = LocalizationManager.Instance.GetString(key, args);
        Assert.That(text, Is.Not.EqualTo(key), "The strings aren't loaded.");
        return within.GetVisualDescendants().OfType<TextBlock>().Any(block => block.IsEffectivelyVisible && block.Text == text);
    }
}
