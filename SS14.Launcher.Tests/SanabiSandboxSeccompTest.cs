#nullable enable
using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using NUnit.Framework;
using SS14.Launcher.Models.SanabiSandbox;

namespace SS14.Launcher.Tests;

/// <summary>
///     Runs the system call filter the way the kernel does. That works for both processor types, and doesn't need programs
///         that make each call.
/// </summary>
[TestFixture]
public sealed class SanabiSandboxSeccompTest
{
    private const uint Allowed = 0x7FFF0000;
    private const uint Killed = 0x80000000;
    private const uint PretendsToWork = 0x00050000;
    private const uint NotPermitted = 0x00050000 | 1;
    private const uint Missing = 0x00050000 | 38;
    private const uint NoSuchFamily = 0x00050000 | 97;

    private const uint X64 = 0xC000003E;
    private const uint Arm64 = 0xC00000B7;

    // From the kernel's own tables.
    [TestCase(101u, 117u, NotPermitted, Description = "ptrace")]
    [TestCase(165u, 40u, NotPermitted, Description = "mount")]
    [TestCase(155u, 41u, NotPermitted, Description = "pivot_root")]
    [TestCase(266u, 36u, PretendsToWork, Description = "symlinkat")]
    [TestCase(248u, 217u, NotPermitted, Description = "add_key")]
    [TestCase(250u, 219u, NotPermitted, Description = "keyctl")]
    [TestCase(272u, 97u, NotPermitted, Description = "unshare")]
    [TestCase(298u, 241u, NotPermitted, Description = "perf_event_open")]
    [TestCase(304u, 265u, NotPermitted, Description = "open_by_handle_at")]
    [TestCase(308u, 268u, NotPermitted, Description = "setns")]
    [TestCase(310u, 270u, NotPermitted, Description = "process_vm_readv")]
    [TestCase(311u, 271u, NotPermitted, Description = "process_vm_writev")]
    [TestCase(321u, 280u, NotPermitted, Description = "bpf")]
    [TestCase(323u, 282u, NotPermitted, Description = "userfaultfd")]
    [TestCase(425u, 425u, Missing, Description = "io_uring_setup")]
    [TestCase(428u, 428u, Missing, Description = "open_tree")]
    [TestCase(430u, 430u, Missing, Description = "fsopen")]
    [TestCase(0u, 63u, Allowed, Description = "read")]
    [TestCase(59u, 221u, Allowed, Description = "execve")]
    [TestCase(257u, 56u, Allowed, Description = "openat")]
    [TestCase(435u, 435u, Allowed, Description = "clone3")]
    public void SystemCalls(uint x64Number, uint arm64Number, uint expected)
    {
        Assert.That(Run(Architecture.X64, X64, x64Number), Is.EqualTo(expected));
        Assert.That(Run(Architecture.Arm64, Arm64, arm64Number), Is.EqualTo(expected));
    }

    [TestCase(1u, 0u, Allowed, Description = "Unix")]
    [TestCase(2u, 0u, Allowed, Description = "IPv4")]
    [TestCase(10u, 0u, Allowed, Description = "IPv6")]
    [TestCase(16u, 0u, Allowed, Description = "Netlink, network interfaces")]
    [TestCase(16u, 15u, Allowed, Description = "Netlink, devices")]
    [TestCase(16u, 12u, NoSuchFamily, Description = "Netlink, firewall")]
    [TestCase(16u, 6u, NoSuchFamily, Description = "Netlink, IPsec")]
    [TestCase(17u, 0u, NoSuchFamily, Description = "Packets")]
    [TestCase(38u, 0u, NoSuchFamily, Description = "Kernel cryptography")]
    [TestCase(40u, 0u, NoSuchFamily, Description = "Virtual machines")]
    [TestCase(15u, 0u, NoSuchFamily, Description = "Mixing up family and protocol")]
    public void Sockets(uint family, uint protocol, uint expected)
    {
        Assert.That(Run(Architecture.X64, X64, 41, family, protocol), Is.EqualTo(expected));
        Assert.That(Run(Architecture.Arm64, Arm64, 198, family, protocol), Is.EqualTo(expected));
    }

    [Test]
    public void OtherNumberingsAreNoWayAround()
    {
        const uint x86 = 0x40000003;
        const uint x32Bit = 0x40000000;
        Assert.That(Run(Architecture.X64, x86, 0), Is.EqualTo(Killed));
        Assert.That(Run(Architecture.Arm64, X64, 63), Is.EqualTo(Killed));
        Assert.That(Run(Architecture.X64, X64, x32Bit | 101), Is.EqualTo(Missing));
        Assert.That(Run(Architecture.X64, X64, x32Bit), Is.EqualTo(Missing));
    }

    private static uint Run(Architecture architecture, uint callArchitecture, uint number, uint firstArgument = 0, uint thirdArgument = 0)
    {
        // struct seccomp_data: number, architecture, instruction pointer, six arguments.
        var data = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(data, number);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), callArchitecture);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), firstArgument);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(32), thirdArgument);

        var program = SanabiSandboxSeccomp.Build(architecture);
        var accumulator = 0u;
        for (var position = 0; ; position += 8)
        {
            var instruction = program.AsSpan(position, 8);
            var value = BinaryPrimitives.ReadUInt32LittleEndian(instruction[4..]);
            var code = BinaryPrimitives.ReadUInt16LittleEndian(instruction);
            switch (code)
            {
                case 0x20: // Load a word
                    accumulator = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)value));
                    break;
                case 0x15: // Jump if equal
                    position += 8 * instruction[accumulator == value ? 2 : 3];
                    break;
                case 0x35: // Jump if greater or equal
                    position += 8 * instruction[accumulator >= value ? 2 : 3];
                    break;
                case 0x06: // Return
                    return value;
                default:
                    throw new InvalidOperationException($"Unknown instruction {code:x}");
            }
        }
    }
}
