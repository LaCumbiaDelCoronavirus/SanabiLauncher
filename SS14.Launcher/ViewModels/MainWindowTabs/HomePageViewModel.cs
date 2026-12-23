using System;
using System.Linq;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.VisualTree;
using DynamicData;
using DynamicData.Alias;
using ReactiveUI.Fody.Helpers;
using Splat;
using SS14.Launcher.Localization;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.ServerStatus;
using SS14.Launcher.Utility;
using SS14.Launcher.Views;
using ReactiveUI;

namespace SS14.Launcher.ViewModels.MainWindowTabs;

public class HomePageViewModel : MainWindowTabViewModel
{
    public MainWindowViewModel MainWindowViewModel { get; }
    private readonly DataManager _cfg;
    private readonly ServerStatusCache _statusCache = new ServerStatusCache();
    private readonly ServerListCache _serverListCache;

    public HomePageViewModel(MainWindowViewModel mainWindowViewModel)
    {
        MainWindowViewModel = mainWindowViewModel;
        _cfg = Locator.Current.GetRequiredService<DataManager>();
        _serverListCache = Locator.Current.GetRequiredService<ServerListCache>();
        _serverListCache.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ServerListCache.Status))
                this.RaisePropertyChanged(nameof(RefreshEnabled));
        };

        _cfg.FavoriteServers
            .Connect()
            .Select(x => new ServerEntryViewModel(MainWindowViewModel, _statusCache.GetStatusFor(x.Address), x, _statusCache, _cfg) { ViewedInFavoritesPane = true })
            .OnItemAdded(a =>
            {
                if (IsSelected)
                    _statusCache.InitialUpdateStatus(a.CacheData);
            })
            .Sort(Comparer<ServerEntryViewModel>.Create((a, b) =>
            {
                var dc = a.Favorite!.RaiseTime.CompareTo(b.Favorite!.RaiseTime);
                if (dc != 0)
                {
                    return -dc;
                }
                return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            }))
            .Bind(out var favorites)
            .Subscribe(_ =>
            {
                FavoritesEmpty = favorites.Count == 0;
                FavoritesListVisible &= !FavoritesEmpty;
            });

        Favorites = favorites;

        FavoritesEmpty = favorites.Count == 0;
        // when starting the launcher, favorites list will start visible if we have any favorites
        FavoritesListVisible = !FavoritesEmpty;
    }

    public ReadOnlyObservableCollection<ServerEntryViewModel> Favorites { get; }
    public ObservableCollection<ServerEntryViewModel> Suggestions { get; } = new();

    [Reactive] public bool FavoritesEmpty { get; private set; } = true;
    [Reactive] public bool FavoritesListVisible { get; private set; } = false;

    public override string Name => LocalizationManager.Instance.GetString("tab-home-title");
    public Control? Control { get; set; }

    public bool RefreshEnabled => _serverListCache.Status.AllowsRefresh();

    public async void DirectConnectPressed()
    {
        if (!TryGetWindow(out var window))
        {
            return;
        }

        var res = await new DirectConnectDialog().ShowDialog<string?>(window);
        if (res == null)
        {
            return;
        }

        ConnectingViewModel.StartConnect(MainWindowViewModel, res);
    }

    public async void AddFavoritePressed()
    {
        if (!TryGetWindow(out var window))
        {
            return;
        }

        var (name, address) = await new AddFavoriteDialog().ShowDialog<(string name, string address)>(window);

        // The dialog was closed without submitting.
        if (address == null)
            return;

        if (!TryAddFavorite(_cfg, name, address))
            MainWindowViewModel.ShowMessage("tab-home-duplicate-favorite-title", "tab-home-duplicate-favorite-message");
    }

    /// <returns>False if the address is already a favorite.</returns>
    internal static bool TryAddFavorite(DataManager cfg, string name, string address)
    {
        try
        {
            cfg.AddFavoriteServer(new FavoriteServer(name, address));
        }
        catch (ArgumentException)
        {
            return false;
        }

        cfg.CommitConfig();
        return true;
    }

    private bool TryGetWindow([NotNullWhen(true)] out Window? window)
    {
        window = Control?.GetVisualRoot() as Window;
        return window != null;
    }

    public void RefreshPressed()
    {
        if (!RefreshEnabled)
            return;

        _statusCache.Refresh();
        _serverListCache.RequestRefresh();
    }

    public override void Selected()
    {
        foreach (var favorite in Favorites)
        {
            _statusCache.InitialUpdateStatus(favorite.CacheData);
        }
        _serverListCache.RequestInitialUpdate();
    }

    public void ToggleFavoritesListVisible()
    {
        if (FavoritesEmpty)
            return; // FavoritesListVisible is going to be false here, and we shouldnt make it true

        FavoritesListVisible = !FavoritesListVisible;
    }
}
