using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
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

    /// <summary>Bubblewrap's options, except for <c>--seccomp</c>.</summary>
    public List<string> Options { get; set; } = [];

    /// <summary>The game and its arguments.</summary>
    public List<string> Command { get; set; } = [];

    /// <summary>The complete environment of the game.</summary>
    public Dictionary<string, string> Environment { get; set; } = [];

    public int? UdpPort { get; set; }
    public int SocksPort { get; set; }

    /// <summary>The socket of the sound server, or null for no sound.</summary>
    public string? SoundServer { get; set; }
}

[JsonSerializable(typeof(SanabiSandboxPlan))]
internal sealed partial class SanabiSandboxJsonContext : JsonSerializerContext;

/// <summary>
///     The process between the launcher and the sandboxed game, which is the launcher's own program again. It starts the
///         sandbox, whose network is empty except for two sockets that <c>Sanabi.SandboxStart</c> opens in there and
///         passes out to this. What arrives on them goes to the launcher, through Unix sockets in a directory the game
///         doesn't see. The game can't see this process either.
/// </summary>
internal static class SanabiSandboxHost
{
    public const string Argument = "--sanabi-sandbox-host";
    public const string PlanFileName = "plan.json";
    public const string SeccompFileName = "seccomp.bpf";
    private const string OptionsFileName = "options";

    // The game can see this name.
    private const string StartDirectoryName = "start";
    private const string MountedStartDirectory = $"{SanabiSandboxRequests.MountedDirectory}/{StartDirectoryName}";
    private const string StartProgramName = "start.dll";
    private const string StartSocketName = "start.sock";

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
        // Any library in the launcher can have left something open for its child processes, which this is one of. An open
        // folder would be a way out of the sandbox.
        SanabiSandboxNative.StopInheritance();

        // It has the login token in it, so don't leave it lying around.
        var planPath = Path.Combine(directory, PlanFileName);
        var plan = JsonSerializer.Deserialize(File.ReadAllBytes(planPath), SanabiSandboxJsonContext.Default.SanabiSandboxPlan)!;
        File.Delete(planPath);

        using var cancel = new CancellationTokenSource();
        using var launcher = Connect(directory, SanabiSandboxNetwork.UdpSocketName);

        if (plan.SoundServer is { } soundServer)
        {
            // Here rather than in the launcher, whose user interface could make the sound stutter.
            var soundListener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            soundListener.Bind(new UnixDomainSocketEndPoint(Path.Combine(directory, SanabiSandboxAudio.SocketName)));
            soundListener.Listen(4);
            _ = Task.Run(() => SanabiSandboxAudio.RunAsync(soundListener, soundServer, cancel.Token));
        }

        var startDirectory = Path.Combine(directory, StartDirectoryName);
        using var startListener = PrepareStart(startDirectory);

        // In a file, as the game can read bubblewrap's command line, but none of its business is where things really are.
        var optionsPath = Path.Combine(directory, OptionsFileName);
        List<string> options = [.. plan.Options, "--ro-bind", startDirectory, MountedStartDirectory, "--remount-ro", "/"];
        File.WriteAllText(optionsPath, string.Concat(options.Select(option => option + '\0')));

        var startInfo = new ProcessStartInfo(plan.Bubblewrap)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            ArgumentList =
            {
                "--seccomp", SanabiSandboxNative.OpenInheritable(Path.Combine(directory, SeccompFileName)).ToString(),
                "--args", SanabiSandboxNative.OpenInheritable(optionsPath).ToString(),
                "--",
                Path.Combine(GetRuntimeRoot(), "dotnet"), $"{MountedStartDirectory}/{StartProgramName}",
                $"{MountedStartDirectory}/{StartSocketName}", (plan.UdpPort ?? 0).ToString(), plan.SocksPort.ToString(),
            },
        };
        foreach (var argument in plan.Command)
            startInfo.ArgumentList.Add(argument);

        startInfo.Environment.Clear();
        foreach (var (name, value) in plan.Environment)
            startInfo.Environment[name] = value;

        // It would leave a socket behind that the game's own runtime can't replace. Sanabi.SandboxStart removes this again.
        startInfo.Environment["DOTNET_EnableDiagnostics"] = "0";

        // From this thread, which lives as long as the process: --die-with-parent is about the thread that started it.
        using var game = Process.Start(startInfo)!;
        game.StandardInput.Close();

        if (WaitForSockets(startListener, game) is not { } start)
        {
            game.WaitForExit();
            return game.ExitCode != 0 ? game.ExitCode : FailureExitCode;
        }

        var (startConnection, udpSocket, socksListener) = start;
        Directory.Delete(startDirectory, recursive: true);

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

        // Everything is ready, and the game can take over.
        using (startConnection)
            startConnection.Send([1]);

        game.WaitForExit();
        cancel.Cancel();
        return game.ExitCode;
    }

    /// <summary>
    ///     Writes what the sandbox starts first. All of it is gone once the game runs.
    /// </summary>
    private static Socket PrepareStart(string directory)
    {
        Directory.CreateDirectory(directory);

        using (var program = typeof(SanabiSandboxHost).Assembly.GetManifestResourceStream(StartProgramName)!)
        using (var file = File.Create(Path.Combine(directory, StartProgramName)))
            program.CopyTo(file);

        var version = Environment.Version;
        File.WriteAllText(
            Path.Combine(directory, Path.ChangeExtension(StartProgramName, ".runtimeconfig.json")),
            $$$"""{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "{{{version.Major}}}.{{{version.Minor}}}.0"} } }""");

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(Path.Combine(directory, StartSocketName)));
        listener.Listen(1);
        return listener;
    }

    /// <summary>
    ///     Gets the sockets that were opened in the sandbox. Null if it ended before that.
    /// </summary>
    private static (Socket Connection, Socket Udp, Socket Socks)? WaitForSockets(Socket listener, Process game)
    {
        while (!listener.Poll(TimeSpan.FromMilliseconds(50), SelectMode.SelectRead))
        {
            if (game.HasExited)
                return null;
        }

        var connection = listener.Accept();
        try
        {
            var data = new byte[256];
            Span<int> descriptors = stackalloc int[2];
            var length = SanabiSandboxNative.ReceiveWithDescriptors(connection, data, descriptors);

            // The one thing that must not go wrong unnoticed: in the normal network, the game could reach everything.
            var network = new FileInfo("/proc/self/ns/net").LinkTarget;
            if (network == null || !network.StartsWith("net:[", StringComparison.Ordinal) || Encoding.UTF8.GetString(data, 0, length) == network)
                throw new SanabiSandboxException("The network isn't isolated.");

            return (connection, Take(descriptors[0]), Take(descriptors[1]));
        }
        catch
        {
            // Without an answer, the game isn't started.
            connection.Dispose();
            throw;
        }

        static Socket Take(int descriptor) => new(new SafeSocketHandle(descriptor, ownsHandle: true));
    }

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
