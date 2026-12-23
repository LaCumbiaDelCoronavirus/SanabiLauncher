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
