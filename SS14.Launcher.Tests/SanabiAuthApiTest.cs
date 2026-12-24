#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Linguini.Bundle.Builder;
using NUnit.Framework;
using Splat;
using SS14.Launcher.Api;
using SS14.Launcher.Localization;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.Logins;
using SS14.Launcher.ViewModels.Login;
using static SS14.Launcher.Tests.SanabiRecordingHttpHandler;

namespace SS14.Launcher.Tests;

/// <summary>
///     Auth calls against unusable responses and URLs, and the check on the auth server URL the user types.
/// </summary>
[TestFixture]
[NonParallelizable] // Registers the localization manager process-wide.
public sealed class SanabiAuthApiTest
{
    private const string AuthUrl = "https://auth.invalid/";

    public enum Failure
    {
        UnknownCharset,
        CancelledBody,
        UnparsableUrl,
    }

    [OneTimeSetUp]
    public static void RegisterLocalization()
    {
        // The real strings need Avalonia's asset loader. With no strings, GetString returns the key.
        var loc = new LocalizationManager(null!);
        var bundle = LinguiniBuilder.Builder().CultureInfo(new CultureInfo("en-US")).SkipResources().UncheckedBuild();
        typeof(LocalizationManager).GetField("_bundle", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(loc, bundle);
        Locator.CurrentMutable.RegisterConstant(loc);
    }

    [OneTimeTearDown]
    public static void UnregisterLocalization() => Locator.CurrentMutable.UnregisterCurrent<LocalizationManager>();

    [Test]
    public async Task RequestsThatCannotSucceedReportAnErrorAfterOneAttempt(
        [Values] Failure failure,
        [Values(HttpStatusCode.OK, HttpStatusCode.InternalServerError)] HttpStatusCode code)
    {
        var handler = new SanabiRecordingHttpHandler(_ => new HttpResponseMessage(code) { Content = Content(failure) });
        var api = new AuthApi(new HttpClient(handler), null!);
        var server = Server(failure == Failure.UnparsableUrl ? "https://[unparsable/" : AuthUrl);
        var attempts = failure == Failure.UnparsableUrl ? 0 : 1;

        // Calls that never read a successful response's body cannot fail on it.
        var readsBody = code != HttpStatusCode.OK || failure == Failure.UnparsableUrl;

        var sent = 0;
        void AssertAttempted(string call)
        {
            sent += attempts;
            Assert.That(handler.Requests, Has.Count.EqualTo(sent), call);
        }

        var login = await api.AuthenticateAsync(new AuthApi.AuthenticateRequest("user", "password", server));
        AssertAttempted("authenticate");
        Assert.That(login.Code, Is.EqualTo(AuthApi.AuthenticateDenyResponseCode.UnknownError));
        Assert.That(login.Errors, Has.Length.EqualTo(1));

        var register = await api.RegisterAsync("user", "a@b.invalid", "password", server);
        AssertAttempted("register");
        Assert.That(register.Errors, Has.Length.EqualTo(1));

        var resend = await api.ResendConfirmationAsync("a@b.invalid", server);
        AssertAttempted("resend confirmation");
        Assert.That(resend, readsBody ? Has.Length.EqualTo(1) : Is.Null);

        Assert.ThrowsAsync<AuthApiException>(() => api.RefreshTokenAsync("token", server, Guid.NewGuid()));
        AssertAttempted("refresh");

        if (readsBody)
            Assert.ThrowsAsync<AuthApiException>(() => api.CheckTokenAsync("token", server, Guid.NewGuid()));
        else
            Assert.That(await api.CheckTokenAsync("token", server, Guid.NewGuid()), Is.True);

        AssertAttempted("check token");

        Assert.DoesNotThrowAsync(() => api.LogoutTokenAsync("token", server, Guid.NewGuid()));
        AssertAttempted("logout");
    }

    [Test]
    public async Task NewFailuresDoNotShowExceptionText()
    {
        var handler = new SanabiRecordingHttpHandler(_ => Json("{}"));
        var api = new AuthApi(new HttpClient(handler), null!);

        var errors = await api.ResendConfirmationAsync("a@b.invalid", Server("https://[unparsable/"));

        Assert.That(errors, Is.EqualTo(new[] { "auth-error-connection" }));
    }

    [Test]
    public async Task DenialsWithoutErrorsStillHaveOne()
    {
        var handler = new SanabiRecordingHttpHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("register")
                ? Json("{}", HttpStatusCode.UnprocessableEntity)
                : Json("""{"code":"TfaRequired"}""", HttpStatusCode.Unauthorized));
        var api = new AuthApi(new HttpClient(handler), null!);

        var login = await api.AuthenticateAsync(new AuthApi.AuthenticateRequest("user", "password", Server(AuthUrl)));
        var register = await api.RegisterAsync("user", "a@b.invalid", "password", Server(AuthUrl));

        Assert.Multiple(() =>
        {
            Assert.That(login.Code, Is.EqualTo(AuthApi.AuthenticateDenyResponseCode.TfaRequired));
            Assert.That(login.Errors, Has.Length.EqualTo(1));
            Assert.That(register.Errors, Has.Length.EqualTo(1));
            Assert.That(handler.Requests, Has.Count.EqualTo(2));
        });
    }

