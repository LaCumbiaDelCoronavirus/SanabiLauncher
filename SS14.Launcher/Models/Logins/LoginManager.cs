using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using DynamicData;
using ReactiveUI;
using Sanabi.Framework.Data;
using Serilog;
using SS14.Launcher.Api;
using SS14.Launcher.Models.Data;

namespace SS14.Launcher.Models.Logins;

// This is different from DataManager in that this class actually manages logic more complex than raw storage.
// Checking and refreshing tokens, marking accounts as "need signing in again", etc...
public sealed class LoginManager : ReactiveObject
{
    // TODO: If the user tries to connect to a server or such
    // on the split second interval that the launcher does a token refresh
    // (once a week, if you leave it open for long).
    // there is a possibility the token used by said action will be invalid because it's actively being replaced
    // oh well.
    // Do I really care to fix that?

    private readonly DataManager _dataManager;
    private readonly AuthApi _authApi;

    private IObservableCache<ActiveLoginData, Guid> _logins;

    /// <summary>
    ///     <see cref="ActiveLoginData"> of the currently active
    ///         account, if any.
    ///
    ///     Should not be set directly.
    /// </summary>
    //public LoggedInAccount? ActiveAccount { get => _activeLoginId == null ? null : _logins.Lookup(_activeLoginId.Value).Value; }
    public LoggedInAccount? ActiveAccount { get; private set; }

    /// <summary>
    ///     Raised right before the account seed has been regenerated (if necessary) and AfterActiveAccountUpdate is raised, but after
    ///         the new active account has been set. The single parameter is the
    ///         new account.
    /// </summary>
    public Action<LoggedInAccount?>? BeforeActiveAccountUpdate = null;

    /// <summary>
    ///     Raised when the active account is changed, with the single
    ///         parameter being the new account.
    /// </summary>
    public Action<LoggedInAccount?>? AfterActiveAccountUpdate = null;

    /// <summary>
    ///     Raised when the auth server rejects the active account's token (it expired or was revoked,
    ///         e.g. after a long period of inactivity), so the user has to log in again.
    ///         May be raised off the UI thread.
    /// </summary>
    public event Action<LoggedInAccount>? ActiveAccountLoginExpired;

    /// <summary>
    ///     Sets a new account to be active in by it's ID, or logs out (if possible)
    ///         if none is provided.
    /// </summary>
    /// <param name="value">The account ID, if any.</param>
    /// <exception cref="ArgumentException">Thrown when setting a new active account, but there is no login data for it.</exception>
    public void SetActiveAccountById(Guid? newAccountId)
    {
        if (newAccountId != null)
        {
            var lookup = _logins.Lookup(newAccountId.Value);
            if (!lookup.HasValue)
                throw new ArgumentException("We do not have a login with that ID.");

            SetActiveAccountFull(newAccountId, lookup.Value);
        }
        else
            SetActiveAccountFull(null, null);
    }

    /// <summary>
    ///     If setting a new existing active account, refreshes tokens first.
    ///         Otherwise logs out.
    /// </summary>
    /// <inheritdoc cref="SetActiveAccountById(Guid?)"/>
    public async Task TryRefreshTokensAndSetActiveAccountById(Guid? value)
    {
        if (value.HasValue)
            await RefreshTokens(value.Value);

        SetActiveAccountById(value);
    }

    /// <summary>
    ///     Sets a new account via a <see cref="LoggedInAccount"/>. Logs out
    ///         if none is provided.
    /// </summary>
    public void SetActiveAccount(LoggedInAccount? loggedInAccount)
        => SetActiveAccountFull(loggedInAccount?.UserId, loggedInAccount);

    public void SetActiveAccountFull(Guid? newAccountId, LoggedInAccount? newLoggedInAccount)
    {
        ActiveAccount = newLoggedInAccount;

        this.RaisePropertyChanged(nameof(ActiveAccount));
        _dataManager.SelectedLoginId = newAccountId;

        BeforeActiveAccountUpdate?.Invoke(ActiveAccount);

        if (newAccountId is { } activatedId)
            EnsureSpoofingSeed(activatedId);

        AfterActiveAccountUpdate?.Invoke(ActiveAccount);
    }

