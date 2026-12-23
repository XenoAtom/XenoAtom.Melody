using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Linux.Security;

namespace XenoAtom.Melody.Linux;

/// <summary>
/// Snapshot of Linux kernel UAPI features probed at runtime.
/// </summary>
public readonly record struct KernelFeatures
{
    /// <summary>Gets the kernel release string reported by <c>uname(2)</c>, if available.</summary>
    public string KernelRelease { get; init; }

    /// <summary>Gets the OS memory page size in bytes.</summary>
    public int PageSize { get; init; }

    /// <summary>Gets a value indicating whether <c>openat2(2)</c> is implemented by the kernel.</summary>
    public bool OpenAt2Supported { get; init; }

    /// <summary>Gets a value indicating whether <c>clone3(2)</c> is implemented by the kernel.</summary>
    public bool Clone3Supported { get; init; }

    /// <summary>Gets a value indicating whether <c>pidfd_open(2)</c> is implemented by the kernel.</summary>
    public bool PidFdSupported { get; init; }

    /// <summary>
    /// Gets a value indicating whether <c>clone3(2)</c> implements <see cref="CloneFlags.AutoReap"/>,
    /// <see cref="CloneFlags.NoNewPrivs"/> and <see cref="CloneFlags.PidFdAutoKill"/> (Linux 7.1).
    /// </summary>
    public bool PidFdAutoKillSupported { get; init; }

    /// <summary>Gets a value indicating whether <c>open_tree(2)</c> implements <see cref="OpenTreeFlags.Namespace"/> (Linux 7.0).</summary>
    public bool OpenTreeNamespaceSupported { get; init; }

    /// <summary>Gets a value indicating whether <c>close_range(2)</c> is implemented by the kernel.</summary>
    public bool CloseRangeSupported { get; init; }

    /// <summary>Gets a value indicating whether <c>epoll_pwait2(2)</c> is implemented by the kernel.</summary>
    public bool EpollPWait2Supported { get; init; }

    /// <summary>Gets a value indicating whether <c>memfd_create(2)</c> supports <c>MFD_NOEXEC_SEAL</c>.</summary>
    public bool MemFdNoExecSealSupported { get; init; }

    /// <summary>Gets a value indicating whether <c>io_uring_setup(2)</c> is available and permitted.</summary>
    public bool IoUringSupported { get; init; }

    /// <summary>Gets the <see cref="IoUringFeatures"/> flags reported when <see cref="IoUringSupported"/> is <see langword="true"/>.</summary>
    public IoUringFeatures IoUringFeatures { get; init; }

    /// <summary>Gets the active Landlock ABI version (0 if Landlock is disabled or unavailable; 11 on Linux 7.3).</summary>
    public int LandlockAbiVersion { get; init; }

    /// <summary>Gets a value indicating whether <c>seccomp(2)</c> filter mode is supported.</summary>
    public bool SeccompSupported { get; init; }
}

