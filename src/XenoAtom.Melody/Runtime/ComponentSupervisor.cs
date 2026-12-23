// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using Stopwatch = System.Diagnostics.Stopwatch;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Process;
using XenoAtom.Linux.Security;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Runtime;

/// <summary>
/// Strict environment allowlist builder that never inherits parent process environment variables
/// and explicitly blocks dynamic loader and CLR injection variables (<c>LD_PRELOAD</c>,
/// <c>DOTNET_STARTUP_HOOKS</c>, <c>CORECLR_PROFILER</c>, <c>COMPlus_*</c>, etc.).
/// </summary>
public static class EnvironmentAllowlist
{
    /// <summary>
    /// Determines whether an environment variable name is explicitly forbidden for spawned components.
    /// </summary>
    /// <param name="name">The environment variable name.</param>
    /// <returns><see langword="true"/> if forbidden; otherwise <see langword="false"/>.</returns>
    public static bool IsForbidden(string name)
    {
        return name is not ("DOTNET_ROOT" or "PATH" or "HOME" or "TMPDIR" or "LANG" or "LC_ALL" or "TERM" or
            "DOTNET_CLI_HOME" or "NUGET_PACKAGES" or "NUGET_SCRATCH" or "NUGET_CERT_REVOCATION_MODE" or "DOTNET_CLI_TELEMETRY_OPTOUT" or
            "DOTNET_SKIP_FIRST_TIME_EXPERIENCE" or "DOTNET_NOLOGO" or "DOTNET_EnableWriteXorExecute" or
            "DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER" or "MSBUILDDISABLENODEREUSE" or
            "DOTNET_EnableCrashReportOnly" or "DOTNET_CrashReportRootPath" or "DOTNET_CrashReportTimeoutSeconds" or
            "MELODY_GENERATION" or "MELODY_COMPONENT" or SystemLink.EnvironmentVariable or LogServiceWriter.SocketEnvironmentVariable or "MELODY_BOOT_MODE" or
            BootTarget.TargetVariable or BootTarget.DiskVariable or BootTarget.ReasonVariable or
            "MELODY_BOOT_ID"); // A component sees no /proc/sys, where the id of the boot is.
    }

    /// <summary>
    /// Builds a clean <c>KEY=VALUE</c> environment vector strictly from an explicit allowlist,
    /// rejecting forbidden variables, NUL characters, and <c>=</c> inside keys.
    /// </summary>
    /// <param name="entries">Explicitly allowed environment key/value pairs.</param>
    /// <returns>Sorted <c>KEY=VALUE</c> environment vector.</returns>
    /// <exception cref="UnauthorizedAccessException">Thrown when a forbidden environment variable is supplied.</exception>
    /// <exception cref="ArgumentException">Thrown when a key or value contains NUL or invalid syntax.</exception>
    public static IReadOnlyList<string> Build(IReadOnlyDictionary<string, string> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var result = new List<string>(entries.Count);
        foreach (KeyValuePair<string, string> pair in entries.OrderBy(static k => k.Key, StringComparer.Ordinal))
        {
            string key = pair.Key;
            string value = pair.Value ?? string.Empty;

            if (string.IsNullOrWhiteSpace(key) || key.Contains('=') || key.Contains('\0') || value.Contains('\0'))
            {
                throw new ArgumentException($"Invalid environment entry '{key}'.", nameof(entries));
            }

            if (IsForbidden(key) || (key == "DOTNET_EnableWriteXorExecute" && value != "1"))
            {
                throw new UnauthorizedAccessException($"Forbidden environment variable '{key}' cannot be passed to a supervised component.");
            }

            result.Add($"{key}={value}");
        }

        result.Add("DOTNET_EnableDiagnostics=0");
        if (!entries.ContainsKey("DOTNET_EnableWriteXorExecute")) result.Add("DOTNET_EnableWriteXorExecute=1");
        result.Sort(StringComparer.Ordinal);
        return result;
    }
}

/// <summary>
/// Builds audited classic BPF seccomp profiles for Melody components.
/// </summary>
/// <remarks>
/// The confined profile denies by name what an application has no use for: kernel and system administration, mounts,
/// namespaces, access to other processes, key rings and <c>io_uring</c>. The kernel checks most of these operations again,
/// but a denied syscall cannot reach them at all. Every other syscall of the pinned Linux tables was reviewed and is allowed:
/// a test fails when the tables contain one that is in neither group.
/// </remarks>
public static class SeccompProfiles
{
    /// <summary>
    /// The newest syscall classified by the confined profile. The kernel adds syscalls in increasing order, with the same number
    /// on every architecture, so what follows is unknown to this profile and is reported as not implemented.
    /// </summary>
    internal const LinuxSyscallId NewestClassifiedSyscall = LinuxSyscallId.Fchroot;

    /// <summary>The syscalls that the confined profile denies on every architecture.</summary>
    internal static ReadOnlySpan<LinuxSyscallId> DeniedSyscalls =>
    [
        // Rings: their operations are not seen by seccomp.
        LinuxSyscallId.IoUringSetup,
        LinuxSyscallId.IoUringEnter,
        LinuxSyscallId.IoUringRegister,

        // Kernel code: modules, kexec, eBPF.
        LinuxSyscallId.InitModule,
        LinuxSyscallId.FinitModule,
        LinuxSyscallId.DeleteModule,
        LinuxSyscallId.KexecLoad,
        LinuxSyscallId.KexecFileLoad,
        LinuxSyscallId.Bpf,

        // Mounts and root directory.
        LinuxSyscallId.Mount,
        LinuxSyscallId.Umount2,
        LinuxSyscallId.PivotRoot,
        LinuxSyscallId.Chroot,
        LinuxSyscallId.Fchroot,
        LinuxSyscallId.FsOpen,
        LinuxSyscallId.FsConfig,
        LinuxSyscallId.FsMount,
        LinuxSyscallId.FsPick,
        LinuxSyscallId.MoveMount,
        LinuxSyscallId.OpenTree,
        LinuxSyscallId.OpenTreeAttr,
        LinuxSyscallId.MountSetAttr,

        // Namespaces, credentials and execution domain. The flags of clone are filtered separately.
        LinuxSyscallId.Unshare,
        LinuxSyscallId.SetNs,
        LinuxSyscallId.ListNs,
        LinuxSyscallId.CapSet,
        LinuxSyscallId.LsmSetSelfAttr,
        LinuxSyscallId.Personality,

        // Other processes, and the memory faults of this one.
        LinuxSyscallId.Ptrace,
        LinuxSyscallId.ProcessVmReadV,
        LinuxSyscallId.ProcessVmWriteV,
        LinuxSyscallId.ProcessMadvise,
        LinuxSyscallId.ProcessMRelease,
        LinuxSyscallId.PidFdGetFd,
        LinuxSyscallId.Kcmp,
        LinuxSyscallId.MovePages,
        LinuxSyscallId.MigratePages,
        LinuxSyscallId.PerfEventOpen,
        LinuxSyscallId.UserFaultFd,

        // Key rings are not isolated by a namespace.
        LinuxSyscallId.AddKey,
        LinuxSyscallId.RequestKey,
        LinuxSyscallId.KeyCtl,

        // Files opened without a path, and events of a whole mount.
        LinuxSyscallId.OpenByHandleAt,
        LinuxSyscallId.FanotifyInit,

        // System administration.
        LinuxSyscallId.Reboot,
        LinuxSyscallId.SwapOn,
        LinuxSyscallId.SwapOff,
        LinuxSyscallId.QuotaCtl,
        LinuxSyscallId.QuotaCtlFd,
        LinuxSyscallId.Acct,
        LinuxSyscallId.Syslog,
        LinuxSyscallId.VHangup,
        LinuxSyscallId.SetHostName,
        LinuxSyscallId.SetDomainName,
        LinuxSyscallId.SetTimeOfDay,
        LinuxSyscallId.ClockSetTime,
    ];

