#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using SS14.Launcher.Models.SanabiSandbox;

namespace SS14.Launcher.Tests;

/// <summary>
///     What the sandbox lets through of the game's sound commands and requests, without a real sandbox.
/// </summary>
[TestFixture]
[Platform("Linux")]
public sealed class SanabiSandboxFilterTest
{
    private const uint Tag = 77;

    [TestCase(5u, Description = "Recording")]
    [TestCase(11u, Description = "Looking for microphones")]
    [TestCase(51u, Description = "Loading modules")]
    [TestCase(87u, Description = "Extensions")]
    [TestCase(101u, Description = "Shared memory channel")]
    [TestCase(104u, Description = "Object messages")]
    [TestCase(9999u, Description = "Unknown commands")]
    public async Task RefusesSoundCommand(uint command)
    {
        await using var connection = await FilteredConnection.OpenAsync();
        await connection.Game.WriteAsync(SanabiSandboxAudio.BuildCommand(command, Tag));

        // An allowed one after it shows that nothing of the first got through.
        var allowed = SanabiSandboxAudio.BuildCommand(22, Tag + 1);
        await connection.Game.WriteAsync(allowed);

        Assert.That(await ReadAsync(connection.Game, 35), Is.EqualTo(SanabiSandboxAudio.BuildError(Tag)));
        Assert.That(await ReadAsync(connection.Server, allowed.Length), Is.EqualTo(allowed));
    }

    [Test]
    public async Task AnswersServerInfoWithoutAskingTheServer()
    {
        await using var connection = await FilteredConnection.OpenAsync();
        await connection.Game.WriteAsync(SanabiSandboxAudio.BuildCommand(20, Tag));
        var allowed = SanabiSandboxAudio.BuildCommand(22, Tag + 1);
        await connection.Game.WriteAsync(allowed);

        var expected = SanabiSandboxAudio.BuildServerInfo(Tag);
        Assert.That(await ReadAsync(connection.Game, expected.Length), Is.EqualTo(expected));
        Assert.That(await ReadAsync(connection.Server, allowed.Length), Is.EqualTo(allowed));
    }

    [Test]
    public async Task PassesSoundOn()
    {
        await using var connection = await FilteredConnection.OpenAsync();
        var sound = new byte[20 + 200_000];
        new Random(1).NextBytes(sound);
        Array.Clear(sound, 0, 20);
        BinaryPrimitives.WriteInt32BigEndian(sound, 200_000);

        var received = ReadAsync(connection.Server, sound.Length);
        await connection.Game.WriteAsync(sound);
        Assert.That(await received, Is.EqualTo(sound));
    }

    [Test]
    public async Task NeitherSideSeesSupportForSharedMemory()
    {
        await using var connection = await FilteredConnection.OpenAsync();
        await connection.Game.WriteAsync(SanabiSandboxAudio.BuildCommand(8, Tag, 0xC0000023));
        Assert.That(await ReadAsync(connection.Server, 35), Is.EqualTo(SanabiSandboxAudio.BuildCommand(8, Tag, 0x23)));

        await connection.Server.WriteAsync(SanabiSandboxAudio.BuildCommand(2, Tag, 0xC0000023));
        Assert.That(await ReadAsync(connection.Game, 35), Is.EqualTo(SanabiSandboxAudio.BuildCommand(2, Tag, 0x23)));
    }