/// <summary>
/// Non-destructive runtime feature probing for Linux 6.12+ kernel capabilities.
/// </summary>
public static unsafe class KernelFeatureProbe
{
    /// <summary>
    /// Probes the running Linux kernel for required and optional Melody UAPI features without mutating process state.
    /// </summary>
    /// <returns>A <see cref="KernelFeatures"/> snapshot describing available kernel facilities.</returns>
    public static KernelFeatures Probe()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return new KernelFeatures
            {
                KernelRelease = string.Empty,
                PageSize = LinuxRuntimeInfo.PageSize,
            };
        }

        string release = LinuxProcess.Uname().TryGetValue(out var uts) ? uts.Release : string.Empty;

        // Probe openat2 with invalid dirfd (-1) and size 0: returns EINVAL/EBADF if implemented, ENOSYS if missing.
        nint openAt2Raw = LinuxSyscall.Syscall4(LinuxSyscallId.OpenAt2, -1, 0, 0, 0);
        bool openAt2 = !IsEnosys(openAt2Raw);

        // Probe clone3 with NULL args and size 0: returns EINVAL if implemented, ENOSYS if missing.
        nint clone3Raw = LinuxSyscall.Syscall2(LinuxSyscallId.Clone3, 0, 0);
        bool clone3 = !IsEnosys(clone3Raw);

        // Probe pidfd_open with invalid flags: returns EINVAL if implemented, ENOSYS if missing.
        nint pidfdRaw = LinuxSyscall.Syscall2(LinuxSyscallId.PidFdOpen, -1, unchecked((nint)0xFFFFFFFF));
        bool pidfd = !IsEnosys(pidfdRaw);

        // Probe the clone3 flags with a pidfd address that is never writable: the kernel checks the flags first (EINVAL when
        // it does not know them), then fails to store the pidfd (EFAULT) before a child can run.
        var cloneArgs = new CloneArgs
        {
            Flags = (ulong)(CloneFlags.PidFd | CloneFlags.ClearSigHand | CloneFlags.AutoReap | CloneFlags.NoNewPrivs | CloneFlags.PidFdAutoKill),
            PidFd = ulong.MaxValue,
        };
        nint autoKillRaw = LinuxSyscall.Syscall2(LinuxSyscallId.Clone3, (nint)(&cloneArgs), sizeof(CloneArgs));
        bool pidfdAutoKill = LinuxError.TryGetError(autoKillRaw, out var autoKillError) && autoKillError == LinuxError.BadAddress;

        // Probe OPEN_TREE_NAMESPACE with an invalid FD: the kernel checks the flags first (EINVAL when it does not know them),
        // then the privileges and the FD.
        var openTreeError = LinuxFs.OpenTree(BorrowedFd.Invalid, [], OpenTreeFlags.Namespace | OpenTreeFlags.EmptyPath | OpenTreeFlags.CloExec).Error;
        bool openTreeNamespace = openTreeError == LinuxError.BadFileDescriptor || openTreeError == LinuxError.OperationNotPermitted;

        // Probe close_range with invalid range (first > last): returns EINVAL without closing anything.
        nint closeRangeRaw = LinuxSyscall.Syscall3(LinuxSyscallId.CloseRange, 10, 5, 0);
        bool closeRange = !IsEnosys(closeRangeRaw);

        // Probe epoll_pwait2 with invalid epfd (-1): returns EBADF/EINVAL if implemented, ENOSYS if missing.
        nint epollPWait2Raw = LinuxSyscall.Syscall6(LinuxSyscallId.EpollPWait2, -1, 0, 0, 0, 0, 8);
        bool epollPWait2 = !IsEnosys(epollPWait2Raw);

        // Probe memfd_create with MFD_NOEXEC_SEAL
        bool memfdNoExecSeal = false;
        var memfdRes = MemFd.Create("melody-probe"u8, MemFdFlags.CloExec | MemFdFlags.AllowSealing | MemFdFlags.NoExecSeal);
        if (memfdRes.TryGetValue(out var probedMemFd))
        {
            memfdNoExecSeal = true;
            probedMemFd.Dispose();
        }

        // Probe Landlock ABI version
        int landlockAbi = Landlock.ProbeAbiVersion().TryGetValue(out int abi) ? abi : 0;

        // Probe seccomp via SECCOMP_GET_ACTION_AVAIL (op = 2) for SECCOMP_RET_ALLOW
        uint allowAction = (uint)SeccompReturn.Allow;
        nint seccompRaw = LinuxSyscall.Syscall3(LinuxSyscallId.Seccomp, 2, 0, (nint)(&allowAction));
        bool seccomp = !IsEnosys(seccompRaw) && !LinuxError.TryGetError(seccompRaw, out _);

        // Probe io_uring with a minimal 2-entry ring and immediately close it
        bool ioUringSupported = false;
        IoUringFeatures ioUringFeatures = default;
        var uringParams = new IoUringParams();
        var uringSetup = IoUring.SetupRaw(2, ref uringParams);
        if (uringSetup.TryGetValue(out var uringFd))
        {
            ioUringSupported = true;
            ioUringFeatures = (IoUringFeatures)uringParams.Features;
            uringFd.Dispose();
        }

        return new KernelFeatures
        {
            KernelRelease = release,
            PageSize = LinuxRuntimeInfo.PageSize,
            OpenAt2Supported = openAt2,
            Clone3Supported = clone3,
            PidFdSupported = pidfd,
            PidFdAutoKillSupported = pidfdAutoKill,
            OpenTreeNamespaceSupported = openTreeNamespace,
            CloseRangeSupported = closeRange,
            EpollPWait2Supported = epollPWait2,
            MemFdNoExecSealSupported = memfdNoExecSeal,
            IoUringSupported = ioUringSupported,
            IoUringFeatures = ioUringFeatures,
            LandlockAbiVersion = landlockAbi,
            SeccompSupported = seccomp,
        };
    }

    private static bool IsEnosys(nint rawResult) =>
        LinuxError.TryGetError(rawResult, out var err) && err == LinuxError.FunctionNotImplemented;
}
