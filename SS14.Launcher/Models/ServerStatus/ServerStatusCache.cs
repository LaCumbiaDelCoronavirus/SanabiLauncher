using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;
using Splat;
using SS14.Launcher.Api;
using SS14.Launcher.Models.SanabiDownload;
using SS14.Launcher.Utility;

namespace SS14.Launcher.Models.ServerStatus;

/// <summary>
///     Caches information pulled from servers and updates it asynchronously.
/// </summary>
public sealed class ServerStatusCache : IServerSource
{
    // Yes this class "memory leaks" because it never frees these data objects.
    // Oh well!
    private readonly Dictionary<string, CacheReg> _cachedData = new();
    public readonly HttpClient _http;

    /// <summary>
    ///     Latest instance, so server entry view models can trigger info updates without dependency injection.
    /// </summary>
    public static ServerStatusCache Instance = null!;

    public ServerStatusCache()
    {
        Instance = this;
        _http = Locator.Current.GetRequiredService<HttpClient>();
    }

    /// <summary>
    ///     Gets an uninitialized status for a server address.
    ///     This does NOT start fetching the data.
    /// </summary>
    /// <param name="serverAddress">The address of the server to fetch data for.</param>
    public ServerStatusData GetStatusFor(string serverAddress)
    {
        if (_cachedData.TryGetValue(serverAddress, out var reg))
            return reg.Data;

        var data = new ServerStatusData(serverAddress);
        reg = new CacheReg(data);
        _cachedData.Add(serverAddress, reg);

        return data;
    }

    /// <summary>
    ///     Do the initial status update for a server status. This only acts once.
    /// </summary>
    public void InitialUpdateStatus(ServerStatusData data)
    {
        var reg = _cachedData[data.Address];
        if (reg.DidInitialStatusUpdate)
            return;

        UpdateStatusFor(reg);
    }

    private async void UpdateStatusFor(CacheReg reg)
    {
        reg.DidInitialStatusUpdate = true;
        await reg.Semaphore.WaitAsync();
        var cancelSource = reg.Cancellation = new CancellationTokenSource();
        var cancel = cancelSource.Token;
        try
        {
            await UpdateStatusFor(reg.Data, _http, cancel);
        }
        finally
        {
            reg.Semaphore.Release();
        }
    }

    /// <summary>
    ///     Fetches the status of one server into <paramref name="data"/>. Never throws; once
    ///         <paramref name="cancel"/> is cancelled, whoever cancelled owns the state and nothing is written.
    /// </summary>
    public static async Task UpdateStatusFor(ServerStatusData data, HttpClient http, CancellationToken cancel)
    {
        try
        {
            if (!UriHelper.TryParseSs14Uri(data.Address, out var parsedAddress))
            {
                Log.Warning("Server {Server} has invalid URI {Uri}", data.Name, data.Address);
                data.Status = ServerStatusCode.Offline;
                return;
            }

            var statusAddr = UriHelper.GetServerStatusAddress(parsedAddress);
            data.Status = ServerStatusCode.FetchingStatus;

            var status = await FetchStatus(http, statusAddr, cancel);
            cancel.ThrowIfCancellationRequested();

            ApplyStatus(data, status, null);
        }
        catch (Exception) when (cancel.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            // Footprint: a failed status request is not retried, the user has to refresh. Vanilla asks once per
            // refresh too. Don't add a retry here: it would be extra traffic to the game server.
            if (e is not (JsonException or HttpRequestException or InvalidDataException or IOException
                or AggregateException or OperationCanceledException))
            {
                Log.Error(e, "Unexpected error while fetching the status of {Server}", data.Address);
            }

            data.Status = ServerStatusCode.HostErr;
        }
    }

    private static async Task<ServerApi.ServerStatus> FetchStatus(HttpClient http, Uri statusAddr,
        CancellationToken cancel)
    {
        // Server pings are PERMANENTLY DISABLED: this status GET is the only request the launcher makes to
        // this game server here. Do not add ICMP/UDP/TCP/HTTP probes before connecting — launcher-originated
        // probes are a detection vector, and status is fetched automatically for favourites/startup.

        // geg launchercacas what is this VVV
        // await Task.Delay(Random.Shared.Next(150, 5000), cancel);

        // Before the timeout starts, waiting for our turn isn't the server's fault.
        using (await SanabiDownloadPriority.EnterBackgroundRequestAsync(cancel))
        using (var linkedToken = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            linkedToken.CancelAfter(ConfigConstants.ServerStatusTimeout);

            return await http.GetFromJsonAsync<ServerApi.ServerStatus>(statusAddr, linkedToken.Token)
                   ?? throw new InvalidDataException();
        }
    }

