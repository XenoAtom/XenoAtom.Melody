// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using Microsoft.Win32.SafeHandles;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.Security;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Runtime;

/// <summary>What one <see cref="KernelRight"/> gives to a service: capabilities, system calls, directories, or a descriptor that System opens for it.</summary>
/// <param name="Right">The right.</param>
internal sealed record KernelRightEntry(KernelRight Right)
{
    /// <summary>Gets the capabilities that the service has although it does not run as root.</summary>
    internal LinuxCapability[] Capabilities { get; init; } = [];

    /// <summary>Gets the system calls that <see cref="SeccompProfiles"/> denies to everyone else.</summary>
    internal LinuxSyscallId[] Syscalls { get; init; } = [];

    /// <summary>Gets the directories that the service sees besides its own. The service starts without one that does not exist.</summary>
    internal KernelRightDirectory[] Directories { get; init; } = [];

    /// <summary>Gets the name under which the service finds the descriptor, or <see langword="null"/> without one.</summary>
    internal string? DescriptorName { get; init; }

    /// <summary>
    /// Opens the descriptor. It must not allow more than the right does: the service can do with it what it wants. It returns <see langword="null"/> when the machine does not have what it opens,
    /// and the service starts without it.
    /// </summary>
    internal Func<OwnedFd?>? OpenDescriptor { get; init; }
}

/// <summary>A directory of the machine that a <see cref="KernelRight"/> or a <see cref="DeviceClass"/> shows to a service, without what is mounted in it. No device in it can be opened, whatever the capabilities of the service are.</summary>
/// <param name="Path">The directory. No part of the path can be a link.</param>
/// <param name="Access">What the service can do there, as far as the modes of the files allow it.</param>
internal sealed record KernelRightDirectory(string Path, LandlockAccessFs Access = KernelRightDirectory.Read)
{
    /// <summary>The access to a directory whose files can only be read.</summary>
    internal const LandlockAccessFs Read = LandlockAccessFs.ReadFile | LandlockAccessFs.ReadDir;

    /// <summary>
    /// Gets whether the group of the service gets the directory, with the mode 0770. It needs this to delete files that belong to root. The directory is the root of a file system, and the service
    /// starts without it when that is not mounted.
    /// </summary>
    internal bool IsForGroup { get; init; }
}

/// <summary>The table of the kernel rights. A new right is a new row, and nothing else in the sandbox changes.</summary>
internal static class KernelRights
{
    /// <summary>Gets one row for each <see cref="KernelRight"/>.</summary>
    internal static KernelRightEntry[] All { get; } =
    [
        new(KernelRight.ReadKernelLog)
        {
            Directories = [new(KernelLogCopyHeader.DirectoryPath)], // The kernel log of earlier boots, from PID 1.
            DescriptorName = "kernel-log",
            OpenDescriptor = static () => LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/dev/kmsg"u8,
                OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.NonBlocking | OpenFlags.CloExec)).ThrowIfError("open /dev/kmsg"),
        },
        new(KernelRight.SetTime)
        {
            Capabilities = [LinuxCapability.SysTime],
            Syscalls = [LinuxSyscallId.ClockSetTime, LinuxSyscallId.SetTimeOfDay],
        },
        new(KernelRight.ManageNetwork) { Capabilities = [LinuxCapability.NetAdmin] },
        new(KernelRight.ReceiveCrashDumps)
        {
            // The kernel says in which group a process has crashed, by the inode number of its folder.
            Directories = [new("/sys/fs/cgroup")],
            DescriptorName = "coredump-socket",
            OpenDescriptor = CoreDumpSocket.Open,
        },
        new(KernelRight.ReadKernelCrashes)
        {
            Directories = [new("/sys/fs/pstore", KernelRightDirectory.Read | LandlockAccessFs.RemoveFile) { IsForGroup = true }],
        },
        new(KernelRight.LoadModules)
        {
            // The modules are in /lib, which every service can read.
            Capabilities = [LinuxCapability.SysModule],
            Syscalls = [LinuxSyscallId.InitModule, LinuxSyscallId.FinitModule, LinuxSyscallId.DeleteModule],
            DescriptorName = ModuleOptions.DescriptorName, // It has the options for modules, and the service does not see this file.
            OpenDescriptor = static () => LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(ModuleOptions.Path),
                OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec)).ThrowIfError($"open {ModuleOptions.Path}"),
        },
        new(KernelRight.ManageDevices)
        {
            // Only the kernel creates devices. The service creates links to them, and folders for the links.
            Capabilities = [LinuxCapability.Chown, LinuxCapability.FOwner, LinuxCapability.DacOverride],
            Directories =
            [
                new("/sys"),
                new("/usr/share/hwdata"), // The names of cards.
                new("/dev", LandlockAccessFs.ReadDir | LandlockAccessFs.MakeDir | LandlockAccessFs.MakeSym | LandlockAccessFs.RemoveDir | LandlockAccessFs.RemoveFile),
            ],
            DescriptorName = "uevents",
            OpenDescriptor = static () => UeventMonitor.OpenSocket().ThrowIfError("open the socket of the device events"),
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

    /// <summary>Opens the pairing file of the machine. Only root can read it, so the service gets a descriptor. A machine that is not paired has none.</summary>
    private static OwnedFd? OpenPairing()
    {
        foreach (string path in new[] { PairingFile.FirmwarePath, PairingFile.InstalledPath })
        {
            LinuxResult<OwnedFd> opened = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec));
            if (opened.IsError && opened.Error == LinuxError.NoSuchFileOrDirectory) continue;
            return opened.ThrowIfError($"open {path}");
        }

        return null;
    }

    /// <summary>Reads the pairing file of the machine, for another disk of it.</summary>
    /// <returns>Its content, or <see langword="null"/> when the machine is not paired.</returns>
    /// <exception cref="InvalidDataException">The file cannot be used.</exception>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="LinuxException">The file cannot be opened.</exception>
    internal static byte[]? ReadPairing()
    {
        using OwnedFd? opened = OpenPairing();
        if (opened is null) return null;
        using var file = new FileStream(new SafeFileHandle((nint)opened.Detach(), ownsHandle: true), FileAccess.Read);
        byte[] buffer = new byte[PairingFile.MaxLength];
        byte[] content = buffer.AsSpan(0, file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)).ToArray();
        PairingFile.Parse(content);
        return content;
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
    /// <returns>The names and the descriptors, which belong to the caller. What the machine does not have is missing.</returns>
    /// <exception cref="LinuxException">One of them cannot be opened. The others are closed.</exception>
    internal static (string Name, OwnedFd Descriptor)[] OpenDescriptors(KernelRight[] rights)
    {
        var opened = new List<(string Name, OwnedFd Descriptor)>();
        try
        {
            foreach (KernelRight right in rights)
            {
                if (Get(right) is { OpenDescriptor: { } open } entry && open() is { } descriptor) opened.Add((entry.DescriptorName!, descriptor));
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