    [TestCase(0x80000000u)]
    [TestCase(0x40000000u)]
    [TestCase(0x20000000u)]
    public async Task ClosesTheConnectionOnSharedMemory(uint flag)
    {
        await using var connection = await FilteredConnection.OpenAsync();
        var packet = new byte[20];
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16), flag);
        await connection.Game.WriteAsync(packet);
        Assert.ThrowsAsync<InvalidDataException>(() => connection.Filter.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [TestCase("https://example.com/", "https://example.com/")]
    [TestCase("http://example.com/x", "http://example.com/x")]
    [TestCase("https://google.com@evil.example/", null)]
    [TestCase("http://192.168.1.1/reboot", null)]
    [TestCase("http://localhost:8080/", null)]
    [TestCase("http://router/", null)]
    [TestCase("file:///etc/passwd", null)]
    [TestCase("steam://run/1", null)]
    [TestCase("javascript:alert(1)", null)]
    [TestCase("", null)]
    public void Links(string link, string? expected)
        => Assert.That(SanabiSandboxRequests.ParseOpen($"open\t/tmp\t{link}", "/home/user/data")?.Target, Is.EqualTo(expected));

    [Test]
    public void OnlyItsOwnFoldersAreOpened()
    {
        var root = Directory.CreateTempSubdirectory("sandbox-folders").FullName;
        try
        {
            var data = Path.Combine(root, "data");
            Directory.CreateDirectory(Path.Combine(data, "replays"));
            Directory.CreateDirectory(Path.Combine(root, "data-other"));
            Directory.CreateDirectory(Path.Combine(root, "private", "inner"));
            Directory.CreateSymbolicLink(Path.Combine(data, "link"), Path.Combine(root, "private"));
            File.WriteAllText(Path.Combine(data, "run.desktop"), "");

            Assert.Multiple(() =>
            {
                Assert.That(Open(data, "."), Is.EqualTo(data));
                Assert.That(Open(data, "replays"), Is.EqualTo(Path.Combine(data, "replays")));
                Assert.That(Open(data, ".."), Is.Null);
                Assert.That(Open(data, "../data-other"), Is.Null);
                Assert.That(Open(data, "link"), Is.Null);
                Assert.That(Open(data, "link/inner"), Is.Null);
                Assert.That(Open(data, "run.desktop"), Is.Null);
                Assert.That(Open("relative", "."), Is.Null);
            });

            string? Open(string directory, string target)
                => SanabiSandboxRequests.ParseOpen($"open\t{directory}\t{target}", data)?.Target;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestCase("ss14://server.example", null, true)]
    [TestCase("ss14s://server.example:1212", null, true)]
    [TestCase("https://server.example", null, false)]
    [TestCase("ss14://192.168.1.1", null, false)]
    [TestCase("ss14://localhost", "server.example", false)]
    [TestCase("ss14://localhost", "localhost", true)]
    public void Redials(string address, string? currentHost, bool expected)
    {
        var line = $"redial\tR\tC{Convert.ToHexString(Encoding.UTF8.GetBytes(address))}";
        Assert.That(SanabiSandboxRequests.ParseRedial(line, currentHost) != null, Is.EqualTo(expected));
    }

    [TestCase("redial\tR\tCxyz")]
    [TestCase("redial\tR")]
    [TestCase("redial\t:Ping\t:Ping")]
    [TestCase("something")]
    public void MalformedRedials(string line) => Assert.That(SanabiSandboxRequests.ParseRedial(line, null), Is.Null);

    private static async Task<byte[]> ReadAsync(Stream stream, int length)
    {
        var data = new byte[length];
        await stream.ReadExactlyAsync(data).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        return data;
    }

    private sealed class FilteredConnection : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cancel = new();

        public required NetworkStream Game { get; init; }
        public required NetworkStream Server { get; init; }
        public Task Filter { get; private set; } = null!;

        public static async Task<FilteredConnection> OpenAsync()
        {
            var (game, gameInside) = await ConnectAsync();
            var (server, serverInside) = await ConnectAsync();
            var connection = new FilteredConnection { Game = game, Server = server };
            connection.Filter = SanabiSandboxAudio.FilterAsync(gameInside, serverInside, connection._cancel.Token);
            return connection;
        }

        private static async Task<(NetworkStream, NetworkStream)> ConnectAsync()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await client.ConnectAsync(listener.LocalEndpoint);
            return (new NetworkStream(client, ownsSocket: true), new NetworkStream(await listener.AcceptSocketAsync(), ownsSocket: true));
        }

        public async ValueTask DisposeAsync()
        {
            await _cancel.CancelAsync();
            await Filter.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await Game.DisposeAsync();
            await Server.DisposeAsync();
            _cancel.Dispose();
        }
    }
}
