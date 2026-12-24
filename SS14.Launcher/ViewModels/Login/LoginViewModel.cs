using System;
using System.Threading.Tasks;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Sanabi.Framework.Data;
using Sanabi.Framework.Proxy;
using SS14.Launcher.Api;
using SS14.Launcher.Localization;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.Logins;
using SS14.Launcher.Utility;

namespace SS14.Launcher.ViewModels.Login;

public class LoginViewModel : BaseLoginViewModel
{
    private readonly AuthApi _authApi;
    private readonly LoginManager _loginMgr;
    private readonly DataManager _dataManager;
    private readonly LocalizationManager _loc = LocalizationManager.Instance;

    [Reactive] public string EditingUsername { get; set; } = "";
    [Reactive] public string EditingPassword { get; set; } = "";
    [Reactive] public string EditingPrimaryAuthServer { get; set; } = SanabiAuthManager.DefaultEnterableAuthUrl;

    [Reactive] public bool IsInputValid { get; private set; }
    [Reactive] public bool IsPasswordVisible { get; set; }

    /// <summary>
    ///     Accounts are stored by username, so a login by email can't be matched to one and uses the proxy profile and
    ///         fingerprint in use. Shown only when that could differ from the account's own.
    /// </summary>
    public bool ShowEmailHint =>
        EditingUsername.Contains('@') &&
        _loginMgr.Logins.Count > 0 &&
        (_dataManager.GetCVar(SanabiCVars.PassSpoofedFingerprint) ||
         SanabiProxyProfilesCVar.Parse(_dataManager.GetCVar(SanabiCVars.ProxyProfiles)).Count > 0);

    public LoginViewModel(MainWindowLoginViewModel parentVm, AuthApi authApi,
        LoginManager loginMgr, DataManager dataManager) : base(parentVm)
    {
        BusyText = _loc.GetString("login-login-busy-logging-in");
        _authApi = authApi;
        _loginMgr = loginMgr;
        _dataManager = dataManager;

        this.WhenAnyValue(x => x.EditingUsername, x => x.EditingPassword)
            .Subscribe(s => { IsInputValid = !string.IsNullOrEmpty(s.Item1) && !string.IsNullOrEmpty(s.Item2); });

        this.WhenAnyValue(x => x.EditingUsername)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(ShowEmailHint)));
    }

    public async void OnLogInButtonPressed()
    {
        if (!IsInputValid || Busy)
        {
            return;
        }

        if (!TryGetAuthServer(EditingPrimaryAuthServer, out var authServer))
            return;

        Busy = true;
        try
        {
            var request = new AuthApi.AuthenticateRequest(EditingUsername, EditingPassword, authServer)
            {
                StoredAccountId = _loginMgr.FindStoredAccount(EditingUsername, authServer)?.UserId,
            };

            var resp = await _authApi.AuthenticateAsync(request);

            await DoLogin(this, request, resp, _loginMgr, _authApi);

            _dataManager.CommitConfig();
        }
        finally
        {
            Busy = false;
        }
    }

    public static async Task<bool> DoLogin<T>(
        T vm,
        AuthApi.AuthenticateRequest request,
        AuthenticateResult resp,
        LoginManager loginMgr,
        AuthApi authApi)
        where T : BaseLoginViewModel, IErrorOverlayOwner
    {
        var loc = LocalizationManager.Instance;
        if (resp.IsSuccess)
        {
            var loginInfo = resp.LoginInfo;
            var oldLogin = loginMgr.Logins.Lookup(loginInfo.UserId);
            if (oldLogin.HasValue)
            {
                // Already had this login, apparently.
                // Thanks user.
                //
                // Log the OLD token out since we don't need two of them.
                // This also has the upside of re-available-ing the account
                // if the user used the main login prompt on an account we already had, but as expired.

                loginMgr.EnsureAuthServersLoaded(oldLogin.Value);
                foreach (var oldAuthServerInfo in oldLogin.Value.SupportedAuthServers!)
                    await authApi.LogoutTokenAsync(oldLogin.Value.LoginInfo.Token.Token, oldAuthServerInfo, loginInfo.UserId);

                // Only after the logout: the old token belongs to the servers saved until now.
                loginMgr.AdoptAuthServer(oldLogin.Value, request.AuthServerInfo);

                // Swap in the new token *before* activating: activating a still-expired account keeps the user on
                // the login screen, which is exactly what re-logging in is supposed to get them out of.
                loginMgr.UpdateToNewToken(oldLogin.Value, loginInfo.Token);
                await loginMgr.TryRefreshTokensAndSetActiveAccountById(loginInfo.UserId);
                return true;
            }

            loginMgr.AddFreshLogin(loginInfo, request.AuthServerInfo);
            await loginMgr.TryRefreshTokensAndSetActiveAccountById(loginInfo.UserId);
            return true;
        }

        if (resp.Code == AuthApi.AuthenticateDenyResponseCode.TfaRequired)
        {
            vm.ParentVM.SwitchToAuthTfa(request);
            return false;
        }

        var errors = AuthErrorsOverlayViewModel.AuthCodeToErrors(resp.Errors, resp.Code, request.AuthServerInfo);
        vm.OverlayControl = new AuthErrorsOverlayViewModel(vm, loc.GetString("login-login-error-title"), errors);
        return false;
    }

    public void RegisterPressed()
    {
        // TODO LCDC: REGISTRATION
        // // WASABI
        // ParentVM.SwitchToRegister();

        // Registration is purely via website now, sorry.
        Helpers.OpenUri(ConfigConstants.AccountRegisterUrl);
    }

    public void ResendConfirmationPressed()
    {
        // Registration is purely via website now, sorry.
        Helpers.OpenUri(ConfigConstants.AccountResendConfirmationUrl);
    }
}
