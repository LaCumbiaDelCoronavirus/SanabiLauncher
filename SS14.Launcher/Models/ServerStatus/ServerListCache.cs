using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Serilog;
using Splat;
using SS14.Launcher.Utility;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using SS14.Launcher.Api;
using SS14.Launcher.Models.Data;
using static SS14.Launcher.Api.HubApi;
using SS14.Launcher.ViewModels;

namespace SS14.Launcher.Models.ServerStatus;

/// <summary>
///     Caches the Hub's server list.
/// </summary>
public sealed class ServerListCache : ReactiveObject, IServerSource
{
    private readonly HubApi _hubApi;
    private readonly DataManager _dataManager;

    private readonly Func<Uri[]> _enabledDefaultHubs;
    private readonly TimeSpan _refreshTimeout;

    /// <summary>
    ///     The refresh in progress. Any other refresh is stale and must not touch the list or the status.
    /// </summary>
    private CancellationTokenSource? _refreshCancel;

    public ObservableCollection<ServerStatusData> AllServers => _allServers;
    private readonly SanabiResetCollection<ServerStatusData> _allServers = new();

    [Reactive]
    public RefreshListStatus Status { get; private set; } = RefreshListStatus.NotUpdated;

    /// <summary>
    ///     False from the start of a refresh until its first servers arrive, while the list still has the old ones.
    /// </summary>
    [Reactive]
    public bool IsListCurrent { get; private set; } = true;

    public ServerListCache()
        : this(
            Locator.Current.GetRequiredService<HubApi>(),
            Locator.Current.GetRequiredService<DataManager>(),
            () => HubSettingsViewModel.EnabledDefaultHubs,
            TimeSpan.FromSeconds(10))
    {
    }

    internal ServerListCache(HubApi hubApi, DataManager dataManager, Func<Uri[]> enabledDefaultHubs,
        TimeSpan refreshTimeout)
    {
        _hubApi = hubApi;
        _dataManager = dataManager;
        _enabledDefaultHubs = enabledDefaultHubs;
        _refreshTimeout = refreshTimeout;
    }

    /// <summary>
    /// This function requests the initial update from the server if one hasn't already been requested.
    /// </summary>
    public void RequestInitialUpdate()
    {
        if (Status == RefreshListStatus.NotUpdated)
        {
            RequestRefresh();
        }
    }

    /// <summary>
    /// This function performs a refresh.
    /// </summary>
    public void RequestRefresh()
    {
        var previous = _refreshCancel;
        var refresh = _refreshCancel = new CancellationTokenSource(_refreshTimeout);
        previous?.Cancel();

        RefreshServerList(refresh);
    }

    private async void RefreshServerList(CancellationTokenSource refresh)
    {
        try
        {
            // The old servers stay until the first new ones arrive, but only to look at.
            // Footprint: don't let them be used meanwhile, vanilla has no list to use during a refresh.
            IsListCurrent = false;
            Status = RefreshListStatus.UpdatingMaster;

            await PublishAsHubsAnswer(refresh, StartHubRequests(refresh.Token));
        }
        catch (Exception e)
        {
            Log.Error(e, "Failed to fetch server list due to exception");
            if (refresh == _refreshCancel)
            {
                Publish([]);
                Status = RefreshListStatus.Error;
            }
        }
        finally
        {
            // A disposed source must not stay around for the next refresh to cancel.
            if (refresh == _refreshCancel)
                _refreshCancel = null;

            refresh.Dispose();
        }
    }

    /// <summary>
    ///     Asks every enabled hub for its servers, all at the same time.
    /// </summary>
    /// <returns>The requests, highest priority first.</returns>
    private List<(Task<ServerListEntry[]> Request, Uri Hub)> StartHubRequests(CancellationToken cancel)
    {
        var requests = new List<(Task<ServerListEntry[]> Request, Uri Hub)>();

        // Queue requests: default hub(s)
        foreach (var hubAddress in _enabledDefaultHubs())
            requests.Add((_hubApi.GetServers(UrlFallbackSet.FromSingle(hubAddress), cancel), hubAddress));

        // Queue requests: custom hubs
        foreach (var hub in _dataManager.Hubs.OrderBy(h => h.Priority))
            requests.Add((_hubApi.GetServers(UrlFallbackSet.FromSingle(hub.Address), cancel), hub.Address));

        return requests;
    }

    /// <summary>
    ///     Shows the servers of each hub once it and all hubs with a higher priority have answered or failed, so one
    ///         slow hub doesn't hold up those before it.
    /// </summary>
    private async Task PublishAsHubsAnswer(CancellationTokenSource refresh,
        List<(Task<ServerListEntry[]> Request, Uri Hub)> requests)
    {
        // Server pings are PERMANENTLY DISABLED. Entries are only built from the hub-provided status. Never probe game
        // servers from here: launcher-originated probes before connecting are a detection vector.
        var servers = new List<ServerStatusData>();
        var addresses = new Dictionary<string, string>(); // Server address -> hub that provided it.
        var allSucceeded = true;

        for (var i = 0; i < requests.Count; i++)
        {
            // Footprint: never skip ahead to a hub that answered sooner. Servers it shares with a hub of higher priority
            // would first be listed under the wrong one, and opening them would ask the wrong hub for their info.
            var (request, hub) = requests[i];
            await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            if (refresh != _refreshCancel)
                return;

            if (request.IsCompletedSuccessfully)
            {
                AddServers(request.Result, hub, servers, addresses);
            }
            else
            {
                // Footprint: a failed hub is not asked again until the next refresh, as in vanilla. Don't add
                // automatic retries: the hub would see more requests than a vanilla launcher sends.
                LogFailedRequest(request, hub);
                allSucceeded = false;
            }

            // Don't rebuild the list for every hub if the next one is there already.
            if (servers.Count != 0 && i + 1 < requests.Count && !requests[i + 1].Request.IsCompleted)
            {
                await PrepareFonts(servers);
                if (refresh != _refreshCancel)
                    return;

                Publish(servers);
            }
        }

        await PrepareFonts(servers);
        if (refresh != _refreshCancel)
            return;

        Publish(servers);

        if (_allServers.Count == 0)
            // We did not get any servers
            Status = RefreshListStatus.Error;
        else if (!allSucceeded)
            // Some hubs succeeded and returned data
            Status = RefreshListStatus.PartialError;
        else
            Status = RefreshListStatus.Updated;
    }

