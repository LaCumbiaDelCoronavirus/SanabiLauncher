using System;
using ReactiveUI.Fody.Helpers;
using SS14.Launcher.Api;
using SS14.Launcher.Localization;
using SS14.Launcher.Models.Data;

namespace SS14.Launcher.ViewModels.Login;

public sealed class ForgotPasswordViewModel : BaseLoginViewModel
{
    private readonly AuthApi _authApi;
    private readonly Guid? _accountId;
    private readonly LocalizationManager _loc = LocalizationManager.Instance;

    [Reactive] public string EditingEmail { get; set; } = "";
    [Reactive] public string EditingPrimaryAuthServer { get; set; } = SanabiAuthManager.DefaultEnterableAuthUrl;

    private bool _errored;

    public ForgotPasswordViewModel(
        MainWindowLoginViewModel parentVM,
        AuthApi authApi,
        Guid? accountId = null)
        : base(parentVM)
    {
        _authApi = authApi;
        _accountId = accountId;
    }

    public async void SubmitPressed()
    {
        if (Busy)
            return;

        if (!TryGetAuthServer(EditingPrimaryAuthServer, out var authServer))
        {
            _errored = true; // So that closing the overlay stays on this screen.
            return;
        }

        Busy = true;
        try
        {
            BusyText = _loc.GetString("login-forgot-busy-sending");
            var errors = await _authApi.ForgotPasswordAsync(EditingEmail, authServer, accountId: _accountId);

            _errored = errors != null;

            if (!_errored)
            {
                // This isn't an error lol but that's what I called the control.
                OverlayControl = new AuthErrorsOverlayViewModel(this, _loc.GetString("login-forgot-success-title"), new[]
                {
                    _loc.GetString("login-forgot-success-message")
                });
            }
            else
            {
                OverlayControl = new AuthErrorsOverlayViewModel(this, _loc.GetString("login-forgot-error"), errors!);
            }
        }
        finally
        {
            Busy = false;
        }
    }

    public override void OverlayOk()
    {
        if (_errored)
        {
            base.OverlayOk();
        }
        else
        {
            // If the overlay was a success overlay, switch back to login.
            ParentVM.SwitchToLogin();
        }
    }
}
