using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sanabi.Framework.Data;
using Sanabi.Framework.Game.Managers;
using Sanabi.Framework.Game.Patches;
using Sanabi.Framework.Proxy;
using Serilog;
using Splat;
using SS14.Launcher.Models.Logins;
using SS14.Launcher.Models.SanabiSandbox;
using SS14.Launcher.Utility;

namespace SS14.Launcher.Models;

public partial class Connector
{
    private static int _sandboxedGames;

    public static bool IsSandboxedGameRunning => Volatile.Read(ref _sandboxedGames) > 0;

    /// <summary>
    ///     The last sandboxed game is gone, or one that the launcher has something to show for. The argument is whether the launcher still has something to show or do for it.
    ///         Raised on any thread, like <see cref="SandboxOpenRequested"/>.
    /// </summary>
    internal static event Action<bool>? SandboxedGameEnded;

    /// <summary>
    ///     A sandboxed game wants to open something, which the user has to answer.
    /// </summary>
    internal static event Action<SanabiSandboxOpenRequest>? SandboxOpenRequested;

    /// <summary>
    ///     Keeps count of the sandboxed games, for as long as it isn't disposed.
    /// </summary>
    internal sealed class SandboxedGame : IDisposable
    {
        private bool _disposed;

        public bool LauncherNeeded { get; set; }

