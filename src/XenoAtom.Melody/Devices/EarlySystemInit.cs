// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Devices;

/// <summary>
/// Result of mounting a single kernel virtual filesystem or storage target during Stage 1 boot.
/// </summary>
/// <param name="TargetPath">Mountpoint path (for example <c>/proc</c> or <c>/tmp</c>).</param>
/// <param name="FileSystemType">Linux filesystem type (for example <c>proc</c>, <c>tmpfs</c>, <c>cgroup2</c>).</param>
/// <param name="Succeeded">Whether the mount succeeded or was already mounted.</param>
/// <param name="Error">The Linux error if mounting failed.</param>
public sealed record MountStepResult(
    string TargetPath,
    string FileSystemType,
    bool Succeeded,
    LinuxError Error);

/// <summary>
/// Complete early-boot diagnostic report produced by <see cref="EarlySystemInit.Initialize"/>.
/// </summary>
public sealed class EarlySystemInitReport
{
    /// <summary>Gets or sets the per-mountpoint results.</summary>
    public required IReadOnlyList<MountStepResult> Mounts { get; init; }

    /// <summary>Gets or sets the probed Linux kernel UAPI features.</summary>
    public required KernelFeatures KernelFeatures { get; init; }

    /// <summary>Gets or sets a value indicating whether the UTC RTC wall clock appeared plausible.</summary>
    public bool ClockPlausible { get; init; }

    /// <summary>Gets or sets the observed UTC timestamp during initialization.</summary>
    public DateTimeOffset ObservedUtcTime { get; init; }

    /// <summary>Gets or sets a value indicating whether kernel <c>getrandom(2)</c> entropy initialization succeeded.</summary>
    public bool EntropyReady { get; init; }

    /// <summary>Gets or sets a value indicating whether loopback (<c>lo</c>) was brought up via <c>RtNetlink</c>.</summary>
    public bool LoopbackUp { get; init; }

    /// <summary>Gets or sets non-fatal warnings encountered during early initialization.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Gets a value indicating whether the kernel has what the confinement of untrusted apps requires: Landlock (<see cref="ComponentSupervisor.RequiredLandlockAbi"/>), seccomp, <c>openat2</c>, mount namespaces created from a tree and lifetimes bound to a pidfd.</summary>
    public bool StrictConfinementSupported =>
        KernelFeatures.LandlockAbiVersion >= ComponentSupervisor.RequiredLandlockAbi &&
        KernelFeatures.SeccompSupported &&
        KernelFeatures.OpenAt2Supported &&
        KernelFeatures.OpenTreeNamespaceSupported &&
        KernelFeatures.PidFdAutoKillSupported;
}

/// <summary>
/// Performs Stage 1 Linux kernel filesystem mounting, kernel feature probing, UTC RTC sanity checking,
/// blocking <c>getrandom(2)</c> entropy readiness waiting, and loopback (<c>lo</c>) bring-up.
/// </summary>
public sealed class EarlySystemInit
{
    private readonly Dictionary<string, MountStepResult> _mounted = new(StringComparer.Ordinal);

    private static readonly DateTimeOffset MinPlausibleUtc = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset MaxPlausibleUtc = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Validates whether <paramref name="utcTime"/> falls within a plausible modern UTC wall-clock window
    /// without inventing or modifying wall time.
    /// </summary>
    public static bool IsClockPlausible(DateTimeOffset utcTime) =>
        utcTime >= MinPlausibleUtc && utcTime < MaxPlausibleUtc;