    /// <summary>The syscalls that the confined profile also denies on x86-64, the only architecture that has them.</summary>
    internal static ReadOnlySpan<LinuxSyscallId> DeniedX64Syscalls =>
    [
        LinuxSyscallId.Iopl,
        LinuxSyscallId.IoPerm,
        LinuxSyscallId.ModifyLdt,
    ];

    /// <summary>
    /// Builds the confined seccomp BPF filter for <see cref="IsolationProfile.App"/> and
    /// <see cref="IsolationProfile.BuildWorker"/> components targeting <paramref name="architecture"/>.
    /// </summary>
    /// <remarks>
    /// A denied syscall fails with <c>EPERM</c>. <c>clone3</c>, and any syscall newer than the pinned tables, fail with <c>ENOSYS</c>.
    /// </remarks>
    /// <param name="architecture">Target 64-bit Linux architecture.</param>
    /// <returns>An immutable compiled <see cref="SeccompFilter"/>.</returns>
    public static SeccompFilter BuildConfinedProfile(LinuxArchitecture architecture) => Build(architecture, [], [], []);

    /// <summary>
    /// Builds the profile of a service: the confined one, with the system calls of its kernel rights, without changes to input devices that
    /// it may only read, and with sockets only for what the sandbox controls. Landlock knows the ports of TCP and UDP. Every other protocol
    /// could receive without a granted port, or reach what no other part of the sandbox restricts, such as a virtual machine host over vsock.
    /// </summary>
    /// <param name="architecture">The architecture of the machine.</param>
    /// <param name="rights">The rights of the service.</param>
    /// <param name="development">What development opens in addition, or <see langword="null"/> for a normal start.</param>
    internal static SeccompFilter BuildServiceProfile(LinuxArchitecture architecture, ServiceRights rights, DevelopmentLaunch? development = null)
    {
        // Without a bound port, listen opens a random one, and Landlock does not see it. During development, .NET listens on a Unix socket for the
        // profilers, and the filter cannot see the difference.
        ReadOnlySpan<LinuxSyscallId> denied = rights.Network is { Listen.Length: > 0 } || development is not null ? [] : [LinuxSyscallId.Listen];
        LinuxSyscallId[] allowed = [.. rights.Kernel.SelectMany(static right => KernelRights.Get(right).Syscalls)];

        const ushort Load = 0x20, JumpIfEqual = 0x15, And = 0x54, Return = 0x06;
        const uint Family = 16, Type = 24, Protocol = 32, Level = 24, Option = 32; // The low words of the arguments. The kernel only uses these too.
        uint denial = Seccomp.ReturnErrno(LinuxError.OperationNotPermitted);
        const uint Allow = (uint)SeccompReturn.Allow;
        uint socket = (uint)SyscallNumbers.GetNumber(LinuxSyscallId.Socket, architecture);
        uint socketPair = (uint)SyscallNumbers.GetNumber(LinuxSyscallId.SocketPair, architecture);
        uint setSocketOption = (uint)SyscallNumbers.GetNumber(LinuxSyscallId.SetSockOpt, architecture);

        // Unix sockets reach nobody: the view has no socket files of others, and Landlock restricts the abstract names.
        ReadOnlySpan<SockFilter> onlyUnix =
        [
            SockFilter.Stmt(Load, Family),
            SockFilter.Jump(JumpIfEqual, 1 /* AF_UNIX */, 0, 1),
            SockFilter.Stmt(Return, Allow),
            SockFilter.Stmt(Return, denial),
        ];
        // For Hot Reload in a service without network. TCP reaches only the empty network of the service.
        ReadOnlySpan<SockFilter> onlyUnixAndTcp =
        [
            SockFilter.Stmt(Load, Family),
            SockFilter.Jump(JumpIfEqual, 1 /* AF_UNIX */, 8, 0),
            SockFilter.Jump(JumpIfEqual, 2 /* AF_INET */, 1, 0),
            SockFilter.Jump(JumpIfEqual, 10 /* AF_INET6 */, 0, 7),
            SockFilter.Stmt(Load, Type),
            SockFilter.Stmt(And, 0xF),
            SockFilter.Jump(JumpIfEqual, 1 /* SOCK_STREAM */, 0, 4),
            SockFilter.Stmt(Load, Protocol),
            SockFilter.Jump(JumpIfEqual, 0, 1, 0),
            SockFilter.Jump(JumpIfEqual, 6 /* IPPROTO_TCP */, 0, 1),
            SockFilter.Stmt(Return, Allow),
            SockFilter.Stmt(Return, denial),
        ];
        ReadOnlySpan<SockFilter> network =
        [
            SockFilter.Stmt(Load, Family),
            SockFilter.Jump(JumpIfEqual, 1 /* AF_UNIX */, 15, 0),
            SockFilter.Jump(JumpIfEqual, 2 /* AF_INET */, 5, 0),
            SockFilter.Jump(JumpIfEqual, 10 /* AF_INET6 */, 4, 0),
            SockFilter.Jump(JumpIfEqual, 16 /* AF_NETLINK */, 0, 2),
            SockFilter.Stmt(Load, Protocol),
            SockFilter.Jump(JumpIfEqual, 0 /* NETLINK_ROUTE, which lists the addresses */, 10, 0),
            SockFilter.Stmt(Return, denial),
            SockFilter.Stmt(Load, Type), // TCP and UDP. Others, such as MPTCP and SMC, are not TCP for Landlock.
            SockFilter.Stmt(And, 0xF),
            SockFilter.Jump(JumpIfEqual, 1 /* SOCK_STREAM */, 0, 3),
            SockFilter.Stmt(Load, Protocol),
            SockFilter.Jump(JumpIfEqual, 0, 4, 0),
            SockFilter.Jump(JumpIfEqual, 6 /* IPPROTO_TCP */, 3, 4),
            SockFilter.Jump(JumpIfEqual, 2 /* SOCK_DGRAM */, 0, 3),
            SockFilter.Stmt(Load, Protocol),
            SockFilter.Jump(JumpIfEqual, 0, 0, 2),
            SockFilter.Stmt(Return, Allow),
            SockFilter.Stmt(Return, denial),
            SockFilter.Jump(JumpIfEqual, 17 /* IPPROTO_UDP */, 0, 1),
            SockFilter.Stmt(Return, Allow),
            SockFilter.Stmt(Return, denial),
        ];

        // The last close of a socket waits until the peer has all data, for as long as SO_LINGER says, also when the socket does not block.
        // A service can make this the close of System: it sends the socket over its control connection and closes its own. TCP_ULP turns
        // TCP into a protocol that waits by itself, such as SMC.
        // The error is the one for an option that does not exist: .NET sets a linger of 0 before it resets a connection, and after EPERM it
        // would never close the descriptor.
        uint noOption = Seccomp.ReturnErrno(LinuxError.ProtocolNotAvailable);
        ReadOnlySpan<SockFilter> options =
        [
            SockFilter.Stmt(Load, Level),
            SockFilter.Jump(JumpIfEqual, 1 /* SOL_SOCKET */, 0, 2),
            SockFilter.Stmt(Load, Option),
            SockFilter.Jump(JumpIfEqual, 13 /* SO_LINGER */, 4, 3),
            SockFilter.Jump(JumpIfEqual, 6 /* SOL_TCP */, 0, 2),
            SockFilter.Stmt(Load, Option),
            SockFilter.Jump(JumpIfEqual, 31 /* TCP_ULP */, 1, 0),
            SockFilter.Stmt(Return, Allow),
            SockFilter.Stmt(Return, noOption),
        ];

        // The input drivers do not ask how a device was opened: with read access alone, a service could keep all input to itself, or give a
        // key another meaning for everybody. What changes a device has the direction "write" in its number. Allowed is only what concerns
        // the open file itself: its end, which events it gets, and their clock.
        uint ioctl = (uint)SyscallNumbers.GetNumber(LinuxSyscallId.Ioctl, architecture);
        const uint Command = 24, WriteToInput = 0x4000_4500 /* 'E' */, WriteToJoystick = 0x4000_6A00 /* 'j' */;
        ReadOnlySpan<SockFilter> readOnlyInput =
        [
            SockFilter.Stmt(Load, Command),
            SockFilter.Stmt(And, 0x4000_FF00),
            SockFilter.Jump(JumpIfEqual, WriteToInput, 1, 0),
            SockFilter.Jump(JumpIfEqual, WriteToJoystick, 6, 5),
            SockFilter.Stmt(Load, Command),
            SockFilter.Stmt(And, 0xFF),
            SockFilter.Jump(JumpIfEqual, 0x91 /* EVIOCREVOKE */, 2, 0),
            SockFilter.Jump(JumpIfEqual, 0x93 /* EVIOCSMASK */, 1, 0),
            SockFilter.Jump(JumpIfEqual, 0xA0 /* EVIOCSCLOCKID */, 0, 1),
            SockFilter.Stmt(Return, Allow),
            SockFilter.Stmt(Return, denial),
        ];
        // Every class whose drivers do not know the difference is always to write, so this is only about input.
        ReadOnlySpan<SockFilter> devices = Array.Exists(rights.Devices, static device => !device.ReadWrite) ? [SockFilter.Jump(JumpIfEqual, ioctl, 0, (byte)readOnlyInput.Length), .. readOnlyInput] : [];

        ReadOnlySpan<SockFilter> sockets = rights.Network is not null ? network : development is { HotReload: not null } ? onlyUnixAndTcp : onlyUnix;
        return Build(architecture, allowed, denied,
        [
            SockFilter.Jump(JumpIfEqual, socket, 0, (byte)sockets.Length),
            .. sockets,
            SockFilter.Jump(JumpIfEqual, socketPair, 0, (byte)onlyUnix.Length),
            .. onlyUnix,
            SockFilter.Jump(JumpIfEqual, setSocketOption, 0, (byte)options.Length),
            .. options,
            .. devices,
        ]);
    }

