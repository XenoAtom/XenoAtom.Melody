// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Text;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;

namespace XenoAtom.Melody.Bootstrap;

/// <summary>
/// The logs that the kernel has saved in the storage of the firmware (<c>pstore</c>) when it panicked, which it also does when PID 1 ends. PID 1 only counts them. The crash service makes a report of
/// each one, and erases them when a boot has succeeded. So their number is the number of boots in a row that failed.
/// </summary>
internal static class KernelPanics
{
    private const string PstoreDirectory = "/sys/fs/pstore";
    private const string EfiModule = "kernel/drivers/firmware/efi/efi-pstore.ko";

    // A damaged storage can have more.
    private const int MaxRecords = 256;

    /// <summary>Mounts <c>pstore</c> and loads the driver that keeps it in the EFI variables. From then on, the kernel saves its log when it panics.</summary>
    /// <param name="modules">Loads the driver.</param>
    /// <param name="kernelRelease">The release of the running kernel.</param>
    /// <returns>Why the log of a panic is not saved in the EFI variables, or <see langword="null"/>.</returns>
    internal static string? Enable(ModuleLoader modules, string kernelRelease)
    {
        MountStepResult mount = EarlySystemInit.MountVirtualFs(PstoreDirectory, "pstore", MountAttrFlags.NoDev | MountAttrFlags.NoSuid | MountAttrFlags.NoExec);
        if (!mount.Succeeded) return $"pstore cannot be mounted: {mount.Error}";
        if (!Directory.Exists("/sys/firmware/efi")) return "the machine did not boot with UEFI";

        // Alpine disables it by default.
        LinuxResult loaded = modules.LoadFromKernel(kernelRelease, EfiModule, "pstore_disable=0");
        return loaded.IsSuccess ? null : $"efi-pstore cannot be loaded: {loaded.Error}";
    }

    /// <summary>Counts the panics. A record that cannot be read does not count.</summary>
    /// <exception cref="IOException">The storage cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The caller is not root.</exception>
    internal static int Count(string directory = PstoreDirectory)
    {
        if (!Directory.Exists(directory)) return 0;
        int count = 0;
        Span<byte> start = stackalloc byte[32];
        foreach (string path in Directory.EnumerateFiles(directory, "dmesg-*").Take(MaxRecords))
        {
            try
            {
                using FileStream record = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 0);
                if (IsPanic(start[..record.ReadAtLeast(start, start.Length, throwOnEndOfStream: false)])) count++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The crash service tells of it.
            }
        }

        return count;
    }

    // The kernel cuts its log into parts and writes the last one, which has the number 1, first. The number before it counts the crashes of one boot. After an oops, the boot can go on.
    private static bool IsPanic(ReadOnlySpan<byte> start)
    {
        ReadOnlySpan<byte> panic = "Panic#"u8;
        return start.StartsWith(panic) && Utf8Parser.TryParse(start[panic.Length..], out uint _, out int length) && start[(panic.Length + length)..].StartsWith(" Part1\n"u8);
    }
}
