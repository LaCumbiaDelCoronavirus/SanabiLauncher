#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using Sanabi.Framework.Data;
using SS14.Launcher.Api;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.Logins;
using SS14.Launcher.ViewModels.Login;
using static SS14.Launcher.Tests.SanabiRecordingHttpHandler;

namespace SS14.Launcher.Tests;

/// <summary>
///     Token refresh and logout of stored accounts, and where their tokens are sent.
/// </summary>
[TestFixture]
[NonParallelizable] // Every DataManager uses the same settings.db.
public sealed class SanabiAccountsTest
{
    private const string CustomAuth = "https://custom.invalid/";
    private const string OtherAuth = "https://other.invalid/";

    private static string SettingsDb
        => $"Data Source={Path.Combine(LauncherPaths.DirUserData, "settings.db")};Mode=ReadWriteCreate";

    // DoLogin looks the strings up even when the login succeeded.
    [OneTimeSetUp]
    public void RegisterLocalization() => SanabiAuthApiTest.RegisterLocalization();

    [OneTimeTearDown]
    public void UnregisterLocalization() => SanabiAuthApiTest.UnregisterLocalization();

    [SetUp]
    public void SetUp()
    {
        LauncherPaths.CreateDirs();
        SqliteConnection.ClearAllPools();
        File.Delete(Path.Combine(LauncherPaths.DirUserData, "settings.db"));
    }

    // A token with little time left is refreshed, otherwise it is only checked.
    [TestCase(30, "api/auth/ping")]
    [TestCase(1, "api/auth/refresh")]
    public async Task RefreshAllTokensUsesAndKeepsTheSavedAuthServer(int daysLeft, string path)
    {
        var id = Guid.Empty;
        SaveAccounts(cfg => id = AddAccount(cfg, "custom", CustomAuth, daysLeft));

        var handler = new SanabiRecordingHttpHandler(_ => Json(
            """{"newToken":"new","expireTime":"2100-01-01T00:00:00Z"}"""));
        var (cfg, logins) = Load(handler);

        await logins.RefreshAllTokens();
        cfg.Close();

        Assert.That(handler.Requests.Select(r => r.Uri.AbsoluteUri), Is.EqualTo(new[] { CustomAuth + path }));
        Assert.That(SavedAuthServers(id), Is.EqualTo(CustomAuth));
    }

    [Test]
    public async Task AnAccountThatFailsDoesNotFailTheOthers()
    {
        SaveAccounts(cfg =>
        {
            // A lone separator is a list with a set of no URLs, which can't be used.
            AddAccount(cfg, "broken", ",", 30);
            AddAccount(cfg, "custom", CustomAuth, 30);
        });

        var handler = new SanabiRecordingHttpHandler(_ => Json("{}"));
        var (cfg, logins) = Load(handler);

        await logins.RefreshAllTokens();
        cfg.Close();

        Assert.That(handler.Requests.Select(r => r.Uri.AbsoluteUri), Is.EqualTo(new[] { CustomAuth + "api/auth/ping" }));
    }

    [Test]
    public async Task LogoutRemovesTheAccountItStartedWithEvenIfAnotherBecomesActive()
    {
        Guid first = Guid.Empty, second = Guid.Empty;
        SaveAccounts(setup =>
        {
            first = AddAccount(setup, "first", CustomAuth, 30);
            second = AddAccount(setup, "second", "https://other.invalid/", 30);
        });

        var response = new TaskCompletionSource<HttpResponseMessage>();
        var handler = new SanabiRecordingHttpHandler((_, _) => response.Task);
        var (cfg, logins) = Load(handler);
        logins.SetActiveAccountById(first);

        var logout = logins.Logout(logins.ActiveAccount!);
        logins.SetActiveAccountById(second);
        cfg.Close();
        response.SetResult(Json("{}"));
        await logout;

        Assert.That(logins.ActiveAccount?.UserId, Is.EqualTo(second));
        Assert.That(cfg.Logins.Keys, Is.EqualTo(new[] { second }));
        Assert.That(handler.Requests.Select(r => r.Uri.AbsoluteUri),
            Is.EqualTo(new[] { CustomAuth + "api/auth/logout" }));

        // Committed without the launcher having to close.
        Assert.That(() => SavedLogins(), Is.EqualTo(1).After(10_000, 50));
    }

