using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace SS14.Launcher.Models.SanabiSandbox;

/// <summary>
///     What <see cref="SanabiSandboxHost"/> has to do, handed over in a file.
/// </summary>
internal sealed class SanabiSandboxPlan
{
    public string Bubblewrap { get; set; } = "";

    /// <summary>Everything after <c>bwrap</c>, except for <c>--seccomp</c>.</summary>
    public List<string> Arguments { get; set; } = [];

    /// <summary>The complete environment of the game.</summary>
    public Dictionary<string, string> Environment { get; set; } = [];

    public int? UdpPort { get; set; }
    public int SocksPort { get; set; }

    /// <summary>The socket of the sound server, or null for no sound.</summary>
    public string? SoundServer { get; set; }

    /// <summary>The network that the game must not be in.</summary>
    public string LauncherNetwork { get; set; } = "";
}

[JsonSerializable(typeof(SanabiSandboxPlan))]
internal sealed partial class SanabiSandboxJsonContext : JsonSerializerContext;

/// <summary>
///     The process between the launcher and the sandboxed game. The launcher starts itself again as this, already inside
///         an empty network namespace, in which this then starts the game. So the game sees the loopback interface that
///         this listens on and no other, while this can still reach the launcher through Unix sockets in a directory the
///         game doesn't see. The game can't see this process either.
/// </summary>
internal static class SanabiSandboxHost
{
    public const string Argument = "--sanabi-sandbox-host";
    public const string PlanFileName = "plan.json";
    public const string SeccompFileName = "seccomp.bpf";

    private const int FailureExitCode = 70;

    /// <returns>Whether this process was one of these, and is done.</returns>
    public static bool TryRun(string[] args)
    {
        if (args is not [Argument, var directory])
            return false;

        try
        {
            Environment.ExitCode = Run(directory);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"The sandbox failed: {e}");
            Environment.ExitCode = FailureExitCode;
        }

        return true;
    }

    private static int Run(string directory)
    {
        // It has the login token in it, so don't leave it lying around.
        var planPath = Path.Combine(directory, PlanFileName);
        var plan = JsonSerializer.Deserialize(File.ReadAllBytes(planPath), SanabiSandboxJsonContext.Default.SanabiSandboxPlan)!;
        File.Delete(planPath);

        EnsureNetworkIsIsolated(plan.LauncherNetwork);

        using var cancel = new CancellationTokenSource();
        using var launcher = Connect(directory, SanabiSandboxNetwork.UdpSocketName);

        var udpSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udpSocket.Bind(new IPEndPoint(IPAddress.Loopback, plan.UdpPort ?? 0));

        var socksListener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socksListener.Bind(new IPEndPoint(IPAddress.Loopback, plan.SocksPort));
        socksListener.Listen(16);

        if (plan.SoundServer is { } soundServer)
        {
            // Here rather than in the launcher, whose user interface could make the sound stutter.
            var soundListener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            soundListener.Bind(new UnixDomainSocketEndPoint(Path.Combine(directory, SanabiSandboxAudio.SocketName)));
            soundListener.Listen(4);
            _ = Task.Run(() => SanabiSandboxAudio.RunAsync(soundListener, soundServer, cancel.Token));
        }

        var startInfo = new ProcessStartInfo(plan.Bubblewrap) { UseShellExecute = false, RedirectStandardInput = true };
        startInfo.ArgumentList.Add("--seccomp");
        startInfo.ArgumentList.Add(SanabiSandboxNative.OpenInheritable(Path.Combine(directory, SeccompFileName)).ToString());
        foreach (var argument in plan.Arguments)
            startInfo.ArgumentList.Add(argument);

        startInfo.Environment.Clear();
        foreach (var (name, value) in plan.Environment)
            startInfo.Environment[name] = value;

        // From this thread, which lives as long as the process: --die-with-parent is about the thread that started it.
        using var game = Process.Start(startInfo)!;
        game.StandardInput.Close();

        _ = Task.Run(() => ForwardTcpAsync(socksListener, directory, cancel.Token));
        _ = Task.Run(async () =>
        {
            try
            {
                await using var stream = new NetworkStream(launcher);
                await SanabiSandboxDatagrams.RunAsync(stream, udpSocket, new IPEndPoint(IPAddress.Any, 0), cancel.Token);
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // Handled below.
            }

            // The launcher is gone, and with it the game's only way to its server.
            if (!cancel.IsCancellationRequested)
                game.Kill(entireProcessTree: true);
        });

        game.WaitForExit();
        cancel.Cancel();
        return game.ExitCode;
    }

    /// <summary>
    ///     The one thing that must not go wrong unnoticed: were this still the normal network, the game would have it too.
    /// </summary>
    private static void EnsureNetworkIsIsolated(string launcherNetwork)
    {
        // The first line of the routes is a header.
        if (string.IsNullOrEmpty(launcherNetwork) || GetNetworkNamespace() == launcherNetwork || File.ReadAllLines("/proc/net/route").Length > 1)
            throw new SanabiSandboxException("The network isn't isolated.");
    }

    /// <summary>
    ///     Identifies the network that this process is in.
    /// </summary>
    public static string GetNetworkNamespace()
        => new FileInfo("/proc/self/ns/net").LinkTarget ?? throw new SanabiSandboxException("The current network is unknown.");

    /// <summary>
    ///     The folder of the .NET installation that runs the launcher. The game uses the same one.
    /// </summary>
    public static string GetRuntimeRoot()
        // <root>/shared/Microsoft.NETCore.App/<version>/System.Private.CoreLib.dll
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", ".."));

    private static async Task ForwardTcpAsync(Socket listener, string directory, CancellationToken cancel)
    {
        while (true)
        {
            var connection = await listener.AcceptAsync(cancel);
            connection.NoDelay = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    await using var game = new NetworkStream(connection, ownsSocket: true);
                    await using var launcher = new NetworkStream(Connect(directory, SanabiSandboxNetwork.TcpSocketName), ownsSocket: true);
                    await SanabiSandboxStreams.PumpAsync(game, launcher, cancel);
                }
                catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                {
                    // The game notices by its connection closing.
                }
            }, CancellationToken.None);
        }
    }

    private static Socket Connect(string directory, string name)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Connect(new UnixDomainSocketEndPoint(Path.Combine(directory, name)));
        return socket;
    }
}
