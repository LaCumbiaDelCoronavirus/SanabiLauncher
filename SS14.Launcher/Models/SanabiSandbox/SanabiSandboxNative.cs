using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace SS14.Launcher.Models.SanabiSandbox;

/// <summary>
///     The few things the sandbox needs from Linux that .NET has no API for.
/// </summary>
internal static unsafe class SanabiSandboxNative
{
    private const int SolSocket = 1;
    private const int ScmRights = 1;
    private const int MsgNoSignal = 0x4000;

    [StructLayout(LayoutKind.Sequential)]
    private struct IoVector
    {
        public void* Base;
        public nuint Length;
    }

    // The glibc and 64-bit musl layouts are the same for what's used here.
    [StructLayout(LayoutKind.Sequential)]
    private struct MessageHeader
    {
        public void* Name;
        public uint NameLength;
        public IoVector* Vectors;
        public nuint VectorCount;
        public void* Control;
        public nuint ControlLength;
        public int Flags;
    }

    [DllImport("libc", EntryPoint = "sendmsg", SetLastError = true)]
    private static extern nint SendMessage(int socket, MessageHeader* message, int flags);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MakeFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    private static extern nint Write(int descriptor, void* data, nuint length);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int descriptor);

    /// <summary>
    ///     Creates a named pipe that only this user can use. Unlike .NET's ones it's a file that a shell can write to.
    /// </summary>
    public static void CreatePipe(string path)
    {
        const uint userReadWrite = 0x180;
        if (MakeFifo(path, userReadWrite) != 0)
            throw new IOException($"Couldn't create {path}: error {Marshal.GetLastPInvokeError()}");
    }

    /// <summary>
    ///     Writes an empty line to a pipe. If it's full, its reader isn't waiting for anything.
    /// </summary>
    public static void WakePipe(string path)
    {
        const int readWrite = 2, nonBlocking = 0x800;
        var descriptor = Open(path, readWrite | nonBlocking);
        if (descriptor < 0)
            return;

        var line = (byte)'\n';
        Write(descriptor, &line, 1);
        Close(descriptor);
    }

    /// <summary>
    ///     Opens a file read-only so that child processes inherit it, which .NET's own handles never are.
    /// </summary>
    public static int OpenInheritable(string path)
    {
        var descriptor = Open(path, 0);
        if (descriptor < 0)
            throw new IOException($"Couldn't open {path}: error {Marshal.GetLastPInvokeError()}");

        return descriptor;
    }

    /// <summary>
    ///     Sends <paramref name="data"/> along with open file descriptors (<c>SCM_RIGHTS</c>).
    /// </summary>
    public static void SendWithDescriptors(Socket socket, ReadOnlySpan<byte> data, ReadOnlySpan<int> descriptors)
    {
        // struct cmsghdr { size_t length; int level; int type; } followed by the descriptors, padded to 8 bytes.
        const int headerLength = 16;
        var length = headerLength + descriptors.Length * sizeof(int);
        Span<byte> control = stackalloc byte[(length + 7) & ~7];
        control.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(control, (ulong)length);
        BinaryPrimitives.WriteInt32LittleEndian(control[8..], SolSocket);
        BinaryPrimitives.WriteInt32LittleEndian(control[12..], ScmRights);
        MemoryMarshal.AsBytes(descriptors).CopyTo(control[headerLength..]);

        fixed (byte* dataPointer = data)
        fixed (byte* controlPointer = control)
        {
            var vector = new IoVector { Base = dataPointer, Length = (nuint)data.Length };
            var message = new MessageHeader
            {
                Vectors = &vector,
                VectorCount = 1,
                Control = controlPointer,
                ControlLength = (nuint)control.Length,
            };

            var sent = SendMessage((int)socket.Handle, &message, MsgNoSignal);
            if (sent != data.Length)
                throw new IOException($"Couldn't pass file descriptors: error {Marshal.GetLastPInvokeError()}");
        }
    }
}
