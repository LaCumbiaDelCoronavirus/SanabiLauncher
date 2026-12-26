using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace SS14.Launcher.Models.SanabiSandbox;

/// <summary>
///     Something the game wants opened outside of the sandbox. Only the user can allow that.
/// </summary>
internal sealed class SanabiSandboxOpenRequest(string target, bool isFolder)
{
    private readonly TaskCompletionSource<bool> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The whole link, or the path of the folder.</summary>
    public string Target => target;
    public bool IsFolder => isFolder;

    /// <summary>Whether the user allowed it.</summary>
    public Task<bool> Answered => _answer.Task;

    public void Answer(bool allow) => _answer.TrySetResult(allow);
}

/// <summary>
///     Lets the sandboxed game ask for the two things that it normally starts programs for: opening a link (or its own
///         folder), and starting the launcher to go to another server. In the sandbox, both programs are scripts that write
///         a line to a named pipe. This reads them, on the assumption that they're from an attacker.
/// </summary>
internal sealed class SanabiSandboxRequests : IDisposable
{
    private const string OpenKind = "open";
    private const string RedialKind = "redial";
    private const string PipeName = "requests";

    private const int MaxLineLength = 8192;
    private const int MaxLinkLength = 2048;

    /// <summary>
    ///     After the user said no this often, nothing is asked anymore until the next launch.
    /// </summary>
    private const int MaxRefusals = 3;
    private const int MaxLoggedIgnored = 50;

    // More than anybody clicks, but not enough to keep the computer busy.
    private static readonly TimeSpan RequestDelay = TimeSpan.FromMilliseconds(100);

    private readonly string _directory;
    private readonly string _userData;
    private readonly string? _serverHost;
    private readonly FileStream _pipe;
    private readonly CancellationTokenSource _cancelSource = new();
    private volatile int _refusals;
    private int _ignored;
    private volatile bool _asking;

    /// <summary>
    ///     Raised on another thread. Until it's answered, others are ignored.
    /// </summary>
    public event Action<SanabiSandboxOpenRequest>? OpenRequested;

    /// <summary>
    ///     The server that the game wants to go to once it's closed, and the reason that server gave.
    /// </summary>
    public (Uri Address, string Reason)? Redial { get; private set; }

    /// <param name="directory">The sandbox's directory, for the pipe and scripts.</param>
    /// <param name="userData">The only folder that may be opened.</param>
    /// <param name="serverHost">The host that the user connected to.</param>
    public SanabiSandboxRequests(string directory, string userData, string? serverHost)
    {
        _directory = directory;
        _userData = userData;
        _serverHost = serverHost;

        SanabiSandboxNative.CreatePipe(PipePath);
        // For writing too, as reading would otherwise end whenever a script does.
        _pipe = new FileStream(PipePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 0);

        // One write, so that lines can't mix. The arguments of the second one are: --commands :RedialWait <reason> <address>
        WriteScript("xdg-open", $"""printf '{OpenKind}\t%s\t%s\n' "$PWD" "$1" > {MountedPipePath}""");
        WriteScript("launcher", $"""printf '{RedialKind}\t%s\t%s\n' "$3" "$4" > {MountedPipePath}""");

        new Thread(Read) { IsBackground = true, Name = "Sandbox requests" }.Start();
    }

    public const string MountedDirectory = "/run/launcher";
    private const string MountedPipePath = $"{MountedDirectory}/{PipeName}";

    /// <summary>Goes in front of the game's PATH, so that <c>xdg-open</c> is ours.</summary>
    public const string MountedProgramDirectory = $"{MountedDirectory}/bin";

    /// <summary>What the game starts to get to another server.</summary>
    public const string MountedLauncherPath = $"{MountedProgramDirectory}/launcher";

    private string PipePath => Path.Combine(_directory, PipeName);

    public string[] GetMountArguments() =>
    [
        "--ro-bind", PipePath, MountedPipePath,
        "--ro-bind", Path.Combine(_directory, "xdg-open"), $"{MountedProgramDirectory}/xdg-open",
        "--ro-bind", Path.Combine(_directory, "launcher"), MountedLauncherPath,
    ];