    public static void ApplyStatus(ServerStatusData data, ServerApi.ServerStatus status, TimeSpan? roundTripTime)
    {
        data.Status = ServerStatusCode.Online;
        data.Name = status.Name;
        data.PlayerCount = Math.Max(0, status.PlayerCount);
        data.SoftMaxPlayerCount = Math.Max(0, status.SoftMaxPlayerCount);

        data.MapName = status.Map ?? "N/A";
        data.Preset = status.DisplayedPreset ?? "N/A";

        switch (status.RunLevel)
        {
            case ServerApi.GameRunLevel.InRound:
                data.RoundStatus = GameRoundStatus.InRound;
                break;
            case ServerApi.GameRunLevel.PostRound:
            case ServerApi.GameRunLevel.PreRoundLobby:
                data.RoundStatus = GameRoundStatus.InLobby;
                break;
            default:
                data.RoundStatus = GameRoundStatus.Unknown;
                break;
        }

        // The server controls this, so an unreadable time means no time rather than an exception.
        data.RoundStartTime = DateTime.TryParse(status.RoundStartTime, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var roundStartTime)
            ? roundStartTime
            : null;

        // JSON allows null elements, which tag inference and the filters don't expect.
        var baseTags = status.Tags?.Where(tag => tag != null).ToArray() ?? [];
        status = status with { Tags = baseTags };
        var inferredTags = ServerTagInfer.InferTags(status);

        data.Tags = baseTags.Concat(inferredTags).ToArray();
    }

    public static async void UpdateInfoForCore(ServerStatusData data, Func<CancellationToken, Task<ServerInfo?>> fetch)
        => await FetchInfoInto(data, fetch);

    /// <summary>
    ///     Body of <see cref="UpdateInfoForCore"/>. Never throws, and writes nothing once a newer fetch has
    ///         replaced <see cref="ServerStatusData.InfoCancel"/>.
    /// </summary>
    internal static async Task FetchInfoInto(ServerStatusData data, Func<CancellationToken, Task<ServerInfo?>> fetch)
    {
        if (data.StatusInfo == ServerStatusInfoCode.Fetching)
            return;

        if (data.Status != ServerStatusCode.Online)
        {
            Log.Error("Refusing to fetch info for server {Server} before we know it's online", data.Address);
            return;
        }

        data.InfoCancel?.Cancel();
        var cancelSource = data.InfoCancel = new CancellationTokenSource();
        var cancel = cancelSource.Token;

        try
        {
            data.StatusInfo = ServerStatusInfoCode.Fetching;

            ServerInfo info;
            using (var linkedToken = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                linkedToken.CancelAfter(ConfigConstants.ServerStatusTimeout);

                info = await fetch(linkedToken.Token) ?? throw new InvalidDataException();
            }

            if (data.InfoCancel != cancelSource)
                return;

            cancel.ThrowIfCancellationRequested();

            data.StatusInfo = ServerStatusInfoCode.Fetched;
            data.Description = info.Desc;
            data.Links = info.Links;
        }
        catch (Exception e)
        {
            if (data.InfoCancel != cancelSource)
                return;

            if (cancel.IsCancellationRequested)
            {
                data.StatusInfo = ServerStatusInfoCode.NotFetched;
                return;
            }

            // Footprint: a failed or timed out info request is not retried until the entry is expanded again or
            // its status changes, as in vanilla. Don't refetch on StatusInfo changes: that would loop.
            if (e is not (JsonException or HttpRequestException or InvalidDataException or OperationCanceledException))
                Log.Error(e, "Unexpected error while fetching info for {Server}", data.Address);

            data.StatusInfo = ServerStatusInfoCode.Error;
        }
    }

    public void Refresh()
    {
        // TODO: This refreshes everything.
        // Which means if you're hitting refresh on your home page, it'll refresh the servers list too.
        // This is wasteful.

        foreach (var datum in _cachedData.Values)
        {
            if (!datum.DidInitialStatusUpdate)
                continue;

            datum.Cancellation?.Cancel();
            datum.Data.InfoCancel?.Cancel();

            datum.Data.StatusInfo = ServerStatusInfoCode.NotFetched;
            datum.Data.Links = null;
            datum.Data.Description = null;
            datum.Data.ForgetHostLookup();

            UpdateStatusFor(datum);
        }
    }

    public void Clear()
    {
        foreach (var value in _cachedData.Values)
        {
            value.Cancellation?.Cancel();
            value.Data.InfoCancel?.Cancel();
        }

        _cachedData.Clear();
    }

    void IServerSource.UpdateInfoFor(ServerStatusData statusData)
    {
        UpdateInfoForCore(statusData, async cancel =>
        {
            var uriBuilder = new UriBuilder(UriHelper.GetServerInfoAddress(statusData.Address));
            uriBuilder.Query = "?can_skip_build=1";
            return await _http.GetFromJsonAsync<ServerInfo>(uriBuilder.ToString(), cancel);
        });
    }

    private sealed class CacheReg
    {
        public readonly ServerStatusData Data;
        public readonly SemaphoreSlim Semaphore = new(1);
        public CancellationTokenSource? Cancellation;
        public bool DidInitialStatusUpdate;

        public CacheReg(ServerStatusData data)
        {
            Data = data;
        }
    }
}
