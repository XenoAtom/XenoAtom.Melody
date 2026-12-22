// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Process;
using XenoAtom.Linux.Security;
using XenoAtom.Melody.Capabilities;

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
            "MELODY_GENERATION" or "MELODY_COMPONENT" or "MELODY_READY_FD" or "MELODY_DEV_CHANNEL" or "MELODY_BOOT_MODE");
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
    public static SeccompFilter BuildConfinedProfile(LinuxArchitecture architecture)
    {
        var builder = new SeccompFilterBuilder(
            architecture,
            defaultAction: (uint)SeccompReturn.Allow,
            archMismatchAction: (uint)SeccompReturn.KillProcess);

        foreach (LinuxSyscallId syscall in DeniedSyscalls)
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

        var instructions = builder.Build().Instructions.ToArray().ToList();
        instructions.RemoveAt(instructions.Count - 1);
        uint newest = (uint)SyscallNumbers.GetNumber(NewestClassifiedSyscall, architecture);
        instructions.Add(SockFilter.Jump(0x25, newest, 0, 1)); // nr > newest
        instructions.Add(SockFilter.Stmt(0x06, Seccomp.ReturnErrno(LinuxError.FunctionNotImplemented)));
        instructions.Add(SockFilter.Jump(0x15, (uint)SyscallNumbers.GetNumber(LinuxSyscallId.Clone, architecture), 0, 3));
        instructions.Add(SockFilter.Stmt(0x20, 16)); // low word of args[0]
        instructions.Add(SockFilter.Jump(0x45, 0x7E020000, 0, 1)); // CLONE_NEW* namespace flags
        instructions.Add(SockFilter.Stmt(0x06, Seccomp.ReturnErrno(LinuxError.OperationNotPermitted)));
        instructions.Add(SockFilter.Stmt(0x06, (uint)SeccompReturn.Allow));
        return new SeccompFilter(instructions.ToArray());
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
    public string CreateAndConfigureCgroup(string cgroupName, ResourceQuota quota, out OwnedFd? cgroupFd)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cgroupName);
        ArgumentNullException.ThrowIfNull(quota);
        if (!ComponentManifest.IsValidLogicalName(cgroupName))
        {
            throw new ArgumentException($"Invalid cgroup name '{cgroupName}'.", nameof(cgroupName));
        }

        Directory.CreateDirectory(_rootPath);
        if (LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            WriteRequiredCgroupFile(Path.GetDirectoryName(Path.GetFullPath(_rootPath))!, "cgroup.subtree_control", "+memory +cpu +pids");
            WriteRequiredCgroupFile(_rootPath, "cgroup.subtree_control", "+memory +cpu +pids");
        }
        string cgPath = Path.Combine(_rootPath, cgroupName);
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

    private static void WriteRequiredCgroupFile(string path, string name, string content)
    {
        using var stream = new FileStream(Path.Combine(path, name), FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.Write(Encoding.ASCII.GetBytes(content));
    }

    /// <summary>
    /// Kills all processes inside <paramref name="cgroupPath"/> via <c>cgroup.kill</c>,
    /// waits briefly for the cgroup to drain, and removes the empty cgroup directory.
    /// </summary>
    public void KillAndRemoveCgroup(string cgroupPath, TimeSpan? drainTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(cgroupPath) || !Directory.Exists(cgroupPath))
        {
            return;
        }

        string fullPath = Path.GetFullPath(cgroupPath);
        string rootPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_rootPath)) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(rootPrefix, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Cgroup cleanup must remain beneath its configured root.");
        WriteRequiredCgroupFile(cgroupPath, "cgroup.kill", "1");

        TimeSpan timeout = drainTimeout ?? TimeSpan.FromSeconds(5);
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        string eventsPath = Path.Combine(cgroupPath, "cgroup.events");

        while (Environment.TickCount64 < deadline)
        {
            if (!File.Exists(eventsPath))
            {
                break;
            }

            try
            {
                string content = File.ReadAllText(eventsPath);
                if (content.Contains("populated 0", StringComparison.Ordinal))
                {
                    break;
                }
            }
            catch (IOException)
            {
                break;
            }

            Thread.Sleep(20);
        }

        try
        {
            Directory.Delete(cgroupPath, recursive: false);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

}

/// <summary>
/// Options for launching a supervised component via <see cref="ComponentSupervisor"/>.
/// </summary>
public sealed class ComponentLaunchSpec
{
    /// <summary>Gets or sets the approved <see cref="CapabilityGrant"/> for the component.</summary>
    public required CapabilityGrant Grant { get; init; }

    /// <summary>Gets or sets the executable path (for example <c>/usr/dotnet/dotnet</c>).</summary>
    public required string ExecutablePath { get; init; }

    /// <summary>Gets or sets the argument vector (<c>argv</c>, starting with <c>argv[0]</c>).</summary>
    public required IReadOnlyList<string> Arguments { get; init; }

    /// <summary>Gets or sets the explicit allowlisted environment variables.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    /// <summary>Gets or sets additional read-only runtime paths to allow in Landlock (for example <c>/usr/dotnet</c>, <c>/usr/lib</c>, <c>/lib</c>).</summary>
    public IReadOnlyList<string> ReadOnlyRuntimePaths { get; init; } =
    [
        "/usr/dotnet",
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

    /// <summary>Gets or sets an optional working directory path.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Gets or sets optional extra FD mappings passed into the child.</summary>
    public IReadOnlyList<FdMapping> ExtraFdMappings { get; init; } = [];
}

/// <summary>
/// Live handle to a supervised component process managed by <see cref="ComponentSupervisor"/>.
/// </summary>
public sealed class SupervisedProcess : IDisposable
{
    private readonly OwnedFd? _pidFd;
    private readonly OwnedFd? _readinessReadFd;
    private readonly CgroupManager? _cgroupManager;
    private int _disposed;
    private readonly object _exitLock = new();
    private SigInfo? _exitInfo;

    /// <summary>
    /// Initializes a new <see cref="SupervisedProcess"/>.
    /// </summary>
    public SupervisedProcess(
        string componentId,
        string generationId,
        int pid,
        OwnedFd? pidFd,
        OwnedFd? readinessReadFd,
        string? cgroupPath,
        CgroupManager? cgroupManager)
    {
        ComponentId = componentId;
        GenerationId = generationId;
        Pid = pid;
        _pidFd = pidFd;
        _readinessReadFd = readinessReadFd;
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

    /// <summary>Gets the owned <c>pidfd</c> monitoring this process, if available.</summary>
    public OwnedFd? PidFdHandle => _pidFd;

    /// <summary>
    /// Formats the generation-bound readiness token expected over the inherited readiness pipe.
    /// </summary>
    public static string FormatReadinessToken(string generationId) => $"MELODY_READY:{generationId}\n";

    /// <summary>
    /// Waits for the generation-bound readiness heartbeat token (<c>MELODY_READY:&lt;generationId&gt;</c>)
    /// within <paramref name="gracePeriod"/> while checking for early child exit.
    /// </summary>
    public bool WaitForReadiness(TimeSpan gracePeriod, CancellationToken cancellationToken = default)
    {
        if (_readinessReadFd is null || !LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return false;
        }

        var accumulated = new StringBuilder(128);
        byte[] buf = new byte[256];
        long deadline = Environment.TickCount64 + (long)gracePeriod.TotalMilliseconds;

        using FdLease pipeLease = _readinessReadFd.Borrow();
        while (!cancellationToken.IsCancellationRequested && Environment.TickCount64 < deadline)
        {
            // Check if child already exited.
            if (TryPollExit(out _))
            {
                return false;
            }

            var readRes = LinuxIO.Read(pipeLease.Fd, buf);
            if (readRes.IsSuccess)
            {
                if (readRes.Value == 0)
                {
                    // Pipe write end closed without sending readiness token.
                    return false;
                }

                accumulated.Append(Encoding.UTF8.GetString(buf, 0, readRes.Value));
                if (HasCompleteReadinessToken(accumulated.ToString(), GenerationId))
                {
                    return !TryPollExit(out _);
                }

                if (accumulated.Length > 4096)
                {
                    return false;
                }
            }
            else if (readRes.Error == LinuxError.TryAgain || readRes.Error == LinuxError.Interrupted)
            {
                Thread.Sleep(20);
            }
            else
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Non-blocking check via <c>waitid(P_PIDFD, ..., WEXITED | WNOHANG)</c> for whether the process has exited.
    /// </summary>
    public bool TryPollExit(out SigInfo exitInfo)
    {
        lock (_exitLock)
        {
            if (_exitInfo is { } cached) { exitInfo = cached; return true; }
            if (!TryPollExitCore(out exitInfo)) return false;
            _exitInfo = exitInfo;
            return true;
        }
    }

    internal static bool HasCompleteReadinessToken(string text, string generationId)
    {
        string expected = FormatReadinessToken(generationId);
        return text.StartsWith(expected, StringComparison.Ordinal) ||
            text.Contains("\n" + expected, StringComparison.Ordinal);
    }

    private bool TryPollExitCore(out SigInfo exitInfo)
    {
        exitInfo = default;
        if (_pidFd is null || !LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return false;
        }

        using FdLease lease = _pidFd.Borrow();
        var waitRes = PidFd.WaitId(lease.Fd, WaitIdOptions.Exited | WaitIdOptions.NoHang);
        if (waitRes.IsSuccess && waitRes.Value.Pid > 0)
        {
            exitInfo = waitRes.Value;
            return true;
        }

        return waitRes.IsError && waitRes.Error == LinuxError.NoChildProcesses;
    }

    /// <summary>
    /// Stops the component gracefully (<c>SIGTERM</c>), escalates to <c>SIGKILL</c> and cgroup teardown,
    /// and reaps the process via <c>waitid(2)</c>.
    /// </summary>
    public void StopAndReap(TimeSpan? gracefulTimeout = null)
    {
        TimeSpan timeout = gracefulTimeout ?? TimeSpan.FromSeconds(5);

        if (_pidFd is not null && LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            using FdLease lease = _pidFd.Borrow();
            _ = PidFd.SendSignal(lease.Fd, 15); // SIGTERM

            long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
            bool reaped = false;
            while (Environment.TickCount64 < deadline)
            {
                var w = PidFd.WaitId(lease.Fd, WaitIdOptions.Exited | WaitIdOptions.NoHang);
                if ((w.IsSuccess && w.Value.Pid > 0) || (w.IsError && w.Error == LinuxError.NoChildProcesses))
                {
                    reaped = true;
                    break;
                }

                Thread.Sleep(25);
            }

            if (!reaped)
            {
                _ = PidFd.SendSignal(lease.Fd, 9); // SIGKILL
                if (CgroupPath is not null)
                {
                    _cgroupManager?.KillAndRemoveCgroup(CgroupPath, TimeSpan.FromSeconds(3));
                }

                LinuxResult<SigInfo> finalWait;
                do
                {
                    finalWait = PidFd.WaitId(lease.Fd, WaitIdOptions.Exited);
                }
                while (finalWait.IsError && finalWait.Error == LinuxError.Interrupted);
            }
        }

        if (CgroupPath is not null)
        {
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

        _readinessReadFd?.Dispose();
        _pidFd?.Dispose();
    }
}

/// <summary>
/// Launches and supervises Melody components via <see cref="LinuxSpawn"/> with strict environment allowlisting,
/// cgroup v2 resource limits, fail-closed Landlock confinement, seccomp filtering, pidfd monitoring,
/// and clean cgroup teardown.
/// </summary>
public sealed class ComponentSupervisor
{
    /// <summary>Target child file descriptor slot used for the generation-bound readiness pipe.</summary>
    public const int ReadinessChildFd = 3;

    /// <summary>
    /// The minimum Landlock ABI version required to launch a confined component: the first one with every right that its ruleset
    /// restricts. The kernel shipped by Melody has a newer one, so an older kernel is an error and not a reason to restrict less.
    /// </summary>
    public const int RequiredLandlockAbi = 10;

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
    /// <param name="readinessWriteFd">Optional readiness pipe write end FD mapped to child FD 3.</param>
    /// <param name="workingDirectoryFd">Opened working directory FD, required when the specification names a working directory.</param>
    /// <returns>The configured <see cref="SpawnOptions"/>.</returns>
    /// <exception cref="PlatformNotSupportedException">The kernel does not support <see cref="RequiredLandlockAbi"/> and the component is confined (fail-closed).</exception>
    /// <exception cref="InvalidOperationException">A required confinement or working-directory descriptor is missing.</exception>
    /// <exception cref="UnauthorizedAccessException">A confined component requests root credentials or a forbidden environment variable.</exception>
    public SpawnOptions BuildSpawnOptions(
        ComponentLaunchSpec spec,
        LinuxArchitecture architecture,
        BorrowedFd? cgroupFd = null,
        BorrowedFd? landlockRulesetFd = null,
        BorrowedFd? readinessWriteFd = null,
        BorrowedFd? workingDirectoryFd = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(spec.Grant);
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.ExecutablePath);
        ArgumentNullException.ThrowIfNull(spec.Arguments);
        BorrowedFd groupFd = cgroupFd ?? BorrowedFd.Invalid;
        BorrowedFd rulesetFd = landlockRulesetFd ?? BorrowedFd.Invalid;
        BorrowedFd readyFd = readinessWriteFd ?? BorrowedFd.Invalid;
        BorrowedFd workdirFd = workingDirectoryFd ?? BorrowedFd.Invalid;
        if (spec.WorkingDirectory is not null && !workdirFd.IsValid)
            throw new InvalidOperationException("The requested working directory must be opened before spawning.");

        bool isConfined = spec.Grant.Profile != IsolationProfile.System || spec.Grant.RequireLandlock;

        if (isConfined)
        {
            ThrowIfLandlockUnsupported(spec.Grant.ComponentId);
            if (!rulesetFd.IsValid || !groupFd.IsValid)
                throw new InvalidOperationException("Confined components require both a Landlock ruleset and cgroup placement.");
            if (spec.Uid == 0 || spec.Gid == 0)
                throw new UnauthorizedAccessException("Confined components must use an unprivileged UID and GID.");
        }

        // Always build environment strictly from explicit allowlist (never inherit parent env).
        var envDict = new Dictionary<string, string>(spec.Environment, StringComparer.Ordinal)
        {
            ["MELODY_GENERATION"] = spec.Grant.GenerationId,
            ["MELODY_COMPONENT"] = spec.Grant.ComponentId,
        };
        if (readyFd.IsValid)
        {
            envDict["MELODY_READY_FD"] = ReadinessChildFd.ToString(CultureInfo.InvariantCulture);
        }

        IReadOnlyList<string> cleanEnv = EnvironmentAllowlist.Build(envDict);

        // Do not set PR_SET_PDEATHSIG from managed .NET code: Linux binds PDEATHSIG to the
        // spawning OS thread (not the parent process), so ThreadPool worker retirement would
        // spuriously SIGKILL supervised children. Teardown is enforced via pidfd + cgroup.kill.
        SpawnFlags flags = SpawnFlags.CloseOtherFds | SpawnFlags.ResetSignals;
        CloneFlags cloneFlags = CloneFlags.PidFd | CloneFlags.ClearSigHand;

        if (isConfined)
        {
            flags |= SpawnFlags.SetNoNewPrivs | SpawnFlags.DropCapabilities | SpawnFlags.SetUidGid | SpawnFlags.DropSupplementaryGroups;
            cloneFlags |= CloneFlags.NewIpc | CloneFlags.NewUts;
            // Never inherit the host network, including for loopback-only components.
            cloneFlags |= CloneFlags.NewNet;
        }

        if (groupFd.IsValid)
        {
            cloneFlags |= CloneFlags.IntoCgroup;
        }

        var fdMappings = new List<FdMapping>(spec.ExtraFdMappings);
        if (readyFd.IsValid)
        {
            fdMappings.Add(new FdMapping(readyFd, ReadinessChildFd, KeepCloExec: false));
        }

        var rlimits = new List<RLimitEntry>
        {
            new(RLimitResource.NoFile, (ulong)spec.Grant.Quota.MaxOpenFiles, (ulong)spec.Grant.Quota.MaxOpenFiles),
        };

        SeccompFilter? seccomp = isConfined ? SeccompProfiles.BuildConfinedProfile(architecture) : null;

        return new SpawnOptions
        {
            ExecutablePath = spec.ExecutablePath,
            Arguments = spec.Arguments,
            Environment = cleanEnv,
            Flags = flags,
            CloneFlags = cloneFlags,
            CgroupFd = groupFd,
            LandlockRulesetFd = rulesetFd,
            WorkdirFd = workdirFd,
            Uid = spec.Uid,
            Gid = spec.Gid,
            KeepCapabilitiesMask = 0,
            FdMappings = fdMappings,
            RLimits = rlimits,
            SeccompFilter = seccomp,
        };
    }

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
    /// Launches a supervised component on Linux with cgroup v2 limits, a Landlock ruleset,
    /// seccomp profile, strict environment allowlist, and a generation-bound readiness pipe.
    /// </summary>
    public SupervisedProcess Launch(ComponentLaunchSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            throw new PlatformNotSupportedException("Launching Linux processes requires a supported 64-bit Linux host.");
        }

        bool isConfined = spec.Grant.Profile != IsolationProfile.System || spec.Grant.RequireLandlock;
        string cgroupName = $"{spec.Grant.ComponentId}-{Guid.NewGuid().ToString("N")[..8]}";
        string? cgroupPath = null;
        OwnedFd? cgroupFd = null;
        OwnedFd? landlockFd = null;
        OwnedFd? readyRead = null;
        OwnedFd? readyWrite = null;
        OwnedFd? workingDirectoryFd = null;
        OwnedFd? devNullFd = null;

        try
        {
            try
            {
                cgroupPath = _cgroupManager.CreateAndConfigureCgroup(cgroupName, spec.Grant.Quota, out cgroupFd);
            }
            catch (IOException) when (!isConfined)
            {
                // System component may start before cgroup subtree delegation is available.
            }

            if (isConfined)
            {
                landlockFd = CreateLandlockRuleset(spec);
            }

            var pipeRes = LinuxIO.Pipe2(PipeFlags.CloExec | PipeFlags.NonBlocking);
            if (pipeRes.IsError)
            {
                throw new LinuxException(pipeRes.Error, "pipe2(readiness)");
            }

            (readyRead, readyWrite) = pipeRes.Value;
            if (spec.WorkingDirectory is not null)
            {
                var how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec,
                    resolve: ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks);
                workingDirectoryFd = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(spec.WorkingDirectory), in how)
                    .ThrowIfError("open component working directory");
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
                // CoreCLR PAL_InitializeCoreCLR fails with 0x8007FF07 if standard FDs 0/1/2 are closed.
                // Bind any unmapped standard descriptor to /dev/null rather than leaving it EBADF.
                var nullHow = OpenHow.Create(OpenFlags.ReadWrite | OpenFlags.CloExec,
                    resolve: ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks);
                devNullFd = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/dev/null"u8, in nullHow)
                    .ThrowIfError("open /dev/null for standard FDs");
            }

            using FdPin? cgPin = cgroupFd?.Pin();
            using FdPin? llPin = landlockFd?.Pin();
            using FdPin? workdirPin = workingDirectoryFd?.Pin();
            using FdPin? nullPin = devNullFd?.Pin();
            using FdLease rwLease = readyWrite.Borrow();

            SpawnOptions spawnOpts = BuildSpawnOptions(
                spec,
                LinuxRuntimeInfo.CurrentArchitecture,
                cgroupFd: cgPin is not null ? cgPin.Fd : BorrowedFd.Invalid,
                landlockRulesetFd: llPin is not null ? llPin.Fd : BorrowedFd.Invalid,
                readinessWriteFd: rwLease.Fd,
                workingDirectoryFd: workdirPin?.Fd);

            if (nullPin is not null)
            {
                spawnOpts.FdMappings = EnsureStandardFdMappings(spawnOpts.FdMappings, nullPin.Fd);
            }

            SpawnResult result = LinuxSpawn.Spawn(spawnOpts);
            if (!result.IsSuccess || result.PidFd is null)
            {
                throw new LinuxException(result.Error, $"xenolinux_spawn failed at stage {result.FailedStage}");
            }

            // Close parent copy of write end so EOF is observed immediately if child exits.
            readyWrite.Dispose();
            readyWrite = null;
            landlockFd?.Dispose();
            landlockFd = null;
            cgroupFd?.Dispose();
            cgroupFd = null;
            workingDirectoryFd?.Dispose();
            workingDirectoryFd = null;
            devNullFd?.Dispose();
            devNullFd = null;

            OwnedFd transferRead = readyRead;
            readyRead = null;

            return new SupervisedProcess(
                spec.Grant.ComponentId,
                spec.Grant.GenerationId,
                result.Pid,
                result.PidFd,
                transferRead,
                cgroupPath,
                _cgroupManager);
        }
        catch
        {
            readyWrite?.Dispose();
            readyRead?.Dispose();
            landlockFd?.Dispose();
            cgroupFd?.Dispose();
            workingDirectoryFd?.Dispose();
            devNullFd?.Dispose();
            if (cgroupPath is not null)
            {
                _cgroupManager.KillAndRemoveCgroup(cgroupPath, TimeSpan.FromSeconds(1));
            }

            throw;
        }
    }

    internal OwnedFd CreateLandlockRuleset(ComponentLaunchSpec spec)
    {
        ThrowIfLandlockUnsupported(spec.Grant.ComponentId);

        // Every right is restricted, and the rules below give back only the access to files. Without a rule, a component cannot
        // use TCP or UDP, nor connect to a named UNIX socket that it did not create, even in a directory granted to it.
        var attr = new LandlockRulesetAttr
        {
            HandledAccessFs = Landlock.GetSupportedAccessFs(RequiredLandlockAbi),
            HandledAccessNet = Landlock.GetSupportedAccessNet(RequiredLandlockAbi),
            Scoped = Landlock.GetSupportedScope(RequiredLandlockAbi),
        };

        OwnedFd ruleset = Landlock.CreateRuleset(in attr, RequiredLandlockAbi).ThrowIfError("landlock_create_ruleset");
        try
        {
            using FdLease rulesetLease = ruleset.Borrow();

            foreach (string roPath in spec.ReadOnlyRuntimePaths)
            {
                LandlockAccessFs pathRights = string.Equals(roPath, "/dev/null", StringComparison.Ordinal)
                    ? (LandlockAccessFs.ReadFile | LandlockAccessFs.WriteFile) & attr.HandledAccessFs
                    : (roPath.StartsWith("/proc", StringComparison.Ordinal) || roPath.StartsWith("/sys", StringComparison.Ordinal) || roPath.StartsWith("/dev/", StringComparison.Ordinal))
                        ? (LandlockAccessFs.ReadFile | LandlockAccessFs.ReadDir) & attr.HandledAccessFs
                        : LandlockAccessFs.ReadOnly & attr.HandledAccessFs;
                AddPathRuleIfExists(rulesetLease.Fd, roPath, pathRights, resolveTrustedLink: true);
            }

            foreach (ResolvedDirectoryGrant dir in spec.Grant.Directories.Values)
            {
                LandlockAccessFs access = MapDirectoryRightsToLandlock(dir.Rights) & attr.HandledAccessFs;
                if (access != LandlockAccessFs.None)
                {
                    AddPathRuleIfExists(rulesetLease.Fd, dir.HostPath, access);
                }
            }

            return ruleset;
        }
        catch
        {
            ruleset.Dispose();
            throw;
        }
    }

    private const LandlockAccessFs LandlockFileOnlyMask =
        LandlockAccessFs.Execute |
        LandlockAccessFs.WriteFile |
        LandlockAccessFs.ReadFile |
        LandlockAccessFs.Truncate |
        LandlockAccessFs.IoctlDev |
        LandlockAccessFs.ResolveUnix;

    private static void AddPathRuleIfExists(BorrowedFd rulesetFd, string path, LandlockAccessFs access, bool resolveTrustedLink = false)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        bool isDirectory = Directory.Exists(path);
        bool isFile = !isDirectory && File.Exists(path);
        if (!isDirectory && !isFile)
        {
            return;
        }

        // Distribution runtime aliases such as /lib -> /usr/lib are trusted
        // launcher configuration, not capability paths supplied by components.
        if (resolveTrustedLink)
        {
            FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
            path = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
            isDirectory = Directory.Exists(path);
        }

        LandlockAccessFs effectiveAccess = isDirectory ? access : access & LandlockFileOnlyMask;
        if (effectiveAccess == LandlockAccessFs.None)
        {
            return;
        }

        OpenHow how = OpenHow.Create(OpenFlags.Path | OpenFlags.CloExec | OpenFlags.NoFollow,
            resolve: ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks);
        var openRes = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), in how);
        if (openRes.TryGetValue(out OwnedFd? pathFd))
        {
            using (pathFd)
            using (FdLease pathLease = pathFd.Borrow())
            {
                Landlock.AddPathBeneathRule(rulesetFd, pathLease.Fd, effectiveAccess).ThrowIfError("landlock_add_rule");
            }
        }
        else
        {
            throw new LinuxException(openRes.Error, "open Landlock path");
        }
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
