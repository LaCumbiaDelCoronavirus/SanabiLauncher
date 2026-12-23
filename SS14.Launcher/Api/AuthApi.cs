using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.Serialization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Serilog;
using SS14.Launcher.Localization;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.SanabiProxy;
using SS14.Launcher.Utility;

namespace SS14.Launcher.Api;

public sealed class AuthApi
{
    private readonly HttpClient _httpClient;
    private readonly DataManager _dataManager;

    public AuthApi(HttpClient http, DataManager dataManager)
    {
        _httpClient = http;
        _dataManager = dataManager;
    }

    private static void BeforeAuthCall()
    {
        Log.Warning($"!!AUTHAPI CALL!!");
    }

    // Footprint: every auth call is a single attempt, as in the vanilla launcher. A failure is reported to the
    // caller and must not be answered with a retry or a follow-up request.
    /// <summary>
    ///     Whether an exception means the request or its response failed, as opposed to a bug worth crashing on.
    ///         Callers are mostly <c>async void</c>, so anything missed here takes the launcher down.
    /// </summary>
    private static bool IsConnectionError(Exception exception) => exception is HttpRequestException
        or AggregateException
        or OperationCanceledException // HttpClient timeout
        or IOException
        or InvalidOperationException // Unusable URL or response charset
        or NotSupportedException // Unsupported URL scheme
        or UriFormatException;

    private static string[] ConnectionErrors(Exception exception)
    {
        if (exception is HttpRequestException or AggregateException)
            return new[] { $"Connection error to authentication server: {exception.Message}" };

        // The text of these can contain the URL, so it only goes to the log.
        return new[] { LocalizationManager.Instance.GetString("auth-error-connection") };
    }

    /// <param name="accountId">The stored account the request belongs to, if any.</param>
    private Task<HttpResponseMessage> PostAsync<T>(UrlFallbackSet url, T body, Guid? accountId)
    {
        var content = JsonContent.Create(body);
        return url.SendAsync(_httpClient,
            target => new HttpRequestMessage(HttpMethod.Post, target) { Content = content }.ForAccount(accountId));
    }

    private const string UnknownErrorText = "Server returned unknown error";