    /// <summary>
    ///     Server names are full of emoji and other scripts. Finding fonts for them while the list is shown would freeze it.
    /// </summary>
    private static Task PrepareFonts(List<ServerStatusData> servers)
        => SanabiFontFallbackCache.Instance?.PrepareAsync(servers.Select(server => server.Name)) ?? Task.CompletedTask;

    private void Publish(List<ServerStatusData> servers)
    {
        // Lists of one refresh only ever grow, so the same length means that the last hubs added nothing.
        if (!IsListCurrent || servers.Count != _allServers.Count)
            _allServers.ReplaceAll(servers);

        IsListCurrent = true;
    }

    /// <summary>
    ///     Adds a hub's servers, except for those that a hub with a higher priority provided already.
    /// </summary>
    private static void AddServers(ServerListEntry[] entries, Uri hub, List<ServerStatusData> servers,
        Dictionary<string, string> addresses)
    {
        foreach (var entry in entries)
        {
            // Don't add server if it was already provided by another hub with higher priority
            if (entry?.Address is { } address && addresses.TryGetValue(address, out var previousHub))
            {
                Log.Verbose("Not adding {Entry} from {ThisHub} because it was already provided by {PreviousHub}",
                    address,
                    hub.AbsoluteUri,
                    previousHub);

                continue;
            }

            if (TryCreateStatusData(entry, hub.AbsoluteUri) is not { } statusData)
                continue;

            addresses.Add(statusData.Address, hub.AbsoluteUri);
            servers.Add(statusData);
        }
    }

    private static void LogFailedRequest(Task request, Uri hub)
    {
        if (request.IsFaulted)
        {
            // request.Exception is non-null, see https://learn.microsoft.com/en-us/dotnet/api/system.threading.tasks.task.isfaulted?view=net-7.0#remarks
            foreach (var ex in request.Exception!.InnerExceptions)
            {
                Log.Warning("Request to hub {HubAddress} failed: {Message}", hub, ex.Message);
            }
        }
        else if (request.IsCanceled)
        {
            Log.Warning("Request to hub {HubAddress} failed: canceled", hub);
        }
    }

    /// <summary>
    ///     Null (and logged) for an entry that can't be used, so that one bad entry doesn't fail the whole list.
    /// </summary>
    private static ServerStatusData? TryCreateStatusData(ServerListEntry? entry, string hubAddress)
    {
        if (entry?.Address == null || entry.StatusData == null)
        {
            Log.Warning("Skipping incomplete server entry {Entry} from {HubAddress}", entry?.Address, hubAddress);
            return null;
        }

        try
        {
            var statusData = new ServerStatusData(entry.Address, hubAddress);
            ServerStatusCache.ApplyStatus(statusData, entry.StatusData, roundTripTime: null);
            return statusData;
        }
        catch (Exception e)
        {
            Log.Warning(e, "Skipping bad server entry {Entry} from {HubAddress}", entry.Address, hubAddress);
            return null;
        }
    }

    void IServerSource.UpdateInfoFor(ServerStatusData statusData)
    {
        if (statusData.HubAddress == null)
        {
            Log.Error("Tried to get server info for hubbed server {Name} without HubAddress set", statusData.Name);
            return;
        }

        ServerStatusCache.UpdateInfoForCore(
            statusData,
            async token => await _hubApi.GetServerInfo(statusData.Address, statusData.HubAddress, token));
    }
}

public class ServerStatusDataWithFallbackName
{
    public readonly ServerStatusData Data;
    public readonly string? FallbackName;

    public ServerStatusDataWithFallbackName(ServerStatusData data, string? name)
    {
        Data = data;
        FallbackName = name;
    }
}

public enum RefreshListStatus
{
    /// <summary>
    /// Hasn't started updating yet?
    /// </summary>
    NotUpdated,

    /// <summary>
    /// Fetching master server list.
    /// </summary>
    UpdatingMaster,

    /// <summary>
    ///     Status entries being prepared after fetching hubs. Historically this was when servers were pinged;
    ///         server pings are permanently disabled (see ServerStatusData remarks for why).
    /// </summary>
    Pinging,

    /// <summary>
    /// Fetched information from ALL servers from the hub.
    /// </summary>
    Updated,

    /// <summary>
    /// A connection error occured when fetching from at least one hub.
    /// </summary>
    PartialError,

    /// <summary>
    /// An error occured.
    /// </summary>
    Error,
}
