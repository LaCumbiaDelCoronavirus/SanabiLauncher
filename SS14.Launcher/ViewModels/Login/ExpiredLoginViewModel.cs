using System;
using System.Linq;
using ReactiveUI.Fody.Helpers;
using SS14.Launcher.Api;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.Logins;

namespace SS14.Launcher.ViewModels.Login;

public class ExpiredLoginViewModel : BaseLoginViewModel
{
    private readonly DataManager _cfg;
    private readonly AuthApi _authApi;
    private readonly LoginManager _loginMgr;

    public ExpiredLoginViewModel(
        MainWindowLoginViewModel parentVm,
        DataManager cfg,
        AuthApi authApi,
        LoginManager loginMgr,
        LoggedInAccount account)
    : base(parentVm)
    {
        _cfg = cfg;
        _authApi = authApi;
        _loginMgr = loginMgr;
        Account = account;

        // The password must go to the account's own auth server, not to the official one.
        loginMgr.EnsureAuthServersLoaded(account);
        if (account.SupportedAuthServers!.FirstOrDefault() is { } authServer)
            EditingPrimaryAuthServer = authServer.UrlSet.Urls[0];
    }

    [Reactive] public string EditingPassword { get; set; } = "";
    [Reactive] public string EditingPrimaryAuthServer { get; set; } = SanabiAuthManager.DefaultEnterableAuthUrl;
    public LoggedInAccount Account { get; }
    public override Guid? LoginAccountId => Account.UserId;
    public override bool CanResetPassword => SanabiAuthManager.IsOfficialAuthUrl(EditingPrimaryAuthServer);

    public async void OnLogInButtonPressed()
    {
        if (Busy)
            return;

        if (!TryGetAuthServer(EditingPrimaryAuthServer, out var authServer))
            return;

        Busy = true;
        try
        {
            var request = new AuthApi.AuthenticateRequest(Account.UserId, EditingPassword, authServer);
            var resp = await _authApi.AuthenticateAsync(request);

            await LoginViewModel.DoLogin(this, request, resp, _loginMgr, _authApi);

            _cfg.CommitConfig();
        }
        finally
        {
            Busy = false;
        }
    }

    public void OnLogOutButtonPressed()
    {
        _cfg.RemoveLogin(Account.LoginInfo);
        _cfg.CommitConfig();

        ParentVM.SwitchToLogin();
    }
}
