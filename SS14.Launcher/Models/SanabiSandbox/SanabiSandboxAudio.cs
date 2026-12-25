using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SS14.Launcher.Models.SanabiSandbox;

/// <summary>
///     The sandboxed game's connection to the sound server (PulseAudio, or PipeWire acting as it). The server lets any
///         program record the microphone and other programs, and load modules that run commands. So this reads along, and
///         only passes on the commands needed to play sound. Everything else is answered with "access denied".
/// </summary>
internal static class SanabiSandboxAudio
{
    public const string SocketName = "audio.sock";

    // A packet is five big-endian integers (length, channel, two for the offset, flags), then its payload.
    private const int HeaderLength = 20;
    private const uint CommandChannel = uint.MaxValue;
    private const uint SeekModeMask = 0xFF;

    private const int MaxCommandLength = 1 << 20;
    private const int MaxDataLength = 1 << 24; // The same limit as in PulseAudio.

    // In a command, integers have this byte in front.
    private const byte IntegerTag = (byte)'L';
    private const int IntegerLength = 5;

    private const uint CommandError = 0;
    private const uint CommandReply = 2;
    private const uint CommandAuthenticate = 8;
    private const uint CommandGetServerInfo = 20;
    private const uint AccessDenied = 1;

    // The bits above say whether shared memory is supported. It would go around this, and needs file descriptors.
    private const uint ProtocolVersionMask = 0xFFFF;

    /// <summary>
    ///     From PulseAudio's native-common.h. The numbers are part of the protocol and never change.
    /// </summary>
    private static readonly HashSet<uint> AllowedCommands =
    [
        3, // CREATE_PLAYBACK_STREAM
        4, // DELETE_PLAYBACK_STREAM
        CommandAuthenticate,
        9, // SET_CLIENT_NAME
        10, // LOOKUP_SINK
        12, // DRAIN_PLAYBACK_STREAM
        14, // GET_PLAYBACK_LATENCY
        21, // GET_SINK_INFO
        22, // GET_SINK_INFO_LIST
        35, // SUBSCRIBE
        41, // CORK_PLAYBACK_STREAM
        42, // FLUSH_PLAYBACK_STREAM
        43, // TRIGGER_PLAYBACK_STREAM
        46, // SET_PLAYBACK_STREAM_NAME
        60, // PREBUF_PLAYBACK_STREAM
        72, // SET_PLAYBACK_STREAM_BUFFER_ATTR
        74, // UPDATE_PLAYBACK_STREAM_SAMPLE_RATE
    ];

    /// <summary>
    ///     The sound server's socket, or null if there is none. The game is silent then.
    /// </summary>
    public static string? FindServerSocket()
    {
        const string prefix = "unix:";
        var configured = Environment.GetEnvironmentVariable("PULSE_SERVER");
        if (configured != null && configured.StartsWith(prefix, StringComparison.Ordinal))
            configured = configured[prefix.Length..];

        var path = string.IsNullOrEmpty(configured)
            ? Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? "/", "pulse", "native")
            : configured;