    /// <summary>
    ///     Gives the account a spoofing seed of its own if it has none yet. Needs its settings loaded.
    /// </summary>
    private void EnsureSpoofingSeed(Guid userId)
    {
        if (!_dataManager.GetAccountCVarOrDefault(SanabiAccountCVars.ShouldRegenerateSeed, userId))
            return;

        // The spoofing seed derives the HWID and launcher fingerprint: generate it from the OS CSPRNG,
        // never System.Random (which is predictable from observable outputs/time-seeded state).
        var ulongBytes = (Span<byte>)stackalloc byte[8];
        RandomNumberGenerator.Fill(ulongBytes);

        _dataManager.SetAccountCVar(SanabiAccountCVars.SpoofingSeed, userId, BitConverter.ToInt64(ulongBytes));
        _dataManager.SetAccountCVar(SanabiAccountCVars.ShouldRegenerateSeed, userId, false);
        _dataManager.CommitConfig();
    }

    public IObservableCache<LoggedInAccount, Guid> Logins { get; private set; }

#pragma warning disable CS8618 // Non-nullable variable must contain a non-null value when exiting constructor. Consider declaring it as nullable.
    public LoginManager(DataManager cfg, AuthApi authApi)
#pragma warning restore CS8618 // Non-nullable variable must contain a non-null value when exiting constructor. Consider declaring it as nullable.
    {
        _dataManager = cfg;
        _dataManager.SetLoginManager(this);

        _authApi = authApi;
    }

    public void Initialise()
    {
        _logins = _dataManager.Logins
            .Connect()
            .Transform(p => new ActiveLoginData(p))
            .OnItemRemoved(p =>
            {
                if (p.LoginInfo.UserId == ActiveAccount?.UserId)
                    SetActiveAccount(null);
            })
            .AsObservableCache();

        Logins = _logins
            .Connect()
            .Transform((data, guid) => (LoggedInAccount)data)
            .AsObservableCache();
    }

    /// <summary>
    ///     Restores the persisted selected account before the UI or any startup HTTP traffic exists.
    ///     This must happen before startup requests (launcher info, favourites, token checks): otherwise they use
    ///         the logged-out fingerprint and logged-out proxy profile, leaking a direct connection / the wrong
    ///         identity before the account's proxy and spoofed fingerprint are applied. Does nothing if there is no
    ///         valid selected account.
    /// </summary>
    public void RestoreSelectedAccount()
    {
        if (_dataManager.SelectedLoginId is { } selectedLoginId &&
            _logins.Lookup(selectedLoginId).HasValue)
        {
            SetActiveAccount(_logins.Lookup(selectedLoginId).Value);
        }
    }

    /// <summary>
    ///     Refreshes the tokens of all accounts at once, each through its own proxy profile and with its own
    ///         fingerprint. An account whose proxy fails its check sends nothing; the others go on.
    /// </summary>
    public async Task RefreshAllTokens()
    {
        Log.Debug("Refreshing all tokens.");

        await Task.WhenAll(_logins.Items.Select((login, index) => RefreshInTurn(login, index)));
    }

    /// <summary>
    ///     Refreshes one of several accounts, later ones after a short wait. Never throws, so that one account
    ///         cannot fail the rest.
    /// </summary>
    private async Task RefreshInTurn(ActiveLoginData loginData, int index)
    {
        const int delayStart = 2;
        const int delayValue = 200;

        try
        {
            if (index > delayStart)
                await Task.Delay(delayValue * (index - delayStart));

            await RefreshTokens(loginData);
        }
        catch (Exception e)
        {
            Log.Error(e, "Unable to refresh token for {login}", loginData.LoginInfo);
        }
    }

