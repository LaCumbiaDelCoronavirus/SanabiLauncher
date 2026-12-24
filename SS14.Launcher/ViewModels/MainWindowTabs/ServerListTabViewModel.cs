using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Reactive.Linq;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Splat;
using SS14.Launcher.Localization;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.ServerStatus;
using SS14.Launcher.Utility;

namespace SS14.Launcher.ViewModels.MainWindowTabs;

public class ServerListTabViewModel : MainWindowTabViewModel
{
    private readonly LocalizationManager _loc = LocalizationManager.Instance;
    private readonly DataManager _dataManager;
    private readonly MainWindowViewModel _windowVm;
    private readonly ServerListCache _serverListCache;

    public ObservableCollection<ServerEntryViewModel> SearchedServers => _searchedServers;
    private readonly SanabiResetCollection<ServerEntryViewModel> _searchedServers = new();

    /// <summary>
    ///     The view model of every server searched up so far, so that searching and filtering keeps entries open.
    /// </summary>
    private readonly Dictionary<ServerStatusData, ServerEntryViewModel> _entries = new();

    private string? _searchString;

    public override string Name => _loc.GetString("tab-servers-title");

    public string? SearchString
    {
        get => _searchString;
        set => this.RaiseAndSetIfChanged(ref _searchString, value);
    }

    private const int throttleMs = 200;

    public bool SpinnerVisible => _serverListCache.Status < RefreshListStatus.Updated;

    /// <inheritdoc cref="ServerListCache.IsListCurrent"/>
    public bool IsListCurrent => _serverListCache.IsListCurrent || _searchedServers.Count == 0;

    public string ListText
    {
        get
        {
            var status = _serverListCache.Status;
            switch (status)
            {
                case RefreshListStatus.Error:
                    return _loc.GetString("tab-servers-list-status-error");
                case RefreshListStatus.PartialError:
                    return _loc.GetString("tab-servers-list-status-partial-error");
                case RefreshListStatus.UpdatingMaster:
                    return _loc.GetString("tab-servers-list-status-updating-master");
                case RefreshListStatus.Pinging:
                    // No server pings happen (permanently disabled); this is just status preparation.
                    return _loc.GetString("tab-servers-list-status-updating");
                case RefreshListStatus.NotUpdated:
                    return "";
                case RefreshListStatus.Updated:
                default:
                    if (SearchedServers.Count == 0 && _serverListCache.AllServers.Count != 0)
                        return _loc.GetString("tab-servers-list-status-none-filtered");

                    if (_serverListCache.AllServers.Count == 0)
                        return _loc.GetString("tab-servers-list-status-none");

                    return "";
            }
        }
    }

    public bool RefreshEnabled => _serverListCache.Status.AllowsRefresh();

    public bool NoHubsPresent { get; set; }
    [Reactive] public bool FiltersVisible { get; set; }

    public ServerListFiltersViewModel Filters { get; }

    public ServerListTabViewModel(MainWindowViewModel windowVm, DataManager dataManager)
        : this(windowVm, dataManager, Locator.Current.GetRequiredService<ServerListCache>())
    {
    }

    internal ServerListTabViewModel(MainWindowViewModel windowVm, DataManager dataManager,
        ServerListCache serverListCache)
    {
        _dataManager = dataManager;

        Filters = new ServerListFiltersViewModel(dataManager, _loc);
        Filters.FiltersUpdated += FiltersOnFiltersUpdated;

        _windowVm = windowVm;
        _serverListCache = serverListCache;

        _serverListCache.AllServers.CollectionChanged += ServerListUpdated;

        _serverListCache.PropertyChanged += (_, args) =>
        {
            switch (args.PropertyName)
            {
                case nameof(ServerListCache.Status):
                    this.RaisePropertyChanged(nameof(ListText));
                    this.RaisePropertyChanged(nameof(SpinnerVisible));
                    this.RaisePropertyChanged(nameof(RefreshEnabled));
                    break;
                case nameof(ServerListCache.IsListCurrent):
                    this.RaisePropertyChanged(nameof(IsListCurrent));
                    break;
            }

            NoHubsPresent = _dataManager.Hubs.Count == 0 && HubSettingsViewModel.EnabledDefaultHubs.Length == 0;
            this.RaisePropertyChanged(nameof(NoHubsPresent));
        };

        _loc.LanguageSwitched += () => Filters.UpdatePresentFilters(_serverListCache.AllServers);

        this.WhenAnyValue(x => x.SearchString)
            .Throttle(TimeSpan.FromMilliseconds(throttleMs), RxApp.MainThreadScheduler)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => UpdateSearchedList());
    }

    private void FiltersOnFiltersUpdated()
    {
        UpdateSearchedList();
    }

    public override void Selected()
    {
        _serverListCache.RequestInitialUpdate();
    }

    public void RefreshPressed()
    {
        if (!RefreshEnabled)
            return;

        _serverListCache.RequestRefresh();
    }

    private void ServerListUpdated(object? sender, NotifyCollectionChangedEventArgs notifyCollectionChangedEventArgs)
    {
        // New data needs new view models. Servers of hubs that answered earlier in the same refresh keep theirs.
        var servers = _serverListCache.AllServers.ToHashSet();
        foreach (var removed in _entries.Keys.Where(server => !servers.Contains(server)).ToList())
            _entries.Remove(removed);

        Filters.UpdatePresentFilters(_serverListCache.AllServers);

        UpdateSearchedList();
    }

    internal void UpdateSearchedList()
    {
        var sortList = new List<ServerStatusData>();

        foreach (var server in _serverListCache.AllServers)
        {
            if (!DoesSearchMatch(server))
                continue;

            sortList.Add(server);
        }

        Filters.ApplyFilters(sortList);

        sortList.Sort(ServerSortComparer.Instance);

        _searchedServers.ReplaceAll(sortList.Select(ResolveEntry).ToList());

        this.RaisePropertyChanged(nameof(ListText));
        this.RaisePropertyChanged(nameof(IsListCurrent));
    }

    private ServerEntryViewModel ResolveEntry(ServerStatusData server)
    {
        if (!_entries.TryGetValue(server, out var entry))
        {
            entry = new ServerEntryViewModel(_windowVm, server, _serverListCache, _dataManager);
            _entries.Add(server, entry);
        }

        return entry;
    }

    private bool DoesSearchMatch(ServerStatusData data)
    {
        if (string.IsNullOrWhiteSpace(SearchString))
            return true;

        return data.Name != null &&
               data.Name.Contains(SearchString, StringComparison.CurrentCultureIgnoreCase);
    }

    private sealed class ServerSortComparer : NotNullComparer<ServerStatusData>
    {
        public static readonly ServerSortComparer Instance = new();

        public override int Compare(ServerStatusData x, ServerStatusData y)
        {
            // Sort by player count descending.
            var res = x.PlayerCount.CompareTo(y.PlayerCount);
            if (res != 0)
                return -res;

            // Sort by name.
            res = string.Compare(x.Name, y.Name, StringComparison.CurrentCultureIgnoreCase);
            if (res != 0)
                return res;

            // Sort by address.
            return string.Compare(x.Address, y.Address, StringComparison.Ordinal);
        }
    }
}