    private void WriteScript(string name, string command)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, $"#!/bin/sh\n{command}\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    private void Read()
    {
        var cancel = _cancelSource.Token;
        var buffer = new byte[4096];
        var line = new MemoryStream();
        var tooLong = false;

        try
        {
            while (!cancel.IsCancellationRequested)
            {
                var read = _pipe.Read(buffer);
                foreach (var value in buffer.AsSpan(0, read))
                {
                    if (value != '\n')
                    {
                        tooLong |= line.Length >= MaxLineLength;
                        if (!tooLong)
                            line.WriteByte(value);

                        continue;
                    }

                    if (!tooLong && line.Length > 0)
                        HandleSafely(Encoding.UTF8.GetString(line.ToArray()));

                    line.SetLength(0);
                    tooLong = false;
                    cancel.WaitHandle.WaitOne(RequestDelay);
                    if (cancel.IsCancellationRequested)
                        return;
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
            if (!cancel.IsCancellationRequested)
                Log.Warning(e, "Stopped listening to the sandboxed game's requests");
        }
        finally
        {
            _pipe.Dispose();
        }
    }

    private void HandleSafely(string line)
    {
        try
        {
            Handle(line);
        }
        catch (Exception e)
        {
            // This isn't a thread that anything else watches, so the game could end the launcher with one bad line.
            Log.Error(e, "Couldn't handle a request of the sandboxed game");
        }
    }

    private void Handle(string line)
    {
        if (ParseRedial(line, _serverHost) is { } redial)
        {
            Redial = redial;
            return;
        }

        if (ParseOpen(line, _userData) is not { } request)
        {
            if (++_ignored <= MaxLoggedIgnored)
                Log.Warning("Ignored a request of the sandboxed game");

            return;
        }

        if (_asking || _refusals >= MaxRefusals || OpenRequested is not { } openRequested)
            return;

        _asking = true;
        _ = OpenOnceAnsweredAsync(request);
        openRequested(request);
    }

    private async Task OpenOnceAnsweredAsync(SanabiSandboxOpenRequest request)
    {
        var allowed = await request.Answered;
        _refusals = allowed ? 0 : _refusals + 1;
        _asking = false;

        if (!allowed)
            return;

        try
        {
            // Never with UseShellExecute: that runs the target itself if it's an executable file.
            using var process = Process.Start(new ProcessStartInfo("xdg-open", [request.Target]));
        }
        catch (Exception e)
        {
            Log.Error(e, "Couldn't open what the sandboxed game asked for");
        }
    }

    internal static SanabiSandboxOpenRequest? ParseOpen(string line, string userData)
    {
        if (line.Split('\t') is not [OpenKind, var directory, var target] || target.Length is 0 or > MaxLinkLength)
            return null;

        if (Uri.TryCreate(target, UriKind.Absolute, out var link) && !link.IsFile)
            return ParseLink(link);

        // The engine opens "." in the folder it wants to show. It always becomes the game's main folder, as that's the only
        // one the game can't replace, for example with a program or a link to somewhere else.
        if (!Path.IsPathRooted(directory) || directory.Contains('\0') || target.Contains('\0'))
            return null;

        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target, directory));
        var inside = path == userData || path.StartsWith(userData + "/", StringComparison.Ordinal);
        return inside ? new SanabiSandboxOpenRequest(userData, isFolder: true) : null;
    }

    private static SanabiSandboxOpenRequest? ParseLink(Uri link)
    {
        try
        {
            // What comes before an @ is often there to look like the real host. Links into the local network could make
            // the browser do something to a router or a program there.
            if (link.Scheme is not ("http" or "https") || link.UserInfo.Length != 0 || SanabiSandboxNetwork.IsLocalName(link.IdnHost))
                return null;

            // Without other alphabets in the host, as some of their letters look the same as Latin ones.
            return new SanabiSandboxOpenRequest(new UriBuilder(link) { Host = link.IdnHost }.Uri.AbsoluteUri, isFolder: false);
        }
        catch (UriFormatException)
        {
            // Some hosts are only looked at closely now.
            return null;
        }
    }

    internal static (Uri Address, string Reason)? ParseRedial(string line, string? serverHost)
    {
        if (line.Split('\t') is not [RedialKind, ['R', .. var reason], ['C', .. var address]])
            return null;

        try
        {
            var addressText = Encoding.UTF8.GetString(Convert.FromHexString(address));
            if (!UriHelper.TryParseSs14Uri(addressText, out var uri) || uri.UserInfo.Length != 0)
                return null;

            // A server on the user's own network may send them back to itself, but others can't send them there.
            if (SanabiSandboxNetwork.IsLocalName(uri.IdnHost) && !string.Equals(uri.IdnHost, serverHost, StringComparison.OrdinalIgnoreCase))
                return null;

            return (uri, Encoding.UTF8.GetString(Convert.FromHexString(reason)));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_cancelSource.IsCancellationRequested)
            return;

        _cancelSource.Cancel();

        // Reading can't be cancelled, so give it something to read.
        SanabiSandboxNative.WakePipe(PipePath);
    }
}
