using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace SS14.Launcher.Models.SanabiSandbox;

/// <summary>
///     Copies bytes both ways between two connections.
/// </summary>
internal static class SanabiSandboxStreams
{
    public static async Task PumpAsync(Stream first, Stream second, CancellationToken cancel)
    {
        await Task.WhenAll(CopyAsync(first, second, cancel), CopyAsync(second, first, cancel));
    }

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken cancel)
    {
        try
        {
            await from.CopyToAsync(to, cancel);
        }
        finally
        {
            // Pass on that this side is done sending. The other direction may still have something to say.
            if (to is NetworkStream network)
                ShutdownSend(network.Socket);
        }
    }

    private static void ShutdownSend(Socket socket)
    {
        try
        {
            socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // Already closed.
        }
    }
}

/// <summary>
///     Carries UDP datagrams over a stream, each with its length in front. Used at both ends.
/// </summary>
internal static class SanabiSandboxDatagrams
{
    private const int MaxSize = ushort.MaxValue;

    /// <param name="peer">Set if <paramref name="udp"/> isn't connected: then replies go to whoever sent last.</param>
    /// <returns>When the stream ends.</returns>
    public static async Task RunAsync(Stream stream, Socket udp, IPEndPoint? peer, CancellationToken cancel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var followSender = peer != null;
        EndPoint? lastSender = null;

        var toStream = UdpToStreamAsync();
        var toUdp = StreamToUdpAsync();

        try
        {
            await await Task.WhenAny(toStream, toUdp);
        }
        finally
        {
            await stop.CancelAsync();
        }

        async Task UdpToStreamAsync()
        {
            var buffer = new byte[sizeof(ushort) + MaxSize];
            while (true)
            {
                int length;
                try
                {
                    if (followSender)
                    {
                        var received = await udp.ReceiveFromAsync(buffer.AsMemory(sizeof(ushort)), SocketFlags.None, peer!, stop.Token);
                        lastSender = received.RemoteEndPoint;
                        length = received.ReceivedBytes;
                    }
                    else
                    {
                        length = await udp.ReceiveAsync(buffer.AsMemory(sizeof(ushort)), SocketFlags.None, stop.Token);
                    }
                }
                catch (SocketException)
                {
                    // E.g. nobody is listening at the other end (yet). It isn't a connection, so that ends nothing.
                    await Task.Delay(10, stop.Token);
                    continue;
                }

                BinaryPrimitives.WriteUInt16LittleEndian(buffer, (ushort)length);
                await stream.WriteAsync(buffer.AsMemory(0, sizeof(ushort) + length), stop.Token);
            }
        }

        async Task StreamToUdpAsync()
        {
            var buffer = new byte[MaxSize];
            var lengthBytes = new byte[sizeof(ushort)];
            while (true)
            {
                await stream.ReadExactlyAsync(lengthBytes, stop.Token);
                var datagram = buffer.AsMemory(0, BinaryPrimitives.ReadUInt16LittleEndian(lengthBytes));
                await stream.ReadExactlyAsync(datagram, stop.Token);

                try
                {
                    if (!followSender)
                        await udp.SendAsync(datagram, SocketFlags.None, stop.Token);
                    else if (lastSender is { } target)
                        await udp.SendToAsync(datagram, SocketFlags.None, target, stop.Token);
                }
                catch (SocketException)
                {
                    // Lost, like any datagram can be.
                }
            }
        }
    }
}
