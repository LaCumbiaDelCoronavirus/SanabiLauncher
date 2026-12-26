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
    private const int MsgCloseOnExec = 0x40000000;

    // struct cmsghdr { size_t length; int level; int type; }, which the descriptors follow.
    private const int ControlHeaderLength = 16;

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

    [DllImport("libc", EntryPoint = "recvmsg", SetLastError = true)]
    private static extern nint ReceiveMessage(int socket, MessageHeader* message, int flags);

    [DllImport("libc", EntryPoint = "execve", SetLastError = true)]
    private static extern int ExecuteNative([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte** arguments, byte** environment);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MakeFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    private static extern nint Write(int descriptor, void* data, nuint length);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int ControlDescriptor(int descriptor, int command, int argument);

    [DllImport("libc", EntryPoint = "close")]
    public static extern int CloseDescriptor(int descriptor);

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
        CloseDescriptor(descriptor);
    }

    /// <summary>
    ///     Keeps child processes from inheriting anything that is open now, except for the standard streams.
    /// </summary>
    public static void StopInheritance()
    {
        const int setDescriptorFlags = 2, closeOnExec = 1, lastStandardStream = 2;
        foreach (var path in Directory.GetFileSystemEntries("/proc/self/fd"))
        {
            // Fails for the one that was used to list them.
            if (int.TryParse(Path.GetFileName(path), out var descriptor) && descriptor > lastStandardStream)
                ControlDescriptor(descriptor, setDescriptorFlags, closeOnExec);
        }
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
        var length = ControlHeaderLength + descriptors.Length * sizeof(int);
        Span<byte> control = stackalloc byte[PadControl(length)];
        control.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(control, (ulong)length);
        BinaryPrimitives.WriteInt32LittleEndian(control[8..], SolSocket);
        BinaryPrimitives.WriteInt32LittleEndian(control[12..], ScmRights);
        MemoryMarshal.AsBytes(descriptors).CopyTo(control[ControlHeaderLength..]);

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

    /// <summary>
    ///     The other end of <see cref="SendWithDescriptors"/>. Blocks until there's something to receive.
    /// </summary>
    /// <param name="data">Gets the received data, whose length is returned.</param>
    /// <param name="descriptors">Gets the descriptors, of which there must be this many.</param>
    public static int ReceiveWithDescriptors(Socket socket, Span<byte> data, Span<int> descriptors)
    {
        var length = ControlHeaderLength + descriptors.Length * sizeof(int);
        Span<byte> control = stackalloc byte[PadControl(length)];
        control.Clear();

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

            var received = ReceiveMessage((int)socket.Handle, &message, MsgCloseOnExec);
            if (received <= 0 ||
                BinaryPrimitives.ReadUInt64LittleEndian(control) != (ulong)length ||
                BinaryPrimitives.ReadInt32LittleEndian(control[8..]) != SolSocket ||
                BinaryPrimitives.ReadInt32LittleEndian(control[12..]) != ScmRights)
            {
                throw new IOException("Didn't get the expected file descriptors.");
            }

            MemoryMarshal.Cast<byte, int>(control[ControlHeaderLength..length]).CopyTo(descriptors);
            return (int)received;
        }
    }

    private static int PadControl(int length) => (length + 7) & ~7;

    /// <summary>
    ///     Replaces this process with another program. Only returns by throwing.
    /// </summary>
    /// <param name="arguments">The first one is the program's name.</param>
    /// <param name="environment">Everything it gets, as <c>name=value</c>.</param>
    public static void Execute(string path, string[] arguments, string[] environment)
    {
        ExecuteNative(path, ToNative(arguments), ToNative(environment));
        throw new IOException($"Couldn't start {path}: error {Marshal.GetLastPInvokeError()}");

        // Not freed: this process is about to be gone, whichever way.
        static byte** ToNative(string[] strings)
        {
            var pointers = (byte**)NativeMemory.AllocZeroed((nuint)strings.Length + 1, (nuint)sizeof(byte*));
            for (var i = 0; i < strings.Length; i++)
                pointers[i] = (byte*)Marshal.StringToCoTaskMemUTF8(strings[i]);

            return pointers;
        }
    }
}
