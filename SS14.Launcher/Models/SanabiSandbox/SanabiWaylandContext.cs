using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net.Sockets;
using System.Text;

namespace SS14.Launcher.Models.SanabiSandbox;

/// <summary>
///     The game's way to open a window. Many compositors let any program that connects type into other windows, record
///         the screen or read the clipboard, which would be a way out of the sandbox. A connection made through a
///         "security context" (<c>wp_security_context_v1</c>) doesn't get those, so the game only gets a socket of that
///         kind. If the compositor doesn't know them, its normal socket will do, provided it offers nothing dangerous.
/// </summary>
internal sealed class SanabiWaylandContext : IDisposable
{
    private const string ManagerInterface = "wp_security_context_manager_v1";
    private const int TimeoutMs = 5000;

    private const uint DisplayId = 1;
    private const uint RegistryId = 2;
    private const uint CallbackId = 3;
    private const uint ManagerId = 4;
    private const uint ContextId = 5;
    private const uint SecondCallbackId = 6;

    /// <summary>
    ///     What lets a program act on, or look at, more than its own windows.
    /// </summary>
    private static readonly HashSet<string> DangerousInterfaces =
    [
        // Typing and clicking anywhere.
        "org_kde_kwin_fake_input",
        "zwp_virtual_keyboard_manager_v1",
        "zwlr_virtual_pointer_manager_v1",
        "zwp_input_method_v1",
        "zwp_input_method_manager_v2",

        // Seeing the screen.
        "zkde_screencast_unstable_v1",
        "zwlr_screencopy_manager_v1",
        "zwlr_export_dmabuf_manager_v1",
        "ext_image_copy_capture_manager_v1",
        "hyprland_toplevel_export_manager_v1",
        "weston_screenshooter",
        "weston_capture_v1",

        // Reading the clipboard without being focused.
        "ext_data_control_manager_v1",
        "zwlr_data_control_manager_v1",

        // Other programs' windows.
        "org_kde_plasma_window_management",
        "zwlr_foreign_toplevel_manager_v1",

        // It could make another socket without these limits.
        ManagerInterface,
    ];

    private readonly Socket? _listener;
    private readonly AnonymousPipeServerStream? _closePipe;

    /// <summary>
    ///     The socket to give to the game.
    /// </summary>
    public string SocketPath { get; }

    private SanabiWaylandContext(string socketPath, Socket? listener = null, AnonymousPipeServerStream? closePipe = null)
    {
        SocketPath = socketPath;
        _listener = listener;
        _closePipe = closePipe;
    }

    /// <summary>
    ///     The compositor's own socket, from the environment.
    /// </summary>
    /// <exception cref="SanabiSandboxException">This isn't a Wayland session.</exception>
    public static string FindCompositorSocket()
    {
        var display = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        if (!string.IsNullOrEmpty(display))
        {
            // Path.Combine leaves an absolute path as it is, which is allowed here.
            var path = Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? "/", display);
            if (File.Exists(path))
                return path;
        }

