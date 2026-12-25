using System;

namespace SS14.Launcher.Models.SanabiSandbox;

/// <summary>
///     The game can't be sandboxed here. The launch must fail then: starting it without the sandbox instead would
///         drop the protection without the user noticing.
/// </summary>
public sealed class SanabiSandboxException(string message, Exception? inner = null) : Exception(message, inner)
{
    public SanabiSandboxProblem Problem { get; init; } = SanabiSandboxProblem.Other;
}

/// <summary>
///     The reasons that the user can do something about.
/// </summary>
public enum SanabiSandboxProblem
{
    Other,
    BubblewrapMissing,
    BubblewrapOutdated,

    /// <summary>The system doesn't let bubblewrap create sandboxes.</summary>
    Blocked,

    /// <summary>The same, on a system with Ubuntu's restriction.</summary>
    BlockedByAppArmor,

    /// <summary>It's only needed on X11.</summary>
    CageMissing,
}
