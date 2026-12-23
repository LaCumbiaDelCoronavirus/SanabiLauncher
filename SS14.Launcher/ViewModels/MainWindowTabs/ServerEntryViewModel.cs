using System;
using System.ComponentModel;
using System.Threading;
using Microsoft.Toolkit.Mvvm.ComponentModel;
using Microsoft.Toolkit.Mvvm.Messaging;
using SS14.Launcher.Localization;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.ServerStatus;
using static SS14.Launcher.Utility.HubUtility;

namespace SS14.Launcher.ViewModels.MainWindowTabs;

public sealed class ServerEntryViewModel : ObservableRecipient, IRecipient<FavoritesChanged>, IViewModelBase
{
    private readonly LocalizationManager _loc = LocalizationManager.Instance;
    private readonly ServerStatusData _cacheData;
    private readonly IServerSource _serverSource;
    private readonly DataManager _cfg;
    private readonly MainWindowViewModel _windowVm;
    private string Address => _cacheData.Address;
    private string _fallbackName = string.Empty;
    private bool _isExpanded;

    public ServerEntryViewModel(MainWindowViewModel windowVm, ServerStatusData cacheData, IServerSource serverSource,
        DataManager cfg)
    {
        _cfg = cfg;
        _windowVm = windowVm;
        _cacheData = cacheData;
        _serverSource = serverSource;
    }

    public ServerEntryViewModel(
        MainWindowViewModel windowVm,
        ServerStatusData cacheData,
        FavoriteServer favorite,
        IServerSource serverSource,
        DataManager cfg)
        : this(windowVm, cacheData, serverSource, cfg)
    {
        Favorite = favorite;
    }

    public ServerEntryViewModel(
        MainWindowViewModel windowVm,
        ServerStatusDataWithFallbackName ssdfb,
        IServerSource serverSource,
        DataManager cfg)
        : this(windowVm, ssdfb.Data, serverSource, cfg)
    {
        FallbackName = ssdfb.FallbackName ?? "";
    }

    public void Tick()
    {
        OnPropertyChanged(nameof(RoundStartTime));
    }

    public void ConnectPressed()
    {
        ConnectingViewModel.StartConnect(_windowVm, Address);
    }

    public FavoriteServer? Favorite { get; }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            // The view writes the value again when it is reattached, that must not count as expanding.
            if (_isExpanded == value)
                return;