    [Test]
    public async Task LogoutRemovesTheLoginWhenTheServerCannotBeReached()
    {
        var id = Guid.Empty;
        SaveAccounts(setup => id = AddAccount(setup, "custom", CustomAuth, 30));

        var handler = new SanabiRecordingHttpHandler(_ => throw new HttpRequestException("Unreachable."));
        var (cfg, logins) = Load(handler);
        logins.SetActiveAccountById(id);

        await logins.Logout(logins.ActiveAccount!);
        cfg.Close();

        Assert.That(logins.ActiveAccount, Is.Null);
        Assert.That(SavedLogins(), Is.Zero);
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task LogoutOfAnAccountNotActivatedTellsItsOwnAuthServerOnce()
    {
        SaveAccounts(setup => AddAccount(setup, "custom", CustomAuth, 30));

        var handler = new SanabiRecordingHttpHandler(_ => Json("{}"));
        var (cfg, logins) = Load(handler);

        await logins.Logout(logins.Logins.Items.Single());
        cfg.Close();

        Assert.That(SavedLogins(), Is.Zero);
        Assert.That(handler.Requests.Select(r => r.Uri.AbsoluteUri),
            Is.EqualTo(new[] { CustomAuth + "api/auth/logout" }));
    }

    [Test]
    public async Task LoggingInAgainToAnAccountNotActivatedLogsTheOldTokenOut()
    {
        var id = Guid.Empty;
        SaveAccounts(setup => id = AddAccount(setup, "custom", CustomAuth, -1));

        var bodies = new List<string>();
        var handler = new SanabiRecordingHttpHandler(async (message, cancel) =>
        {
            bodies.Add(await message.Content!.ReadAsStringAsync(cancel));
            return Json("{}");
        });
        var (cfg, logins) = Load(handler);
        var authApi = new AuthApi(new HttpClient(handler), cfg);

        // Logged in through another server, so that the logout can only have got its URL from the saved ones.
        await LogInAgain(id, OtherAuth, logins, authApi);
        cfg.Close();

        Assert.That(handler.Requests.Select(r => r.Uri.AbsoluteUri),
            Is.EqualTo(new[] { CustomAuth + "api/auth/logout" }));
        Assert.That(bodies.Single(), Does.Contain("\"token\"").IgnoreCase);
        Assert.That(logins.ActiveAccount?.UserId, Is.EqualTo(id));
        Assert.That(logins.ActiveAccount?.Status, Is.EqualTo(AccountLoginStatus.Available));
        Assert.That(SavedToken(id), Is.EqualTo("new"));
        Assert.That(SavedAuthServers(id), Is.EqualTo(OtherAuth));
    }

    [Test]
    public async Task TokenFromAReLoginIsLaterSentOnlyToTheServerThatIssuedIt()
    {
        var id = Guid.Empty;
        SaveAccounts(setup => id = AddAccount(setup, "custom", CustomAuth, 30));

        var handler = new SanabiRecordingHttpHandler(_ => Json("{}"));
        var (cfg, logins) = Load(handler);
        await LogInAgain(id, OtherAuth, logins, new AuthApi(new HttpClient(handler), cfg));
        cfg.Close();

        // The next launch, where the token has to be checked.
        (cfg, logins) = Load(handler);
        await logins.RefreshAllTokens();
        cfg.Close();

        Assert.That(handler.Requests.Select(r => r.Uri.AbsoluteUri),
            Is.EqualTo(new[] { CustomAuth + "api/auth/logout", OtherAuth + "api/auth/ping" }));
    }

    [Test]
    public async Task ReLoggingInThroughASavedServerKeepsTheList()
    {
        const string saved = CustomAuth + "," + OtherAuth + "|https://second.invalid/";
        var id = Guid.Empty;
        SaveAccounts(setup => id = AddAccount(setup, "custom", saved, 30));

        var handler = new SanabiRecordingHttpHandler(_ => Json("{}"));
        var (cfg, logins) = Load(handler);
        await LogInAgain(id, OtherAuth, logins, new AuthApi(new HttpClient(handler), cfg));
        cfg.Close();

        Assert.That(SavedAuthServers(id), Is.EqualTo(saved));
        Assert.That(logins.ActiveAccount?.SupportedAuthServers, Has.Count.EqualTo(2));
    }

    [TestCase(CustomAuth, CustomAuth)]
    [TestCase(CustomAuth + "," + OtherAuth + "|https://second.invalid/", CustomAuth)]
    [TestCase("https://auth.spacestation14.com/,https://auth.fallback.spacestation14.com/",
        SanabiAuthManager.DefaultEnterableAuthUrl)]
    [TestCase(SanabiAccountCVars.AuthServersDefaultSerializedNullEscapeValue, SanabiAuthManager.DefaultEnterableAuthUrl)]
    public void ExpiredLoginSendsThePasswordToTheAccountsAuthServer(string saved, string expected)
    {
        SaveAccounts(setup => AddAccount(setup, "account", saved, -1));

        // Never answers: only where the password goes matters.
        var handler = new SanabiRecordingHttpHandler((_, _) => new TaskCompletionSource<HttpResponseMessage>().Task);
        var (cfg, logins) = Load(handler);
        var screen = new ExpiredLoginViewModel(null!, cfg, new AuthApi(new HttpClient(handler), cfg), logins,
            logins.Logins.Items.Single()) { EditingPassword = "pass" };

        screen.OnLogInButtonPressed();
        cfg.Close();

        Assert.That(screen.EditingPrimaryAuthServer, Is.EqualTo(expected));
        Assert.That(handler.Requests.Select(r => r.Uri.AbsoluteUri),
            Is.EqualTo(new[] { expected + "api/auth/authenticate" }));
    }

    private static Task LogInAgain(Guid id, string authUrl, LoginManager logins, AuthApi authApi)
    {
        var request = new AuthApi.AuthenticateRequest("custom", "pass", new AuthServerInfo(new([authUrl])));
        var token = new LoginToken("new", DateTimeOffset.UtcNow.AddDays(30));
        var response = new AuthenticateResult(new LoginInfo { UserId = id, Username = "custom", Token = token });

        // The view model is only used when the login fails.
        return LoginViewModel.DoLogin<LoginViewModel>(null!, request, response, logins, authApi);
    }

    [TestCase("username", """{"username":"user","userId":null,"password":"pass","tfaCode":null}""")]
    [TestCase("userId",
        """{"username":null,"userId":"11111111-2222-3333-4444-555555555555","password":"pass","tfaCode":null}""")]
    [TestCase("stored", """{"username":"user","userId":null,"password":"pass","tfaCode":null}""")]
    [TestCase("tfa", """{"username":"user","userId":null,"password":"pass","tfaCode":"123456"}""")]
    public async Task LoginRequestBodyIsTheVanillaLaunchers(string form, string expected)
    {
        var server = new AuthServerInfo(new([CustomAuth]));
        var request = form switch
        {
            "username" => new AuthApi.AuthenticateRequest("user", "pass", server),
            "userId" => new AuthApi.AuthenticateRequest(
                Guid.Parse("11111111-2222-3333-4444-555555555555"), "pass", server),
            "stored" => new AuthApi.AuthenticateRequest("user", "pass", server) { StoredAccountId = Guid.NewGuid() },
            _ => new AuthApi.AuthenticateRequest("user", "pass", server) { TfaCode = "123456" },
        };

        var body = "";
        var handler = new SanabiRecordingHttpHandler(async (message, cancel) =>
        {
            body = await message.Content!.ReadAsStringAsync(cancel);
            return Json("{}", HttpStatusCode.InternalServerError);
        });

        await new AuthApi(new HttpClient(handler), null!).AuthenticateAsync(request);

        Assert.That(body, Is.EqualTo(expected));
    }

    private static void SaveAccounts(Action<DataManager> add)
    {
        var cfg = new DataManager();
        cfg.Load();
        add(cfg);
        cfg.Close();
    }

    private static Guid AddAccount(DataManager cfg, string name, string authServers, int daysLeft)
    {
        var id = Guid.NewGuid();
        cfg.AddLogin(new LoginInfo
        {
            UserId = id,
            Username = name,
            Token = new LoginToken("token", DateTimeOffset.UtcNow.AddDays(daysLeft)),
        });
        cfg.AssignAccountCVars([id], typeof(SanabiAccountCVars), overwrite: false);
        cfg.SetAccountCVar(SanabiAccountCVars.AuthServers, id, authServers);
        return id;
    }

    /// <summary>
    ///     The launcher as just started: no account has been activated, so none has its settings loaded.
    /// </summary>
    private static (DataManager, LoginManager) Load(SanabiRecordingHttpHandler handler)
    {
        var cfg = new DataManager();
        cfg.Load();
        var logins = new LoginManager(cfg, new AuthApi(new HttpClient(handler), cfg));
        SanabiAuthManager.Initialize(cfg);
        logins.AfterActiveAccountUpdate += SanabiAuthManager.OnAccountUpdated;
        logins.Initialise();
        return (cfg, logins);
    }

    private static string? SavedAuthServers(Guid id)
    {
        using var connection = new SqliteConnection(SettingsDb);
        return connection.QuerySingleOrDefault<string>("SELECT Value FROM Config WHERE Key = @key",
            new { key = DataManager.GetAccountCVarIdentifier(SanabiAccountCVars.AuthServers, id) });
    }

    private static string SavedToken(Guid id)
    {
        var cfg = new DataManager();
        cfg.Load();
        var token = cfg.Logins.Lookup(id).Value.Token.Token;
        cfg.Close();
        return token;
    }

    private static long SavedLogins()
    {
        using var connection = new SqliteConnection(SettingsDb);
        return connection.QuerySingle<long>("SELECT COUNT(*) FROM Login");
    }
}
