// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.Security;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Runtime;

/// <summary>What one <see cref="KernelRight"/> gives to a service: capabilities, system calls, a directory, or a descriptor that System opens for it.</summary>
/// <param name="Right">The right.</param>
internal sealed record KernelRightEntry(KernelRight Right)
{
    /// <summary>Gets the capabilities that the service has although it does not run as root.</summary>
    internal LinuxCapability[] Capabilities { get; init; } = [];

    /// <summary>Gets the system calls that <see cref="SeccompProfiles"/> denies to everyone else.</summary>
    internal LinuxSyscallId[] Syscalls { get; init; } = [];

    /// <summary>Gets a directory whose files the service can read, or <see langword="null"/> without one. The service starts without it when it does not exist.</summary>
    internal string? Directory { get; init; }

    /// <summary>Gets the name under which the service finds the descriptor, or <see langword="null"/> without one.</summary>
    internal string? DescriptorName { get; init; }

    /// <summary>Opens the descriptor. It must not allow more than the right does: the service can do with it what it wants.</summary>
    internal Func<OwnedFd>? OpenDescriptor { get; init; }
}

/// <summary>The table of the kernel rights. A new right is a new row, and nothing else in the sandbox changes.</summary>
internal static class KernelRights
{
    /// <summary>Gets one row for each <see cref="KernelRight"/>.</summary>
    internal static KernelRightEntry[] All { get; } =
    [
        new(KernelRight.ReadKernelLog)
        {
            Directory = KernelLogCopyHeader.DirectoryPath, // The kernel log of earlier boots, from PID 1.
            DescriptorName = "kernel-log",
            OpenDescriptor = static () => LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/dev/kmsg"u8,
                OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.NonBlocking | OpenFlags.CloExec)).ThrowIfError("open /dev/kmsg"),
        },
        new(KernelRight.SetTime)
        {
            Capabilities = [LinuxCapability.SysTime],
            Syscalls = [LinuxSyscallId.ClockSetTime, LinuxSyscallId.SetTimeOfDay],
        },
        new(KernelRight.ReadPairing)
        {
            DescriptorName = PairingFile.DescriptorName,
            OpenDescriptor = OpenPairing,
        },
    ];

    /// <summary>Gets the row of a right.</summary>
    /// <exception cref="ArgumentException">The right has no row.</exception>
    internal static KernelRightEntry Get(KernelRight right) =>
        Array.Find(All, entry => entry.Right == right) ?? throw new ArgumentException($"The kernel right '{right}' is unknown.", nameof(right));

    /// <summary>Opens the pairing file of the machine. Only root can read it, so the service gets a descriptor.</summary>
    /// <exception cref="InvalidOperationException">There is none.</exception>
    private static OwnedFd OpenPairing()
    {
        foreach (string path in new[] { PairingFile.FirmwarePath, PairingFile.InstalledPath })
        {
            LinuxResult<OwnedFd> opened = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec));
            if (opened.IsError && opened.Error == LinuxError.NoSuchFileOrDirectory) continue;
            return opened.ThrowIfError($"open {path}");
        }

        throw new InvalidOperationException($"This machine is not paired with a PC, so nobody can reach it. A virtual machine gets the pairing from QEMU, with -fw_cfg name={PairingFile.FirmwareName}, and a real machine has {PairingFile.InstalledPath}.");
    }

    /// <summary>Gets the capabilities of all <paramref name="rights"/>, as a mask.</summary>
    internal static ulong GetCapabilities(KernelRight[] rights)
    {
        ulong mask = 0;
        foreach (KernelRight right in rights)
        {
            foreach (LinuxCapability capability in Get(right).Capabilities) mask |= CapabilitySet.Bit(capability);
        }

        return mask;
    }

    /// <summary>
    /// Opens the descriptors of all <paramref name="rights"/>. They are not part of the start of the process: System sends them
    /// with the message that starts the service, as <c>StartInfo.Descriptors</c>.
    /// </summary>
    /// <returns>The names and the descriptors, which belong to the caller.</returns>
    /// <exception cref="LinuxException">One of them cannot be opened. The others are closed.</exception>
    /// <exception cref="InvalidOperationException">The machine does not have what one of them opens. The others are closed.</exception>
    internal static (string Name, OwnedFd Descriptor)[] OpenDescriptors(KernelRight[] rights)
    {
        var opened = new List<(string Name, OwnedFd Descriptor)>();
        try
        {
            foreach (KernelRight right in rights)
            {
                if (Get(right) is { OpenDescriptor: { } open } entry) opened.Add((entry.DescriptorName!, open()));
            }

            return [.. opened];
        }
        catch
        {
            foreach ((_, OwnedFd descriptor) in opened) descriptor.Dispose();
            throw;
        }
    }
}