        return Path.IsPathRooted(path) && File.Exists(path) ? path : null;
    }

    /// <summary>
    ///     Serves the game until cancelled.
    /// </summary>
    public static async Task RunAsync(Socket listener, string serverSocket, CancellationToken cancel)
    {
        while (true)
        {
            var connection = await listener.AcceptAsync(cancel);
            _ = Task.Run(async () =>
            {
                try
                {
                    await using var game = new NetworkStream(connection, ownsSocket: true);
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    await using var server = new NetworkStream(Connect(socket, serverSocket), ownsSocket: true);
                    await FilterAsync(game, server, cancel);
                }
                catch (Exception e) when (e is IOException or SocketException or OperationCanceledException
                                              or ObjectDisposedException or InvalidDataException)
                {
                    if (e is InvalidDataException)
                        await Console.Error.WriteLineAsync($"The sandbox closed a sound connection: {e.Message}");
                }
            }, CancellationToken.None);
        }
    }

    private static Socket Connect(Socket socket, string path)
    {
        try
        {
            socket.Connect(new UnixDomainSocketEndPoint(path));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     Returns or throws once either side is done, or the game sends something that isn't allowed even to be asked.
    /// </summary>
    internal static async Task FilterAsync(Stream game, Stream server, CancellationToken cancel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        // Both the server's packets and our refusals go to the game, and mustn't end up inside each other.
        using var gameWriting = new SemaphoreSlim(1);

        var tasks = new[] { GameToServerAsync(game, server, gameWriting, stop.Token), ServerToGameAsync(server, game, gameWriting, stop.Token) };
        try
        {
            await await Task.WhenAny(tasks);
        }
        finally
        {
            await stop.CancelAsync();

            // gameWriting is in use until then.
            await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static async Task GameToServerAsync(Stream game, Stream server, SemaphoreSlim gameWriting, CancellationToken cancel)
    {
        var header = new byte[HeaderLength];
        var buffer = new byte[64 * 1024];

        while (true)
        {
            await game.ReadExactlyAsync(header, cancel);
            var (length, isCommand) = CheckHeader(header);

            if (!isCommand)
            {
                await server.WriteAsync(header, cancel);
                await CopyAsync(game, server, length, buffer, cancel);
                continue;
            }

            var packet = new byte[length];
            await game.ReadExactlyAsync(packet, cancel);
            var command = ReadInteger(packet, 0);
            var tag = ReadInteger(packet, 1);

            if (!AllowedCommands.Contains(command))
            {
                var isServerInfo = command == CommandGetServerInfo;
                if (!isServerInfo)
                    await Console.Error.WriteLineAsync($"The sandbox refused sound command {command}.");

                await gameWriting.WaitAsync(cancel);
                try
                {
                    await game.WriteAsync(isServerInfo ? BuildServerInfo(tag) : BuildError(tag), cancel);
                }
                finally
                {
                    gameWriting.Release();
                }

                continue;
            }

            if (command == CommandAuthenticate)
                RemoveSharedMemory(packet);

            await server.WriteAsync(header, cancel);
            await server.WriteAsync(packet, cancel);
        }
    }

    private static async Task ServerToGameAsync(Stream server, Stream game, SemaphoreSlim gameWriting, CancellationToken cancel)
    {
        var header = new byte[HeaderLength];
        var buffer = new byte[64 * 1024];
        var authenticated = false;

        while (true)
        {
            await server.ReadExactlyAsync(header, cancel);
            var (length, isCommand) = CheckHeader(header);

            // Read it before taking the lock. Servers don't send sound without a recording, only commands.
            if (!isCommand)
                throw new InvalidDataException("the server sent sound.");

            var packet = new byte[length];
            await server.ReadExactlyAsync(packet, cancel);

            // The first reply is always to the authentication, as nothing else works before it.
            if (!authenticated && ReadInteger(packet, 0) == CommandReply)
            {
                RemoveSharedMemory(packet);
                authenticated = true;
            }

            await gameWriting.WaitAsync(cancel);
            try
            {
                await game.WriteAsync(header, cancel);
                await game.WriteAsync(packet, cancel);
            }
            finally
            {
                gameWriting.Release();
            }
        }
    }

    private static (int Length, bool IsCommand) CheckHeader(byte[] header)
    {
        var length = BinaryPrimitives.ReadUInt32BigEndian(header);
        var isCommand = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4)) == CommandChannel;
        var flags = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(16));

        // The other flags are all about shared memory.
        if ((flags & ~SeekModeMask) != 0 || (isCommand && flags != 0))
            throw new InvalidDataException("shared memory isn't allowed.");

        if (length > (isCommand ? MaxCommandLength : MaxDataLength))
            throw new InvalidDataException("a packet is too long.");

        return ((int)length, isCommand);
    }

    /// <summary>
    ///     Reads one of the integers that a command starts with.
    /// </summary>
    private static uint ReadInteger(byte[] packet, int index)
    {
        var start = index * IntegerLength;
        if (packet.Length < start + IntegerLength || packet[start] != IntegerTag)
            throw new InvalidDataException("a command is malformed.");

        return BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(start + 1));
    }

    /// <summary>
    ///     For an authentication and its reply, which both have the protocol version after the command and tag.
    /// </summary>
    private static void RemoveSharedMemory(byte[] packet)
    {
        var version = ReadInteger(packet, 2) & ProtocolVersionMask;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(2 * IntegerLength + 1), version);
    }

    internal static byte[] BuildError(uint tag) => BuildCommand([CommandError, tag, AccessDenied]);

    /// <summary>
    ///     Answers what the server is. The real answer has the user's and computer's name in it, but OpenAL crashes the game
    ///         if it's refused. It isn't the real one with these removed, because the game could mix up which reply is which.
    /// </summary>
    internal static byte[] BuildServerInfo(uint tag)
    {
        byte[] sampleSpecification = [(byte)'a', 3, 2, .. BigEndian(48000)]; // 16 bit, stereo
        byte[] channelMap = [(byte)'m', 2, 1, 2]; // Left, right

        byte[] payload =
        [
            IntegerTag, .. BigEndian(CommandReply),
            IntegerTag, .. BigEndian(tag),
            .. Text("pulseaudio"),
            .. Text("17.0"),
            .. Text("user"),
            .. Text("localhost"),
            .. sampleSpecification,
            .. Text("@DEFAULT_SINK@"), // The server understands this name.
            .. Text("@DEFAULT_SOURCE@"),
            IntegerTag, .. BigEndian(0),
            .. channelMap,
        ];

        return [.. BigEndian((uint)payload.Length), .. BigEndian(CommandChannel), .. new byte[HeaderLength - 8], .. payload];

        static byte[] Text(string text) => [(byte)'t', .. Encoding.UTF8.GetBytes(text), 0];
    }

    private static byte[] BigEndian(uint value)
    {
        var bytes = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    /// <summary>
    ///     A packet with a command made up of integers only.
    /// </summary>
    internal static byte[] BuildCommand(params uint[] values)
    {
        var packet = new byte[HeaderLength + values.Length * IntegerLength];
        BinaryPrimitives.WriteUInt32BigEndian(packet, (uint)(values.Length * IntegerLength));
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), CommandChannel);

        foreach (var (index, value) in values.Index())
        {
            var start = HeaderLength + index * IntegerLength;
            packet[start] = IntegerTag;
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(start + 1), value);
        }

        return packet;
    }

    private static async Task CopyAsync(Stream from, Stream to, int length, byte[] buffer, CancellationToken cancel)
    {
        while (length > 0)
        {
            var read = await from.ReadAsync(buffer.AsMemory(0, Math.Min(length, buffer.Length)), cancel);
            if (read == 0)
                throw new EndOfStreamException();

            await to.WriteAsync(buffer.AsMemory(0, read), cancel);
            length -= read;
        }
    }
}
