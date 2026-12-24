#nullable enable
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NUnit.Framework;
using SS14.Launcher.Models;
using SS14.Launcher.Models.SanabiSandbox;
using SS14.Launcher.Tests;
using SS14.Launcher.Views;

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

    private static MainWindow Start()
        => SanabiUiTestApp.Start(new SanabiRecordingHttpHandler(request => SanabiUiTestApp.Answer(request))).Window;
}