    public async Task<AuthenticateResult> AuthenticateAsync(AuthenticateRequest request)
    {
        BeforeAuthCall();
        try
        {
            var authUrl = request.AuthServerInfo.GetAuthUrl();

            // Only a stored account logs in again by its ID.
            using var resp = await PostAsync(authUrl, request, request.UserId);

            if (resp.IsSuccessStatusCode)
            {
                var respJson = await resp.Content.AsJson<AuthenticateResponse>();
                var token = new LoginToken(respJson.Token, respJson.ExpireTime);
                return new AuthenticateResult(new LoginInfo
                {
                    UserId = respJson.UserId,
                    Token = token,
                    Username = respJson.Username
                });
            }

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                // Login failure.
                var respJson = await resp.Content.AsJson<AuthenticateDenyResponse>();
                return new AuthenticateResult(respJson.Errors ?? new[] { UnknownErrorText }, respJson.Code);
            }

            Log.Error("Server returned unexpected HTTP status code: {responseCode}", resp.StatusCode);
            Log.Debug("Response for error:\n{response}\n{content}", resp, await resp.Content.ReadAsStringAsync());
            // Unknown error? uh oh.
            return new AuthenticateResult(
                new[] { UnknownErrorText },
                AuthenticateDenyResponseCode.UnknownError);
        }
        catch (JsonException e)
        {
            Log.Error(e, "JsonException in AuthenticateAsync");
            return new AuthenticateResult(
                new[] { "Server sent invalid response" },
                AuthenticateDenyResponseCode.UnknownError);
        }
        catch (Exception e) when (IsConnectionError(e))
        {
            Log.Error(e, "Connection error in AuthenticateAsync");
            return new AuthenticateResult(ConnectionErrors(e), AuthenticateDenyResponseCode.UnknownError);
        }
    }

    public async Task<RegisterResult> RegisterAsync(string username, string email, string password, AuthServerInfo authServerInfo)
    {
        BeforeAuthCall();
        try
        {
            var request = new RegisterRequest(username, email, password);

            var authUrl = authServerInfo.GetRegisterUrl();

            using var resp = await _httpClient.PostAsJsonAsync(authUrl, request);

            if (resp.IsSuccessStatusCode)
            {
                var respJson = await resp.Content.AsJson<RegisterResponse>();
                return new RegisterResult(respJson.Status);
            }

            if (resp.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // Register failure.
                var respJson = await resp.Content.AsJson<RegisterResponseError>();
                return new RegisterResult(respJson.Errors ?? new[] { UnknownErrorText });
            }

            Log.Error("Server returned unexpected HTTP status code: {responseCode}", resp.StatusCode);
            Log.Debug("Response for error:\n{response}\n{content}", resp, await resp.Content.ReadAsStringAsync());
            // Unknown error? uh oh.
            return new RegisterResult(new[] { UnknownErrorText });
        }
        catch (JsonException e)
        {
            Log.Error(e, "JsonException in RegisterAsync");
            return new RegisterResult(new[] { "Server sent invalid response" });
        }
        catch (Exception e) when (IsConnectionError(e))
        {
            Log.Error(e, "Connection error in RegisterAsync");
            return new RegisterResult(ConnectionErrors(e));
        }
    }

    /// <param name="accountId">The stored account whose password was forgotten, if known.</param>
    /// <returns>Any errors that occured</returns>
    public async Task<string[]?> ForgotPasswordAsync(string email, AuthServerInfo authServerInfo, Guid? accountId = null)
    {
        BeforeAuthCall();
        try
        {
            var request = new ResetPasswordRequest(email);

            var authUrl = authServerInfo.GetResetPasswordUrl();

            using var resp = await PostAsync(authUrl, request, accountId);

            if (resp.IsSuccessStatusCode)
            {
                return null;
            }

            // Unknown error? uh oh.
            Log.Error("Server returned unexpected HTTP status code: {responseCode}", resp.StatusCode);
            Log.Debug("Response for error:\n{response}\n{content}", resp, await resp.Content.ReadAsStringAsync());
            return new[] { UnknownErrorText };
        }
        catch (Exception e) when (IsConnectionError(e))
        {
            Log.Error(e, "Connection error in ForgotPasswordAsync");
            return ConnectionErrors(e);
        }
    }

    public async Task<string[]?> ResendConfirmationAsync(string email, AuthServerInfo authServerInfo)
    {
        BeforeAuthCall();
        try
        {
            var request = new ResendConfirmationRequest(email);

            var authUrl = authServerInfo.GetResendConfirmationUrl();

            using var resp = await _httpClient.PostAsJsonAsync(authUrl, request);

            if (resp.IsSuccessStatusCode)
            {
                return null;
            }

            // Unknown error? uh oh.
            Log.Error("Server returned unexpected HTTP status code: {responseCode}", resp.StatusCode);
            Log.Debug("Response for error:\n{response}\n{content}", resp, await resp.Content.ReadAsStringAsync());
            return new[] { UnknownErrorText };
        }
        catch (Exception e) when (IsConnectionError(e))
        {
            Log.Error(e, "Connection error in ResendConfirmationAsync");
            return ConnectionErrors(e);
        }
    }

    /// <param name="accountId">The account the token belongs to.</param>
    /// <returns>Null if the server refused to refresh the token (it expired).</returns>
    /// <exception cref="AuthApiException">
    ///     Thrown if an unexpected error occured.
    /// </exception>
    public async Task<LoginToken?> RefreshTokenAsync(string token, AuthServerInfo authServerInfo, Guid accountId)
    {
        BeforeAuthCall();
        try
        {
            var request = new RefreshRequest(token);

            var authUrl = authServerInfo.GetRefreshUrl();

            using var resp = await PostAsync(authUrl, request, accountId);

            if (resp.IsSuccessStatusCode)
            {
                var response = await resp.Content.AsJson<RefreshResponse>();

                return new LoginToken(response.NewToken, response.ExpireTime);
            }

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                Log.Warning("Got unauthorized while trying to refresh token. Guess it expired.");

                return null;
            }

            // Unknown error? uh oh.
            Log.Error("Server returned unexpected HTTP status code: {responseCode}", resp.StatusCode);
            Log.Debug("Response for error:\n{response}\n{content}", resp, await resp.Content.ReadAsStringAsync());

            throw new AuthApiException($"Server returned unexpected HTTP status code: {resp.StatusCode}");
        }
        catch (Exception httpE) when (IsConnectionError(httpE))
        {
            Log.Error(httpE, "Connection error in RefreshTokenAsync");
            throw new AuthApiException("Connection error", httpE);
        }
        catch (JsonException jsonE)
        {
            Log.Error(jsonE, "JsonException in ResendConfirmationAsync");
            throw new AuthApiException("JsonException thrown", jsonE);
        }
    }

    /// <param name="accountId">The account the token belongs to.</param>
    public async Task LogoutTokenAsync(string token, AuthServerInfo authServerInfo, Guid accountId)
    {
        BeforeAuthCall();
        try
        {
            var request = new LogoutRequest(token);

            var authUrl = authServerInfo.GetLogoutUrl();

            using var resp = await PostAsync(authUrl, request, accountId);

            if (resp.IsSuccessStatusCode)
            {
                return;
            }

            // Unknown error? uh oh.
            Log.Error("Server returned unexpected HTTP status code: {responseCode}", resp.StatusCode);
            Log.Debug("Response for error:\n{response}\n{content}", resp, await resp.Content.ReadAsStringAsync());
        }
        catch (Exception httpE) when (IsConnectionError(httpE))
        {
            // Does it make sense to just... swallow this exception? The token will stay "active" until it expires.
            Log.Error(httpE, "Connection error in LogoutTokenAsync");
        }
    }

    /// <summary>
    ///     Check if a token is still valid.
    /// </summary>
    /// <param name="accountId">The account the token belongs to.</param>
    /// <returns>True if the token is still valid.</returns>
    /// <exception cref="AuthApiException">
    ///     Thrown if an unexpected error occured.
    /// </exception>
    public async Task<bool> CheckTokenAsync(string token, AuthServerInfo authServerInfo, Guid accountId)
    {
        BeforeAuthCall();
        try
        {
            var authUrl = authServerInfo.GetPingUrl();

            using var resp = await authUrl.SendAsync(_httpClient, url =>
            {
                var requestMessage = new HttpRequestMessage(HttpMethod.Get, url);
                requestMessage.Headers.Authorization = new AuthenticationHeaderValue("SS14Auth", token);
                return requestMessage.ForAccount(accountId);
            });

            if (resp.IsSuccessStatusCode)
            {
                return true;
            }

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                return false;
            }

            // Unknown error? uh oh.
            Log.Error("Server returned unexpected HTTP status code: {responseCode}", resp.StatusCode);
            Log.Debug("Response for error:\n{response}\n{content}", resp, await resp.Content.ReadAsStringAsync());
            throw new AuthApiException($"Server returned unexpected HTTP status code: {resp.StatusCode}");
        }
        catch (Exception httpE) when (IsConnectionError(httpE))
        {
            // Does it make sense to just... swallow this exception? The token will stay "active" until it expires.
            Log.Error(httpE, "Connection error in CheckTokenAsync");
            throw new AuthApiException("Connection error", httpE);
        }
    }

    // Footprint: this is the login request body, which must stay the vanilla launcher's. AuthServerInfo only picks
    // the URL, so it is never serialized.
    public sealed record AuthenticateRequest(string? Username, Guid? UserId, string Password, [property: JsonIgnore] AuthServerInfo AuthServerInfo, string? TfaCode = null)
    {
        public AuthenticateRequest(string username, string password, AuthServerInfo authServerInfo) : this(username, null, password, authServerInfo, null)
        {

        }

        public AuthenticateRequest(Guid userId, string password, AuthServerInfo authServerInfo) : this(null, userId, password, authServerInfo, null)
        {

        }
    }

    public sealed record AuthenticateResponse(string Token, string Username, Guid UserId, DateTimeOffset ExpireTime);

    public sealed record AuthenticateDenyResponse(string[]? Errors, AuthenticateDenyResponseCode Code);

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum AuthenticateDenyResponseCode
    {
        // @formatter:off
        None = 0,
        InvalidCredentials = 1,
        AccountUnconfirmed = 2,
        TfaRequired = 3,
        TfaInvalid = 4,
        AccountLocked = 5,

        // Not actually from the API, but used internally.
        UnknownError = -1,
        // @formatter:on
    }

    public sealed record RegisterRequest(string Username, string Email, string Password);

    public sealed record RegisterResponse(RegisterResponseStatus Status);

    public sealed record RegisterResponseError(string[]? Errors);

    public sealed record ResetPasswordRequest(string Email);

    public sealed record ResendConfirmationRequest(string Email);

    public sealed record LogoutRequest(string Token);

    public sealed record RefreshRequest(string Token);

    public sealed record RefreshResponse(DateTimeOffset ExpireTime, string NewToken);
}

