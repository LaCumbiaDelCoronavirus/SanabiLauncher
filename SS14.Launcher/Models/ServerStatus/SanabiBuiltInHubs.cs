using System;
using Sanabi.Framework.Data;
using SS14.Launcher.Models.Data;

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
}
