using System;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using NUnit.Framework;
using SS14.Launcher.Tests;
using SS14.Launcher.Views;
using static SS14.Launcher.UiTests.SanabiUiTestApp;

namespace SS14.Launcher.UiTests;

/// <summary>
///     What opening the launcher sends, and that the window doesn't wait for any of it.
/// </summary>
[TestFixture]
public sealed class SanabiStartupTest
{
    [AvaloniaTest]
    public async Task OpeningTheLauncherSendsEveryRequestOnce()
    {
        var handler = new SanabiRecordingHttpHandler(request => Answer(request));
        var (window, _) = Start(handler, favorites: ["ss14://one.invalid", "ss14://two.invalid"]);

        await WaitFor(() => handler.Requests.Count(IsStatus) >= 2 && handler.Requests.Any(IsHub));
        await Task.Delay(300); // Time for anything that shouldn't be sent.

        var requests = handler.Requests;
        window.Close();
        Assert.Multiple(() =>
        {
            Assert.That(requests.Where(IsStatus).Select(r => r.Uri.AbsoluteUri), Is.EquivalentTo(new[]
            {
                "http://one.invalid:1212/status", "http://two.invalid:1212/status",
            }));
            Assert.That(requests.Count(r => r.Uri.Host == UpstreamInfoHost), Is.EqualTo(1));
            Assert.That(requests.Select(r => r.Uri.AbsoluteUri), Is.Unique);
        });
    }

    [AvaloniaTest]
    public async Task TheWindowIsUsableWhileTheLauncherInfoHangs()
    {
        var release = new TaskCompletionSource();
        var handler = new SanabiRecordingHttpHandler(async (request, _) =>
        {
            if (!IsLauncherInfo(request.RequestUri!))
                return Answer(request);

            await release.Task;
            return SanabiRecordingHttpHandler.Json("""{"messages":{},"allowedVersions":["another version"]}""");
        });

        var (window, viewModel) = Start(handler);
        await WaitFor(() => handler.Requests.Any(r => IsLauncherInfo(r.Uri)) && handler.Requests.Any(IsHub));

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.BusyTask, Is.Null);
            Assert.That(viewModel.OutOfDate, Is.False);
        });

        release.SetResult();
        await WaitFor(() => viewModel.OutOfDate);
        window.Close();
    }

    [AvaloniaTest]
    public void TheLoginScreenIsOnlyBuiltWhenNeeded()
    {
        var (window, viewModel) = Start(new SanabiRecordingHttpHandler(request => Answer(request)));
        Assert.That(window.GetVisualDescendants().OfType<MainWindowLogin>(), Is.Empty);

        viewModel.SetLoginMenuShowing(true);
        window.UpdateLayout();
        var login = window.GetVisualDescendants().OfType<MainWindowLogin>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(login.IsEffectivelyVisible, Is.True);
            Assert.That(login.DataContext, Is.SameAs(viewModel.LoginViewModel));
        });

        viewModel.SetLoginMenuShowing(false);
        Assert.That(login.IsEffectivelyVisible, Is.False);
        window.Close();
    }

    private static bool IsLauncherInfo(Uri uri)
        => uri.AbsolutePath.EndsWith(".json", StringComparison.Ordinal) && uri.Host != UpstreamInfoHost;

    private static bool IsStatus(SanabiRecordingHttpHandler.Request request)
        => request.Uri.AbsolutePath == "/status";

    private static bool IsHub(SanabiRecordingHttpHandler.Request request)
        => request.Uri.AbsolutePath.EndsWith("/api/servers", StringComparison.Ordinal);
}
