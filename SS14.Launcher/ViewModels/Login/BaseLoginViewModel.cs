using System;
using System.Diagnostics.CodeAnalysis;
using ReactiveUI.Fody.Helpers;
using SS14.Launcher.Localization;
using SS14.Launcher.Models.Data;

namespace SS14.Launcher.ViewModels.Login;

public abstract class BaseLoginViewModel : ViewModelBase, IErrorOverlayOwner
{
    [Reactive] public bool Busy { get; protected set; }
    [Reactive] public string? BusyText { get; protected set; }
    [Reactive] public ViewModelBase? OverlayControl { get; set; }
    public MainWindowLoginViewModel ParentVM { get; }

    protected BaseLoginViewModel(MainWindowLoginViewModel parentVM)
    {
        ParentVM = parentVM;
    }

    /// <summary>
    ///     Opens a link in the browser. Replaced by tests.
    /// </summary>
    internal Action<string> OpenUri { get; init; } = Helpers.OpenUri;

    /// <summary>
    ///     The stored account this screen logs in to, if it is one. Its requests use that account's own proxy profile.
    /// </summary>
    public virtual Guid? LoginAccountId => null;

    /// <summary>
    ///     Whether the password can be reset on the official website, i.e. the auth server is the official one.
    /// </summary>
    public virtual bool CanResetPassword => true;

    /// <summary>
    ///     As in vanilla, a password is reset on the website: nothing is sent from here.
    /// </summary>
    public void ForgotPasswordPressed()
    {
        if (CanResetPassword)
            OpenUri(ConfigConstants.AccountForgotPasswordUrl);
    }

    public virtual void Activated()
    {

    }

    public virtual void OverlayOk()
    {
        OverlayControl = null;
    }

    /// <summary>
    ///     Reads the auth server URL the user typed, showing an error overlay if nothing can be sent to it.
    /// </summary>
    protected bool TryGetAuthServer(string? url, [NotNullWhen(true)] out AuthServerInfo? authServerInfo)
    {
        if (SanabiAuthManager.TryGetInfoFromUrl(url, out authServerInfo))
            return true;

        var loc = LocalizationManager.Instance;
        OverlayControl = new AuthErrorsOverlayViewModel(this, loc.GetString("auth-server-url-invalid-title"),
            [loc.GetString("auth-server-url-invalid-message")]);
        return false;
    }
}
