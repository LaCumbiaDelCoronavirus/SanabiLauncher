using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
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
    private readonly ServerListCollection _allServers = new();

    [Reactive]
    public RefreshListStatus Status { get; private set; } = RefreshListStatus.NotUpdated;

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
            _allServers.Clear();
            Status = RefreshListStatus.UpdatingMaster;

            var requests = await FetchHubs(refresh.Token);
            if (refresh == _refreshCancel)
                Publish(requests);
        }
        catch (Exception e)
        {
            Log.Error(e, "Failed to fetch server list due to exception");
            if (refresh == _refreshCancel)
                Status = RefreshListStatus.Error;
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
    ///     Asks every enabled hub for its servers, returning once all requests have finished one way or another.
    /// </summary>
    private async Task<List<(Task<ServerListEntry[]> Request, Uri Hub)>> FetchHubs(CancellationToken cancel)
    {
        var requests = new List<(Task<ServerListEntry[]> Request, Uri Hub)>();

        // Queue requests: default hub(s)
        foreach (var hubAddress in _enabledDefaultHubs())
            requests.Add((_hubApi.GetServers(UrlFallbackSet.FromSingle(hubAddress), cancel), hubAddress));

        // Queue requests: custom hubs
        foreach (var hub in _dataManager.Hubs.OrderBy(h => h.Priority))
            requests.Add((_hubApi.GetServers(UrlFallbackSet.FromSingle(hub.Address), cancel), hub.Address));

        // Await all requests
        try
        {
            // await Task.Delay(2000, cancel);
            await Task.WhenAll(requests.Select(t => t.Request));
        }
        catch
        {
            // Let's handle any exceptions later, when we have more context
        }

        return requests;
    }

    private void Publish(List<(Task<ServerListEntry[]> Request, Uri Hub)> requests)
    {
        // Server pings are PERMANENTLY DISABLED. This status transition used to correspond to ICMP pings;
        // it now only builds entries from the hub-provided status. Never probe game servers from here:
        // launcher-originated probes before connecting are a detection vector.
        Status = RefreshListStatus.Pinging;
        var servers = MergeResponses(requests, out var allSucceeded);
        Status = RefreshListStatus.UpdatingMaster;

        _allServers.AddItems(servers);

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
    ///     Combines the hub responses, which are in priority order, into one entry per server address.
    /// </summary>
    private static List<ServerStatusData> MergeResponses(
        List<(Task<ServerListEntry[]> Request, Uri Hub)> requests,
        out bool allSucceeded)
    {
        var servers = new List<ServerStatusData>();
        var addresses = new Dictionary<string, string>(); // Server address -> hub that provided it.
        allSucceeded = true;

        foreach (var (request, hub) in requests)
        {
            if (!request.IsCompletedSuccessfully)
            {
                // Footprint: a failed hub is not asked again until the next refresh, as in vanilla. Don't add
                // automatic retries: the hub would see more requests than a vanilla launcher sends.
                LogFailedRequest(request, hub);
                allSucceeded = false;
                continue;
            }

            foreach (var entry in request.Result)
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

        return servers;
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

    private sealed class ServerListCollection : ObservableCollection<ServerStatusData>
    {
        public void AddItems(IEnumerable<ServerStatusData> items)
        {
            foreach (var item in items)
            {
                Items.Add(item);
            }

            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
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
