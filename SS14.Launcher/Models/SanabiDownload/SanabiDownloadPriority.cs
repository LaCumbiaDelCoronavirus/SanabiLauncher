using System;
using System.Threading;
using System.Threading.Tasks;
using Sanabi.Framework.Data;

namespace SS14.Launcher.Models.SanabiDownload;

/// <summary>
///     Keeps the launcher's own background traffic out of the way of a running download
///         (see <see cref="SanabiCVars.PrioritiseDownloads"/>).
/// </summary>
public static class SanabiDownloadPriority
{
    private static readonly Lock StateLock = new();
    private static readonly SemaphoreSlim TrickleSlot = new(1, 1);

    private static int _activeDownloads;
    private static TaskCompletionSource _idle = CompletedSignal();

    /// <summary>
    ///     Marks a prioritised download as running until the result is disposed.
    /// </summary>
    public static IDisposable BeginDownload()
    {
        lock (StateLock)
        {
            if (_activeDownloads++ == 0)
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return new Releaser(EndDownload);
    }

    /// <summary>
    ///     For bulky traffic nobody is waiting on: returns once no prioritised download is running.
    /// </summary>
    public static Task WaitUntilIdleAsync(CancellationToken cancel = default) => IdleTask.WaitAsync(cancel);

    /// <summary>
    ///     For small traffic that shows up in the UI: while a prioritised download runs, lets such requests through
    ///         one at a time instead of all at once. Dispose the result when the request is done.
    /// </summary>
    public static async Task<IDisposable?> EnterBackgroundRequestAsync(CancellationToken cancel = default)
    {
        var idle = IdleTask;
        if (idle.IsCompleted)
            return null;

        using var waitCancel = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var slot = TrickleSlot.WaitAsync(waitCancel.Token);
        if (await Task.WhenAny(slot, idle).ConfigureAwait(false) == slot)
        {
            await slot.ConfigureAwait(false);
            return new Releaser(() => TrickleSlot.Release());
        }

        // The download ended while we queued, no need to take turns anymore.
        await waitCancel.CancelAsync().ConfigureAwait(false);
        try
        {
            await slot.ConfigureAwait(false);
            TrickleSlot.Release();
        }
        catch (OperationCanceledException)
        {
        }

        cancel.ThrowIfCancellationRequested();
        return null;
    }

    private static Task IdleTask
    {
        get
        {
            lock (StateLock)
                return _idle.Task;
        }
    }

    private static void EndDownload()
    {
        lock (StateLock)
        {
            if (--_activeDownloads == 0)
                _idle.TrySetResult();
        }
    }

    private static TaskCompletionSource CompletedSignal()
    {
        var signal = new TaskCompletionSource();
        signal.SetResult();
        return signal;
    }

    private sealed class Releaser(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
