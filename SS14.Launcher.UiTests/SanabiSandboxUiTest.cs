#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using SS14.Launcher.Models;
using SS14.Launcher.Models.SanabiSandbox;
using SS14.Launcher.Tests;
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

        Assert.That(await request.Answered, Is.EqualTo(expected));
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
            Assert.That(await window.Clipboard!.GetTextAsync(), Is.EqualTo("sudo test"));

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

    private static MainWindow Start()
        => SanabiUiTestApp.Start(new SanabiRecordingHttpHandler(request => SanabiUiTestApp.Answer(request))).Window;
}