    // The checks start and end with the number of the system call in the accumulator.
    private static SeccompFilter Build(LinuxArchitecture architecture, ReadOnlySpan<LinuxSyscallId> allowedAgain, ReadOnlySpan<LinuxSyscallId> alsoDenied, ReadOnlySpan<SockFilter> checks)
    {
        var builder = new SeccompFilterBuilder(
            architecture,
            defaultAction: (uint)SeccompReturn.Allow,
            archMismatchAction: (uint)SeccompReturn.KillProcess);

        foreach (LinuxSyscallId syscall in DeniedSyscalls)
        {
            if (!allowedAgain.Contains(syscall)) builder.DenyWithErrno(syscall, LinuxError.OperationNotPermitted);
        }

        foreach (LinuxSyscallId syscall in alsoDenied)
        {
            builder.DenyWithErrno(syscall, LinuxError.OperationNotPermitted);
        }

        if (architecture == LinuxArchitecture.X64)
        {
            foreach (LinuxSyscallId syscall in DeniedX64Syscalls)
            {
                builder.DenyWithErrno(syscall, LinuxError.OperationNotPermitted);
            }
        }

        // clone3 hides flags behind a pointer; require the inspectable legacy clone
        // path (libc falls back on ENOSYS) while retaining ordinary thread creation.
        builder.DenyWithErrno(LinuxSyscallId.Clone3, LinuxError.FunctionNotImplemented);

        uint newest = (uint)SyscallNumbers.GetNumber(NewestClassifiedSyscall, architecture);
        uint clone = (uint)SyscallNumbers.GetNumber(LinuxSyscallId.Clone, architecture);
        return builder.Build(
        [
            .. checks,
            SockFilter.Jump(0x25, newest, 0, 1), // nr > newest
            SockFilter.Stmt(0x06, Seccomp.ReturnErrno(LinuxError.FunctionNotImplemented)),
            SockFilter.Jump(0x15, clone, 0, 3),
            SockFilter.Stmt(0x20, 16), // low word of args[0]
            SockFilter.Jump(0x45, 0x7E020000, 0, 1), // CLONE_NEW* namespace flags
            SockFilter.Stmt(0x06, Seccomp.ReturnErrno(LinuxError.OperationNotPermitted)),
        ]);
    }
}

/// <summary>
/// Manages Linux cgroup v2 directories, resource limits (<c>memory.max</c>, <c>cpu.max</c>, <c>pids.max</c>),
/// and clean cgroup teardown (<c>cgroup.kill</c>).
/// </summary>
public sealed class CgroupManager
{
    /// <summary>Default cgroup v2 root hierarchy for Melody components.</summary>
    public const string DefaultCgroupRoot = "/sys/fs/cgroup/melody";

    /// <summary>
    /// The cgroup v2 root of the services that end after Stage 2, because they keep what it said last. When Stage 2 ends, PID 1 gives
    /// them a short time to end by themselves. It gives none to those beneath <see cref="DefaultCgroupRoot"/>.
    /// </summary>
    public const string LastCgroupRoot = "/sys/fs/cgroup/melody-last";

    private readonly string _rootPath;

    /// <summary>
    /// Initializes a new <see cref="CgroupManager"/> rooted at <paramref name="rootPath"/>.
    /// </summary>
    public CgroupManager(string rootPath = DefaultCgroupRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        _rootPath = rootPath;
    }

    /// <summary>Gets the cgroup v2 root path.</summary>
    public string RootPath => _rootPath;

