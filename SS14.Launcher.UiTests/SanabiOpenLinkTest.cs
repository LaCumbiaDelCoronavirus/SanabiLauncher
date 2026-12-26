using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.NUnit;
using NUnit.Framework;
using Splat;
using SS14.Launcher.Models.Logins;
using SS14.Launcher.Tests;
using SS14.Launcher.Utility;

namespace SS14.Launcher.UiTests;

/// <summary>
///     Links to servers (<c>ss14://</c>), which arrive as a command.
/// </summary>
[TestFixture]
public sealed class SanabiOpenLinkTest
{
    /// <summary>
    ///     If the launcher was closed, nothing has checked the account's login yet, and nothing does until it connects.
    /// </summary>
    [AvaloniaTest]
    [TestCase(AccountLoginStatus.Unsure, true)]
    [TestCase(AccountLoginStatus.Available, true)]
    [TestCase(AccountLoginStatus.Expired, false)]
    public async Task ConnectsUnlessTheLoginExpired(AccountLoginStatus status, bool expected)
    {
        // The server never answers, so that the launcher keeps showing that it's connecting.
        var handler = new SanabiRecordingHttpHandler(async (request, cancel) =>
        {
            if (request.RequestUri!.Host == "linked.example.com")
                await Task.Delay(Timeout.Infinite, cancel);

            return SanabiUiTestApp.Answer(request);
        });
        var (window, viewModel) = SanabiUiTestApp.Start(handler);

        try
        {
            SanabiUiTestApp.LogIn(status);
            var commands = Locator.Current.GetRequiredService<LauncherCommands>();
            await commands.QueueCommand(LauncherCommands.ConstructConnectCommand(new Uri("ss14://linked.example.com:1212")));

            if (expected)
                await SanabiUiTestApp.WaitFor(() => handler.Requests.Any(IsToServer));
            else
                await Task.Delay(500);

            Assert.That(viewModel.ConnectingVM != null, Is.EqualTo(expected));
            Assert.That(handler.Requests.Count(IsToServer), Is.EqualTo(expected ? 1 : 0));
            Assert.That(handler.Requests.Any(request => request.Uri.AbsolutePath.Contains("/api/auth/")), Is.False,
                "The login may only be checked when the game starts");
        }
        finally
        {
            viewModel.ConnectingVM?.Cancel();
            window.Close();
        }

        static bool IsToServer(SanabiRecordingHttpHandler.Request request)
            => request.Uri.AbsoluteUri == "http://linked.example.com:1212/info";
    }
}
