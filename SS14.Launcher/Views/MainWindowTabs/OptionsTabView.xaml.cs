using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ReactiveUI;
using Splat;
using SS14.Launcher.Localization;
using SS14.Launcher.Models.ContentManagement;
using SS14.Launcher.Utility;
using SS14.Launcher.ViewModels.MainWindowTabs;

namespace SS14.Launcher.Views.MainWindowTabs;

public partial class OptionsTabView : UserControl
{
    public OptionsTabView()
    {
        InitializeComponent();

        Flip.Command = ReactiveCommand.Create(() =>
        {
            var window = (Window?)VisualRoot;
            if (window == null)
                return;

            window.Classes.Add("DoAFlip");

            DispatcherTimer.RunOnce(() => { window.Classes.Remove("DoAFlip"); }, TimeSpan.FromSeconds(1));
        });
    }

    public async void ClearEnginesPressed(object? _1, RoutedEventArgs _2)
    {
        ((OptionsTabViewModel)DataContext!).ClearEngines();
        await ClearEnginesButton.DisplayDoneMessage();
    }

    public async void ClearServerContentPressed(object? _1, RoutedEventArgs _2)
    {
        // Clearing a lot of content takes a while, don't let it be started twice.
        ClearServerContentButton.IsEnabled = false;
        var result = await ((OptionsTabViewModel)DataContext!).ClearServerContent();

        var (messageKey, duration) = result switch
        {
            SanabiContentClearResult.Cleared => ("tab-options-clear-content-done", 2000),
            SanabiContentClearResult.ClientRunning => ("tab-options-clear-content-blocked", 4000),
            _ => ("tab-options-clear-content-failed", 4000)
        };

        var locMgr = Locator.Current.GetService<LocalizationManager>()!;
        await ClearServerContentButton.DisplayDoneMessage(locMgr.GetString(messageKey), duration: duration);
    }

    private async void OpenHubSettings(object? sender, RoutedEventArgs args)
    {
        await new HubSettingsDialog().ShowDialog((Window)this.GetVisualRoot()!);
    }
}
