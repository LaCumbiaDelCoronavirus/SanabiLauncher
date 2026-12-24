using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace SS14.Launcher;

public class LauncherMessaging
{
    /// <summary>
    /// Initial commands that are fed into the launcher commands system on startup of the launcher.
    /// </summary>
    private string[] _initialCommands = Array.Empty<string>();

    /// <summary>
    /// *The* pipe server stream.
    /// </summary>
    private NamedPipeServerStream? _pipeServer;

    /// <summary>
    /// Cancellation token used to safely shut down the pipe server.
    /// </summary>
    private readonly CancellationTokenSource _pipeServerSelfDestruct = new();

    private Task? _serverTask;

    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ErrorPause = TimeSpan.FromMilliseconds(100);

    private readonly string _basePipeName;

    /// <summary>
    ///     The platform-specific name of the pipe, once <see cref="SendCommandsOrClaim"/> has run.
    /// </summary>
    internal string PipeName { get; private set; } = "";

    public LauncherMessaging() : this(ConfigConstants.LauncherCommandsNamedPipeName)
    {
    }

    /// <summary>
    ///     For tests, which must not talk to an installed launcher.
    /// </summary>
    internal LauncherMessaging(string basePipeName)
    {
        _basePipeName = basePipeName;
    }

    /// <summary>
    /// Either sends a command (a string containing anything except a carriage return or newline) to the primary launcher process,
    ///  or claims the primary launcher process, provides a hook for commands, and then passes the sent command to that hook.
    /// Returns true if the command was sent elsewhere (and the application should shutdown now).
    /// Returns false if we are the primary launcher process.
    /// This function should only ever be called once.
    /// This occurs before Avalonia init.
    /// </summary>
    /// <param name="command">The sent command.</param>
    /// <param name="sendAnyway">If true, when claimed, the hook is given the command immediately for later processing.</param>
    public bool SendCommandsOrClaim(string[] commands, bool sendAnyway = true)
    {
        // Verify command matches rules
        foreach (var command in commands)
        {
            if (command.Contains('\n') || command.Contains('\r'))
                throw new ArgumentOutOfRangeException(nameof(command), "No newlines are allowed in a launcher IPC command.");
        }

        var actualPipeName = _basePipeName;

        // NOTE: On Unix, NamedPipeStream allows passing full rooted file paths.
        if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { } runtimeDir && !string.IsNullOrEmpty(runtimeDir))
        {
            // Use XDG_RUNTIME_DIR to store the pipe if available.
            actualPipeName = Path.Combine(runtimeDir, actualPipeName);
        }
        else if (!OperatingSystem.IsMacOS())
        {
            // Pipes use TMPDIR on macOS which is user-specific, so we don't need to give them a funny name to avoid multi-user problems.
            // On other platforms, throw the user name along with the pipe name to avoid any conflicts.
            actualPipeName += "_" + Convert.ToHexString(Encoding.UTF8.GetBytes(Environment.UserName));
        }

        PipeName = actualPipeName;

        // Must use Console since we are in pre-init context. Better than nothing if this somehow misdetects.

        // So during testing on Linux, I found that NamedPipeServerStream does NOT have it's "mutex" semantics.
        // Don't know who to blame for this, don't care, let's just try connecting first.
        try
        {
            using (var client = new NamedPipeClientStream(".", actualPipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly))
            {
                // If we are waiting more than 5 seconds something has gone HORRIBLY wrong and we should just let the launcher start.
                SanabiPipeProbe.Connect(client, actualPipeName, ConfigConstants.LauncherCommandsNamedPipeTimeout);
                // Command is newline-terminated.
                byte[] commandEncoded = Encoding.UTF8.GetBytes(string.Join('\n', commands) + "\n");
                client.Write(commandEncoded);
            }
            Console.WriteLine("Passed commands to primary launcher");
            return true;
        }
        catch (Exception)
        {
            // Ok, so we're server (we hope)
            Console.WriteLine("We are primary launcher (or primary launcher is out for lunch)");
        }

        // Try to create server
        try
        {
            _pipeServer = new NamedPipeServerStream(actualPipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        }
        catch (Exception e)
        {
            Console.WriteLine($"Pipe server: Could not be created: {e}");
        }

        if (sendAnyway)
        {
            _initialCommands = commands;
        }
        return false;
    }

    public void StartServerTask(LauncherCommands lc) => StartServerTask(lc.QueueCommand);

    internal void StartServerTask(Func<string, ValueTask> queueCommand)
    {
        _serverTask = ServerTask(queueCommand);
    }

    public void StopAndWait()
    {
        _pipeServerSelfDestruct.Cancel();
        try
        {
            if (_serverTask?.Wait(StopTimeout) == false)
                Log.Warning("Pipe server: Did not stop in time");
        }
        catch (AggregateException e)
        {
            Log.Warning(e, "Pipe server: Failed");
        }
    }

    /// <summary>
    /// This is the actual async server task, responsible for making everything else someone else's problem.
    /// This occurs post-Avalonia-init.
    /// </summary>
    private async Task ServerTask(Func<string, ValueTask> queueCommand)
    {
        var token = _pipeServerSelfDestruct.Token;
        // Handle initial commands before actually doing server stuff (as there may be no server).
        foreach (string s in _initialCommands)
        {
            await queueCommand(s);
        }

        // Actual server code
        if (_pipeServer == null) return;
        // With the pipe server created, we can move on
        try
        {
            while (!token.IsCancellationRequested)
            {
                await ServeConnection(_pipeServer, queueCommand, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // We're gucci
        }
        finally
        {
            await _pipeServer.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Waits for one client and handles what it sends. Only cancellation escapes, so a bad client can't end the server.
    /// </summary>
    private static async Task ServeConnection(
        NamedPipeServerStream pipeServer,
        Func<string, ValueTask> queueCommand,
        CancellationToken cancel)
    {
        try
        {
            await pipeServer.WaitForConnectionAsync(cancel).ConfigureAwait(false);
            await SanabiPipeCommandReader.ReadLinesAsync(pipeServer, queueCommand, cancel).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Not much we can do here.
            Log.Warning(e, "Pipe server: Exception during a connection");
            // Don't spin if the pipe itself is what's broken.
            await Task.Delay(ErrorPause, cancel).ConfigureAwait(false);
        }
        finally
        {
            Disconnect(pipeServer);
        }
    }

    private static void Disconnect(NamedPipeServerStream pipeServer)
    {
        try
        {
            pipeServer.Disconnect();
        }
        catch (InvalidOperationException)
        {
            // No client got as far as connecting.
        }
    }
}
