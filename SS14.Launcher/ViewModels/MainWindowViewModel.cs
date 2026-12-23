using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reactive.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AnimatedImage.Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DynamicData;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Sanabi.Framework.Data;
using Serilog;
using Splat;
using SS14.Launcher.Api;
using SS14.Launcher.Localization;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.SanabiDownload;
using SS14.Launcher.Models.Logins;
using SS14.Launcher.Utility;
using SS14.Launcher.ViewModels.Login;
using SS14.Launcher.ViewModels.MainWindowTabs;
using SS14.Launcher.Views;

namespace SS14.Launcher.ViewModels;

public sealed class MainWindowViewModel : ViewModelBase, IErrorOverlayOwner
{
    private readonly DataManager _cfg;
    private readonly LoginManager _loginMgr;
    private readonly LauncherInfoManager _infoManager;
    private readonly LocalizationManager _loc;

    private int _selectedIndex;

    public DataManager Cfg => _cfg;
    [Reactive] public bool OutOfDate { get; set; }

    [Reactive] public IReadOnlyList<ChangelogEntryViewModel> ChangelogEntries { get; private set; } = [];
    [Reactive] public AnimatedImageSource? ChangelogMediaSource { get; private set; }
    public bool HasChangelogEntries => ChangelogEntries.Count > 0;
    public bool HasChangelogMedia => ChangelogMediaSource != null;

    public HomePageViewModel HomeTab { get; }
    public ServerListTabViewModel ServersTab { get; }
    public NewsTabViewModel NewsTab { get; }
    public OptionsTabViewModel OptionsTab { get; }
    public SanabiProxyTabViewModel ProxyTab { get; }
    public SanabiProxyBannerViewModel ProxyBanner { get; }