    /// <summary>
    /// Ensures <c>/proc</c> is mounted so Stage 1 PID 1 can read <c>/proc/cmdline</c> before full early init.
    /// </summary>
    /// <returns>The mount result for <c>/proc</c>, or a no-op success result on non-Linux hosts.</returns>
    public static MountStepResult EnsureProcMounted()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget || File.Exists("/proc/cmdline"))
        {
            return new MountStepResult("/proc", "proc", true, LinuxError.None);
        }

        MountAttrFlags hardenedVolatile = MountAttrFlags.NoDev | MountAttrFlags.NoSuid | MountAttrFlags.NoExec;
        return MountVirtualFs("/proc", "proc", hardenedVolatile);
    }

    /// <summary>Tells whether a file system is mounted on a directory, on a disk or in memory. Without one, it is a directory of the read-only image.</summary>
    internal static bool IsMountPoint(string path) =>
        LinuxFs.Statx(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), StatxAtFlags.None, StatxMask.BasicStats, out StatxBuffer stat).IsSuccess &&
        (stat.Attributes & StatxAttributes.MountRoot) != 0;

    /// <summary>
    /// Runs Stage 1 early system initialization: mounts <c>/proc</c>, <c>/sys</c>, <c>/dev</c>, <c>/dev/pts</c>,
    /// <c>/dev/shm</c>, <c>/run</c>, <c>/tmp</c> (<c>nodev,nosuid,noexec</c>), and cgroup v2 (<c>/sys/fs/cgroup</c>);
    /// probes kernel features; checks UTC clock sanity; waits for <c>getrandom(2)</c> entropy; and brings up <c>lo</c>.
    /// Another call on the same instance only repeats the mounts that failed.
    /// </summary>
    /// <param name="bringUpLoopback">Whether to bring up the loopback (<c>lo</c>) interface via <see cref="RtNetlink"/>.</param>
    /// <returns>An <see cref="EarlySystemInitReport"/> summarizing every step.</returns>
    public EarlySystemInitReport Initialize(bool bringUpLoopback)
    {
        var mounts = new List<MountStepResult>(8);
        var warnings = new List<string>();

        if (LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            MountAttrFlags hardenedVolatile = MountAttrFlags.NoDev | MountAttrFlags.NoSuid | MountAttrFlags.NoExec;

            // PID 1 already mounted procfs to read the kernel command line.
            mounts.Add(EnsureProcMounted());
            bool sysMounted = Mount("/sys", "sysfs", hardenedVolatile);
            // A child mounted before its parent would disappear below that parent on retry.
            if (Mount("/dev", "devtmpfs", MountAttrFlags.NoSuid | MountAttrFlags.NoExec))
            {
                Mount("/dev/pts", "devpts", MountAttrFlags.NoSuid | MountAttrFlags.NoExec);
                Mount("/dev/shm", "tmpfs", hardenedVolatile, "size=128m");
            }

            Mount("/run", "tmpfs", hardenedVolatile, "size=64m");
            Mount("/tmp", "tmpfs", hardenedVolatile, "size=256m");
            if (sysMounted) Mount("/sys/fs/cgroup", "cgroup2", hardenedVolatile);

            bool Mount(string path, string type, MountAttrFlags flags, string? size = null)
            {
                MountStepResult result = EnsureVirtualFs(path, type, flags, size);
                mounts.Add(result);
                return result.Succeeded;
            }

            foreach (MountStepResult m in mounts)
            {
                if (!m.Succeeded)
                {
                    warnings.Add($"Failed to mount {m.FileSystemType} on {m.TargetPath}: {m.Error}");
                }
            }

            if (warnings.Count == 0)
            {
                // Configure nodes and sticky directories only on the mounted filesystems.
                new DeviceNodePolicyApplier().EnsureBaseDevEnvironment("/dev");
            }
        }

        KernelFeatures features = KernelFeatureProbe.Probe();
        if (LinuxRuntimeInfo.IsSupportedLinuxTarget && features.LandlockAbiVersion < ComponentSupervisor.RequiredLandlockAbi)
        {
            warnings.Add($"Landlock ABI v{ComponentSupervisor.RequiredLandlockAbi} unavailable (reported ABI {features.LandlockAbiVersion}); untrusted apps will be blocked.");
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool clockOk = IsClockPlausible(now);
        if (!clockOk)
        {
            warnings.Add($"System UTC RTC time '{now:O}' is outside plausible range; deadlines still use monotonic clocks.");
        }

        bool entropyReady = WaitForKernelEntropy();
        if (LinuxRuntimeInfo.IsSupportedLinuxTarget && !entropyReady)
        {
            warnings.Add("Kernel getrandom(2) entropy pool readiness check failed.");
        }

        bool loopbackUp = false;
        if (bringUpLoopback && LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            LinuxResult loRes = RtNetlink.BringUpLoopback();
            loopbackUp = loRes.IsSuccess;
            if (!loopbackUp)
            {
                warnings.Add($"Failed to bring up loopback interface lo via rtnetlink: {loRes.Error}");
            }
        }

        return new EarlySystemInitReport
        {
            Mounts = mounts,
            KernelFeatures = features,
            ClockPlausible = clockOk,
            ObservedUtcTime = now,
            EntropyReady = entropyReady,
            LoopbackUp = loopbackUp,
            Warnings = warnings,
        };
    }

    internal MountStepResult EnsureVirtualFs(string path, string type, MountAttrFlags flags, string? size = null)
    {
        if (_mounted.TryGetValue(path, out var mounted)) return mounted;

        MountStepResult result = MountVirtualFs(path, type, flags, size);
        if (result.Succeeded) _mounted.Add(path, result);
        return result;
    }

    /// <summary>
    /// Mounts a single virtual filesystem via the Linux Mount API (<c>fsopen</c> / <c>fsconfig</c> / <c>fsmount</c> / <c>move_mount</c>).
    /// </summary>
    public static MountStepResult MountVirtualFs(
        string targetPath,
        string fsType,
        MountAttrFlags attrFlags,
        string? sizeOption = null)
    {
        try
        {
            Directory.CreateDirectory(targetPath);
        }
        catch (IOException)
        {
        }

        var fsOpenRes = LinuxFs.FsOpen(Encoding.UTF8.GetBytes(fsType), FsOpenFlags.CloExec);
        if (fsOpenRes.IsError)
        {
            return new MountStepResult(targetPath, fsType, false, fsOpenRes.Error);
        }

        using OwnedFd fsFd = fsOpenRes.Value;
        using FdLease fsLease = fsFd.Borrow();

        if (!string.IsNullOrEmpty(sizeOption))
        {
            int eq = sizeOption.IndexOf('=');
            if (eq > 0)
            {
                string key = sizeOption[..eq];
                string val = sizeOption[(eq + 1)..];
                var optionResult = LinuxFs.FsConfig(fsLease.Fd, FsConfigCommand.SetString, Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(val));
                if (optionResult.IsError) return FromMountResult(targetPath, fsType, optionResult);
            }
        }

        LinuxResult createRes = LinuxFs.FsConfig(fsLease.Fd, FsConfigCommand.CmdCreate, ReadOnlySpan<byte>.Empty);
        if (createRes.IsError)
        {
            return FromMountResult(targetPath, fsType, createRes);
        }

        var mntRes = LinuxFs.FsMount(fsLease.Fd, FsMountFlags.CloExec, attrFlags);
        if (mntRes.IsError)
        {
            return new MountStepResult(targetPath, fsType, false, mntRes.Error);
        }

        using OwnedFd mntFd = mntRes.Value;
        using FdLease mntLease = mntFd.Borrow();
        LinuxResult moveRes = LinuxFs.MoveMount(
            mntLease.Fd,
            ReadOnlySpan<byte>.Empty,
            BorrowedFd.AtFdCwd,
            Encoding.UTF8.GetBytes(targetPath),
            MoveMountFlags.FromEmptyPath);

        if (moveRes.IsError)
        {
            return FromMountResult(targetPath, fsType, moveRes);
        }

        return new MountStepResult(targetPath, fsType, true, LinuxError.None);
    }

    /// <summary>
    /// Mounts a persistent storage block device (for example <c>/dev/vda</c>) onto <paramref name="targetPath"/>
    /// using the Linux Mount API. Never auto-formats on failure.
    /// </summary>
    public static MountStepResult MountBlockDevice(
        string devicePath,
        string targetPath,
        string fsType = "ext4",
        MountAttrFlags attrFlags = MountAttrFlags.NoSuid | MountAttrFlags.NoDev)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        LinuxResult<OwnedFd> opened = OpenBlockDevice(devicePath, fsType, attrFlags, option: null);
        if (!opened.TryGetValue(out OwnedFd? mount)) return new MountStepResult(targetPath, fsType, false, opened.Error);
        using (mount)
        {
            try
            {
                Directory.CreateDirectory(targetPath);
            }
            catch (IOException)
            {
            }

            using FdLease lease = mount.Borrow();
            return FromMountResult(targetPath, fsType, LinuxFs.MoveMount(
                lease.Fd,
                ReadOnlySpan<byte>.Empty,
                BorrowedFd.AtFdCwd,
                Encoding.UTF8.GetBytes(targetPath),
                MoveMountFlags.FromEmptyPath));
        }
    }

    /// <summary>
    /// Mounts the filesystem of a block device without attaching it to a directory. Only who has the descriptor reaches it, through
    /// <c>/proc/self/fd</c>, and it is unmounted when the descriptor is closed or the process ends.
    /// </summary>
    /// <param name="devicePath">The device, such as <c>/dev/vda1</c>.</param>
    /// <param name="fsType">The name of the filesystem. Its driver is already loaded.</param>
    /// <param name="attrFlags">The attributes of the mount.</param>
    /// <param name="option">An option of the filesystem, as <c>name=value</c>, or <see langword="null"/>.</param>
    /// <returns>The descriptor of the mount, or the error of the kernel.</returns>
    /// <exception cref="ArgumentException">An argument is empty.</exception>
    public static LinuxResult<OwnedFd> OpenBlockDevice(string devicePath, string fsType, MountAttrFlags attrFlags, string? option)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(devicePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(fsType);
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) return LinuxError.OperationNotSupported;

        LinuxResult<OwnedFd> context = LinuxFs.FsOpen(Encoding.UTF8.GetBytes(fsType), FsOpenFlags.CloExec);
        if (!context.TryGetValue(out OwnedFd? filesystem)) return context.Error;
        using (filesystem)
        {
            using FdLease lease = filesystem.Borrow();
            LinuxResult result = LinuxFs.FsConfig(lease.Fd, FsConfigCommand.SetString, "source"u8, Encoding.UTF8.GetBytes(devicePath));
            if (result.IsSuccess && option?.Split('=', 2) is [var name, var value])
                result = LinuxFs.FsConfig(lease.Fd, FsConfigCommand.SetString, Encoding.UTF8.GetBytes(name), Encoding.UTF8.GetBytes(value));
            if (result.IsSuccess && (attrFlags & MountAttrFlags.ReadOnly) != 0) result = LinuxFs.FsConfig(lease.Fd, FsConfigCommand.SetFlag, "ro"u8, []);
            if (result.IsSuccess) result = LinuxFs.FsConfig(lease.Fd, FsConfigCommand.CmdCreate, []);
            return result.IsSuccess ? LinuxFs.FsMount(lease.Fd, FsMountFlags.CloExec, attrFlags) : result.Error;
        }
    }

    /// <summary>
    /// Bind-mounts an existing directory <paramref name="sourcePath"/> onto <paramref name="targetPath"/>
    /// using the Linux Mount API (<c>open_tree(OPEN_TREE_CLONE)</c> + optional <c>mount_setattr(RDONLY)</c> + <c>move_mount</c>).
    /// </summary>
    /// <param name="sourcePath">Existing source directory (for example <c>/dev</c>).</param>
    /// <param name="targetPath">Destination mountpoint directory (for example <c>/mnt/os/dev</c>).</param>
    /// <param name="readOnly">Whether to make the bind mount read-only.</param>
    /// <param name="recursive">Whether to include the filesystems mounted below <paramref name="sourcePath"/>.</param>
    /// <returns>The mount result.</returns>
    public static MountStepResult BindMount(
        string sourcePath,
        string targetPath,
        bool readOnly,
        bool recursive)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return new MountStepResult(targetPath, "bind", false, LinuxError.OperationNotSupported);
        }

        try
        {
            Directory.CreateDirectory(targetPath);
        }
        catch (IOException)
        {
        }

        var treeRes = LinuxFs.OpenTree(
            BorrowedFd.AtFdCwd,
            Encoding.UTF8.GetBytes(sourcePath),
            OpenTreeFlags.Clone | OpenTreeFlags.CloExec | (recursive ? OpenTreeFlags.Recursive : OpenTreeFlags.None));
        if (treeRes.IsError)
        {
            return new MountStepResult(targetPath, "bind", false, treeRes.Error);
        }

        using OwnedFd treeFd = treeRes.Value;
        using FdLease treeLease = treeFd.Borrow();

        if (readOnly)
        {
            var attr = new MountAttr
            {
                AttrSet = MountAttrFlags.ReadOnly | MountAttrFlags.NoSuid | MountAttrFlags.NoDev,
            };
            LinuxResult attrRes = LinuxFs.MountSetAttr(
                treeLease.Fd,
                ReadOnlySpan<byte>.Empty,
                (uint)(OpenTreeFlags.EmptyPath | (recursive ? OpenTreeFlags.Recursive : OpenTreeFlags.None)),
                in attr);
            if (attrRes.IsError)
            {
                return new MountStepResult(targetPath, "bind", false, attrRes.Error);
            }
        }

        LinuxResult moveRes = LinuxFs.MoveMount(
            treeLease.Fd,
            ReadOnlySpan<byte>.Empty,
            BorrowedFd.AtFdCwd,
            Encoding.UTF8.GetBytes(targetPath),
            MoveMountFlags.FromEmptyPath);

        return FromMountResult(targetPath, "bind", moveRes);
    }

    /// <summary>
    /// Waits for the Linux kernel CSPRNG to initialize via blocking <c>getrandom(2)</c>, retrying on <c>EINTR</c>.
    /// Never invents userspace seeds.
    /// </summary>
    public static bool WaitForKernelEntropy()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return true;
        }

        Span<byte> oneByte = stackalloc byte[1];
        for (int attempt = 0; attempt < 32; attempt++)
        {
            var res = LinuxProcess.GetRandom(oneByte, GetRandomFlags.None);
            if (res.IsSuccess && res.Value == 1)
            {
                return true;
            }

            if (res.Error == LinuxError.Interrupted)
            {
                continue;
            }

            return false;
        }

        return false;
    }

    // EBUSY is not evidence that the requested device, filesystem and mount
    // restrictions are already active. Never turn it into a successful mount.
    internal static MountStepResult FromMountResult(string target, string fsType, LinuxResult result) =>
        new(target, fsType, result.IsSuccess, result.IsSuccess ? LinuxError.None : result.Error);
}
