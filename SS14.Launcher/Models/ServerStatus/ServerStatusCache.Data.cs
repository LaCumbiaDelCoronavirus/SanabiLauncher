using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Toolkit.Mvvm.ComponentModel;
using Sanabi.Framework.Data;
using Sanabi.Framework.Misc.Net;
using Serilog;

namespace SS14.Launcher.Models.ServerStatus;

/// <summary>
///     Status data shown for one server.
/// </summary>
/// <remarks>
///     Server pings are PERMANENTLY DISABLED. The launcher must never send ICMP/TCP/UDP/HTTP probes to a game
///         server (or resolve+probe it) before connecting: any such traffic from the launcher is a launcher-only
///         detection vector, and the old ICMP ping bursts were visible to server administrators before the game
///         even connected. Do not re-add ping options, ping helpers, or probe calls here; the only pre-connect
///         traffic to a game server is its normal /status and /info HTTP requests.
/// </remarks>
public sealed class ServerStatusData : ObservableObject, IServerStatusData
{
    private string? _name;
    private string? _desc;
    private int _playerCount;
    private int _softMaxPlayerCount;
    private DateTime? _roundStartTime;
    private GameRoundStatus _roundStatus;
    private ServerStatusCode _status = ServerStatusCode.FetchingStatus;
    private ServerStatusInfoCode _statusInfo = ServerStatusInfoCode.NotFetched;
    private ServerInfoLink[]? _links;
    private string[] _tags = Array.Empty<string>();

    public ServerStatusData(string address)
    {
        Address = address;
    }

    public ServerStatusData(string address, string hubAddress)
    {
        Address = address;
        HubAddress = hubAddress;
    }

    /// <summary>
    ///     Updates the display-only host address for an expanded server entry.
    ///     The historical method name is kept for compatibility, but it never pings the server: server pings are
    ///         permanently disabled (see the class remarks). It only resolves the advertised hostname to an IP
    ///         for display, and skips even that while a proxy is active so DNS cannot leak outside the proxy.
    /// </summary>
    public async Task UpdateMiscData()
    {
        // Footprint: the host is looked up once until a refresh, so a failed lookup is not retried by re-expanding.
        // Vanilla does no lookup. Don't look up more often than that: each one can be a DNS query.
        if (_hostLookedUp)
            return;

        TrueAddress = "Fetching host…";

        // ICMP/other probing is permanently disabled. The only thing this method may do is a display-only DNS
        // lookup; skip it while proxied because DNS would go outside the proxy and reveal the real address.
        if (LazySanabiConfig.ProxyActive)
        {
            TrueAddress = "N/A [hidden while a proxy profile is in use]";
            MiscDataUpdateCallback?.Invoke();
            return;
        }

        _hostLookedUp = true; // Before the lookup, so that one still running isn't started again.
        await UpdateTrueIp();
        MiscDataUpdateCallback?.Invoke();
    }

    /// <summary>
    ///     Lets the next <see cref="UpdateMiscData"/> look up the host again. For a refresh.
    /// </summary>
    public void ForgetHostLookup() => _hostLookedUp = false;

    private async Task UpdateTrueIp()
    {
        // not dns
        if (!Uri.TryCreate(Address, UriKind.Absolute, out var uri))
        {
            TrueAddress = "ERR [bad URI]";
            return;
        }

        IPAddress? ipAddress;
        try
        {
            ipAddress = await ResolveHost(uri.Host);
        }
        catch (Exception e)
        {
            Log.Debug(e, "Host lookup of {Host} failed", uri.Host);
            ipAddress = null;
        }

        if (ipAddress == null)
        {
            TrueAddress = "ERR [couldn't get host IP]";
            return;
        }

        if (uri.Port == -1)
            TrueAddress = $"{ipAddress}:{Global.DefaultServerPort} [unspecified port; defaulting to {Global.DefaultServerPort}]";
        else
            TrueAddress = $"{ipAddress}:{uri.Port}";
    }

    public Action? MiscDataUpdateCallback = null;
    private bool _hostLookedUp;

    /// <summary>
    ///     Replaced by tests, which count the lookups.
    /// </summary>
    internal Func<string, Task<IPAddress?>> ResolveHost { get; set; } =
        host => NetHelpers.TryParseHostToIp(host, forgiving: true);

    public string TrueAddress = "Fetching host…"; // Display-only: actual IP where Address may be a site. Resolved on expand; never probed/pinged.

    /// <summary>
    ///     Fixed placeholder shown instead of a ping estimate. Server pings are permanently disabled because
    ///         launcher-originated probes before connecting are a detection vector (see class remarks).
    /// </summary>
    public const string PingsDisabledDisplay = "N/A [server pings permanently disabled]";

    /// <summary>
    ///     Always <see cref="PingsDisabledDisplay"/>; retained so the expanded server entry can explain why no
    ///         ping is shown. Do not reintroduce ping measurement here (see class remarks).
    /// </summary>
    public string DisplayedPing => PingsDisabledDisplay;

    public string Address { get; }
    public string? HubAddress { get; }

    public string? Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public string? Description
    {
        get => _desc;
        set => SetProperty(ref _desc, value);
    }

    private string _mapName = "Undetermined (check status on serverlist)";
    public string MapName
    {
        get => _mapName;
        set => SetProperty(ref _mapName, value);
    }

    private string _preset = "Undetermined (check status on serverlist)";
    public string Preset
    {
        get => _preset;
        set => SetProperty(ref _preset, value);
    }

    /// <summary>
    ///     Always null: server pings are permanently disabled (see class remarks).
    /// </summary>
    public TimeSpan? Ping
    {
        get => null;
        set { }
    }

    public ServerStatusCode Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    public ServerStatusInfoCode StatusInfo
    {
        get => _statusInfo;
        set => SetProperty(ref _statusInfo, value);
    }

    public int PlayerCount
    {
        get => _playerCount;
        set => SetProperty(ref _playerCount, value);
    }

    /// <summary>
    /// 0 means there's no maximum.
    /// </summary>
    public int SoftMaxPlayerCount
    {
        get => _softMaxPlayerCount;
        set => SetProperty(ref _softMaxPlayerCount, value);
    }

    public DateTime? RoundStartTime
    {
        get => _roundStartTime;
        set => SetProperty(ref _roundStartTime, value);
    }

    public GameRoundStatus RoundStatus
    {
        get => _roundStatus;
        set => SetProperty(ref _roundStatus, value);
    }

    public ServerInfoLink[]? Links
    {
        get => _links;
        set => SetProperty(ref _links, value);
    }

    public string[] Tags
    {
        get => _tags;
        set => SetProperty(ref _tags, value);
    }

    public CancellationTokenSource? InfoCancel;
}