    public MainWindowViewModel()
    {
        _cfg = Locator.Current.GetRequiredService<DataManager>();
        _loginMgr = Locator.Current.GetRequiredService<LoginManager>();
        _infoManager = Locator.Current.GetRequiredService<LauncherInfoManager>();
        _loc = LocalizationManager.Instance;

        ServersTab = new ServerListTabViewModel(this, _cfg);
        NewsTab = new NewsTabViewModel();
        HomeTab = new HomePageViewModel(this);
        OptionsTab = new OptionsTabViewModel(this);
        ProxyTab = new SanabiProxyTabViewModel();
        ProxyBanner = new SanabiProxyBannerViewModel(this);

        var tabs = new List<MainWindowTabViewModel>();
        tabs.Add(HomeTab);
        tabs.Add(ServersTab);
        //tabs.Add(NewsTab);
        tabs.Add(OptionsTab);
        tabs.Add(new SanabiTabViewModel(this));
        tabs.Add(ProxyTab);
#if DEVELOPMENT
        tabs.Add(new DevelopmentTabViewModel());
#endif
        Tabs = tabs;

        AccountDropDown = new AccountDropDownViewModel(this);
        LoginViewModel = new MainWindowLoginViewModel(this);

        _loginMgr.AfterActiveAccountUpdate += (_) =>
        {
            this.RaisePropertyChanged(nameof(Username));
            this.RaisePropertyChanged(nameof(ShowLoginMenu));
        };

        SetLoginMenuShowing(_cfg.GetCVar(SanabiCVars.StartOnLoginMenu));

        _loc.LanguageSwitched += () =>
        {
            if (OutOfDate)
                RefreshChangelogEntries();
        };

        this.WhenAnyValue(x => x.ChangelogEntries)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(HasChangelogEntries)));
        this.WhenAnyValue(x => x.ChangelogMediaSource)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(HasChangelogMedia)));

        // Show the privacy notice once, on first launch, before anything else grabs the user's attention.
        if (!_cfg.GetCVar(SanabiCVars.PrivacyNoticeAcknowledged))
            OverlayViewModel = new SanabiPrivacyNoticeViewModel(this, _cfg);
    }

    [Reactive] public bool FancyBackgroundEnabled { get; set; }
    public void SetFancyBackground(bool? val = null)
    {
        val ??= _cfg.GetCVar(SanabiCVars.FancyBackground);
        FancyBackgroundEnabled = val.Value;

        if (val.Value)
        {
            Control?.SetValue(TemplatedControl.BackgroundProperty, Brushes.Transparent);
            //Control?.SetValue(TopLevel.TransparencyLevelHintProperty, [WindowTransparencyLevel.AcrylicBlur]);
            AppWindowTransparency = [WindowTransparencyLevel.AcrylicBlur];

            return;
        }

        Control?.ClearValue(TemplatedControl.BackgroundProperty); // Window d
        //Control?.SetValue(TopLevel.TransparencyLevelHintProperty, [WindowTransparencyLevel.None]);
        AppWindowTransparency = [WindowTransparencyLevel.None];
    }

    [Reactive] public WindowTransparencyLevel[] AppWindowTransparency { get; set; }


    public void InitialiseModel()
    {
        if (_cfg.SelectedLoginId is { } selectedLoginId &&
            _loginMgr.Logins.TryLookup(selectedLoginId, out var loginData))
        {
            // Program restores the selected account before the UI starts (so its proxy/fingerprint apply to
            // startup traffic). Don't reactivate the same account here: a duplicate SetActiveAccount would
            // reload/regenerate per-account values mid-startup and could change the fingerprint/HWID or emit
            // extra account events. Only re-run the switch when it wasn't restored, or the account is expired
            // (which still needs to clear it and show the re-login screen).
            if (_loginMgr.ActiveAccount?.UserId != selectedLoginId ||
                loginData.Status == AccountLoginStatus.Expired)
            {
                TrySwitchToAccount(loginData);
            }
        }

        _loginMgr.AfterActiveAccountUpdate += (acc) =>
        {
            // An expired account keeps (or gets) the login menu; TrySwitchToAccount shows the re-login screen for it.
            // Anything else - a freshly logged-in account, or going account-less - leaves the login menu.
            if (acc is { } &&
                acc.ShouldShowLoginUponSwitching())
                return;

            SelectedIndex = 0;
            SetLoginMenuShowing(false);
        };

        _loginMgr.ActiveAccountLoginExpired += (acc) =>
            Dispatcher.UIThread.Post(() => PromptReLogin(acc));
    }

    /// <summary>
    ///     The auth server dropped the active account's login (e.g. after a long period of inactivity);
    ///         deselect it and put the user on the re-login screen for it.
    /// </summary>
    private void PromptReLogin(LoggedInAccount account)
    {
        // Already handled (e.g. the user switched away, or this fired twice).
        if (_loginMgr.ActiveAccount?.UserId != account.UserId)
            return;

        Log.Information("Login for {login} expired, prompting to log in again", account.LoginInfo);
        TrySwitchToAccount(account);
    }

    private static bool _didStartingInit = false;

    /// <summary>
    ///     Initialises <see cref="LauncherInfoManager"/>.
    ///         Also checks for launcher update.
    ///
    ///     This accesses external hub API and is therefore
    ///         a security risk.
    /// </summary>
    // TODO fix busytask not working here whatever i dont care.
    private async void SCRISK_DoStartingInitialisation()
    {
        _didStartingInit = true;
        try
        {
            await StartLauncherInfo();
        }
        catch (Exception e)
        {
            // This is async void, an exception here would take down the whole launcher.
            Log.Error(e, "Startup initialisation failed");
        }
        finally
        {
            BusyTask = null;
        }
    }

    private async Task StartLauncherInfo()
    {
        BusyTask = _loc.GetString("main-window-busy-endpoint-init");

        var launcherInfo = Locator.Current.GetRequiredService<LauncherInfoManager>();

        // Right before the fork loads its own launcher info, replay the vanilla launcher's startup info.json
        // request (discarded) so the fork isn't missing it on the wire. Opt-out: SanabiCVars.MimicUpstreamRequests.
        Locator.Current.GetRequiredService<SanabiUpstreamMimicry>().FireStartupRequestsInBackground();

        launcherInfo.Initialize();

        BusyTask = _loc.GetString("main-window-busy-checking-update");

        // The launcher info is retried for longer than anyone should look at the busy screen. The check carries on
        // behind it, and still shows the "out of date" overlay if it turns out to be needed.
        await Task.WhenAny(CheckLauncherUpdateAndLogErrors(), Task.Delay(TimeSpan.FromSeconds(4.5)));
    }

    private async Task CheckLauncherUpdateAndLogErrors()
    {
        try
        {
            await SCRISK_CheckLauncherUpdate();
        }
        catch (Exception e)
        {
            Log.Error(e, "Failed to check for launcher updates");
        }
    }

    public void SetLoginMenuShowing(bool value, bool switchViewmodelToLogin = true)
    {
        if (!value && !_didStartingInit)
            SCRISK_DoStartingInitialisation();

        ShowLoginMenu = value;
        this.RaisePropertyChanged(nameof(ShowLoginMenu));

        if (value)
        {
            RunDeselectedOnTab();

            if (switchViewmodelToLogin)
                LoginViewModel.SwitchToLogin();
        }
        else
            // "Switch" to main window.
            RunSelectedOnTab();
    }

    public MainWindow? Control { get; set; }

    public IReadOnlyList<MainWindowTabViewModel> Tabs { get; }

    private bool _transitioningImagesEnabled;
    public bool TransitioningImagesVisible
    {
        get => _transitioningImagesEnabled && !FancyBackgroundEnabled;
        set => this.RaiseAndSetIfChanged(ref _transitioningImagesEnabled, value);
    }

    [Reactive] public bool ShowLoginMenu { get; set; }
    public bool LoggedIn => _loginMgr.ActiveAccount != null;
    private string? Username => _loginMgr.ActiveAccount?.Username;

    public AccountDropDownViewModel AccountDropDown { get; }

    public MainWindowLoginViewModel LoginViewModel { get; }

    [Reactive] public ConnectingViewModel? ConnectingVM { get; set; }

    [Reactive] public string? BusyTask { get; set; }
    [Reactive] public ViewModelBase? OverlayViewModel { get; private set; }

    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            RunDeselectedOnTab();
            this.RaiseAndSetIfChanged(ref _selectedIndex, value);

            RunSelectedOnTab();
        }
    }

    private void RunDeselectedOnTab()
    {
        var tab = Tabs[_selectedIndex];
        tab.IsSelected = false;

        // if we're deselecting the home tab, dont show transitioning images
        if (tab == HomeTab)
            TransitioningImagesVisible = false;
    }

    private void RunSelectedOnTab()
    {
        var tab = Tabs[_selectedIndex];
        tab.IsSelected = true;
        tab.Selected();

        TransitioningImagesVisible = tab == HomeTab;
    }

    public ICVarEntry<bool> HasDismissedEarlyAccessWarning => Cfg.GetCVarEntry(CVars.HasDismissedEarlyAccessWarning);
    public bool ShouldShowIntelDegradationWarning => IsVulnerableToIntelDegradation(_cfg);
    public bool ShouldShowRosettaWarning => IsAppleSiliconInRosetta(_cfg);

    public string Version => $"v{LauncherVersion.Version}";

    public void OnDiscordButtonPressed()
    {
        Helpers.OpenUri(new Uri(ConfigConstants.DiscordUrl));
    }

    public void OnWebsiteButtonPressed()
    {
        Helpers.OpenUri(new Uri(ConfigConstants.WebsiteUrl));
    }

    private async Task SCRISK_CheckLauncherUpdate()
    {
        // await Task.Delay(1000);
        if (!ConfigConstants.DoVersionCheck)
        {
            return;
        }

        await _infoManager.LoadTask;
        if (_infoManager.Model == null)
        {
            // Error while loading.
            Log.Warning("Unable to check for launcher update due to error, assuming up-to-date.");
            OutOfDate = false;
            return;
        }

        OutOfDate = Array.IndexOf(_infoManager.Model.AllowedVersions, ConfigConstants.CurrentLauncherVersion) == -1;
        Log.Debug("Launcher out of date? {Value}", OutOfDate);

        if (OutOfDate)
            LoadChangelog();
    }

    private async void LoadChangelog()
    {
        try
        {
            await LoadChangelogAsync();
        }
        catch (Exception e)
        {
            // Async void as well, see above.
            Log.Warning(e, "Failed to show the changelog.");
        }
    }

    private async Task LoadChangelogAsync()
    {
        var model = _infoManager.Model;
        if (model == null)
            return;

        try
        {
            RefreshChangelogEntries();
        }
        catch (Exception e)
        {
            Log.Warning(e, "Failed to load changelog data.");
            ChangelogEntries = [];
        }

        await LoadChangelogMedia(model.SafeChangelogMediaUrl);
    }

    private void RefreshChangelogEntries()
    {
        ChangelogEntries = _infoManager.GetLocalizedChangelog()
            .Select(e => new ChangelogEntryViewModel(e.Version, e.Changes))
            .ToArray();
    }

    // Magic-number signatures for the raster formats we're willing to render.
    // PNG is the primary/expected format; the others are supported opportunistically.
    private static readonly (byte[] Signature, string Name)[] SupportedImageSignatures =
    [
        ([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], "PNG"),
        ([0xFF, 0xD8, 0xFF], "JPEG"),
        ([0x47, 0x49, 0x46, 0x38], "GIF"),
        ([0x42, 0x4D], "BMP"),
    ];

    private static bool IsSupportedImage(ReadOnlySpan<byte> header)
    {
        foreach (var (signature, _) in SupportedImageSignatures)
        {
            if (header.Length >= signature.Length && header[..signature.Length].SequenceEqual(signature))
                return true;
        }

        // WEBP: "RIFF" .... "WEBP"
        if (header.Length >= 12 &&
            header[..4].SequenceEqual("RIFF"u8) &&
            header.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return true;
        }

        return false;
    }

    private async Task LoadChangelogMedia(string mediaUrl)
    {
        ChangelogMediaSource = null;

        if (!Uri.TryCreate(mediaUrl, UriKind.Absolute, out var uri))
            return;

        try
        {
            await SanabiDownloadPriority.WaitUntilIdleAsync();

            var http = Locator.Current.GetRequiredService<HttpClient>();

            // Kept alive (not disposed) for the lifetime of the bound AnimatedImageSourceStream,
            // which re-reads from it while rendering animation frames.
            var memStream = await SanabiChangelogMediaDownload.DownloadAsync(http, uri,
                SanabiChangelogMediaDownload.MaxBytes, SanabiChangelogMediaDownload.StallTimeout);

            if (!IsSupportedImage(memStream.GetBuffer().AsSpan(0, (int) memStream.Length)))
            {
                Log.Warning("Changelog media at {Url} is not a recognized image format, skipping.", mediaUrl);
                return;
            }

            memStream.Position = 0;
            ChangelogMediaSource = new AnimatedImageSourceStream(memStream);
        }
        catch (Exception e)
        {
            Log.Warning(e, "Failed to load changelog media image from {Url}", mediaUrl);
            ChangelogMediaSource = null;
        }
    }

    public void ExitPressed()
    {
        OutOfDate = false;
        //Control?.Close();
    }

    public void DownloadPressed()
    {
        Helpers.OpenUri(new Uri(ConfigConstants.DownloadUrl));
    }

    public void DismissEarlyAccessPressed()
    {
        Cfg.SetCVar(CVars.HasDismissedEarlyAccessWarning, true);
        Cfg.CommitConfig();
    }

    public void DismissIntelDegradationPressed()
    {
        Cfg.SetCVar(CVars.HasDismissedIntelDegradation, true);
        Cfg.CommitConfig();
        this.RaisePropertyChanged(nameof(ShouldShowIntelDegradationWarning));
    }

    public void DismissAppleSiliconRosettaPressed()
    {
        Cfg.SetCVar(CVars.HasDismissedRosettaWarning, true);
        Cfg.CommitConfig();
        this.RaisePropertyChanged(nameof(ShouldShowRosettaWarning));
    }

    public void SelectTabServers()
    {
        SelectedIndex = Tabs.IndexOf(ServersTab);
    }

    public void SelectTabProxy()
    {
        // The tabs are hidden behind the login menu; leave it so the tab is actually visible.
        if (ShowLoginMenu)
            SetLoginMenuShowing(false);

        SelectedIndex = Tabs.IndexOf(ProxyTab);
    }

    public void TrySwitchToAccount(LoggedInAccount account)
    {
        switch (account.Status)
        {
            case AccountLoginStatus.Unsure:
                // SCRISK_TrySelectUnsureAccount(account);
                _loginMgr.SetActiveAccount(account); // Who cares
                break;

            case AccountLoginStatus.Available:
                _loginMgr.SetActiveAccount(account);
                break;

            case AccountLoginStatus.Expired:
                _loginMgr.SetActiveAccount(null);
                LoginViewModel.SwitchToExpiredLogin(account);
                break;
        }

        if (account.ShouldShowLoginUponSwitching())
        {
            SetLoginMenuShowing(true);
            LoginViewModel.SwitchToExpiredLogin(account);
        }
    }

    public void OverlayOk()
    {
        OverlayViewModel = null;
    }

    /// <summary>
    ///     Shows a localized message over the window until the user presses OK.
    /// </summary>
    public void ShowMessage(string titleKey, string messageKey)
    {
        OverlayViewModel = new AuthErrorsOverlayViewModel(this, _loc.GetString(titleKey), [_loc.GetString(messageKey)]);
    }

    public bool IsContentBundleDropValid(IStorageFile file)
    {
        return GetContentBundleRejectionKey(file) == null;
    }

    /// <returns>The message saying why the file can't be run now, or null if it can.</returns>
    public string? GetContentBundleRejectionKey(IStorageFile file)
    {
        // Can only load content bundles if logged in, in some capacity.
        if (!LoggedIn)
            return "tab-home-open-file-error-not-logged-in";

        // Disallow if currently connecting to a server.
        if (ConnectingVM != null)
            return "tab-home-open-file-error-connecting";

        return Path.GetExtension(file.Name) == ".zip" ? null : "tab-home-open-file-error-not-zip";
    }

    public void Dropped(IStorageFile file)
    {
        // Trust view validated this.
        Debug.Assert(IsContentBundleDropValid(file));

        ConnectingViewModel.StartContentBundle(this, file);
    }

    private static bool IsVulnerableToIntelDegradation(DataManager cfg)
    {
        var processor = LauncherDiagnostics.GetProcessorModel();

        // No Intel processor, or already dismissed the warning.
        if (!processor.Contains("Intel") || cfg.GetCVar(CVars.HasDismissedIntelDegradation))
            return false;

        // Get the i#-#### from the processor string.
        var match = Regex.Match(processor, @"i\d+-\d+(?:[A-Z]+)?(?=\s|$)");
        if (!match.Success)
            return false;

        var affectedGenerations = new[] { "i3-13", "i5-13", "i7-13", "i9-13", "i3-14", "i5-14", "i7-14", "i9-14" };
        var excludedSuffixes = new[] { "HX", "H", "P", "U" };

        return affectedGenerations.Any(match.Value.Contains) && !excludedSuffixes.Any(match.Value.EndsWith);
    }

    private static bool IsAppleSiliconInRosetta(DataManager cfg)
    {
        if (!OperatingSystem.IsMacOS())
            return false;

        var processor = LauncherDiagnostics.GetProcessorModel();

        return processor.Contains("VirtualApple") && !cfg.GetCVar(CVars.HasDismissedRosettaWarning);
    }
}
