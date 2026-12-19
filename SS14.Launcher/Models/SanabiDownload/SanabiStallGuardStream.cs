using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SS14.Launcher.Models.SanabiDownload;

/// <summary>
///     Read-only stream wrapper whose reads fail if the network goes quiet. HttpClient has no such timeout once the
///         headers are in, so without this a dropped VPN leaves a download hanging forever.
/// </summary>
internal sealed class SanabiStallGuardStream : Stream
{
    private readonly Stream _inner;
    private readonly long _timeoutMilliseconds;
    private readonly Action<int> _onReceived;
    private readonly CancellationTokenSource _stalled = new();
    private readonly Timer _timer;

    // When the read in progress started, or 0. Time spent by the caller between reads is not the network's fault.
    private long _readingSince;

    public SanabiStallGuardStream(Stream inner, TimeSpan timeout, Action<int> onReceived)
    {
        _inner = inner;
        _timeoutMilliseconds = (long)timeout.TotalMilliseconds;
        _onReceived = onReceived;

        // One timer for the stream rather than one per read, there are a lot of reads.
        var interval = TimeSpan.FromMilliseconds(Math.Clamp(_timeoutMilliseconds / 4, 10, 1000));
        _timer = new Timer(_ => CheckStalled(), null, interval, interval);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        using var registration = cancellationToken.UnsafeRegister(
            static state => ((CancellationTokenSource)state!).Cancel(),
            _stalled);

        Volatile.Write(ref _readingSince, Environment.TickCount64);
        try
        {
            var read = await _inner.ReadAsync(buffer, _stalled.Token).ConfigureAwait(false);
            _onReceived(read);
            return read;
        }
        catch (OperationCanceledException e)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("The connection stopped sending data", e);
        }
        finally
        {
            Volatile.Write(ref _readingSince, 0);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    private void CheckStalled()
    {
        var since = Volatile.Read(ref _readingSince);
        if (since != 0 && Environment.TickCount64 - since > _timeoutMilliseconds)
            _stalled.Cancel();
    }

    protected override void Dispose(bool disposing)
    {
        // _stalled is left to the GC: the timer may still be using it, and it holds nothing that needs disposing.
        if (disposing)
        {
            _timer.Dispose();
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