    /// <summary>
    /// Creates a component cgroup directory, configures <c>memory.max</c>, <c>cpu.max</c>, and <c>pids.max</c>,
    /// and returns its directory path (and optional Linux directory FD for <c>CLONE_INTO_CGROUP</c>).
    /// </summary>
    /// <param name="cgroupName">The name, or two of them with a slash: the group is then one of a group of groups, which has no limits of its own.</param>
    /// <param name="quota">The limits.</param>
    /// <param name="cgroupFd">The directory of the group, on Linux.</param>
    /// <exception cref="ArgumentException">The name is not valid.</exception>
    public string CreateAndConfigureCgroup(string cgroupName, ResourceQuota quota, out OwnedFd? cgroupFd)
    {
        ArgumentNullException.ThrowIfNull(quota);
        string cgPath = GetCgroupPath(cgroupName);

        Directory.CreateDirectory(_rootPath);
        if (LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            WriteRequiredCgroupFile(Path.GetDirectoryName(Path.GetFullPath(_rootPath))!, "cgroup.subtree_control", "+memory +cpu +pids");
            WriteRequiredCgroupFile(_rootPath, "cgroup.subtree_control", "+memory +cpu +pids");
        }
        if (cgroupName.IndexOf('/') is var slash and > 0)
        {
            string parent = Path.Combine(_rootPath, cgroupName[..slash]);
            Directory.CreateDirectory(parent);
            if (LinuxRuntimeInfo.IsSupportedLinuxTarget) WriteRequiredCgroupFile(parent, "cgroup.subtree_control", "+memory +cpu +pids");
        }
        Directory.CreateDirectory(cgPath);

        cgroupFd = null;
        try
        {
            WriteRequiredCgroupFile(cgPath, "memory.max", quota.MemoryBytes.ToString(CultureInfo.InvariantCulture));
            // cpu.max uses "$MAX $PERIOD" in microseconds (100000us = 100ms period).
            long cpuQuotaUs = Math.Max(1000L, (long)quota.CpuQuotaPercent * 1000L);
            WriteRequiredCgroupFile(cgPath, "cpu.max", $"{cpuQuotaUs.ToString(CultureInfo.InvariantCulture)} 100000");
            WriteRequiredCgroupFile(cgPath, "pids.max", quota.MaxPids.ToString(CultureInfo.InvariantCulture));

            if (LinuxRuntimeInfo.IsSupportedLinuxTarget)
            {
                OpenHow how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec,
                    resolve: ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks);
                var openRes = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(cgPath), in how);
                cgroupFd = openRes.ThrowIfError("open cgroup");
            }

            return cgPath;
        }
        catch
        {
            cgroupFd?.Dispose();
            cgroupFd = null;
            try { Directory.Delete(cgPath); } catch (IOException) { }
            throw;
        }
    }

    /// <summary>Gets the path of a group, which does not have to exist.</summary>
    /// <exception cref="ArgumentException">The name is not valid.</exception>
    internal string GetCgroupPath(string cgroupName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cgroupName);
        string[] names = cgroupName.Split('/');
        if (names.Length > 2 || !Array.TrueForAll(names, ComponentManifest.IsValidLogicalName)) throw new ArgumentException($"Invalid cgroup name '{cgroupName}'.", nameof(cgroupName));
        return Path.Combine([_rootPath, .. names]);
    }

    /// <summary>Counts the processes that the kernel has killed because their group had reached its memory limit.</summary>
    /// <param name="cgroupPath">The path of the group.</param>
    /// <returns>The count since the group was created. It is 0 when nothing is known.</returns>
    internal static long CountMemoryKills(string? cgroupPath)
    {
        try
        {
            foreach (string line in File.ReadLines($"{cgroupPath}/memory.events"))
            {
                if (line.StartsWith("oom_kill ", StringComparison.Ordinal)) return long.Parse(line.AsSpan("oom_kill ".Length), CultureInfo.InvariantCulture);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
        return 0;
    }

    /// <summary>Removes the group of a process that did not start. A failure is not reported, because it would hide the reason: PID 1 removes what is left.</summary>
    internal void RemoveAfterFailedLaunch(string cgroupPath)
    {
        try
        {
            KillAndRemoveCgroup(cgroupPath, TimeSpan.FromSeconds(1));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
        }
    }

    private static void WriteRequiredCgroupFile(string path, string name, string content)
    {
        using var stream = new FileStream(Path.Combine(path, name), FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.Write(Encoding.ASCII.GetBytes(content));
    }

    /// <summary>
    /// Kills the processes of every component cgroup beneath <see cref="RootPath"/> and removes the cgroups.
    /// PID 1 calls it when Stage 2 is gone: the kernel ended the components Stage 2 supervised, but not the processes they started.
    /// </summary>
    /// <param name="drainTimeout">One drain budget shared by the whole sweep (default five seconds).</param>
    /// <exception cref="ArgumentOutOfRangeException">The drain timeout is negative.</exception>
    /// <exception cref="AggregateException">One or more groups could not be killed, drained or removed. All siblings were attempted.</exception>
    /// <exception cref="IOException">The root cannot be enumerated.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the root was denied.</exception>
    public void KillAndRemoveAllCgroups(TimeSpan? drainTimeout = null)
    {
        TimeSpan timeout = drainTimeout ?? TimeSpan.FromSeconds(5);
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero, nameof(drainTimeout));
        string[] groups;
        try
        {
            groups = Directory.GetDirectories(_rootPath, "*", new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false,
            });
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }

        // Send every kill before waiting for even one group. A blocked task must not keep
        // unrelated apps alive or multiply PID 1's restart delay by the number of groups.
        var pending = new List<string>(groups.Length);
        List<Exception>? failures = null;
        foreach (string path in groups)
        {
            try
            {
                WriteRequiredCgroupFile(path, "cgroup.kill", "1");
                pending.Add(path);
            }
            catch (DirectoryNotFoundException) { } // Already removed.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                (failures ??= []).Add(ex);
            }
        }

        long start = Stopwatch.GetTimestamp();
        foreach (string path in pending)
        {
            try
            {
                DrainAndRemove(path, start, timeout);
            }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
            {
                (failures ??= []).Add(ex);
            }
        }

        if (failures is not null) throw new AggregateException("Incomplete component cgroup cleanup.", failures);
    }

    /// <summary>Waits until no process is left beneath <see cref="RootPath"/>. It kills none and removes no cgroup.</summary>
    /// <param name="timeout">How long to wait. Zero only checks.</param>
    /// <returns><see langword="false"/> if processes are left. Without a root there are none.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is negative.</exception>
    /// <exception cref="IOException">The state of the root cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the root was denied.</exception>
    public bool WaitUntilEmpty(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
        try
        {
            return WaitUntilEmpty(_rootPath, Stopwatch.GetTimestamp(), timeout);
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
    }

    /// <summary>
    /// Kills all processes inside <paramref name="cgroupPath"/> via <c>cgroup.kill</c>,
    /// waits briefly for the cgroup to drain, and removes the empty cgroup directory.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The drain timeout is negative.</exception>
    /// <exception cref="TimeoutException">The cgroup is still populated at the deadline.</exception>
    /// <exception cref="IOException">A required cgroup operation failed.</exception>
    /// <exception cref="UnauthorizedAccessException">Access was denied or the path is outside the configured root.</exception>
    public void KillAndRemoveCgroup(string cgroupPath, TimeSpan? drainTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(cgroupPath)) return;

        TimeSpan timeout = drainTimeout ?? TimeSpan.FromSeconds(5);
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero, nameof(drainTimeout));
        KillCgroup(cgroupPath, path => DrainAndRemove(path, Stopwatch.GetTimestamp(), timeout));
    }

    /// <summary>Kills all processes of a group and waits until they are gone. The group stays, with everything that still counts for it, such as memory that somebody else holds.</summary>
    /// <param name="cgroupPath">The path of the group, which does not have to exist.</param>
    /// <param name="timeout">How long to wait. With zero, this only kills.</param>
    /// <exception cref="TimeoutException">Processes are left after this time.</exception>
    /// <exception cref="IOException">A required cgroup operation failed.</exception>
    /// <exception cref="UnauthorizedAccessException">Access was denied or the path is outside the configured root.</exception>
    internal void KillCgroup(string cgroupPath, TimeSpan timeout) => KillCgroup(cgroupPath, path =>
    {
        if (timeout > TimeSpan.Zero && !WaitUntilEmpty(path, Stopwatch.GetTimestamp(), timeout)) throw CreateStillPopulated(path);
    });

    private void KillCgroup(string cgroupPath, Action<string> then)
    {
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cgroupPath));
        string rootPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_rootPath)) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(rootPrefix, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Cgroup cleanup must remain beneath its configured root.");

        try
        {
            WriteRequiredCgroupFile(fullPath, "cgroup.kill", "1");
            then(fullPath);
        }
        catch (DirectoryNotFoundException) { } // Already removed.
    }

    // "populated" covers the subtree.
    private static bool WaitUntilEmpty(string path, long start, TimeSpan timeout)
    {
        string eventsPath = Path.Combine(path, "cgroup.events");
        double pause = 1; // Killed processes are usually gone after a few milliseconds.
        while (!File.ReadAllText(eventsPath).Contains("populated 0", StringComparison.Ordinal))
        {
            TimeSpan remaining = timeout - Stopwatch.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero) return false;
            Thread.Sleep((int)Math.Clamp(remaining.TotalMilliseconds, 1, pause));
            pause = Math.Min(pause * 2, 20);
        }

        return true;
    }

    private static TimeoutException CreateStillPopulated(string path) => new($"Cgroup '{path}' is still populated after cgroup.kill.");

    private static void DrainAndRemove(string path, long start, TimeSpan timeout)
    {
        if (!WaitUntilEmpty(path, start, timeout)) throw CreateStillPopulated(path);

        // cgroup.kill and "populated" cover the subtree. rmdir must still proceed leaves first;
        // never recursively unlink the kernel's control files.
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
        };
        foreach (string nested in Directory.EnumerateDirectories(path, "*", options).OrderByDescending(static p => p.Length))
            Directory.Delete(nested);
        Directory.Delete(path);
    }
}

