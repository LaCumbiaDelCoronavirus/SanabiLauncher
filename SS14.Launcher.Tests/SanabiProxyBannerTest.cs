#nullable enable
using System;
using NUnit.Framework;
using Sanabi.Framework.Proxy;
using SS14.Launcher.Localization;
using SS14.Launcher.Models.SanabiProxy;
using SS14.Launcher.ViewModels;

namespace SS14.Launcher.Tests;

/// <summary>
///     What the proxy banner says on a screen that logs in to a stored account. There are no strings here, so
///         messages read as their keys.
/// </summary>
[TestFixture]
[NonParallelizable] // Uses the localization manager.
public sealed class SanabiProxyBannerTest
{
    private static readonly Guid Account = Guid.NewGuid();
    private static readonly SanabiProxyProfile InUse = Profile("in use");
    private static readonly SanabiProxyProfile Own = Profile("own");

    [OneTimeSetUp]
    public void RegisterLocalization() => SanabiAuthApiTest.RegisterLocalization();

    [OneTimeTearDown]
    public void UnregisterLocalization() => SanabiAuthApiTest.UnregisterLocalization();

    [Test]
    public void AnAccountsOwnProfileIsShownOnItsLoginScreen()
    {
        var content = Show(menuShowing: true, Account, InUse, own: Own);

        Assert.That(content, Is.EqualTo(new SanabiProxyBannerContent(
            IsVisible: true,
            IsWorking: false,
            IsChecking: false,
            IsFailed: false,
            ProfileName: "proxy-banner-login-profile",
            Details: "proxy-banner-details",
            StatusText: "proxy-banner-status-login",
            ToolTip: "proxy-banner-tooltip")), "Nothing of the profile in use, its error included.");
        Assert.That(Subject(menuShowing: true, Account, InUse, own: Own).Profile, Is.SameAs(Own));
    }

    [Test]
    public void ALoginWithoutAProxySaysSo()
    {
        var content = Show(menuShowing: true, Account, InUse, own: null);

        Assert.Multiple(() =>
        {
            Assert.That(content.IsVisible, Is.True);
            Assert.That(content.IsFailed, Is.False);
            Assert.That(content.ProfileName, Is.EqualTo("proxy-banner-login-direct"));
            Assert.That(content.StatusText, Is.Empty);
        });
    }

    [Test]
    public void TheProfileInUseIsShownAsBefore(
        [Values("same profile", "both none", "menu hidden", "no account")] string situation)
    {
        var inUse = situation == "both none" ? null : InUse;
        var own = situation == "same profile" ? InUse : situation == "both none" ? null : Own;

        var content = Show(
            menuShowing: situation != "menu hidden",
            situation == "no account" ? null : Account,
            inUse,
            own);

        Assert.Multiple(() =>
        {
            Assert.That(content.IsVisible, Is.EqualTo(inUse != null));
            Assert.That(content.IsFailed, Is.True);
            Assert.That(content.ProfileName, Is.EqualTo(inUse == null ? "" : "proxy-banner-profile"));
            Assert.That(content.StatusText, Is.EqualTo("proxy-banner-status-failed"));
            Assert.That(content.ToolTip, Is.EqualTo("broken\n\nproxy-banner-tooltip"));
        });
    }

    private static SanabiProxyBannerSubject Subject(bool menuShowing, Guid? account, SanabiProxyProfile? inUse, SanabiProxyProfile? own)
        => SanabiProxyBannerSubject.Decide(menuShowing, account, inUse, _ => own);

    private static SanabiProxyBannerContent Show(bool menuShowing, Guid? account, SanabiProxyProfile? inUse, SanabiProxyProfile? own)
        => SanabiProxyBannerContent.Create(
            Subject(menuShowing, account, inUse, own), SanabiProxyState.Failed, "broken", LocalizationManager.Instance);

    private static SanabiProxyProfile Profile(string name)
        => new() { Name = name, Launcher = new SanabiProxyEndpoint { Host = "127.0.0.1", Port = 1 } };
}