    [TestCase("https://auth.invalid", AuthUrl)]
    [TestCase("  https://auth.invalid/ \n", AuthUrl)]
    [TestCase("http://localhost:5000/auth", "http://localhost:5000/auth/")]
    public void UsableAuthUrlIsAccepted(string typed, string expected)
    {
        Assert.That(SanabiAuthManager.TryGetInfoFromUrl(typed, out var info), Is.True);
        Assert.That(info!.UrlSet.Urls, Is.EqualTo(new[] { expected }));
    }

    [TestCase(null)]
    [TestCase("   ")]
    [TestCase("auth.invalid")]
    [TestCase("/auth")]
    [TestCase("ftp://auth.invalid/")]
    [TestCase("https://")]
    [TestCase("https://a.invalid/,https://b.invalid/")]
    [TestCase("https://a.invalid/|https://b.invalid/")]
    public void UnusableAuthUrlIsRejected(string? typed)
    {
        Assert.That(SanabiAuthManager.TryGetInfoFromUrl(typed, out _), Is.False);
    }

    public static IEnumerable<string> Screens => ["login", "expired", "register", "confirm", "resend"];

    [TestCaseSource(nameof(Screens))]
    public void UnusableAuthUrlShowsAnErrorAndSendsNothing(string screen)
    {
        // Never answers, so that a screen which does send stops there instead of logging in.
        var handler = new SanabiRecordingHttpHandler((_, _) => new TaskCompletionSource<HttpResponseMessage>().Task);
        var (viewModel, submit) = Screen(screen, new AuthApi(new HttpClient(handler), null!), "https://a.invalid/,x");

        submit();

        var overlay = viewModel.OverlayControl as AuthErrorsOverlayViewModel;
        Assert.That(handler.Requests, Is.Empty);
        Assert.That(overlay?.Title, Is.EqualTo("auth-server-url-invalid-title"));
        Assert.That(viewModel.Busy, Is.False);

        // Closing it stays on the screen; there is no parent here to switch away with.
        overlay!.Ok();
        Assert.That(viewModel.OverlayControl, Is.Null);
    }

    // The screens that do not commit the config or log in afterwards, which needs a loaded launcher.
    [TestCase("resend", "api/auth/resendConfirmation")]
    public void TypedAuthUrlIsTrimmedAndUsed(string screen, string path)
    {
        var handler = new SanabiRecordingHttpHandler(_ => Json("{}"));
        var (_, submit) = Screen(screen, new AuthApi(new HttpClient(handler), null!), " https://auth.invalid ");

        submit();

        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        Assert.That(handler.Requests[0].Uri.AbsoluteUri, Is.EqualTo(AuthUrl + path));
    }