/// <summary>
/// Options for launching a supervised component via <see cref="ComponentSupervisor"/>.
/// </summary>
public sealed class ComponentLaunchSpec
{
    /// <summary>Gets or sets the approved <see cref="CapabilityGrant"/> for the component.</summary>
    public required CapabilityGrant Grant { get; init; }

    internal bool IsConfined => Grant.Profile != IsolationProfile.System || Grant.RequireLandlock;

    /// <summary>Gets or sets the executable path (for example <c>/usr/dotnet/dotnet</c>).</summary>
    public required string ExecutablePath { get; init; }

    /// <summary>Gets or sets the argument vector (<c>argv</c>, starting with <c>argv[0]</c>).</summary>
    public required IReadOnlyList<string> Arguments { get; init; }

    /// <summary>Gets or sets the explicit allowlisted environment variables.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Gets or sets optional runtime paths. With the directories of <see cref="Grant"/>, they are all that a confined component can
    /// see. Files are readable and, outside procfs, sysfs and device paths, executable. <c>/dev/null</c> is also writable, <c>/proc</c> is
    /// an instance with only the processes of the component, and <c>/sys/fs/cgroup</c> is its own cgroup.
    /// The last two paths are reserved: specify them here, not as directory grants. At the same path rights add up,
    /// but a grant with <see cref="ResolvedDirectoryGrant.NoCrossMount"/> excludes submounts.
    /// </summary>
    public IReadOnlyList<string> ReadOnlyRuntimePaths { get; init; } = ["/usr/dotnet", MelodySharedFrameworkInfo.PersistentSharedFrameworksRoot, .. RuntimeDependencies];

    internal static IReadOnlyList<string> RuntimeDependencies { get; } =
    [
        "/usr/lib",
        "/lib",
        "/etc",
        "/usr/share/icu",
        "/proc",
        "/sys/devices/system/cpu",
        "/sys/fs/cgroup",
        "/dev/null",
        "/dev/zero",
        "/dev/urandom",
    ];

    /// <summary>Gets or sets the target unprivileged UID (default 65534 for confined profiles).</summary>
    public uint Uid { get; init; } = 65534;

    /// <summary>Gets or sets the target unprivileged GID (default 65534 for confined profiles).</summary>
    public uint Gid { get; init; } = 65534;

    /// <summary>Gets or sets an optional working directory. A confined component must see it: name a granted path or one beneath it.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Gets or sets optional extra FD mappings passed into the child.</summary>
    public IReadOnlyList<FdMapping> ExtraFdMappings { get; init; } = [];

    /// <summary>
    /// Gets or sets whether the component keeps running when its supervisor ends or disposes its handle. It must then end by itself, and
    /// its cgroup must be one that PID 1 empties: <see cref="CgroupManager.LastCgroupRoot"/>.
    /// </summary>
    public bool OutlivesParent { get; init; }
}

/// <summary>
/// Live handle to a supervised component process managed by <see cref="ComponentSupervisor"/>.
/// </summary>
/// <remarks>
/// The component runs as long as its pidfd is open: disposing this handle, losing the last reference to it, or the end of the
/// supervisor process for any reason makes the kernel kill the component, except with <see cref="ComponentLaunchSpec.OutlivesParent"/>.
/// </remarks>
public sealed class SupervisedProcess : IDisposable
{
    private readonly OwnedFd? _pidFd;
    private readonly CgroupManager? _cgroupManager;
    private OwnedFd? _reportFolder;
    private int _disposed;
    private int _aborted;

    /// <summary>
    /// Initializes a new <see cref="SupervisedProcess"/>.
    /// </summary>
    public SupervisedProcess(
        string componentId,
        string generationId,
        int pid,
        OwnedFd? pidFd,
        string? cgroupPath,
        CgroupManager? cgroupManager)
    {
        ComponentId = componentId;
        GenerationId = generationId;
        Pid = pid;
        _pidFd = pidFd;
        CgroupPath = cgroupPath;
        _cgroupManager = cgroupManager;
    }

    /// <summary>Gets the component identifier.</summary>
    public string ComponentId { get; }

    /// <summary>Gets the generation identifier.</summary>
    public string GenerationId { get; }

    /// <summary>Gets the spawned Linux PID.</summary>
    public int Pid { get; }

    /// <summary>Gets the optional cgroup v2 path created for this component.</summary>
    public string? CgroupPath { get; }

    /// <summary>Gets the lifetime pidfd, if available. Ownership stays with this process handle. Only borrow it for short
    /// operations: a lease delays the close. Never dispose, detach, duplicate or forward this descriptor.</summary>
    public OwnedFd? PidFdHandle => _pidFd;

    /// <summary>
    /// Checks without blocking whether the process has exited. The status stays available until this handle is disposed.
    /// </summary>
    /// <param name="status">How the process ended, when this method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> when the process has exited.</returns>
    /// <exception cref="LinuxException">The kernel cannot report the state of the process.</exception>
    /// <exception cref="ObjectDisposedException">This handle was disposed.</exception>
    public bool TryPollExit(out ProcessExitStatus status)
    {
        status = default;
        if (_pidFd is null || !LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return false;
        }

        using FdLease lease = _pidFd.Borrow();
        ProcessExitStatus? exited = PidFd.WaitForExit(lease.Fd, TimeSpan.Zero).ThrowIfError("wait for component exit");
        status = exited.GetValueOrDefault();
        return exited.HasValue;
    }