    /// <summary>
    ///     Refreshes token(s) for the specified account given it's login id.
    /// </summary>
    public async Task RefreshTokens(Guid loginId)
        => await RefreshTokens(_logins.Lookup(loginId).Value);

    /// <summary>
    ///     Refreshes token(s) for the specified account.
    /// </summary>
    public async Task RefreshTokens(ActiveLoginData loginData)
    {
        if (loginData.Status == AccountLoginStatus.Expired)
        {
            // Literally don't even bother we already know it's dead and the user has to solve it.
            Log.Debug("Token for {login} is already expired", loginData.LoginInfo);
            return;
        }

        if (loginData.LoginInfo.Token.IsTimeExpired())
        {
            // Oh hey, time expiry.
            Log.Debug("Token for {login} expired due to time", loginData.LoginInfo);
            MarkExpired(loginData);
            return;
        }

        try
        {
            await UpdateSingleAccountStatus(loginData);
        }
        catch (AuthApiException e)
        {
            // TODO: Maybe retry to refresh tokens sooner if an error occured.
            // Ignore, I guess.
            Log.Warning(e, "AuthApiException while trying to refresh token for {login}", loginData.LoginInfo);
        }
    }

    public void AddFreshLogin(LoginInfo info, AuthServerInfo authServerInfo)
    {
        _dataManager.AddLogin(info);

        _dataManager.AssignAccountCVars([info.UserId], typeof(SanabiAccountCVars), overwrite: false);
        SaveAuthServer(info.UserId, authServerInfo);

        _logins.Lookup(info.UserId).Value.SetStatus(AccountLoginStatus.Available);
    }

    /// <summary>
    ///     Makes the server a stored account was just logged in through its only auth server, unless one of its URLs
    ///         is already saved. A new token must never be sent to a server other than the one that issued it.
    /// </summary>
    public void AdoptAuthServer(LoggedInAccount account, AuthServerInfo loggedInThrough)
    {
        EnsureAuthServersLoaded(account);

        if (UsesAuthServer(account, loggedInThrough))
            return;

        account.SupportedAuthServers = [loggedInThrough];
        SaveAuthServer(account.UserId, loggedInThrough);
    }

