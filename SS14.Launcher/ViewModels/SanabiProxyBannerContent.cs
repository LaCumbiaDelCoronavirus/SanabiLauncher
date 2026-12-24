using System;
using Sanabi.Framework.Proxy;
using SS14.Launcher.Localization;
using SS14.Launcher.Models.SanabiProxy;

namespace SS14.Launcher.ViewModels;

/// <summary>
///     Which profile the proxy banner is about.
/// </summary>
/// <param name="Profile">The profile, or null for none.</param>
/// <param name="IsForLogin">
///     Whether it is an account's own profile that a login screen will use, and not the one in use.
/// </param>
public readonly record struct SanabiProxyBannerSubject(SanabiProxyProfile? Profile, bool IsForLogin)
{
    /// <param name="loginAccountId">The stored account the login screen logs in to, if it is one.</param>
    /// <param name="inUse">The profile in use, or null for none.</param>
    /// <param name="findAccountProfile">An account's own profile, or null for none.</param>
    public static SanabiProxyBannerSubject Decide(
        bool loginMenuShowing,
        Guid? loginAccountId,
        SanabiProxyProfile? inUse,
        Func<Guid, SanabiProxyProfile?> findAccountProfile)
    {
        if (!loginMenuShowing || loginAccountId is not { } userId)
            return new SanabiProxyBannerSubject(inUse, IsForLogin: false);

        var own = findAccountProfile(userId);
        return new SanabiProxyBannerSubject(own, IsForLogin: !ReferenceEquals(own, inUse));
    }
}

/// <summary>
///     Everything the proxy banner shows.
/// </summary>
public sealed record SanabiProxyBannerContent(
    bool IsVisible,
    bool IsWorking,
    bool IsChecking,
    bool IsFailed,
    string ProfileName,
    string Details,
    string StatusText,
    string ToolTip)
{
    /// <param name="state">State of the profile in use.</param>
    /// <param name="lastError">Why the profile in use failed its check, if it did.</param>
    public static SanabiProxyBannerContent Create(
        SanabiProxyBannerSubject subject,
        SanabiProxyState state,
        string? lastError,
        LocalizationManager loc)
        => subject.IsForLogin
            ? ForLogin(subject.Profile, loc)
            : ForProfileInUse(subject.Profile, state, lastError, loc);

    private static SanabiProxyBannerContent ForProfileInUse(
        SanabiProxyProfile? profile,
        SanabiProxyState state,
        string? lastError,
        LocalizationManager loc)
    {
        var toolTip = loc.GetString("proxy-banner-tooltip");

        return new SanabiProxyBannerContent(
            IsVisible: profile != null,
            IsWorking: state == SanabiProxyState.Working,
            IsChecking: state == SanabiProxyState.Checking,
            IsFailed: state == SanabiProxyState.Failed,
            ProfileName: profile == null ? string.Empty : loc.GetString("proxy-banner-profile", ("name", profile.Name)),
            Details: profile == null ? string.Empty : DescribeProxies(profile, loc),
            StatusText: loc.GetString(state switch
            {
                SanabiProxyState.Working => "proxy-banner-status-working",
                SanabiProxyState.Failed => "proxy-banner-status-failed",
                _ => "proxy-banner-status-checking",
            }),
            ToolTip: state == SanabiProxyState.Failed && lastError != null ? $"{lastError}\n\n{toolTip}" : toolTip);
    }

    /// <summary>
    ///     Nothing has checked this profile, so no state is claimed for it.
    /// </summary>
    private static SanabiProxyBannerContent ForLogin(SanabiProxyProfile? profile, LocalizationManager loc)
        => new(
            IsVisible: true,
            IsWorking: false,
            IsChecking: false,
            IsFailed: false,
            ProfileName: profile == null
                ? loc.GetString("proxy-banner-login-direct")
                : loc.GetString("proxy-banner-login-profile", ("name", profile.Name)),
            Details: DescribeProxies(profile, loc),
            StatusText: profile == null ? string.Empty : loc.GetString("proxy-banner-status-login"),
            ToolTip: loc.GetString("proxy-banner-tooltip"));

    private static string DescribeProxies(SanabiProxyProfile? profile, LocalizationManager loc)
    {
        var direct = loc.GetString("proxy-banner-direct");
        return loc.GetString("proxy-banner-details",
            ("launcher", profile?.Launcher?.DisplayString ?? direct),
            ("game", profile?.Game?.DisplayString ?? direct));
    }
}
