// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using Microsoft.Win32.SafeHandles;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Process;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.CrashService;

/// <summary>What the machine tells the crash service. A test replaces some of it.</summary>
/// <param name="BootId">The identifier that the kernel gave to this boot.</param>
/// <param name="GenerationId">The generation that runs, or <see langword="null"/>.</param>
internal sealed record CrashMachine(Guid BootId, string? GenerationId)
{
    /// <summary>The environment variables that System sets. The service cannot read <c>/proc/sys</c>.</summary>
    internal const string BootIdVariable = "MELODY_BOOT_ID", GenerationVariable = "MELODY_GENERATION";

    private const string CgroupRoot = "/sys/fs/cgroup";

    // Services and their own groups. A machine has some dozens.
    private const int MaxGroups = 10_000;

    /// <summary>Gets the directory with what the kernel has kept of its own crashes.</summary>
    internal string PstoreDirectory { get; init; } = "/sys/fs/pstore";

    /// <summary>Gets what asks the kernel who is at the other end of the coredump socket. The result is <see langword="null"/> for a process that did not crash.</summary>
    internal Func<BorrowedFd, CrashReport?>? ReadPeerOverride { get; init; }

    /// <summary>Gets what opens the file of a descriptor. It returns the time of the last change too.</summary>
    internal Func<OwnedFd, (Stream Content, DateTimeOffset Time)> OpenFile { get; init; } = OpenRegularFile;

    internal static CrashMachine Get()
    {
        if (!Guid.TryParse(Environment.GetEnvironmentVariable(BootIdVariable), out Guid boot)) throw new InvalidOperationException($"System did not set {BootIdVariable}.");
        string? generation = Environment.GetEnvironmentVariable(GenerationVariable);
        return new CrashMachine(boot, string.IsNullOrEmpty(generation) ? null : generation);
    }

    /// <summary>Asks the kernel who crashed. Nothing in the answer comes from the process.</summary>
    internal CrashReport? ReadPeer(BorrowedFd socket) => ReadPeerOverride is { } read ? read(socket) : CrashReporter.ReadPeer(socket, (report, info, _) =>
    {
        report.GenerationId = GenerationId;
        if ((info.Mask & PidFdInfoMask.CgroupId) != 0) report.Component = FindComponent(CgroupRoot, info.CgroupId) ?? CrashReport.UnknownComponent;
    });

    /// <summary>Finds the component whose processes are in a cgroup.</summary>
    /// <param name="root">Where the cgroups are mounted.</param>
    /// <param name="id">The id of the group: the inode number of its folder.</param>
    internal static string? FindComponent(string root, ulong id)
    {
        // System moves the group of a service that ends slowly, so a search can miss it once.
        string? group = FindGroup(root, id) ?? FindGroup(root, id);
        return group is null ? null : CrashReporter.ParseComponent("0::" + group);
    }

    private static string? FindGroup(string root, ulong id)
    {
        var waiting = new Stack<string>(["/melody-last", "/melody"]);
        for (int i = 0; i < MaxGroups && waiting.TryPop(out string? group); i++)
        {
            string path = root + group;
            if (LinuxFs.Statx(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), StatxAtFlags.SymlinkNoFollow, StatxMask.Ino, out StatxBuffer stat).IsError) continue;
            if (stat.Inode == id) return group;
            try
            {
                foreach (string child in Directory.EnumerateDirectories(path)) waiting.Push($"{group}/{Path.GetFileName(child)}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The group has just ended.
            }
        }

        return null;
    }

    private static (Stream, DateTimeOffset) OpenRegularFile(OwnedFd file)
    {
        using FdLease lease = file.Borrow();
        LinuxFs.Statx(lease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.Type | StatxMask.MTime, out StatxBuffer stat).ThrowIfError("read the time of a crash file");

        // Anything else could block forever.
        if (!stat.IsRegularFile) throw new InvalidDataException("It is not a regular file.");
        var time = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(stat.ModifyTime.Seconds, 0, DateTimeOffset.MaxValue.ToUnixTimeSeconds())).AddTicks(stat.ModifyTime.Nanoseconds / 100);
        int copy = (int)LinuxIO.Fcntl(lease.Fd, FcntlCommand.DupFdCloExec).ThrowIfError("fcntl");
        var stream = new FileStream(new SafeFileHandle(copy, ownsHandle: true), FileAccess.Read, bufferSize: 0);
        try
        {
            // The sender may have read it before.
            stream.Position = 0;
            return (stream, time);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }
}
