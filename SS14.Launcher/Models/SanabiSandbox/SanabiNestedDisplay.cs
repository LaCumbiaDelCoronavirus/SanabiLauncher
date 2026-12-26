using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace SS14.Launcher.Models.SanabiSandbox;

/// <summary>
///     A window for the game on X11. Every program that can connect to an X11 server can read what is typed into the
///         others, record the screen and type itself, so the game must never get to it. This starts cage instead: a
///         Wayland compositor for a single program, which is a normal window to X11. The game only connects to that.
///
///     Nobody else is on it, so unlike with <see cref="SanabiWaylandContext"/>, it doesn't matter what cage lets
///         programs do to each other.
/// </summary>
internal sealed class SanabiNestedDisplay : IDisposable
{
    public const string ProgramName = "cage";

    // Cage quits when the program in it does. This one says where to connect to, then waits until the launcher closes
    // the pipe, which also happens if it dies.
    private const string WaitingScript = """printf '%s\n' "$WAYLAND_DISPLAY"; exec cat > /dev/null""";

    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(2);

    private readonly Process _process;

    /// <summary>
    ///     The socket to give to the game.
    /// </summary>
    public string SocketPath { get; private set; } = "";

    private SanabiNestedDisplay(Process process)
    {
        _process = process;
    }

    /// <summary>
    ///     Whether this is an X11 session, or at least offers X11.
    /// </summary>
    public static bool IsX11Available => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"));

    /// <param name="program">Where cage is.</param>
    /// <param name="directory">Where to create the socket, which only the user can open.</param>
    /// <exception cref="SanabiSandboxException">It doesn't work.</exception>
    public static async Task<SanabiNestedDisplay> StartAsync(string program, string directory, CancellationToken cancel)
    {
        // TODO: Copying and pasting between the game and other programs doesn't work on X11: cage has a clipboard of its own,
        // which isn't connected to that of X11. Whatever connects them must not let the game read it unless the user pastes.

        var startInfo = new ProcessStartInfo(program, ["-d", "--", "/bin/sh", "-c", WaitingScript])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment =
            {
                // It would take over the whole screen instead if it found no display to be a window on.
                ["WLR_BACKENDS"] = "x11",
                ["WLR_X11_OUTPUTS"] = "1",
                ["XDG_RUNTIME_DIR"] = directory,
            },
        };
        startInfo.Environment.Remove("WAYLAND_DISPLAY");

        // Otherwise it has an American keyboard.
        foreach (var (name, value) in ReadKeyboardLayout())
            startInfo.Environment[name] = value;

        var process = Process.Start(startInfo)!;
        var display = new SanabiNestedDisplay(process);
        try
        {
            var log = ReadLogAsync(process);

            var socket = await process.StandardOutput.ReadLineAsync(cancel).AsTask().WaitAsync(StartTimeout, cancel);
            if (string.IsNullOrEmpty(socket))
                throw new SanabiSandboxException($"Cage couldn't open a window: {await log.WaitAsync(ExitTimeout, cancel)}");

            display.SocketPath = Path.Combine(directory, socket);
            if (!File.Exists(display.SocketPath))
                throw new SanabiSandboxException("Cage didn't create a display.");

            return display;
        }
        catch (Exception e)
        {
            display.Dispose();

            if (e is TimeoutException)
                throw new SanabiSandboxException("Cage didn't open a window in time.", e);

            throw;
        }
    }

    /// <returns>The end of it, once cage has exited.</returns>
    private static async Task<string> ReadLogAsync(Process process)
    {
        const int keptLines = 5;
        var last = new Queue<string>();
        while (await process.StandardError.ReadLineAsync() is { } line)
        {
            Log.Debug("cage: {Line}", line);
            last.Enqueue(line);
            if (last.Count > keptLines)
                last.Dequeue();
        }

        return string.Join('\n', last);
    }

    /// <summary>
    ///     The keyboard layouts of the X11 session, as the environment variables that cage takes them from. X11 itself tells
    ///         it which one of them is in use.
    /// </summary>
    private static Dictionary<string, string> ReadKeyboardLayout()
    {
        try
        {
            return ParseKeyboardLayout(ReadRootProperty("_XKB_RULES_NAMES"));
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            Log.Warning(e, "Couldn't read the keyboard layout");
            return [];
        }
    }

    /// <param name="property">Five texts, each with a zero after it.</param>
    internal static Dictionary<string, string> ParseKeyboardLayout(byte[] property)
    {
        string[] names = ["RULES", "MODEL", "LAYOUT", "VARIANT", "OPTIONS"];
        var values = Encoding.UTF8.GetString(property).Split('\0');

        // Without a layout the others make no sense.
        if (values.Length < names.Length || values[2].Length == 0)
            return [];

        // Empty ones too, as they mean something else than the default.
        return names.Zip(values).ToDictionary(pair => $"XKB_DEFAULT_{pair.First}", pair => pair.Second);
    }

    private static byte[] ReadRootProperty(string name)
    {
        const nint anyType = 0;
        const int maxLength = 1024; // In units of four bytes.
        const int bytesFormat = 8;

        var display = XOpenDisplay(null);
        if (display == 0)
            return [];

        try
        {
            var atom = XInternAtom(display, name, onlyIfExists: true);
            if (atom == 0 || XGetWindowProperty(display, XDefaultRootWindow(display), atom, 0, maxLength, delete: false, anyType,
                    out _, out var format, out var length, out _, out var data) != 0 || data == 0)
            {
                return [];
            }

            var value = new byte[format == bytesFormat ? length : 0];
            Marshal.Copy(data, value, 0, value.Length);
            XFree(data);
            return value;
        }
        finally
        {
            XCloseDisplay(display);
        }
    }

    [DllImport("libX11.so.6")]
    private static extern nint XOpenDisplay([MarshalAs(UnmanagedType.LPUTF8Str)] string? name);

    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(nint display);

    [DllImport("libX11.so.6")]
    private static extern nint XDefaultRootWindow(nint display);

    [DllImport("libX11.so.6")]
    private static extern nint XInternAtom(nint display, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);

    [DllImport("libX11.so.6")]
    private static extern int XGetWindowProperty(nint display, nint window, nint property, nint offset, nint length,
        [MarshalAs(UnmanagedType.Bool)] bool delete, nint requestedType,
        out nint type, out int format, out nint itemCount, out nint bytesLeft, out nint data);

    [DllImport("libX11.so.6")]
    private static extern int XFree(nint data);

    public void Dispose()
    {
        try
        {
            // On its own, so that it cleans up what it has in /tmp.
            _process.StandardInput.Close();
            if (!_process.WaitForExit(ExitTimeout))
                _process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
            // Already gone.
        }

        _process.Dispose();
    }
}
