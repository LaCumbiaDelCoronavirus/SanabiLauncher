using System;
using System.Net.Http;

namespace SS14.Launcher.Models.SanabiProxy;

/// <summary>
///     Marks requests that belong to one account. The launcher's HTTP client sends them through that account's own
///         proxy profile and with its own fingerprint, whichever account is active. Without the mark, a request uses
///         the active account's.
/// </summary>
public static class SanabiAccountRequest
{
    private static readonly HttpRequestOptionsKey<Guid> AccountKey = new("SanabiAccount");

    /// <param name="accountId">The account, or null if the request belongs to none that is stored here.</param>
    public static HttpRequestMessage ForAccount(this HttpRequestMessage request, Guid? accountId)
    {
        if (accountId is { } userId)
            request.Options.Set(AccountKey, userId);

        return request;
    }

    public static Guid? GetAccount(HttpRequestMessage request)
        => request.Options.TryGetValue(AccountKey, out var userId) ? userId : null;
}