    /// <summary>Waits until the process has exited.</summary>
    /// <param name="timeout">How long.</param>
    /// <returns><see langword="false"/> when it still runs after this time.</returns>
    /// <exception cref="LinuxException">The kernel cannot report the state of the process.</exception>
    /// <exception cref="ObjectDisposedException">This handle was disposed.</exception>
    internal bool WaitForExit(TimeSpan timeout)
    {
        if (_pidFd is null || !LinuxRuntimeInfo.IsSupportedLinuxTarget) return false;
        using FdLease lease = _pidFd.Borrow();
        return PidFd.WaitForExit(lease.Fd, timeout).ThrowIfError("wait for component exit").HasValue;
    }

    /// <summary>The time between the two <c>SIGABRT</c> of <see cref="Abort"/>.</summary>
    internal static readonly TimeSpan AbortInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Ends a process that hangs, so that a crash report tells where. It sends <c>SIGABRT</c>, and a second one after
    /// <see cref="AbortInterval"/>: .NET catches the first one and restores the default action, but a process that hangs goes on.
    /// This returns at once and never throws. The process can end at any time, also before the second signal. Only the first call does something.
    /// </summary>
    /// <remarks>
    /// The signals go through the pidfd, so they never reach another process that got the same id. Do not dispose this handle before the
    /// process has ended: the second signal could no longer be sent.
    /// </remarks>
    public void Abort()
    {
        if (Interlocked.Exchange(ref _aborted, 1) == 0 && SendAbort()) _ = AbortAgainAsync();
    }

    private async Task AbortAgainAsync()
    {
        await Task.Delay(AbortInterval).ConfigureAwait(false);
        SendAbort();
    }

    private bool SendAbort()
    {
        const int SigAbrt = 6;
        // The lease is short: while it is open, a disposal does not end the process.
        if (_pidFd is null || !LinuxRuntimeInfo.IsSupportedLinuxTarget || !_pidFd.TryBorrow(out FdLease lease)) return false;
        using (lease) return PidFd.SendSignal(lease.Fd, SigAbrt).IsSuccess;
    }

    /// <summary>Gets <see cref="CgroupManager.CountMemoryKills"/> from before the start.</summary>
    internal long MemoryKillsBefore { get; init; }

    /// <summary>Gets whether the kernel has killed a process of the group since the start, because the group had reached its memory limit. Otherwise nobody could tell this from another <c>SIGKILL</c>.</summary>
    internal bool HasUsedAllMemory() => CgroupManager.CountMemoryKills(CgroupPath) > MemoryKillsBefore;

    /// <summary>Gets the way into the sandbox, or <see langword="null"/> for every process that was started normally. This object owns it.</summary>
    internal SandboxAccess? SandboxAccess { get; init; }

    /// <summary>Sets the folder into which .NET writes a report when the process crashes. This object owns it.</summary>
    internal OwnedFd? ReportFolder { init => _reportFolder = value; }

    /// <summary>Gives the folder of <see cref="ReportFolder"/> to the caller, who can read it after the end of the process too. It is only there once.</summary>
    /// <returns>The folder, or <see langword="null"/> when there is none.</returns>
    internal OwnedFd? TakeReportFolder() => Interlocked.Exchange(ref _reportFolder, null);

    /// <summary>
    /// Kills all processes of the group at once, also those that the component has started. This does not wait, and the group stays for the next start.
    /// </summary>
    /// <exception cref="IOException">The group cannot be used.</exception>
    /// <exception cref="UnauthorizedAccessException">The group cannot be changed.</exception>
    internal void KillGroup()
    {
        if (CgroupPath is not null) _cgroupManager?.KillCgroup(CgroupPath, TimeSpan.Zero);
    }

    /// <summary>Kills all processes of the group and removes it. This waits until they are gone.</summary>
    /// <param name="timeout">How long to wait.</param>
    /// <exception cref="TimeoutException">Processes are left after this time.</exception>
    /// <exception cref="IOException">The group cannot be used.</exception>
    /// <exception cref="UnauthorizedAccessException">The group cannot be changed.</exception>
    internal void KillAndRemoveGroup(TimeSpan timeout)
    {
        if (CgroupPath is not null) _cgroupManager?.KillAndRemoveCgroup(CgroupPath, timeout);
    }

    /// <summary>
    /// Requests a graceful stop, escalates to <c>SIGKILL</c> and waits up to three more seconds for reaping.
    /// Always attempts to kill and remove the component cgroup, including descendants.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The grace period is negative.</exception>
    /// <exception cref="TimeoutException">The process or its cgroup failed to drain.</exception>
    /// <exception cref="LinuxException">Signaling or waiting failed.</exception>
    /// <exception cref="IOException">Cgroup cleanup failed.</exception>
    /// <exception cref="UnauthorizedAccessException">Cgroup cleanup was denied.</exception>
    /// <exception cref="ObjectDisposedException">This handle was disposed.</exception>
    public void StopAndReap(TimeSpan? gracefulTimeout = null)
    {
        TimeSpan timeout = gracefulTimeout ?? TimeSpan.FromSeconds(5);
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero, nameof(gracefulTimeout));

        try
        {
            if (_pidFd is not null && LinuxRuntimeInfo.IsSupportedLinuxTarget)
            {
                using FdLease lease = _pidFd.Borrow();
                var term = PidFd.SendSignal(lease.Fd, 15);
                if (term.IsError || !PidFd.WaitForReap(lease.Fd, timeout).TryGetValue(out bool reaped) || !reaped)
                    ComponentSupervisor.KillAndWait(lease.Fd);
            }
        }
        finally
        {
            if (CgroupPath is not null)
                _cgroupManager?.KillAndRemoveCgroup(CgroupPath, TimeSpan.FromSeconds(3));
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        TakeReportFolder()?.Dispose();
        SandboxAccess?.Dispose();
        _pidFd?.Dispose();
    }
}

/// <summary>
/// Launches and supervises Melody components via <see cref="LinuxSpawn"/> with strict environment allowlisting,
/// cgroup v2 resource limits, a mount namespace of its own, fail-closed Landlock confinement, seccomp filtering, a lifetime bound to the pidfd,
/// and clean cgroup teardown.
/// </summary>
public sealed partial class ComponentSupervisor
{
    /// <summary>
    /// The minimum Landlock ABI version required to launch a confined component: the first one with every right that its ruleset
    /// restricts. The kernel shipped by Melody has a newer one, so an older kernel is an error and not a reason to restrict less.
    /// </summary>
    public const int RequiredLandlockAbi = 10;

    /// <summary>
    /// Clone flags of the processes Melody starts: the kernel kills each when its supervisor closes the pidfd or ends, even by a
    /// crash, and reaps it. Only <see cref="ComponentLaunchSpec.OutlivesParent"/> leaves out the kill. <c>PR_SET_PDEATHSIG</c> cannot do this: it follows the thread that spawned the child, and the .NET
    /// thread pool retires its threads. <c>no_new_privs</c> is set from the start, so no process Melody starts can gain privileges.
    /// </summary>
    internal const CloneFlags SupervisedCloneFlags =
        CloneFlags.PidFd | CloneFlags.ClearSigHand | CloneFlags.AutoReap | CloneFlags.PidFdAutoKill | CloneFlags.NoNewPrivs;