public readonly struct AuthenticateResult
{
    private readonly LoginInfo? _loginInfo;
    private readonly string[]? _errors;
    public AuthApi.AuthenticateDenyResponseCode Code { get; }

    public AuthenticateResult(LoginInfo loginInfo)
    {
        _loginInfo = loginInfo;
        _errors = null;
        Code = default;
    }

    public AuthenticateResult(string[] errors, AuthApi.AuthenticateDenyResponseCode code)
    {
        _loginInfo = null;
        _errors = errors;
        Code = code;
    }

    public bool IsSuccess => _loginInfo != null;

    public LoginInfo LoginInfo => _loginInfo
                                  ?? throw new InvalidOperationException(
                                      "This AuthenticateResult is not a success.");

    public string[] Errors => _errors
                              ?? throw new InvalidOperationException("This AuthenticateResult is not a failure.");
}

public readonly struct RegisterResult
{
    private readonly RegisterResponseStatus? _status;
    private readonly string[]? _errors;

    public RegisterResult(RegisterResponseStatus status)
    {
        _status = status;
        _errors = null;
    }

    public RegisterResult(string[] errors)
    {
        _status = null;
        _errors = errors;
    }

    public bool IsSuccess => _status != null;

    public RegisterResponseStatus Status => _status
                                            ?? throw new InvalidOperationException(
                                                "This RegisterResult is not a success.");

    public string[] Errors => _errors
                              ?? throw new InvalidOperationException("This RegisterResult is not a failure.");
}

public enum RegisterResponseStatus
{
    Registered,
    RegisteredNeedConfirmation
}

[Serializable]
public class AuthApiException : Exception
{
    public AuthApiException()
    {
    }

    public AuthApiException(string message) : base(message)
    {
    }

    public AuthApiException(string message, Exception inner) : base(message, inner)
    {
    }
}