        public SandboxedGame() => Interlocked.Increment(ref _sandboxedGames);

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            if (Interlocked.Decrement(ref _sandboxedGames) == 0 || LauncherNeeded)
                SandboxedGameEnded?.Invoke(LauncherNeeded);
        }
    }

    private const int FirstUnreservedPort = 1024;

    // What the game asked for right before it closed may not have been read yet.
    // TODO: Wait until the pipe is empty instead. Only one request is read every 100 ms, so if the game sends a few others
    // right before this one, it's read too late and the user stays where they are.
    private static readonly TimeSpan RedialGrace = TimeSpan.FromMilliseconds(300);

    /// <summary>
    ///     Goes to the server that the game asked for before it closed. A game without sandbox starts the launcher for that,
    ///         with the same commands.
    /// </summary>
    /// <param name="account">The account that the game was started with.</param>
    /// <returns>Whether it did ask for one.</returns>
    internal static async Task<bool> RedialFromSandboxAsync(SanabiGameSandbox sandbox, LoginManager loginManager, Guid? account)
    {
        await Task.Delay(RedialGrace);
        if (sandbox.Requests.Redial is not { } redial)
            return false;

        // It could have been waiting for that, to see which accounts belong together.
        if (loginManager.ActiveAccount?.UserId != account)
        {
            Log.Warning("The sandboxed game wants to go to another server, but the account was changed since");
            return false;
        }

        Log.Information("The sandboxed game goes to another server");
        var commands = Locator.Current.GetRequiredService<LauncherCommands>();
        await commands.QueueCommand(LauncherCommands.RedialWaitCommand);
        await commands.QueueCommand("R" + Convert.ToHexString(Encoding.UTF8.GetBytes(redial.Reason)));
        await commands.QueueCommand("C" + Convert.ToHexString(Encoding.UTF8.GetBytes(redial.Address.ToString())));
        return true;
    }

    /// <summary>
    ///     Decided once per launch: the setting can change while it's being prepared.
    /// </summary>
    private bool ShouldSandbox(ClientSession session)
        // On other systems the setting isn't shown, but could have been copied from one with Linux.
        // TODO: A sandbox for Windows, where most players are. AppContainer is the closest thing there: no files or network
        // unless allowed. The routes and requests could stay as they are, the rest is Linux only. Then macOS.
        => session.IsSandboxed ??= OperatingSystem.IsLinux() && _cfg.GetCVar(SanabiCVars.SandboxGame);

    internal sealed partial class ClientSession
    {
        public bool? IsSandboxed { get; set; }
        public SanabiGameSandbox? Sandbox { get; set; }
        public SandboxedGame? SandboxedGame { get; set; }
        public string? SandboxServerHost { get; private set; }
        public SanabiSandboxDestination? SandboxGameServer { get; private set; }
        public List<SanabiSandboxDestination> SandboxTcpHosts { get; } = [];
        public int? SandboxUdpPort { get; private set; }

        /// <summary>
        ///     Lets the sandboxed game reach its server.
        /// </summary>
        /// <param name="serverAddress">The server's own address.</param>
        /// <param name="userAddress">The address that the user connected to.</param>
        /// <param name="relay">What the game's UDP goes through, if there's a proxy.</param>
        /// <returns>The address to give to the game.</returns>
        public async Task<Uri> RouteThroughSandboxAsync(
            Uri serverAddress,
            Uri? userAddress,
            SanabiSocks5UdpRelay? relay,
            CancellationToken cancel = default)
        {
            // Only the user may choose something on their own network, not the server they connected to. Not even if that
            // one is there too.
            var userAllowsPrivate = userAddress != null && SanabiSandboxNetwork.IsLocalName(userAddress.IdnHost);
            var allowPrivate = userAllowsPrivate &&
                               (string.Equals(serverAddress.IdnHost, userAddress!.IdnHost, StringComparison.OrdinalIgnoreCase) ||
                                // Names aren't looked up here if there's a proxy.
                                (relay == null && await SanabiSandboxNetwork.IsSameComputerAsync(serverAddress.IdnHost, userAddress.IdnHost, cancel)));
            SandboxServerHost = userAddress?.IdnHost;
            var port = serverAddress.Port > 0 ? serverAddress.Port : Global.DefaultServerPort;

            SandboxGameServer = relay != null
                ? new SanabiSandboxDestination(relay.LocalEndPoint.Address.ToString(), relay.LocalEndPoint.Port, AllowPrivate: true)
                : new SanabiSandboxDestination(serverAddress.IdnHost, port, allowPrivate);

            // Servers can have large files sent over a WebSocket, on any port.
            SandboxTcpHosts.Add(new SanabiSandboxDestination(serverAddress.IdnHost, Port: null, allowPrivate));
            if (userAddress != null)
                SandboxTcpHosts.Add(new SanabiSandboxDestination(userAddress.IdnHost, Port: null, userAllowsPrivate));

            // Footprint: the game gets a loopback address here, as with a proxy profile. Vanilla gives it the real one.
            // The game can't open the ports that are reserved for the system, so those get another one.
            SandboxUdpPort = port >= FirstUnreservedPort ? port : Global.DefaultServerPort;
            return new UriBuilder("udp", "127.0.0.1", SandboxUdpPort.Value).Uri;
        }
    }

    /// <summary>
    ///     Makes <paramref name="startInfo"/> start the game in the sandbox.
    /// </summary>
    /// <returns>The proxy to give to the game: it has no network of its own.</returns>
    /// <exception cref="SanabiSandboxException">It can't be sandboxed, so it must not be started.</exception>
    private async Task<SanabiProxyEndpoint> EnterSandboxAsync(ProcessStartInfo startInfo, ClientSession session, SanabiProxyEndpoint? gameProxy)
    {
        var tcpHosts = new List<SanabiSandboxDestination>(session.SandboxTcpHosts);
        if (startInfo.Environment.TryGetValue("ROBUST_AUTH_SERVER", out var authServer) &&
            Uri.TryCreate(authServer, UriKind.Absolute, out var authUri))
        {
            // From the user's own settings, so it may be anywhere.
            tcpHosts.Add(new SanabiSandboxDestination(authUri.IdnHost, authUri.Port, AllowPrivate: true));
        }

        var config = new SanabiConfig().Configure(_cfg);
        var spoofsHardwareId = (config.PatchRunLevel & PatchRunLevel.Engine) != 0 && config.RunHwidPatch;

        session.Sandbox = await SanabiGameSandbox.EnterAsync(
            startInfo,
            new SanabiSandboxRoutes(session.SandboxGameServer, tcpHosts, gameProxy),
            [IpcManager.ConfigPipeName, session.Lifeline.PipeName, session.CrashPipeName],
            session.SandboxUdpPort,
            session.SandboxServerHost,
            withMods: _cfg.GetCVar(SanabiCVars.LoadExternalMods),
            withHardwareId: _cfg.GetCVar(SanabiCVars.AllowHwid) && !spoofsHardwareId);

        session.Sandbox.Requests.OpenRequested += request => SandboxOpenRequested?.Invoke(request);
        session.SandboxedGame = new SandboxedGame();
        return SanabiGameSandbox.GameProxy;
    }
}