            _isExpanded = value;
            CheckUpdateInfo(retryFailed: true);
        }
    }

    public string Name => Favorite?.Name ?? _cacheData.Name ?? _fallbackName;

    private string FavoriteButtonText => IsFavorite
        ? _loc.GetString("server-entry-remove-favorite")
        : _loc.GetString("server-entry-add-favorite");

    public bool IsFavorite => _cfg.FavoriteServers.Lookup(Address).HasValue;

    public bool ViewedInFavoritesPane { get; set; }

    public bool HaveData => _cacheData.Status == ServerStatusCode.Online;

    public string ServerStatusString
    {
        get
        {
            switch (_cacheData.Status)
            {
                case ServerStatusCode.Offline:
                    return _loc.GetString("server-entry-offline");
                case ServerStatusCode.HostErr:
                    return _loc.GetString("server-entry-dns-error");
                case ServerStatusCode.FetchingStatus:
                case ServerStatusCode.Online:
                    return _loc.GetString("server-entry-fetching");
                default:
                    throw new NotSupportedException();
            }
        }
    }

    // Give a ratio for servers with a defined player count, or just a current number for those without.
    public string PlayerCountString =>
        _loc.GetString("server-entry-player-count",
            ("players", _cacheData.PlayerCount), ("max", _cacheData.SoftMaxPlayerCount));


    public DateTime? RoundStartTime => _cacheData.RoundStartTime;

    //public string PingString => _cacheData.Ping == null ? "T/O" : $"{_cacheData.Ping.Value.Milliseconds}ms";

    public string RoundStatusString =>
        _cacheData.RoundStatus == GameRoundStatus.InLobby
            ? _loc.GetString("server-entry-status-lobby")
            : "";

    public string Description
    {
        get
        {
            switch (_cacheData.Status)
            {
                case ServerStatusCode.Offline:
                    return _loc.GetString("server-entry-description-offline");
                case ServerStatusCode.FetchingStatus:
                    return _loc.GetString("server-entry-description-fetching");
            }

            return _cacheData.StatusInfo switch
            {
                ServerStatusInfoCode.NotFetched => _loc.GetString("server-entry-description-fetching"),
                ServerStatusInfoCode.Fetching => _loc.GetString("server-entry-description-fetching"),
                ServerStatusInfoCode.Error => _loc.GetString("server-entry-description-error"),
                ServerStatusInfoCode.Fetched => _cacheData.Description ??
                                                _loc.GetString("server-entry-description-none"),
                _ => throw new ArgumentOutOfRangeException()
            };
        }
    }

    public bool IsOnline => _cacheData.Status == ServerStatusCode.Online;

    public string FallbackName
    {
        get => _fallbackName;
        set
        {
            SetProperty(ref _fallbackName, value);
            OnPropertyChanged(nameof(Name));
        }
    }

    public ServerStatusData CacheData => _cacheData;

    public string ViewedAddress =>
        _loc.GetString("server-entry-advertised-address", ("address", _cacheData.Address));
    public string TrueAddress => _loc.GetString("server-entry-host-address", ("address", HostText));
    // Server pings are permanently disabled, so this is a fixed explanation.
    public string DisplayedPing => _loc.GetString("server-entry-estimated-ping");
    public string MapName => _loc.GetString("server-entry-map", ("map", TextOrPlaceholder(_cacheData.MapName)));
    public string DisplayedPreset =>
        _loc.GetString("server-entry-gamemode", ("gamemode", TextOrPlaceholder(_cacheData.Preset)));

    private string HostText => _cacheData.HostState switch
    {
        ServerHostState.Fetching => _loc.GetString("server-entry-host-fetching"),
        ServerHostState.HiddenByProxy => _loc.GetString("server-entry-host-hidden-proxy"),
        ServerHostState.BadUri => _loc.GetString("server-entry-host-bad-uri"),
        ServerHostState.LookupFailed => _loc.GetString("server-entry-host-lookup-failed"),
        ServerHostState.Found => _cacheData.HostAddress!,
        ServerHostState.FoundDefaultPort => _loc.GetString("server-entry-host-default-port",
            ("address", _cacheData.HostAddress), ("port", Global.DefaultServerPort.ToString())),
        _ => throw new ArgumentOutOfRangeException()
    };

    /// <summary>
    ///     A value from the server's status, or why there is none.
    /// </summary>
    private string TextOrPlaceholder(string? reported)
        => reported ?? _loc.GetString(IsOnline ? "server-entry-not-available" : "server-entry-undetermined");

    public string? FetchedFrom
    {
        get
        {
            return _cacheData.HubAddress == null
                ? _loc.GetString("server-entry-hub-unknown")
                : _loc.GetString("server-fetched-from-hub", ("hub", GetHubShortName(_cacheData.HubAddress)));
        }
    }

    public bool ShowFetchedFrom => /*_cfg.HasCustomHubs && */!ViewedInFavoritesPane;

    public void FavoriteButtonPressed()
    {
        if (IsFavorite)
        {
            // Remove favorite.
            _cfg.RemoveFavoriteServer(_cfg.FavoriteServers.Lookup(Address).Value);
        }
        else
        {
            var fav = new FavoriteServer(_cacheData.Name ?? FallbackName, Address);
            _cfg.AddFavoriteServer(fav);
        }

        _cfg.CommitConfig();
    }

    public void FavoriteRaiseButtonPressed()
    {
        if (IsFavorite)
        {
            // Usual business, raise priority
            _cfg.RaiseFavoriteServer(_cfg.FavoriteServers.Lookup(Address).Value);
        }

        _cfg.CommitConfig();
    }

    public void Receive(FavoritesChanged message)
    {
        OnPropertyChanged(nameof(IsFavorite));
        OnPropertyChanged(nameof(FavoriteButtonText));
    }

    /// <param name="retryFailed">Whether an info request that failed before is sent again.</param>
    private void CheckUpdateInfo(bool retryFailed)
    {
        if (!IsExpanded)
            return;

        // Display-only DNS/host lookup. Server pings are permanently disabled (see ServerStatusData remarks);
        // UpdateMiscData must not be changed to probe/ping the server.
        _ = _cacheData.UpdateMiscData();
        if (_cacheData.Status != ServerStatusCode.Online)
            return;

        if (_cacheData.StatusInfo == ServerStatusInfoCode.NotFetched
            || retryFailed && _cacheData.StatusInfo == ServerStatusInfoCode.Error)
            _serverSource.UpdateInfoFor(_cacheData);
    }

    protected override void OnActivated()
    {
        base.OnActivated();

        _cacheData.PropertyChanged += OnCacheDataOnPropertyChanged;
        _cacheData.MiscDataUpdateCallback += OnMiscDataUpdated;

        // Anything may have changed while nobody was listening.
        OnPropertyChanged(string.Empty);

        // Footprint: coming back into view sends nothing for details already asked for, so an open entry may show
        // older details, or a failure, until refresh. Vanilla keeps no entry across a re-filter. Only a request a
        // refresh left owing (NotFetched) is sent; don't retry failed ones here.
        CheckUpdateInfo(retryFailed: false);
    }

    protected override void OnDeactivated()
    {
        base.OnDeactivated();

        _cacheData.PropertyChanged -= OnCacheDataOnPropertyChanged;
        _cacheData.MiscDataUpdateCallback -= OnMiscDataUpdated;
    }

    private void OnMiscDataUpdated()
    {
        OnPropertyChanged(nameof(TrueAddress));
        OnPropertyChanged(nameof(DisplayedPing));
    }

    private void OnCacheDataOnPropertyChanged(object? _, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(IServerStatusData.PlayerCount):
            case nameof(IServerStatusData.SoftMaxPlayerCount):
                OnPropertyChanged(nameof(ServerStatusString));
                OnPropertyChanged(nameof(PlayerCountString));
                break;

            case nameof(IServerStatusData.RoundStartTime):
                OnPropertyChanged(nameof(RoundStartTime));
                break;

            case nameof(IServerStatusData.RoundStatus):
                OnPropertyChanged(nameof(RoundStatusString));
                break;

            case nameof(IServerStatusData.Status):
                OnPropertyChanged(nameof(IsOnline));
                OnPropertyChanged(nameof(ServerStatusString));
                OnPropertyChanged(nameof(PlayerCountString));
                OnPropertyChanged(nameof(Description));
                OnPropertyChanged(nameof(HaveData));
                // Which placeholder they show depends on being online.
                OnPropertyChanged(nameof(MapName));
                OnPropertyChanged(nameof(DisplayedPreset));
                CheckUpdateInfo(retryFailed: true);
                break;

            case nameof(ServerStatusData.MapName):
                OnPropertyChanged(nameof(MapName));
                break;

            case nameof(ServerStatusData.Preset):
                OnPropertyChanged(nameof(DisplayedPreset));
                break;

            case nameof(IServerStatusData.Name):
                OnPropertyChanged(nameof(Name));
                break;

            case nameof(IServerStatusData.Description):
            case nameof(IServerStatusData.StatusInfo):
                OnPropertyChanged(nameof(Description));
                OnPropertyChanged(nameof(HaveData));
                break;
        }
    }
}
