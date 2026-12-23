using System;
using System.Threading.Tasks;
using Serilog;

namespace SS14.Launcher.Utility;

/// <summary>
///     Waits for work only as long as someone should have to look at a busy screen.
/// </summary>
public static class SanabiBoundedWait
{
    /// <summary>
    ///     Starts <paramref name="work"/> and returns when it ends or <paramref name="limit"/> has passed. After that
    ///         the work carries on in the background. Its errors are only logged.
    /// </summary>
    /// <param name="delay">Replaces <see cref="Task.Delay(TimeSpan)"/> in tests.</param>
    public static Task RunAsync(Func<Task> work, TimeSpan limit, Func<TimeSpan, Task>? delay = null)
        => Task.WhenAny(RunAndLogErrorsAsync(work), (delay ?? Task.Delay)(limit));

    private static async Task RunAndLogErrorsAsync(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception e)
        {
            Log.Error(e, "Work with a bounded wait failed");
        }
    }
}
