#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using Splat;
using SS14.Launcher.Localization;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.Logins;
using SS14.Launcher.Models.SanabiCrash;
using SS14.Launcher.Models.SanabiSandbox;
using SS14.Launcher.Tests;
using SS14.Launcher.Utility;
using SS14.Launcher.ViewModels;
using SS14.Launcher.ViewModels.MainWindowTabs;
using SS14.Launcher.Views;
using SS14.Launcher.Views.MainWindowTabs;

namespace SS14.Launcher.UiTests;

public sealed class SanabiSandboxUiTest
{
    [AvaloniaTest]
    public void ClosesNormallyWithoutAGame()
    {
        var window = Start();
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        Assert.That(closed, Is.True);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void OutlivesTheWindowWhileASandboxedGameRuns(bool launcherNeeded)
    {
        var window = Start();
        var closed = false;
        window.Closed += (_, _) => closed = true;

        using var game = new Connector.SandboxedGame { LauncherNeeded = launcherNeeded };
        window.Close();
        Assert.That((closed, window.IsVisible), Is.EqualTo((false, false)));

        game.Dispose();
        Dispatcher.UIThread.RunJobs();
        Assert.That((closed, window.IsVisible), Is.EqualTo((!launcherNeeded, launcherNeeded)));
        window.Close();
    }

    /// <summary>
    ///     What one game needs the launcher for doesn't wait for the others.
    /// </summary>
    [AvaloniaTest]
    public void ShowsTheWindowWhileAnotherGameStillRuns()
    {
        var window = Start();
        using var crashing = new Connector.SandboxedGame { LauncherNeeded = true };
        using var other = new Connector.SandboxedGame();
        window.Close();

        crashing.Dispose();
        Dispatcher.UIThread.RunJobs();
        Assert.That(window.IsVisible, Is.True);

        other.Dispose();
        Dispatcher.UIThread.RunJobs();
        Assert.That(window.IsVisible, Is.True);
        window.Close();
    }

    /// <summary>
    ///     From what the game wrote to the pipe to the request to the new server. <c>SanabiGameSandboxTest</c> covers how it
    ///         gets there.
    /// </summary>
    [AvaloniaTest]
    [Platform("Linux")]
    public async Task GoesToAnotherServerOnceTheGameClosed()
    {
        // The other server never answers, so that the launcher keeps showing that it's connecting.
        var handler = new SanabiRecordingHttpHandler(async (request, cancel) =>
        {
            if (request.RequestUri!.Host == "other.example.com")
                await Task.Delay(Timeout.Infinite, cancel);

            return SanabiUiTestApp.Answer(request);
        });
        var (window, viewModel) = SanabiUiTestApp.Start(handler);
        LogIn();

        var directory = Directory.CreateTempSubdirectory("sandbox-ui").FullName;
        using var requests = new SanabiSandboxRequests(directory, directory, serverHost: null);
        var sandbox = (SanabiGameSandbox)RuntimeHelpers.GetUninitializedObject(typeof(SanabiGameSandbox));
        typeof(SanabiGameSandbox).GetProperty(nameof(SanabiGameSandbox.Requests))!.SetValue(sandbox, requests);

        try
        {
            using var game = new Connector.SandboxedGame();
            window.Close();
            Assert.That(window.IsVisible, Is.False);

            await File.WriteAllTextAsync(Path.Combine(directory, "requests"),
                $"redial\tR{Hex("The server is full")}\tC{Hex("ss14://other.example.com:1213")}\n");
            Assert.That(handler.Requests.Any(IsToOtherServer), Is.False);

            // Not with another account than before.
            var loginManager = Locator.Current.GetRequiredService<LoginManager>();
            Assert.That(await Connector.RedialFromSandboxAsync(sandbox, loginManager, Guid.NewGuid()), Is.False);

            game.LauncherNeeded = await Connector.RedialFromSandboxAsync(sandbox, loginManager, loginManager.ActiveAccount!.UserId);
            game.Dispose();
            await SanabiUiTestApp.WaitFor(() => handler.Requests.Any(IsToOtherServer));

            Assert.That(window.IsVisible, Is.True);
            Assert.That(viewModel.ConnectingVM!.StatusText, Does.Contain("The server is full"));
        }
        finally
        {
            viewModel.ConnectingVM?.Cancel();
            window.Close();
            Directory.Delete(directory, recursive: true);
        }

        static bool IsToOtherServer(SanabiRecordingHttpHandler.Request request)
            => request.Uri.AbsoluteUri == "http://other.example.com:1213/info";

        static string Hex(string text) => Convert.ToHexString(Encoding.UTF8.GetBytes(text));
    }

    private static void LogIn()
    {
        var id = Guid.NewGuid();
        Locator.Current.GetRequiredService<DataManager>().AddLogin(new LoginInfo
        {
            UserId = id,
            Username = "stored",
            Token = new LoginToken("token", DateTimeOffset.UtcNow.AddDays(30)),
        });

        var logins = Locator.Current.GetRequiredService<LoginManager>();
        var account = (LoginManager.ActiveLoginData)logins.Logins.Lookup(id).Value;
        account.SupportedAuthServers = [new AuthServerInfo(ConfigConstants.AuthUrl)]; // Or they'd be read from the disk.
        account.SetStatus(AccountLoginStatus.Available);
        // SetActiveAccount would load the account's settings from the disk.
        typeof(LoginManager).GetProperty(nameof(LoginManager.ActiveAccount))!.SetValue(logins, account);
    }

    [AvaloniaTest]
    [TestCase("OpenButton", true)]
    [TestCase("IgnoreButton", false)]
    [TestCase(null, false)]
    public async Task AsksBeforeOpeningALink(string? button, bool expected)
    {
        Start().Close();
        var request = new SanabiSandboxOpenRequest("https://example.com/", isFolder: false);
        var dialog = new SanabiSandboxOpenDialog(request);
        dialog.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.That(dialog.FindControl<TextBlock>("Target")!.Text, Is.EqualTo("https://example.com/"));
        Assert.That(dialog.FindControl<TextBlock>("Question")!.Text, Does.Contain("link"));

        if (button == null)
            dialog.Close();
        else
            dialog.FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.That(await request.Answered.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo(expected));
        Assert.That(dialog.IsVisible, Is.False);
    }

    [AvaloniaTest]
    [Platform("Linux")]
    public async Task SaysWhyTheSandboxWouldNotWork()
    {
        var directory = Directory.CreateTempSubdirectory("sandbox-ui").FullName;
        var pathBefore = Environment.GetEnvironmentVariable("PATH");
        var displayBefore = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        var x11Before = Environment.GetEnvironmentVariable("DISPLAY");
        try
        {
            Environment.SetEnvironmentVariable("PATH", $"{directory}:{pathBefore}");
            Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", null);
            Environment.SetEnvironmentVariable("DISPLAY", null);
            InstallBubblewrap("0.1.0");

            var (window, viewModel) = SanabiUiTestApp.Start(new SanabiRecordingHttpHandler(request => SanabiUiTestApp.Answer(request)));
            var tab = viewModel.Tabs.OfType<SanabiTabViewModel>().Single();
            viewModel.SelectedIndex = viewModel.Tabs.ToList().IndexOf(tab);
            Dispatcher.UIThread.RunJobs();
            var view = window.GetVisualDescendants().OfType<SanabiTabView>().Single();
            var problem = view.FindControl<StackPanel>("SandboxProblem")!;
            var message = view.FindControl<TextBlock>("SandboxProblemMessage")!;
            Assert.That(problem.IsVisible, Is.False);

            tab.SandboxGame = true;
            await SanabiUiTestApp.WaitFor(() => problem.IsVisible);
            Assert.That(message.Text, Does.Contain("too old"));
            Assert.That(view.FindControl<Button>("SandboxCopyCommand")!.IsEffectivelyVisible, Is.False);

            InstallBubblewrap("0.13.1");
            view.FindControl<Button>("SandboxCheckAgain")!.Command!.Execute(null);
            await SanabiUiTestApp.WaitFor(() => message.Text!.Contains("Wayland or X11 session"));

            tab.SandboxStatus.Show(new SanabiSandboxException("") { Problem = SanabiSandboxProblem.BubblewrapMissing }, "sudo test");
            Dispatcher.UIThread.RunJobs();
            var copy = view.FindControl<Button>("SandboxCopyCommand")!;
            Assert.That(copy.IsEffectivelyVisible, Is.True);
            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            // Copying finishes on another thread.
            string? copied = null;
            for (var i = 0; i < 100 && copied == null; i++)
            {
                await Task.Delay(10);
                copied = await window.Clipboard!.GetTextAsync();
            }

            Assert.That(copied, Is.EqualTo("sudo test"));

            tab.SandboxStatus.Show(new SanabiSandboxException("") { Problem = SanabiSandboxProblem.BlockedByAppArmor }, "sudo test");
            Assert.That(message.Text, Does.Contain("Run this in a terminal"));

            // Turned off right after another check started, whose result must not appear anymore.
            tab.SandboxGame = true;
            tab.SandboxGame = false;
            Assert.That(problem.IsVisible, Is.False);
            await Task.Delay(300);
            Assert.That(problem.IsVisible, Is.False);
            window.Close();
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", pathBefore);
            Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", displayBefore);
            Environment.SetEnvironmentVariable("DISPLAY", x11Before);
            Directory.Delete(directory, recursive: true);
        }

        void InstallBubblewrap(string version)
        {
            var path = Path.Combine(directory, "bwrap");
            File.WriteAllText(path, $"#!/bin/sh\necho bubblewrap {version}\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [AvaloniaTest]
    public void SaysWhyTheGameDidNotStart()
    {
        var (window, viewModel) = SanabiUiTestApp.Start(new SanabiRecordingHttpHandler(request => SanabiUiTestApp.Answer(request)));
        var connector = new Connector();
        var problem = new SanabiSandboxException("The details.") { Problem = SanabiSandboxProblem.Blocked };
        Set(nameof(Connector.ClientFailure), new SanabiClientFailure(SanabiClientFailureKind.LaunchFailed, null, TimeSpan.Zero, problem));
        Set(nameof(Connector.ClientExitedBadly), true);
        Set(nameof(Connector.Status), Connector.ConnectionStatus.ClientExited);

        var connecting = new ConnectingViewModel(connector, viewModel, null, ConnectingViewModel.ConnectionType.Server);
        Dispatcher.UIThread.RunJobs();
        Assert.That(connecting.StatusText, Does.StartWith(LocalizationManager.Instance.GetString("tab-sanabi-sandbox-problem-blocked")).And.Contain("The details."));

        // The report belongs to the window, which may be hidden for another game.
        window.Hide();
        ConnectingViewModel.ShowOwned(new CrashReportDialog(), window);
        Assert.That(window.IsVisible, Is.True);
        Assert.That(window.OwnedWindows, Has.Exactly(1).TypeOf<CrashReportDialog>());
        window.OwnedWindows.Single().Close();
        window.Close();

        void Set(string property, object value)
            => typeof(Connector).GetProperty(property)!.SetValue(connector, value);
    }

    private static MainWindow Start()
        => SanabiUiTestApp.Start(new SanabiRecordingHttpHandler(request => SanabiUiTestApp.Answer(request))).Window;
}
