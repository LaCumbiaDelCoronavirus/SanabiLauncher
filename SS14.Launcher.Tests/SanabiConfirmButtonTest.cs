#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reactive.Concurrency;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using ReactiveUI;
using Sanabi.Framework.Data;
using Splat;
using SS14.Launcher.Api;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.Logins;
using SS14.Launcher.Utility;
using SS14.Launcher.ViewModels;
using SS14.Launcher.Views;
using static SS14.Launcher.Tests.SanabiRecordingHttpHandler;

namespace SS14.Launcher.Tests;

/// <summary>
///     Buttons that need a second click, and the setting that turns off refreshing every token at once.
/// </summary>
[TestFixture]
[NonParallelizable] // Uses settings.db and registers services.
public sealed class SanabiConfirmButtonTest
{
    [Test]
    public void OnlyAClickAfterTheWaitConfirms()
    {
        var delays = new Delays();
        var confirmation = new SanabiClickConfirmation(delays.Delay);

        Assert.That(confirmation.Click(), Is.False);
        Assert.That(confirmation.Click(), Is.False, "clicked again while waiting");
        Assert.That(confirmation.State, Is.EqualTo(SanabiClickConfirmationState.Waiting));

        delays.Elapse(0);
        Assert.That(confirmation.State, Is.EqualTo(SanabiClickConfirmationState.Ready));
        Assert.That(confirmation.Click(), Is.True);
        Assert.That(confirmation.State, Is.EqualTo(SanabiClickConfirmationState.Idle));
        Assert.That(delays.Asked, Is.EqualTo(new[] { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10) }));
    }

    [Test]
    public void AConfirmationThatExpiresOrIsResetNeedsBothClicksAgain()
    {
        var delays = new Delays();
        var confirmation = new SanabiClickConfirmation(delays.Delay);

        confirmation.Click();
        delays.Elapse(0);
        delays.Elapse(1);
        Assert.That(confirmation.State, Is.EqualTo(SanabiClickConfirmationState.Idle), "expired");
        Assert.That(confirmation.Click(), Is.False);

        delays.Elapse(2);
        confirmation.Reset();
        Assert.That(confirmation.State, Is.EqualTo(SanabiClickConfirmationState.Idle), "reset");
        Assert.That(confirmation.Click(), Is.False);
    }

    [Test]
    public void TimersStartedBeforeAResetChangeNothing()
    {
        var delays = new Delays();
        var confirmation = new SanabiClickConfirmation(delays.Delay);

        confirmation.Click();
        confirmation.Reset();
        delays.Elapse(0);
        Assert.That(confirmation.State, Is.EqualTo(SanabiClickConfirmationState.Idle), "wait after a reset");

        confirmation.Click();
        confirmation.Reset();
        confirmation.Click();
        delays.Elapse(1);
        Assert.That(confirmation.State, Is.EqualTo(SanabiClickConfirmationState.Waiting), "old wait");

        delays.Elapse(2);
        confirmation.Reset();
        confirmation.Click();
        delays.Elapse(4);
        delays.Elapse(3);
        Assert.That(confirmation.State, Is.EqualTo(SanabiClickConfirmationState.Ready), "old expiry");
    }

    [Test]
    public void TheButtonRunsItsCommandOnTheSecondClickAndKeepsItsBindings()
    {
        var delays = new Delays();
        var runs = 0;
        var button = new SanabiConfirmButton(new SanabiClickConfirmation(delays.Delay))
        {
            Content = "Do",
            ConfirmContent = "Confirm",
            Command = ReactiveCommand.Create(() => { runs++; }, outputScheduler: ImmediateScheduler.Instance),
            Template = new FuncControlTemplate<SanabiConfirmButton>((owner, scope) => new ContentPresenter
            {
                Name = "PART_ContentPresenter",
                [!ContentPresenter.ContentProperty] = owner[!ContentControl.ContentProperty],
            }.RegisterInNameScope(scope)),
        };
        button.ApplyTemplate();
        var presenter = (ContentPresenter)button.GetType()
            .GetField("_presenter", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(button)!;

        Click(button);
        Assert.That(runs, Is.Zero);
        Assert.That(button.IsEffectivelyEnabled, Is.False);
        Assert.That(button.IsEnabled, Is.True);
        Assert.That(button.Classes, Does.Contain(":confirming"));
        Assert.That(presenter.Content, Is.EqualTo("Confirm"));

        delays.Elapse(0);
        Assert.That(button.IsEffectivelyEnabled, Is.True);
        Click(button);
        Assert.That(runs, Is.EqualTo(1));
        Assert.That(button.Classes, Does.Not.Contain(":confirming"));

        // Content still reaches the presenter after having been covered.
        button.Content = "Changed";
        Assert.That(presenter.Content, Is.EqualTo("Changed"));
    }

    [Test]
    public void TheSettingTurnsRefreshingAllTokensOffWithoutARestart()
    {
        LauncherPaths.CreateDirs();
        SqliteConnection.ClearAllPools();
        File.Delete(Path.Combine(LauncherPaths.DirUserData, "settings.db"));

        var cfg = new DataManager();
        cfg.Load();
        var id = Guid.NewGuid();
        cfg.AddLogin(new LoginInfo
        {
            UserId = id,
            Username = "account",
            Token = new LoginToken("token", DateTimeOffset.UtcNow.AddDays(30)),
        });
        cfg.AssignAccountCVars([id], typeof(SanabiAccountCVars), overwrite: false);

        var handler = new SanabiRecordingHttpHandler(_ => Json("{}"));
        var logins = new LoginManager(cfg, new AuthApi(new HttpClient(handler), cfg));
        SanabiAuthManager.Initialize(cfg);
        logins.Initialise();

        SanabiAuthApiTest.RegisterLocalization();
        Locator.CurrentMutable.RegisterConstant(cfg);
        Locator.CurrentMutable.RegisterConstant(logins);
        try
        {
            // Only BusyTask is used.
            var mainViewModel = (MainWindowViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainWindowViewModel));
            var menu = new AccountDropDownViewModel(mainViewModel);
            var changed = new List<string?>();
            menu.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
            Assert.That(menu.AllowRefreshAllTokens, Is.True, "default");

            cfg.SetCVar(SanabiCVars.AllowRefreshAllTokens, false);
            menu.RefreshAllTokensPressed();

            Assert.That(changed, Does.Contain(nameof(menu.AllowRefreshAllTokens)));
            Assert.That(menu.RefreshAllTokensTooltip, Is.Not.Null);
            Assert.That(handler.Requests, Is.Empty);

            cfg.SetCVar(SanabiCVars.AllowRefreshAllTokens, true);
            menu.RefreshAllTokensPressed();

            Assert.That(menu.RefreshAllTokensTooltip, Is.Null);
            Assert.That(() => handler.Requests.Count, Is.EqualTo(1).After(10_000, 50));
        }
        finally
        {
            Locator.CurrentMutable.UnregisterCurrent<LoginManager>();
            Locator.CurrentMutable.UnregisterCurrent<DataManager>();
            SanabiAuthApiTest.UnregisterLocalization();
            cfg.Close();
        }
    }

    private static void Click(Button button)
        => typeof(SanabiConfirmButton).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(button, null);

    /// <summary>Delays that only elapse when told to.</summary>
    private sealed class Delays
    {
        private readonly List<TaskCompletionSource> _pending = [];

        public List<TimeSpan> Asked { get; } = [];

        public Task Delay(TimeSpan time)
        {
            var source = new TaskCompletionSource();
            _pending.Add(source);
            Asked.Add(time);
            return source.Task;
        }

        public void Elapse(int index) => _pending[index].SetResult();
    }
}