    [TestCase("login")]
    [TestCase("expired")]
    public void ForgotPasswordOpensTheWebsiteAndSendsNothing(string screen)
    {
        var handler = new SanabiRecordingHttpHandler(_ => Json("{}"));
        var api = new AuthApi(new HttpClient(handler), null!);
        var opened = new List<string>();
        BaseLoginViewModel viewModel;
        if (screen == "login")
        {
            viewModel = new LoginViewModel(null!, api, null!, null!) { OpenUri = opened.Add };
        }
        else
        {
            var account = new LoginManager.ActiveLoginData(new LoginInfo { Username = "user" });
            account.SupportedAuthServers = [];
            var logins = new LoginManager(new DataManager(), api);
            viewModel = new ExpiredLoginViewModel(null!, null!, api, logins, account) { OpenUri = opened.Add };
        }

        viewModel.ForgotPasswordPressed();

        Assert.That(opened,
            Is.EqualTo(new[] { "https://account.spacestation14.com/Identity/Account/ForgotPassword" }));
        Assert.That(handler.Requests, Is.Empty);

        // The buttons bind by name at runtime, so a wrong one would only be silently dead.
        var view = screen == "login" ? "LoginView.xaml" : "ExpiredLoginView.xaml";
        Assert.That(File.ReadAllText(Path.Combine(SourceDirectory(), "../SS14.Launcher/Views/Login", view)),
            Does.Contain("Command=\"{Binding ForgotPasswordPressed}\""));
    }

    [TestCase("https://auth.spacestation14.com/", true)]
    [TestCase("https://auth.fallback.spacestation14.com/", true)]
    [TestCase("https://AUTH.spacestation14.com:443", true)]
    [TestCase("https://auth.example.invalid/", false)]
    public void PasswordsAreResetOnTheWebsiteForTheOfficialServerOnly(string authServer, bool official)
    {
        var api = new AuthApi(new HttpClient(new SanabiRecordingHttpHandler(_ => Json("{}"))), null!);
        var account = new LoginManager.ActiveLoginData(new LoginInfo { Username = "user" });
        account.SupportedAuthServers = [Server(authServer)];
        var opened = new List<string>();
        var viewModel = new ExpiredLoginViewModel(null!, null!, api, new LoginManager(new DataManager(), api), account)
            { OpenUri = opened.Add };

        viewModel.ForgotPasswordPressed();

        Assert.That(viewModel.CanResetPassword, Is.EqualTo(official));
        Assert.That(opened, Has.Count.EqualTo(official ? 1 : 0));
    }

    private static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    private static (BaseLoginViewModel, Action Submit) Screen(string name, AuthApi api, string url)
    {
        switch (name)
        {
            case "login":
                var login = new LoginViewModel(null!, api, null!, null!)
                    { EditingUsername = "user", EditingPassword = "password", EditingPrimaryAuthServer = url };
                return (login, login.OnLogInButtonPressed);
            case "expired":
                var account = new LoginManager.ActiveLoginData(new LoginInfo { Username = "user" });
                account.SupportedAuthServers = []; // Loaded already, so the screen reads no settings.
                var logins = new LoginManager(new DataManager(), api);
                var expired = new ExpiredLoginViewModel(null!, null!, api, logins, account) { EditingPrimaryAuthServer = url };
                return (expired, expired.OnLogInButtonPressed);
            case "register":
                var register = new RegisterViewModel(null!, null!, api, null!)
                {
                    EditingUsername = "user", EditingEmail = "a@b.invalid", EditingPassword = "password",
                    EditingPasswordConfirm = "password", Is13OrOlder = true, EditingPrimaryAuthServer = url,
                };
                return (register, register.OnRegisterInButtonPressed);
            case "confirm":
                var confirm = new RegisterNeedsConfirmationViewModel(null!, api, "user", "password", null!, null!)
                    { EditingPrimaryAuthServer = url };
                return (confirm, confirm.ConfirmButtonPressed);
            default:
                var resend = new ResendConfirmationViewModel(null!, api) { EditingPrimaryAuthServer = url };
                return (resend, resend.SubmitPressed);
        }
    }

    private static AuthServerInfo Server(string url) => new(new([url]));

    private static HttpContent Content(Failure failure)
    {
        if (failure == Failure.CancelledBody)
            return new CancelledContent();

        var content = new StringContent("{}");
        if (failure == Failure.UnknownCharset)
            content.Headers.ContentType!.CharSet = "no-such-charset";

        return content;
    }

    /// <summary>
    ///     A body whose read is cancelled, as by a timeout.
    /// </summary>
    private sealed class CancelledContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => Task.FromException(new TaskCanceledException());

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
