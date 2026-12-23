#nullable enable
using System;
using System.Collections.Generic;
using System.Reactive.Concurrency;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using ReactiveUI;
using Splat;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.ViewModels;

namespace SS14.Launcher.Tests;

/// <summary>
///     What a connecting overlay still listens to once it has been closed.
/// </summary>
[TestFixture]
[NonParallelizable] // Registers services and replaces the main thread scheduler.
public sealed class SanabiConnectingViewModelTest
{
    private IScheduler _scheduler = null!;

    [SetUp]
    public void SetUp()
    {
        _scheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = ImmediateScheduler.Instance;
        SanabiAuthApiTest.RegisterLocalization();
    }

    [TearDown]
    public void TearDown()
    {
        Locator.CurrentMutable.UnregisterCurrent<Updater>();
        Locator.CurrentMutable.UnregisterCurrent<DataManager>();
        SanabiAuthApiTest.UnregisterLocalization();
        RxApp.MainThreadScheduler = _scheduler;
    }

    [Test]
    public void AClosedOverlayStopsListeningToTheUpdaterButStillGetsTheCrashReport()
    {
        // Only their change notifications matter, so none of what their constructors need is set up.
        var updater = Uninitialized<Updater>();
        var connector = Uninitialized<Connector>();
        Locator.CurrentMutable.RegisterConstant(updater);
        var settings = new DataManager(); // Never loaded, so nothing is read from or written to disk.
        settings.InitializeCVars();
        Locator.CurrentMutable.RegisterConstant(settings);
        var viewModel = new ConnectingViewModel(connector, Uninitialized<MainWindowViewModel>(), null,
            ConnectingViewModel.ConnectionType.Server);
        var changed = new List<string?>();
        viewModel.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        string[] fromUpdater =
        [
            nameof(ConnectingViewModel.Progress), nameof(ConnectingViewModel.SpeedText),
            nameof(ConnectingViewModel.StatusText),
        ];

        Set(updater, nameof(Updater.Progress), (1L, 2L, Updater.ProgressUnit.Bytes));
        Set(updater, nameof(Updater.Speed), 1L);
        Set(updater, nameof(Updater.Status), Updater.UpdateStatus.Verifying);
        Assert.That(changed, Is.SupersetOf(fromUpdater));

        viewModel.ErrorDismissed();
        changed.Clear();
        Set(updater, nameof(Updater.Progress), (2L, 2L, Updater.ProgressUnit.Bytes));
        Set(updater, nameof(Updater.Speed), 2L);
        Set(updater, nameof(Updater.Status), Updater.UpdateStatus.Ready);
        Set(updater, nameof(Updater.IsReconnecting), true);
        Assert.That(changed, Is.Empty);

        try
        {
            Set(connector, nameof(Connector.CrashReport), "report");
        }
        catch (Exception e)
        {
            // There is no windowing platform to open the report's dialog on.
            TestContext.Out.WriteLine(e.Message);
        }

        Assert.That(changed, Does.Contain(nameof(ConnectingViewModel.HasCrashReport)));
    }

    [Test]
    public void AGameExitingDoesNotCloseAnotherConnectionsOverlay()
    {
        Locator.CurrentMutable.RegisterConstant(Uninitialized<Updater>());
        var settings = new DataManager(); // Never loaded, so nothing is read from or written to disk.
        settings.InitializeCVars();
        Locator.CurrentMutable.RegisterConstant(settings);
        var window = Uninitialized<MainWindowViewModel>();
        var firstConnector = Uninitialized<Connector>();
        var first = new ConnectingViewModel(firstConnector, window, null, ConnectingViewModel.ConnectionType.Server);
        window.ConnectingVM = first;

        Set(firstConnector, nameof(Connector.Status), Connector.ConnectionStatus.ClientRunning);
        Assert.That(window.ConnectingVM, Is.Null, "Its own overlay should close");

        var second = new ConnectingViewModel(Uninitialized<Connector>(), window, null,
            ConnectingViewModel.ConnectionType.Server);
        window.ConnectingVM = second;
        Set(firstConnector, nameof(Connector.Status), Connector.ConnectionStatus.ClientExited);

        Assert.That(window.ConnectingVM, Is.SameAs(second));
    }

    private static T Uninitialized<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static void Set(object target, string property, object value)
        => target.GetType().GetProperty(property)!.GetSetMethod(nonPublic: true)!.Invoke(target, [value]);
}
