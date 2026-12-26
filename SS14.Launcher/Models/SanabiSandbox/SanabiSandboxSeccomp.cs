using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace SS14.Launcher.Models.SanabiSandbox;

/// <summary>
///     Builds the system call filter for the sandboxed game, as a classic BPF program for <c>bwrap --seccomp</c>. Like
///         Flatpak's, it's a list of what is denied: kernel features no game needs, and which are where most ways of
///         breaking out through a kernel bug start.
/// </summary>
internal static class SanabiSandboxSeccomp
{
    private const uint LoadWord = 0x20; // BPF_LD | BPF_W | BPF_ABS
    private const uint JumpIfEqual = 0x15; // BPF_JMP | BPF_JEQ | BPF_K
    private const uint JumpIfGreaterOrEqual = 0x35; // BPF_JMP | BPF_JGE | BPF_K
    private const uint Return = 0x06; // BPF_RET | BPF_K

    // Offsets into struct seccomp_data.
    private const uint OffsetNumber = 0;
    private const uint OffsetArchitecture = 4;
    private const uint OffsetFirstArgument = 16; // The low half: both architectures are little-endian.
    private const uint OffsetThirdArgument = 32;

    private const uint Allow = 0x7FFF0000;
    private const uint KillProcess = 0x80000000;
    private const uint Error = 0x00050000;

    private const uint Nothing = 0;
    private const uint OperationNotPermitted = 1;
    private const uint NotImplemented = 38;
    private const uint AddressFamilyNotSupported = 97;

    // System calls with an x32 number are the same calls under other numbers, so they'd pass the list.
    private const uint X32Bit = 0x40000000;

    // Unix, IPv4 and IPv6.
    private static readonly uint[] AllowedSocketFamilies = [1, 2, 10];

    // .NET lists network interfaces with the first protocol, and SDL waits for new controllers with the other. The rest
    // is for things like firewalls.
    private const uint NetlinkFamily = 16;
    private static readonly uint[] AllowedNetlinkProtocols = [0, 15];

    // TODO: List what is allowed instead. With a list of what is denied, system calls that a newer kernel adds are allowed
    // until somebody adds them here. It needs all that .NET, the graphics drivers and WebView's browser use, on both
    // architectures. Until then, look through the new ones from time to time.

    private sealed record Numbers(uint Architecture, uint Socket, uint[] Links, uint[] Denied);

    private static readonly Numbers X64 = new(0xC000003E, 41, [88, 266], // symlink, symlinkat
    [
        101, // ptrace
        103, // syslog
        134, // uselib
        154, // modify_ldt
        155, // pivot_root
        163, // acct
        165, // mount
        166, // umount2
        167, // swapon
        168, // swapoff
        169, // reboot
        175, // init_module
        176, // delete_module
        179, // quotactl
        246, // kexec_load
        248, // add_key
        249, // request_key
        250, // keyctl
        272, // unshare
        298, // perf_event_open
        303, // name_to_handle_at
        304, // open_by_handle_at
        308, // setns
        310, // process_vm_readv
        311, // process_vm_writev
        313, // finit_module
        320, // kexec_file_load
        321, // bpf
        323, // userfaultfd
    ]);

    private static readonly Numbers Arm64 = new(0xC00000B7, 198, [36], // symlinkat
    [
        39, // umount2
        40, // mount
        41, // pivot_root
        60, // quotactl
        89, // acct
        97, // unshare
        104, // kexec_load
        105, // init_module
        106, // delete_module
        116, // syslog
        117, // ptrace
        142, // reboot
        217, // add_key
        218, // request_key
        219, // keyctl
        224, // swapon
        225, // swapoff
        241, // perf_event_open
        264, // name_to_handle_at
        265, // open_by_handle_at
        268, // setns
        270, // process_vm_readv
        271, // process_vm_writev
        273, // finit_module
        280, // bpf
        282, // userfaultfd
        294, // kexec_file_load
    ]);

    // The same numbers on every architecture. "Not implemented" makes programs fall back to the older calls.
    private static readonly uint[] DeniedAsMissing =
    [
        425, 426, 427, // io_uring_setup, io_uring_enter, io_uring_register
        428, 429, 430, 431, 432, 433, 442, // open_tree, move_mount, fsopen, fsconfig, fsmount, fspick, mount_setattr
    ];

    /// <exception cref="SanabiSandboxException">There's no filter for this processor.</exception>
    public static byte[] Build(Architecture architecture)
    {
        var numbers = architecture switch
        {
            Architecture.X64 => X64,
            Architecture.Arm64 => Arm64,
            _ => throw new SanabiSandboxException($"The sandbox doesn't support {architecture} processors."),
        };

        var program = new List<(uint Code, byte IfTrue, byte IfFalse, uint Value)>
        {
            (LoadWord, 0, 0, OffsetArchitecture),
            (JumpIfEqual, 1, 0, numbers.Architecture),
            (Return, 0, 0, KillProcess),
            (LoadWord, 0, 0, OffsetNumber),
        };

        if (architecture == Architecture.X64)
        {
            program.Add((JumpIfGreaterOrEqual, 0, 1, X32Bit));
            program.Add((Return, 0, 0, Error | NotImplemented));
        }

        foreach (var number in numbers.Denied)
            Deny(number, OperationNotPermitted);

        // Symbolic links only seem to work, but aren't made. In the game's folder, one could make a program outside of the
        // sandbox write somewhere else later. The browser of the engine's WebView makes some at its start, never looks at
        // them again if it's the only one, and gives up on an error.
        foreach (var number in numbers.Links)
            Deny(number, Nothing);

        foreach (var number in DeniedAsMissing)
            Deny(number, NotImplemented);

        // Anything but socket() skips the check of its first argument.
        program.Add((JumpIfEqual, 1, 0, numbers.Socket));
        program.Add((Return, 0, 0, Allow));
        program.Add((LoadWord, 0, 0, OffsetFirstArgument));

        foreach (var family in AllowedSocketFamilies)
            AllowValue(family);

        program.Add((JumpIfEqual, 1, 0, NetlinkFamily));
        program.Add((Return, 0, 0, Error | AddressFamilyNotSupported));
        program.Add((LoadWord, 0, 0, OffsetThirdArgument));

        foreach (var protocol in AllowedNetlinkProtocols)
            AllowValue(protocol);

        program.Add((Return, 0, 0, Error | AddressFamilyNotSupported));

        using var output = new MemoryStream();
        var instruction = new byte[8];
        foreach (var (code, ifTrue, ifFalse, value) in program)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(instruction, (ushort)code);
            instruction[2] = ifTrue;
            instruction[3] = ifFalse;
            BinaryPrimitives.WriteUInt32LittleEndian(instruction.AsSpan(4), value);
            output.Write(instruction);
        }

        return output.ToArray();

        void AllowValue(uint value)
        {
            program.Add((JumpIfEqual, 0, 1, value));
            program.Add((Return, 0, 0, Allow));
        }

        void Deny(uint number, uint error)
        {
            program.Add((JumpIfEqual, 0, 1, number));
            program.Add((Return, 0, 0, Error | error));
        }
    }
}
