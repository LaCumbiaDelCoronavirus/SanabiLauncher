#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SS14.Launcher.Utility;

namespace SS14.Launcher.Tests;

/// <summary>
///     What a fake server does to a request instead of simply answering it.
/// </summary>
public enum Sabotage
{
    None,

    /// <summary>Sends half the body, then drops the connection.</summary>
    CutOff,

    /// <summary>Sends half the body, then nothing while keeping the connection open, like a VPN that died.</summary>
    Stall,

    /// <summary>Flips a byte in the middle of the body.</summary>
    Corrupt,

    /// <summary>Sends the whole body, but drops the connection instead of properly ending the response.</summary>
    Unfinished,

    /// <summary>Answers 503.</summary>
    Unavailable,
}

internal sealed class FakeDownloadServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private int _requests;

    public string Url { get; }

    /// <summary>Decides by request number (from 0; OPTIONS requests don't count).</summary>
    public Func<int, Sabotage> Sabotage { get; set; } = _ => Tests.Sabotage.None;

    /// <summary>Bytes of response bodies sent.</summary>
    public long BytesSent;

    public int Requests => _requests;
    public ConcurrentBag<string?> Ranges { get; } = [];

    /// <summary>Every request in order of arrival, OPTIONS included.</summary>
    public ConcurrentQueue<ReceivedRequest> Received { get; } = [];

    // For /file.
    public byte[] File { get; set; } = [];
    public bool SupportsRanges { get; init; } = true;
    public string? ETag { get; set; }

    // For /manifest and /download.
    public List<byte[]> Blobs { get; } = [];
    public bool PreCompressed { get; init; } = true;
    public string ManifestHash { get; private set; } = "";
    private byte[] _manifest = [];

    public FakeDownloadServer()
    {
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        }

        _listener.Prefixes.Add(Url);
        _listener.Start();
        _ = AcceptAsync();
    }

    public void FillBlobs(int count)
    {
        var random = new Random(1);
        var manifest = new StringBuilder("Robust Content Manifest 1\n");
        for (var i = 0; i < count; i++)
        {
            // One empty file, and a mix of data that does and doesn't compress.
            var blob = new byte[i == 0 ? 0 : random.Next(8, 6000)];
            if (i % 2 == 0)
                random.NextBytes(blob);
            else
                BinaryPrimitives.WriteInt32LittleEndian(blob, i);

            Blobs.Add(blob);
            manifest.Append($"{Convert.ToHexString(Blake2B.HashStream(new System.IO.MemoryStream(blob), 32))} Files/{i:D6}\n");
        }

        _manifest = Encoding.UTF8.GetBytes(manifest.ToString());
        ManifestHash = Convert.ToHexString(Blake2B.HashStream(new System.IO.MemoryStream(_manifest), 32));
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleAsync(context);
                }
                catch (Exception)
                {
                    context.Response.Abort();
                }
            });
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var response = context.Response;
        var requestBody = new System.IO.MemoryStream();
        await context.Request.InputStream.CopyToAsync(requestBody);
        var indices = requestBody.ToArray().Chunk(4).Select(chunk => BinaryPrimitives.ReadInt32LittleEndian(chunk)).ToArray();
        Received.Enqueue(new ReceivedRequest(
            $"{context.Request.HttpMethod} {context.Request.Url!.AbsolutePath}",
            context.Request.Headers["Range"],
            indices));

        if (context.Request.HttpMethod == "OPTIONS")
        {
            response.Headers["X-Robust-Download-Min-Protocol"] = "1";
            response.Headers["X-Robust-Download-Max-Protocol"] = "1";
            response.Close();
            return;
        }

        var sabotage = Sabotage(Interlocked.Increment(ref _requests) - 1);
        if (sabotage == Tests.Sabotage.Unavailable)
        {
            response.StatusCode = 503;
            response.Close();
            return;
        }

        var body = context.Request.Url!.AbsolutePath switch
        {
            "/manifest" or "/manifest.txt" => _manifest,
            "/download" => BuildDownload(indices),
            _ => BuildFile(context),
        };

        if (sabotage == Tests.Sabotage.Corrupt)
        {
            body = body.ToArray();
            body[body.Length / 2] ^= 0xFF;
        }

        if (sabotage == Tests.Sabotage.Unfinished)
            response.SendChunked = true;
        else
            response.ContentLength64 = body.Length;

        var half = sabotage is Tests.Sabotage.CutOff or Tests.Sabotage.Stall ? body.Length / 2 : body.Length;
        await response.OutputStream.WriteAsync(body.AsMemory(0, half));
        Interlocked.Add(ref BytesSent, half);

        switch (sabotage)
        {
            case Tests.Sabotage.CutOff:
            case Tests.Sabotage.Unfinished:
                await response.OutputStream.FlushAsync();
                response.Abort();
                return;
            case Tests.Sabotage.Stall:
                await response.OutputStream.FlushAsync();
                await Task.Delay(Timeout.Infinite, _stop.Token);
                return;
        }

        response.Close();
    }

    private byte[] BuildFile(HttpListenerContext context)
    {
        var range = context.Request.Headers["Range"];
        Ranges.Add(range);

        if (ETag != null)
            context.Response.Headers["ETag"] = ETag;

        var ifRange = context.Request.Headers["If-Range"];
        if (!SupportsRanges || range == null || ifRange != null && ifRange != ETag)
            return File;

        var bounds = range["bytes=".Length..].Split('-');
        var start = int.Parse(bounds[0]);
        var end = Math.Min(int.Parse(bounds[1]) + 1, File.Length);

        context.Response.StatusCode = 206;
        context.Response.Headers["Content-Range"] = $"bytes {start}-{end - 1}/{File.Length}";
        return File[start..end];
    }

    private byte[] BuildDownload(int[] indices)
    {
        if (indices.Distinct().Count() != indices.Length)
            throw new InvalidOperationException("Real servers refuse requests for the same file twice");

        var output = new System.IO.MemoryStream();
        var writer = new System.IO.BinaryWriter(output);
        writer.Write(PreCompressed ? 1 : 0);

        using var compress = new ZStdCCtx();
        foreach (var index in indices)
        {
            var blob = Blobs[index];
            writer.Write(blob.Length);
            if (!PreCompressed)
            {
                writer.Write(blob);
                continue;
            }

            var compressed = new byte[ZStd.CompressBound(blob.Length)];
            var length = compress.Compress(compressed, blob);
            writer.Write(length < blob.Length ? length : 0);
            writer.Write(length < blob.Length ? compressed.AsSpan(0, length) : blob);
        }

        return output.ToArray();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Abort();
    }

    public static byte[] RandomBytes(int length)
    {
        var bytes = new byte[length];
        new Random(2).NextBytes(bytes);
        return bytes;
    }

    public static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    /// <param name="Indices">Files asked for, in the order of the request body.</param>
    public sealed record ReceivedRequest(string Name, string? Range, int[] Indices);
}