        throw new SanabiSandboxException(
            "The sandbox needs a Wayland session. On X11 every program can read what is typed into any other, so the game can't be isolated there.")
        {
            Problem = SanabiSandboxProblem.NoWayland,
        };
    }

    /// <param name="compositorSocket">The compositor's normal socket.</param>
    /// <param name="directory">Where to create the restricted one.</param>
    /// <exception cref="SanabiSandboxException">There's no safe way to give the game a window.</exception>
    public static SanabiWaylandContext Create(string compositorSocket, string directory)
    {
        SanabiWaylandContext? context = null;
        try
        {
            using (var connection = new Connection(compositorSocket))
            {
                var globals = connection.ReadGlobals();
                context = globals.TryGetValue(ManagerInterface, out var managerName)
                    ? CreateRestricted(connection, managerName, Path.Combine(directory, "wayland.sock"))
                    : new SanabiWaylandContext(compositorSocket);
            }

            // Look at it the way the game will, rather than trust that the compositor hides enough.
            using var check = new Connection(context.SocketPath);
            var dangerous = check.ReadGlobals().Keys.Where(DangerousInterfaces.Contains).ToArray();
            if (dangerous.Length > 0)
            {
                throw new SanabiSandboxException(
                    $"The desktop would let the game out of the sandbox through: {string.Join(", ", dangerous)}.");
            }

            return context;
        }
        catch (Exception e)
        {
            context?.Dispose();

            if (e is SanabiSandboxException)
                throw;

            throw new SanabiSandboxException("Couldn't set up a restricted connection to the desktop.", e);
        }
    }

    private static SanabiWaylandContext CreateRestricted(Connection connection, uint managerName, string socketPath)
    {
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        // The compositor stops accepting once the write end closes, so also when the launcher dies.
        var closePipe = new AnonymousPipeServerStream(PipeDirection.Out);

        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            listener.Listen(16);

            // wl_registry.bind
            connection.Send(RegistryId, 0, new Payload().UInt(managerName).String(ManagerInterface).UInt(1).UInt(ManagerId));
            // create_listener
            connection.Send(ManagerId, 1, new Payload().UInt(ContextId),
                (int)listener.Handle, (int)closePipe.ClientSafePipeHandle.DangerousGetHandle());
            // set_sandbox_engine, set_app_id, commit
            connection.Send(ContextId, 1, new Payload().String("org.sanabi.launcher"));
            connection.Send(ContextId, 2, new Payload().String("SS14.Loader"));
            connection.Send(ContextId, 4, new Payload());
            connection.Synchronise(SecondCallbackId);

            // Ours would keep the pipe open.
            closePipe.DisposeLocalCopyOfClientHandle();
            return new SanabiWaylandContext(socketPath, listener, closePipe);
        }
        catch
        {
            closePipe.Dispose();
            listener.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _closePipe?.Dispose();
        _listener?.Dispose();
    }

    /// <summary>
    ///     Just enough of a Wayland client. Integers are in the byte order of the machine, which .NET only supports
    ///         little-endian ones of here.
    /// </summary>
    private sealed class Connection : IDisposable
    {
        private readonly Socket _socket;
        private readonly NetworkStream _stream;

        public Connection(string path)
        {
            _socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
            {
                ReceiveTimeout = TimeoutMs,
                SendTimeout = TimeoutMs,
            };

            try
            {
                _socket.Connect(new UnixDomainSocketEndPoint(path));
                _stream = new NetworkStream(_socket);
            }
            catch
            {
                _socket.Dispose();
                throw;
            }
        }

        public Dictionary<string, uint> ReadGlobals()
        {
            var globals = new Dictionary<string, uint>();

            // wl_display.get_registry
            Send(DisplayId, 1, new Payload().UInt(RegistryId));
            Synchronise(CallbackId, (sender, opcode, body) =>
            {
                if (sender != RegistryId || opcode != 0)
                    return;

                var name = BinaryPrimitives.ReadUInt32LittleEndian(body);
                globals[ReadString(body.AsSpan(4))] = name;
            });

            return globals;
        }

        /// <summary>
        ///     Waits until the compositor has handled everything sent so far.
        /// </summary>
        public void Synchronise(uint callbackId, Action<uint, uint, byte[]>? onEvent = null)
        {
            // wl_display.sync
            Send(DisplayId, 0, new Payload().UInt(callbackId));

            var header = new byte[8];
            while (true)
            {
                _stream.ReadExactly(header);
                var sender = BinaryPrimitives.ReadUInt32LittleEndian(header);
                var sizeAndOpcode = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
                var opcode = sizeAndOpcode & 0xFFFF;
                var size = (int)(sizeAndOpcode >> 16);
                if (size < 8)
                    throw new InvalidDataException("The compositor sent a malformed message.");

                var body = new byte[size - 8];
                _stream.ReadExactly(body);

                if (sender == DisplayId && opcode == 0)
                    throw new InvalidDataException($"The compositor reported an error: {ReadString(body.AsSpan(8))}");

                if (sender == callbackId)
                    return;

                onEvent?.Invoke(sender, opcode, body);
            }
        }

        public void Send(uint objectId, uint opcode, Payload payload, params ReadOnlySpan<int> descriptors)
        {
            var body = payload.ToArray();
            var message = new byte[8 + body.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(message, objectId);
            BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(4), ((uint)message.Length << 16) | opcode);
            body.CopyTo(message, 8);

            if (descriptors.IsEmpty)
                _stream.Write(message);
            else
                SanabiSandboxNative.SendWithDescriptors(_socket, message, descriptors);
        }

        private static string ReadString(ReadOnlySpan<byte> data)
        {
            // The length includes the terminating zero.
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(data);
            return length == 0 ? "" : Encoding.UTF8.GetString(data.Slice(4, length - 1));
        }

        public void Dispose()
        {
            _stream.Dispose();
            _socket.Dispose();
        }
    }

    private sealed class Payload
    {
        private readonly MemoryStream _data = new();

        public Payload UInt(uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
            _data.Write(bytes);
            return this;
        }

        public Payload String(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value + "\0");
            UInt((uint)bytes.Length);
            _data.Write(bytes);
            while (_data.Length % 4 != 0)
                _data.WriteByte(0);

            return this;
        }

        public byte[] ToArray() => _data.ToArray();
    }
}
