using System;
using System.Collections.Generic;
using System.Linq;
using Sanabi.Framework.Data;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Utility;
using SS14.Launcher.ViewModels;

namespace SS14.Launcher.Models.ServerStatus;

/// <summary>
///     Which of the hubs that come with the launcher are asked for servers.
/// </summary>
public static class SanabiBuiltInHubs
{
    /// <summary>
    ///     The enabled ones, highest priority first.
    /// </summary>
    // Footprint: the vanilla launcher never contacts the community hubs, and they'd get our fingerprint header. They must
    // stay off unless the user turns them on.
    public static Uri[] GetEnabled(DataManager dataManager)
    {
        return
        [
            ..dataManager.GetCVar(SanabiCVars.EnableCommunityHubs) ? ConfigConstants.CommunityHubUrls : [],
            ..dataManager.GetCVar(SanabiCVars.EnableStockHub) ? ConfigConstants.OfficialHubUrls : [],
        ];
    }

    /// <summary>
    ///     Every hub to ask in one refresh, each once, highest priority first.
    /// </summary>
    /// <param name="builtIn">The enabled hubs from <see cref="GetEnabled"/>.</param>
    /// <param name="custom">The hubs the user added.</param>
    /// <returns>The URLs to ask, and the address the hub is known by.</returns>
    public static IEnumerable<(UrlFallbackSet Urls, Uri Address)> GetRequests(IEnumerable<Uri> builtIn, IEnumerable<Hub> custom)
    {
        return builtIn.Select(address => (Urls: GetUrls(address), Address: address))
            .Concat(custom.OrderBy(hub => hub.Priority).Select(hub => (Urls: UrlFallbackSet.FromSingle(hub.Address), hub.Address)))
            .DistinctBy(hub => HubSettingsViewModel.NormalizeHubUri(hub.Address.AbsoluteUri));
    }

    // Footprint: as in vanilla, only the official hub has a fallback host, and only for the server list: server info
    // is requested from the main host alone.
    private static UrlFallbackSet GetUrls(Uri address)
        => ConfigConstants.DefaultHubUrls.FirstOrDefault(hub => new Uri(hub.Urls[0]) == address)
           ?? UrlFallbackSet.FromSingle(address);
}
