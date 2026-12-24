using System;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace SS14.Launcher;

/// <summary>
///     Connects to the running launcher's command pipe without waiting when there is none.
///         <see cref="NamedPipeClientStream.Connect(int)"/> keeps retrying a pipe that doesn't exist until its timeout
///         is over, which delayed every normal start of the launcher.
/// </summary>
internal static class SanabiPipeProbe
{
    private const int ErrorFileNotFound = 2;

    /// <exception cref="TimeoutException">Nobody is listening, or whoever is stayed busy.</exception>
    public static void Connect(NamedPipeClientStream client, string pipeName, int timeoutMilliseconds)
    {
        client.Connect(CanWaitFor(pipeName) ? timeoutMilliseconds : 0);
    }

    /// <summary>
    ///     Whether waiting could help, because the pipe exists but is busy.
    /// </summary>
    private static bool CanWaitFor(string pipeName)
    {
        // On Unix it's a socket: a busy launcher's connections queue up, so the first attempt already tells. A socket
        // that refuses is left over from a launcher that crashed.
        if (!OperatingSystem.IsWindows())
            return false;

        // 1 ms rather than 0, which means "the pipe's own default".
        return WaitNamedPipe(@"\\.\pipe\" + pipeName, 1) || Marshal.GetLastPInvokeError() != ErrorFileNotFound;
    }

    [DllImport("kernel32.dll", EntryPoint = "WaitNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WaitNamedPipe(string name, uint timeoutMilliseconds);
}
