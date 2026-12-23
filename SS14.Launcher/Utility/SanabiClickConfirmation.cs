using System;
using System.Threading.Tasks;

namespace SS14.Launcher.Utility;

public enum SanabiClickConfirmationState
{
    Idle,

    /// <summary>Clicked once, not yet accepting the second click.</summary>
    Waiting,

    /// <summary>The next click confirms.</summary>
    Ready,
}

/// <summary>
///     Makes an action need two clicks: the first only arms it, the second is accepted after <see cref="Wait"/>
///         and for <see cref="Expiry"/> after that.
/// </summary>
public sealed class SanabiClickConfirmation(Func<TimeSpan, Task>? delay = null)
{
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan Expiry = TimeSpan.FromSeconds(10);

    private readonly Func<TimeSpan, Task> _delay = delay ?? Task.Delay;

    // Bumped whenever the timers already running stop being relevant.
    private int _generation;

    public SanabiClickConfirmationState State { get; private set; }

    public event Action? Changed;

    /// <returns>True if this click confirms, so the action should run.</returns>
    public bool Click()
    {
        switch (State)
        {
            case SanabiClickConfirmationState.Idle:
                _ = RunTimers(++_generation);
                return false;
            case SanabiClickConfirmationState.Ready:
                Reset();
                return true;
            default:
                return false;
        }
    }

    public void Reset()
    {
        _generation++;
        SetState(SanabiClickConfirmationState.Idle);
    }

    private async Task RunTimers(int generation)
    {
        SetState(SanabiClickConfirmationState.Waiting);

        await _delay(Wait);
        if (generation != _generation)
            return;

        SetState(SanabiClickConfirmationState.Ready);

        await _delay(Expiry);
        if (generation == _generation)
            SetState(SanabiClickConfirmationState.Idle);
    }

    private void SetState(SanabiClickConfirmationState state)
    {
        if (State == state)
            return;

        State = state;
        Changed?.Invoke();
    }
}