    /// <summary>
    ///     Finds the stored account a user name typed on the login screen belongs to, and loads its settings.
    /// </summary>
    /// <returns>Null if there is none on that auth server: the same name elsewhere is another account.</returns>
    public LoggedInAccount? FindStoredAccount(string username, AuthServerInfo authServer)
    {
        foreach (var account in _logins.Items)
        {
            if (!string.Equals(account.Username, username.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;

            EnsureAuthServersLoaded(account);
            if (UsesAuthServer(account, authServer))
                return account;
        }

        return null;
    }

    private static bool UsesAuthServer(LoggedInAccount account, AuthServerInfo authServer)
        => account.SupportedAuthServers!
            .SelectMany(server => server.UrlSet.Urls)
            .Select(SanabiAuthManager.NormalizeAuthUrl)
            .Intersect(authServer.UrlSet.Urls.Select(SanabiAuthManager.NormalizeAuthUrl))
            .Any();

    private void SaveAuthServer(Guid userId, AuthServerInfo authServerInfo)
        => _dataManager.SetAccountCVar(SanabiAccountCVars.AuthServers, userId, SanabiAuthManager.SerializeAuthServerDataString(authServerInfo));

    public void UpdateToNewToken(LoggedInAccount account, LoginToken token)
    {
        var cast = (ActiveLoginData)account;
        cast.SetStatus(AccountLoginStatus.Available);
        account.LoginInfo.Token = token;
    }

    /// <summary>
    ///     Logs the account's token out of its auth servers and removes the login, also if they can't be reached.
    /// </summary>
    public async Task Logout(LoggedInAccount account)
    {
        // Footprint: one request per auth server, as in the vanilla launcher. A failed one is not repeated, so
        // that token stays valid on the server until it expires.
        EnsureAuthServersLoaded(account);
        foreach (var authInfo in account.SupportedAuthServers!)
            await _authApi.LogoutTokenAsync(account.LoginInfo.Token.Token, authInfo, account.UserId);

        _dataManager.RemoveLogin(account.LoginInfo);
        _dataManager.CommitConfig();
    }

    /// <summary>
    ///     Loads the account's settings, if <see cref="LoggedInAccount.SupportedAuthServers"/> isn't set yet: its
    ///         auth servers, and the proxy profile and fingerprint its requests need.
    /// </summary>
    public void EnsureAuthServersLoaded(LoggedInAccount account)
    {
        if (account.SupportedAuthServers is { })
            return;

        // An account not activated yet has no settings loaded. Without its saved auth servers, the token
        // would go to the default one, which would then be saved over the user's.
        _dataManager.AssignAccountCVars([account.UserId], typeof(SanabiAccountCVars), overwrite: false);
        EnsureSpoofingSeed(account.UserId);
        SanabiAuthManager.OnAccountUpdated(account);
    }

    /// <exception cref="AuthApiException">Thrown if an API error occured.</exception>
    public Task<AccountLoginStatus> UpdateSingleAccountStatus(LoggedInAccount account)
    {
        return UpdateSingleAccountStatus((ActiveLoginData)account);
    }

    private async Task<AccountLoginStatus> UpdateSingleAccountStatus(ActiveLoginData data)
    {
        EnsureAuthServersLoaded(data);

        foreach (var authInfo in data.SupportedAuthServers!)
        {
            Log.Debug("Auth API is being contacted with login {login}", data.LoginInfo);
            if (data.LoginInfo.Token.ShouldRefresh())
            {
                Log.Debug("Refreshing token for {login}", data.LoginInfo);
                // If we need to refresh the token anyways we'll just
                // implicitly do the "is it still valid" with the refresh request.
                var newTokenHopefully = await _authApi.RefreshTokenAsync(data.LoginInfo.Token.Token, authInfo, data.UserId);
                if (newTokenHopefully == null)
                {
                    // Token expired or whatever?
                    data.SetStatus(AccountLoginStatus.Expired);
                    Log.Debug("Token for {login} expired while refreshing it", data.LoginInfo);

                }
                else
                {
                    Log.Debug("Refreshed token for {login}", data.LoginInfo);
                    data.LoginInfo.Token = newTokenHopefully.Value;
                    data.SetStatus(AccountLoginStatus.Available);
                }
            }
            else if (data.Status == AccountLoginStatus.Unsure)
            {
                var valid = await _authApi.CheckTokenAsync(data.LoginInfo.Token.Token, authInfo, data.UserId);
                Log.Debug("Token for {login} still valid? {valid}", data.LoginInfo, valid);
                data.SetStatus(valid ? AccountLoginStatus.Available : AccountLoginStatus.Expired);
            }
        }

        // Decided only after every auth server answered, so a transient per-server state never prompts.
        if (data.Status == AccountLoginStatus.Expired)
            MarkExpired(data);

        return data.Status;
    }

    /// <summary>
    ///     Marks a login as expired and, if it's the active account, raises
    ///         <see cref="ActiveAccountLoginExpired"/> so the user gets prompted to log in again.
    /// </summary>
    private void MarkExpired(ActiveLoginData data)
    {
        data.SetStatus(AccountLoginStatus.Expired);

        if (ActiveAccount?.UserId == data.UserId)
            ActiveAccountLoginExpired?.Invoke(data);
    }

    public sealed class ActiveLoginData : LoggedInAccount
    {
        public AccountLoginStatus _status;

        public ActiveLoginData(LoginInfo info) : base(info)
        {
        }

        public override AccountLoginStatus Status => _status;

        public void SetStatus(AccountLoginStatus status)
        {
            this.RaiseAndSetIfChanged(ref _status, status, nameof(Status));
            Log.Debug("Setting status for login {account} to {status}", LoginInfo, status);
        }
    }
}