    private readonly CgroupManager _cgroupManager;
    private readonly Func<int> _landlockAbiProber;

    /// <summary>
    /// Initializes a new <see cref="ComponentSupervisor"/>.
    /// </summary>
    /// <param name="cgroupManager">Optional custom cgroup manager.</param>
    /// <param name="landlockAbiProber">Optional override for probing Landlock ABI version (used in tests).</param>
    public ComponentSupervisor(CgroupManager? cgroupManager = null, Func<int>? landlockAbiProber = null)
    {
        _cgroupManager = cgroupManager ?? new CgroupManager();
        _landlockAbiProber = landlockAbiProber ?? ProbeLandlockAbi;
    }

    /// <summary>
    /// Constructs a validated <see cref="SpawnOptions"/> for <paramref name="spec"/> without executing <c>clone3</c>,
    /// enforcing environment allowlisting, a fail-closed check of the Landlock ABI, seccomp profile attachment,
    /// and resource limits.
    /// </summary>
    /// <param name="spec">Component launch specification.</param>
    /// <param name="architecture">Target Linux CPU architecture for seccomp BPF generation.</param>
    /// <param name="cgroupFd">Optional cgroup v2 directory FD.</param>
    /// <param name="landlockRulesetFd">Optional Landlock ruleset FD.</param>
    /// <param name="mountNamespaceFd">Mount namespace FD with the files of the component, required when it is confined.</param>
    /// <returns>The configured <see cref="SpawnOptions"/>.</returns>
    /// <exception cref="PlatformNotSupportedException">The kernel does not support <see cref="RequiredLandlockAbi"/> and the component is confined (fail-closed).</exception>
    /// <exception cref="InvalidOperationException">A required confinement descriptor is missing.</exception>
    /// <exception cref="UnauthorizedAccessException">A confined component requests root credentials or a forbidden environment variable.</exception>
    public SpawnOptions BuildSpawnOptions(
        ComponentLaunchSpec spec,
        LinuxArchitecture architecture,
        BorrowedFd? cgroupFd = null,
        BorrowedFd? landlockRulesetFd = null,
        BorrowedFd? mountNamespaceFd = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(spec.Grant);
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.ExecutablePath);
        ArgumentNullException.ThrowIfNull(spec.Arguments);
        if (spec.IsConfined) ThrowIfLandlockUnsupported(spec.Grant.ComponentId);

        var envDict = new Dictionary<string, string>(spec.Environment, StringComparer.Ordinal)
        {
            ["MELODY_GENERATION"] = spec.Grant.GenerationId,
            ["MELODY_COMPONENT"] = spec.Grant.ComponentId,
        };

