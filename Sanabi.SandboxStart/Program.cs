using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SS14.Launcher.Models.SanabiSandbox;

namespace Sanabi.SandboxStart;

/// <summary>
///     The first program in the game's sandbox. The network in there is empty, so what the game connects to has to be
///         opened from the inside: this does that, passes the sockets to the launcher's side, and then becomes the game.
///         So nothing of the launcher runs next to it.
/// </summary>
/// <remarks>
///     Every launcher carries this in itself. Its files are deleted before the game starts, see <c>SanabiSandboxHost</c>.
///         A second sandbox around the first one would do as well, but Ubuntu doesn't allow that.
/// </remarks>
internal static class Program
{
    /// <summary>Set for this program only, so the game must not get it.</summary>
    private const string OwnVariable = "DOTNET_EnableDiagnostics";

    /// <param name="args">The socket to pass the others to, the UDP port, the TCP port, the game and its arguments.</param>
    private static int Main(string[] args)
    {
        if (args is not [var launcherSocket, var udpPort, var tcpPort, var game, .. var gameArguments])
            return 1;

        // The first line is a header. Any other would be a way out.
        if (File.ReadAllLines("/proc/net/route").Length > 1)
            throw new InvalidOperationException("The network isn't isolated.");

        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udp.Bind(new IPEndPoint(IPAddress.Loopback, ParsePort(udpPort)));

        using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        tcp.Bind(new IPEndPoint(IPAddress.Loopback, ParsePort(tcpPort)));
        tcp.Listen(16);

        using (var launcher = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            launcher.Connect(new UnixDomainSocketEndPoint(launcherSocket));

            // With the name of this network, for the other side to compare with its own.
            var network = new FileInfo("/proc/self/ns/net").LinkTarget ?? "";
            SanabiSandboxNative.SendWithDescriptors(launcher, Encoding.UTF8.GetBytes(network), [(int)udp.Handle, (int)tcp.Handle]);

            // It answers once it's ready for the game, or closes the connection.
            if (launcher.Receive(new byte[1]) != 1)
                return 1;
        }

        var environment = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .Where(variable => (string)variable.Key != OwnVariable)
            .Select(variable => $"{variable.Key}={variable.Value}");

        // Only returns if it fails.
        SanabiSandboxNative.Execute(game, [game, .. gameArguments], [.. environment]);
        return 1;
    }

    private static int ParsePort(string text) => int.Parse(text, CultureInfo.InvariantCulture);
}
