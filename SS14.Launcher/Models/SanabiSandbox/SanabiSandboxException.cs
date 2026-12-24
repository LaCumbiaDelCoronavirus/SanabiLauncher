using System;

namespace SS14.Launcher.Models.SanabiSandbox;

/// <summary>
///     The game can't be sandboxed here. The launch must fail then: starting it without the sandbox instead would
///         drop the protection without the user noticing.
/// </summary>
public sealed class SanabiSandboxException(string message, Exception? inner = null) : Exception(message, inner);