        return BuildSpawnOptionsCore(spec, architecture, cgroupFd ?? BorrowedFd.Invalid, landlockRulesetFd ?? BorrowedFd.Invalid,
            mountNamespaceFd ?? BorrowedFd.Invalid, envDict, spec.ExtraFdMappings);
    }

    // All launchers use the same confinement.
    internal static SpawnOptions BuildSpawnOptionsCore(
        ComponentLaunchSpec spec, LinuxArchitecture architecture, BorrowedFd groupFd, BorrowedFd rulesetFd,
        BorrowedFd namespaceFd, IReadOnlyDictionary<string, string> environment, IReadOnlyList<FdMapping> fdMappings)
    {
        SpawnFlags flags = SpawnFlags.CloseOtherFds | SpawnFlags.ResetSignals;
        CloneFlags cloneFlags = SupervisedCloneFlags;
        if (spec.OutlivesParent) cloneFlags &= ~CloneFlags.PidFdAutoKill;

        if (spec.IsConfined)
        {
            if (!rulesetFd.IsValid || !groupFd.IsValid || !namespaceFd.IsValid)
                throw new InvalidOperationException("Confined components require a Landlock ruleset, cgroup placement and a mount namespace.");
            if (spec.Uid == 0 || spec.Gid == 0)
                throw new UnauthorizedAccessException("Confined components must use an unprivileged UID and GID.");

            flags |= SpawnFlags.DropCapabilities | SpawnFlags.SetUidGid | SpawnFlags.DropSupplementaryGroups;
            cloneFlags |= CloneFlags.NewIpc | CloneFlags.NewUts;
            // Never inherit the host network, including for loopback-only components.
            cloneFlags |= CloneFlags.NewNet;
        }

        if (groupFd.IsValid)
        {
            cloneFlags |= CloneFlags.IntoCgroup;
        }

        var rlimits = new List<RLimitEntry>
        {
            new(RLimitResource.NoFile, (ulong)spec.Grant.Quota.MaxOpenFiles, (ulong)spec.Grant.Quota.MaxOpenFiles),
            new(RLimitResource.Core, CoreDumpFiles.MaxBytes, CoreDumpFiles.MaxBytes), // Without a limit above 0, the kernel writes no file.
        };

        SeccompFilter? seccomp = spec.IsConfined ? SeccompProfiles.BuildConfinedProfile(architecture) : null;

        return new SpawnOptions
        {
            ExecutablePath = spec.ExecutablePath,
            Arguments = spec.Arguments,
            Environment = EnvironmentAllowlist.Build(environment),
            Flags = flags,
            CloneFlags = cloneFlags,
            CgroupFd = groupFd,
            LandlockRulesetFd = rulesetFd,
            MountNamespaceFd = namespaceFd,
            WorkingDirectory = spec.WorkingDirectory,
            Uid = spec.Uid,
            Gid = spec.Gid,
            KeepCapabilitiesMask = 0,
            FdMappings = fdMappings,
            RLimits = rlimits,
            SeccompFilter = seccomp,
        };
    }

    // Used even after a status ioctl failed. POLLHUP needs no ioctl and confirms the tool is gone.
    internal static void KillAndWait(BorrowedFd pidFd)
    {
        var kill = PidFd.SendSignal(pidFd, 9);
        if (kill.IsError && kill.Error != LinuxError.NoSuchProcess)
            throw new LinuxException(kill.Error, "kill supervised child");

        if (!PidFd.WaitForReap(pidFd, TimeSpan.FromSeconds(3)).ThrowIfError("wait after SIGKILL"))
            throw new TimeoutException("Supervised child was not reaped within three seconds of SIGKILL.");
    }

    internal static void FinishChild(SpawnResult? child, bool reaped)
    {
        using (child)
        {
            if (!reaped && child?.PidFd is { } pidFd)
            {
                using var lease = pidFd.Borrow();
                KillAndWait(lease.Fd);
            }
        }
    }

    /// <summary>Describes why <paramref name="result"/> failed, naming the kernel requirement when the kernel rejects the clone flags.</summary>
    internal static string DescribeSpawnFailure(SpawnResult result) =>
        result is { FailedStage: SpawnStage.Clone3, Error: var error } && error == LinuxError.InvalidArgument
            ? $"{result.FailedStage}: {error} (CLONE_AUTOREAP, CLONE_NNP and CLONE_PIDFD_AUTOKILL require Linux 7.1 or later)"
            : $"{result.FailedStage}: {result.Error}";

    internal static IReadOnlyList<FdMapping> EnsureStandardFdMappings(
        IReadOnlyList<FdMapping> existingMappings,
        BorrowedFd nullDeviceFd)
    {
        if (!nullDeviceFd.IsValid)
        {
            return existingMappings;
        }

        bool has0 = false, has1 = false, has2 = false;
        foreach (FdMapping mapping in existingMappings)
        {
            if (mapping.TargetFd == 0) has0 = true;
            else if (mapping.TargetFd == 1) has1 = true;
            else if (mapping.TargetFd == 2) has2 = true;
        }

        if (has0 && has1 && has2)
        {
            return existingMappings;
        }

        var combined = new List<FdMapping>(existingMappings.Count + 3);
        if (!has0) combined.Add(new FdMapping(nullDeviceFd, 0, KeepCloExec: false));
        if (!has1) combined.Add(new FdMapping(nullDeviceFd, 1, KeepCloExec: false));
        if (!has2) combined.Add(new FdMapping(nullDeviceFd, 2, KeepCloExec: false));
        combined.AddRange(existingMappings);
        return combined;
    }

    /// <summary>
    /// Launches a supervised component on Linux with an allowlisted environment.
    /// Confined components require cgroup v2 limits, a private file view, Landlock and seccomp. Stage 2 keeps the system view.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="spec"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A path is relative or would include a reserved system view.</exception>
    /// <exception cref="PlatformNotSupportedException">The platform or kernel cannot support the requested launch.</exception>
    /// <exception cref="LinuxException">A granted directory could not be opened or kernel setup or spawn failed.</exception>
    /// <exception cref="IOException">Cgroup setup failed or a nested runtime link changed during setup.</exception>
    /// <exception cref="UnauthorizedAccessException">Credentials, environment or filesystem access were refused.</exception>
    public SupervisedProcess Launch(ComponentLaunchSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            throw new PlatformNotSupportedException("Launching Linux processes requires a supported 64-bit Linux host.");
        }

        bool isConfined = spec.IsConfined;
        string cgroupName = $"{spec.Grant.ComponentId}-{Guid.NewGuid().ToString("N")[..8]}";
        string? cgroupPath = null;
        OwnedFd? cgroupFd = null;
        ComponentFileView? files = null;
        OwnedFd? devNullFd = null;
        SpawnResult? child = null;

        try
        {
            if (isConfined)
            {
                ThrowIfLandlockUnsupported(spec.Grant.ComponentId);
            }

            try
            {
                cgroupPath = _cgroupManager.CreateAndConfigureCgroup(cgroupName, spec.Grant.Quota, out cgroupFd);
            }
            catch (IOException) when (!isConfined)
            {
                // System component may start before cgroup subtree delegation is available.
            }

            using FdPin? cgPin = cgroupFd?.Pin();
            if (isConfined)
            {
                if (cgPin is null) throw new InvalidOperationException("Confined components require cgroup v2 placement.");
                files = ComponentFileView.Create(spec, cgPin.Fd);
            }

            bool needsStdNull = false;
            for (int stdFd = 0; stdFd <= 2; stdFd++)
            {
                if (!spec.ExtraFdMappings.Any(m => m.TargetFd == stdFd))
                {
                    needsStdNull = true;
                    break;
                }
            }

            if (needsStdNull)
            {
                devNullFd = OpenNullDevice();
            }

            using FdPin? llPin = files?.LandlockRuleset.Pin();
            using FdPin? namespacePin = files?.MountNamespace.Pin();
            using FdPin? nullPin = devNullFd?.Pin();

            SpawnOptions spawnOpts = BuildSpawnOptions(
                spec,
                LinuxRuntimeInfo.CurrentArchitecture,
                cgroupFd: cgPin is not null ? cgPin.Fd : BorrowedFd.Invalid,
                landlockRulesetFd: llPin is not null ? llPin.Fd : BorrowedFd.Invalid,
                mountNamespaceFd: namespacePin?.Fd);

            if (nullPin is not null)
            {
                spawnOpts.FdMappings = EnsureStandardFdMappings(spawnOpts.FdMappings, nullPin.Fd);
            }

            child = SpawnOrThrow(spawnOpts);
            return new SupervisedProcess(
                spec.Grant.ComponentId,
                spec.Grant.GenerationId,
                child.Pid,
                child.PidFd,
                cgroupPath,
                _cgroupManager);
        }
        catch
        {
            child?.Dispose();
            if (cgroupPath is not null) _cgroupManager.RemoveAfterFailedLaunch(cgroupPath);
            throw;
        }
        finally
        {
            // The new handle owns only the pidfd.
            files?.Dispose();
            cgroupFd?.Dispose();
            devNullFd?.Dispose();
        }
    }

    // CoreCLR PAL_InitializeCoreCLR fails with 0x8007FF07 if standard FDs 0/1/2 are closed.
    // Bind any unmapped standard descriptor to /dev/null rather than leaving it EBADF.
    private static OwnedFd OpenNullDevice()
    {
        var how = OpenHow.Create(OpenFlags.ReadWrite | OpenFlags.CloExec, resolve: ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks);
        return LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/dev/null"u8, in how).ThrowIfError("open /dev/null for standard FDs");
    }

    private static SpawnResult SpawnOrThrow(SpawnOptions options)
    {
        SpawnResult child = LinuxSpawn.Spawn(options);
        if (child.IsSuccess) return child;
        child.Dispose();
        throw new LinuxException(child.Error, $"xenolinux_spawn failed at stage {DescribeSpawnFailure(child)}");
    }

    internal ComponentFileView CreateFileView(ComponentLaunchSpec spec, BorrowedFd cgroupFd)
    {
        ThrowIfLandlockUnsupported(spec.Grant.ComponentId);
        return ComponentFileView.Create(spec, cgroupFd);
    }

    /// <summary>
    /// Translates Melody <see cref="DirectoryRights"/> into corresponding Linux <see cref="LandlockAccessFs"/> flags.
    /// </summary>
    public static LandlockAccessFs MapDirectoryRightsToLandlock(DirectoryRights rights)
    {
        LandlockAccessFs access = LandlockAccessFs.None;
        if ((rights & DirectoryRights.Read) != 0)
        {
            access |= LandlockAccessFs.ReadFile;
        }

        if ((rights & DirectoryRights.List) != 0)
        {
            access |= LandlockAccessFs.ReadDir;
        }

        if ((rights & DirectoryRights.Execute) != 0)
        {
            access |= LandlockAccessFs.Execute;
        }

        if ((rights & DirectoryRights.Write) != 0)
        {
            access |= LandlockAccessFs.WriteFile | LandlockAccessFs.Truncate;
        }

        if ((rights & DirectoryRights.Create) != 0)
        {
            access |= LandlockAccessFs.MakeReg | LandlockAccessFs.MakeDir | LandlockAccessFs.Refer;
        }

        if ((rights & DirectoryRights.Delete) != 0)
        {
            access |= LandlockAccessFs.RemoveFile | LandlockAccessFs.RemoveDir;
        }

        return access;
    }

    private void ThrowIfLandlockUnsupported(string componentId)
    {
        int abi = _landlockAbiProber();
        if (abi < RequiredLandlockAbi)
        {
            throw new PlatformNotSupportedException(
                $"Component '{componentId}' requires Landlock ABI v{RequiredLandlockAbi} (fail-closed), but kernel reported ABI {abi}.");
        }
    }

    private static int ProbeLandlockAbi() =>
        Landlock.ProbeAbiVersion().TryGetValue(out int abi) ? abi : 0;
}
