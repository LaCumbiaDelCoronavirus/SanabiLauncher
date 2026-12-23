namespace SS14.Launcher.Models.ServerStatus;

public static class SanabiRefreshStatus
{
    /// <summary>
    ///     False while the hub list is loading. As in vanilla, a refresh asked for then is ignored: starting over
    ///         would send the hubs (and favourite servers) more requests than a vanilla launcher does.
    /// </summary>
    public static bool AllowsRefresh(this RefreshListStatus status)
        => status is not (RefreshListStatus.UpdatingMaster or RefreshListStatus.Pinging);
}
