using System;
using Avalonia.Controls;
using Avalonia.Threading;
using SS14.Launcher.Models;
using SS14.Launcher.Models.SanabiSandbox;

namespace SS14.Launcher.Views;

/// <summary>
///     A sandboxed game only has a network while the launcher runs. So closing the window during one hides it, and the
///         launcher exits once the game has.
/// </summary>
public partial class MainWindow
{
    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Connector.SandboxedGameEnded -= OnSandboxedGameEnded;
        Connector.SandboxedGameEnded += OnSandboxedGameEnded;
        Connector.SandboxOpenRequested -= OnSandboxOpenRequested;
        Connector.SandboxOpenRequested += OnSandboxOpenRequested;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        // Not when the computer shuts down, for example.
        if (e.Cancel || e.CloseReason != WindowCloseReason.WindowClosing || !Connector.IsSandboxedGameRunning)
            return;

        e.Cancel = true;
        Hide();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        Connector.SandboxedGameEnded -= OnSandboxedGameEnded;
        Connector.SandboxOpenRequested -= OnSandboxOpenRequested;
    }

    private void OnSandboxedGameEnded(bool launcherNeeded)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible)
                return;

            if (launcherNeeded)
                Show();
            else
                Close();
        });
    }

    private static void OnSandboxOpenRequested(SanabiSandboxOpenRequest request)
        // On its own, since this window may be hidden.
        => Dispatcher.UIThread.Post(() => new SanabiSandboxOpenDialog(request).Show());
}
