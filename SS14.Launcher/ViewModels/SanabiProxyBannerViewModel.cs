using System;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Splat;
using SS14.Launcher.Localization;
using SS14.Launcher.Models.SanabiProxy;
using SS14.Launcher.Utility;

namespace SS14.Launcher.ViewModels;

/// <summary>
///     The always-visible strip above the header that says a proxy is in use, through what, and whether it works.
/// </summary>
public sealed class SanabiProxyBannerViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _mainWindow;
    private readonly SanabiProxyManager _proxyManager;
    private readonly LocalizationManager _loc;
    private MainWindowLoginViewModel? _login;

    public SanabiProxyBannerViewModel(MainWindowViewModel mainWindow)
    {
        _mainWindow = mainWindow;
        _proxyManager = Locator.Current.GetRequiredService<SanabiProxyManager>();
        _loc = LocalizationManager.Instance;

        _proxyManager.Changed += Refresh;
        _loc.LanguageSwitched += Refresh;
        Refresh();
    }

    [Reactive] public SanabiProxyBannerContent Content { get; private set; } = null!;

    /// <summary>
    ///     While the login menu shows a screen that logs in to a stored account, the banner is about that account.
    /// </summary>
    public void FollowLoginScreen(MainWindowLoginViewModel login)
    {
        _login = login;
        _mainWindow.WhenAnyValue(x => x.ShowLoginMenu).Subscribe(_ => Refresh());
        login.WhenAnyValue(x => x.Screen).Subscribe(_ => Refresh());
    }

    // Binding; do not rename/remove/change signature
    public void OpenProxyTab() => _mainWindow.SelectTabProxy();

    private void Refresh()
    {
        var subject = SanabiProxyBannerSubject.Decide(
            _mainWindow.ShowLoginMenu,
            _login?.Screen.LoginAccountId,
            _proxyManager.ActiveProfile,
            _proxyManager.FindAccountProfile);

        Content = SanabiProxyBannerContent.Create(subject, _proxyManager.State, _proxyManager.LastError, _loc);
    }
}
