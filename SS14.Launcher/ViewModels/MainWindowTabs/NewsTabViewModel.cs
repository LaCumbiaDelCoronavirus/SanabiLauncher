using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Net.Http;
using CodeHollow.FeedReader;
using ReactiveUI;
using Serilog;
using Splat;
using SS14.Launcher.Localization;
using SS14.Launcher.Models.SanabiDownload;
using SS14.Launcher.Utility;

namespace SS14.Launcher.ViewModels.MainWindowTabs;

public class NewsTabViewModel : MainWindowTabViewModel
{
    private bool _startedPullingNews;
    private bool _newsPulled;

    public NewsTabViewModel()
    {
        NewsEntries = new ObservableCollection<NewsEntryViewModel>(new List<NewsEntryViewModel>());

        this.WhenAnyValue(x => x.NewsPulled)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(NewsNotPulled)));
    }

    public bool NewsPulled
    {
        get => _newsPulled;
        set => this.RaiseAndSetIfChanged(ref _newsPulled, value);
    }

    public bool NewsNotPulled => !NewsPulled;

    public override void Selected()
    {
        base.Selected();

        PullNews();
    }

    private async void PullNews()
    {
        if (_startedPullingNews)
        {
            return;
        }

        _startedPullingNews = true;

        try
        {
            await SanabiDownloadPriority.WaitUntilIdleAsync();

            // Not FeedReader.ReadAsync: that uses its own HTTP client, which ignores the proxy profile.
            var http = Locator.Current.GetRequiredService<HttpClient>();
            var feed = FeedReader.ReadFromString(await http.GetStringAsync(ConfigConstants.NewsFeedUrl));

            foreach (var feedItem in feed.Items)
            {
                NewsEntries.Add(new NewsEntryViewModel(feedItem.Title, new Uri(feedItem.Link)));
            }

            NewsPulled = true;
        }
        catch (Exception e)
        {
            // This is async void, an unhandled exception here would take down the whole launcher.
            Log.Warning(e, "Failed to load news");

            // Try again next time the tab is opened.
            NewsEntries.Clear();
            _startedPullingNews = false;
        }
    }

    public ObservableCollection<NewsEntryViewModel> NewsEntries { get; }

    public override string Name => LocalizationManager.Instance.GetString("tab-news-title");
}
