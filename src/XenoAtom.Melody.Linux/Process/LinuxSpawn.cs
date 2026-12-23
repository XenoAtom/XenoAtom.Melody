using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Melody.Linux.Security;

namespace XenoAtom.Melody.Linux.Process;

/// <summary>
/// Namespace and process creation flags for <c>clone3(2)</c>, <c>unshare(2)</c>, and <c>setns(2)</c>.
/// </summary>
[Flags]
public enum CloneFlags : ulong
{
    /// <summary>No clone flags.</summary>
    None = 0,
    /// <summary>Return a pidfd in <c>clone_args.pidfd</c> (<c>CLONE_PIDFD</c>).</summary>
    PidFd = 0x00001000UL,
    /// <summary>New mount namespace (<c>CLONE_NEWNS</c>).</summary>
    NewMount = 0x00020000UL,
    /// <summary>New cgroup namespace (<c>CLONE_NEWCGROUP</c>).</summary>
    NewCgroup = 0x02000000UL,
    /// <summary>New UTS (hostname) namespace (<c>CLONE_NEWUTS</c>).</summary>
    NewUts = 0x04000000UL,
    /// <summary>New IPC namespace (<c>CLONE_NEWIPC</c>).</summary>
    NewIpc = 0x08000000UL,
    /// <summary>New user namespace (<c>CLONE_NEWUSER</c>).</summary>
    NewUser = 0x10000000UL,
    /// <summary>New PID namespace (<c>CLONE_NEWPID</c>). Not supported by <see cref="LinuxSpawn.Spawn"/> without a namespace reaper.</summary>
    NewPid = 0x20000000UL,
    /// <summary>New network namespace (<c>CLONE_NEWNET</c>).</summary>
    NewNet = 0x40000000UL,
    /// <summary>Reset caught signal handlers to <c>SIG_DFL</c> in child (<c>CLONE_CLEAR_SIGHAND</c>).</summary>
    ClearSigHand = 0x100000000UL,
    /// <summary>Spawn child directly into the cgroup referenced by <c>cgroup</c> FD (<c>CLONE_INTO_CGROUP</c>).</summary>
    IntoCgroup = 0x200000000UL,
    /// <summary>
    /// The kernel reaps the child when it exits, without a zombie or a <c>SIGCHLD</c> (<c>CLONE_AUTOREAP</c>, Linux 7.1).
    /// <c>waitid(2)</c> never returns the child: read its status with <see cref="Process.PidFd.WaitForExit"/>.
    /// </summary>
    AutoReap = 0x400000000UL,
    /// <summary>Set <c>no_new_privs</c> on the child from its creation (<c>CLONE_NNP</c>, Linux 7.1).</summary>
    NoNewPrivs = 0x800000000UL,
    /// <summary>
    /// Kill the child with <c>SIGKILL</c> when the last reference to the pidfd returned by <c>clone3(2)</c> is closed
    /// (<c>CLONE_PIDFD_AUTOKILL</c>, Linux 7.1). Requires <see cref="AutoReap"/>, and <see cref="NoNewPrivs"/> or <c>CAP_SYS_ADMIN</c>.
    /// </summary>
    PidFdAutoKill = 0x1000000000UL,
}

/// <summary>
/// Linux kernel UAPI <c>struct clone_args</c> (88 bytes, identical on <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CloneArgs
{
    /// <summary>Flags bitmask (<c>flags</c>).</summary>
    public ulong Flags;
    /// <summary>Address of <c>int</c> receiving the pidfd (<c>pidfd</c>).</summary>
    public ulong PidFd;
    /// <summary>Address of child TID (<c>child_tid</c>).</summary>
    public ulong ChildTid;
    /// <summary>Address of parent TID (<c>parent_tid</c>).</summary>
    public ulong ParentTid;
    /// <summary>Signal delivered to parent upon child exit (<c>exit_signal</c>).</summary>
    public ulong ExitSignal;
    /// <summary>Lowest byte of stack (<c>stack</c>).</summary>
    public ulong Stack;
    /// <summary>Size of stack (<c>stack_size</c>).</summary>
    public ulong StackSize;
    /// <summary>TLS descriptor (<c>tls</c>).</summary>
    public ulong Tls;
    /// <summary>Pointer to PID array (<c>set_tid</c>).</summary>
    public ulong SetTid;
    /// <summary>Number of entries in <c>set_tid</c> (<c>set_tid_size</c>).</summary>
    public ulong SetTidSize;
    /// <summary>Target cgroup v2 directory FD (<c>cgroup</c>).</summary>
    public ulong Cgroup;
}

/// <summary>
/// Failure stage reported by native <c>xenolinux_spawn</c>.
/// </summary>
public enum SpawnStage : uint
{
    /// <summary>No failure.</summary>
    None = 0,
    /// <summary>Input specification validation failed.</summary>
    Validate = 1,
    /// <summary>Error/barrier pipe creation failed.</summary>
    Pipe = 2,
    /// <summary><c>clone3(2)</c> failed.</summary>
    Clone3 = 3,
    /// <summary>Parent-side <c>CLONE_NEWUSER</c> <c>setgroups</c>/<c>uid_map</c>/<c>gid_map</c> write failed.</summary>
    UserNsMap = 4,
    /// <summary>Parent/child user namespace barrier synchronization failed.</summary>
    UserNsBarrier = 5,
    /// <summary>Joining the mount namespace with <c>setns(2)</c> failed.</summary>
    Mount = 6,
    /// <summary><c>chdir(2)</c> to the working directory failed.</summary>
    Chdir = 7,
    /// <summary><c>prlimit64(2)</c> failed.</summary>
    RLimit = 8,
    /// <summary>Cycle-safe FD remapping or <c>close_range</c> failed.</summary>
    FdMap = 9,
    /// <summary>Credential transition (<c>setgroups</c>/<c>setresgid</c>/<c>setresuid</c>) failed.</summary>
    Credentials = 10,
    /// <summary>Linux capability drop failed.</summary>
    Capabilities = 11,
    /// <summary><c>PR_SET_NO_NEW_PRIVS</c> failed.</summary>
    NoNewPrivs = 12,
    /// <summary><c>landlock_restrict_self(2)</c> failed.</summary>
    Landlock = 13,
    /// <summary><c>seccomp(SECCOMP_SET_MODE_FILTER)</c> failed.</summary>
    Seccomp = 14,
    /// <summary>Signal reset, <c>setsid</c>, or <c>PR_SET_PDEATHSIG</c> failed.</summary>
    Signals = 15,
    /// <summary><c>execveat(2)</c> failed.</summary>
    Exec = 16,
}

/// <summary>
/// Behavior flags for <see cref="LinuxSpawn.Spawn"/> matching <c>XENOLINUX_SPAWN_FLAG_*</c>.
/// </summary>
[Flags]
public enum SpawnFlags : ulong
{
    /// <summary>No special spawn actions.</summary>
    None = 0,
    /// <summary>Close all file descriptors not explicitly mapped in <see cref="SpawnOptions.FdMappings"/>.</summary>
    CloseOtherFds = 1UL << 0,
    /// <summary>Set <c>PR_SET_NO_NEW_PRIVS</c> before Landlock/seccomp/exec.</summary>
    SetNoNewPrivs = 1UL << 1,
    /// <summary>Reset signal dispositions and unblock signal mask in child.</summary>
    ResetSignals = 1UL << 2,
    /// <summary>Transition GID/UID via <c>setresgid</c>/<c>setresuid</c>.</summary>
    SetUidGid = 1UL << 3,
    /// <summary>Drop bounding/ambient/effective/permitted/inheritable capabilities outside <see cref="SpawnOptions.KeepCapabilitiesMask"/>.</summary>
    DropCapabilities = 1UL << 4,
    /// <summary>Execute <see cref="SpawnOptions.ExecutableDirOrFileFd"/> directly using <c>AT_EMPTY_PATH</c>.</summary>
    ExecEmptyPath = 1UL << 5,
    /// <summary>Create a new session via <c>setsid(2)</c>.</summary>
    NewSession = 1UL << 6,
    /// <summary>Configure <c>PR_SET_PDEATHSIG</c> in child.</summary>
    SetParentDeathSignal = 1UL << 7,
    /// <summary>Write <c>deny\n</c> to <c>/proc/&lt;pid&gt;/setgroups</c> before <c>gid_map</c> in a user namespace.</summary>
    WriteSetgroupsDeny = 1UL << 8,
    /// <summary>Replace the inherited supplementary groups with exactly <see cref="SpawnOptions.SupplementaryGroups"/>, by default none.</summary>
    DropSupplementaryGroups = 1UL << 9,
}

/// <summary>
/// Native ABI <c>xenolinux_fd_map</c> (16 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct XenolinuxFdMap
{
    /// <summary>Source file descriptor in parent.</summary>
    public int SourceFd;
    /// <summary>Target file descriptor number in child.</summary>
    public int TargetFd;
    /// <summary>Flags (<c>0</c> = inherit non-CLOEXEC, <c>1</c> = keep CLOEXEC).</summary>
    public uint Flags;
    /// <summary>Reserved (must be 0).</summary>
    public uint Reserved;
}

/// <summary>
/// Native ABI <c>xenolinux_rlimit_entry</c> (24 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct XenolinuxRLimitEntry
{
    /// <summary>Linux <c>RLIMIT_*</c> resource identifier.</summary>
    public uint Resource;
    /// <summary>Reserved (must be 0).</summary>
    public uint Reserved;
    /// <summary>Soft limit (<c>rlim_cur</c>).</summary>
    public ulong SoftLimit;
    /// <summary>Hard limit (<c>rlim_max</c>).</summary>
    public ulong HardLimit;
}

/// <summary>
/// Native ABI <c>xenolinux_spawn_spec</c> (184 bytes, identical on <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct XenolinuxSpawnSpec
{
    /// <summary>Must equal <c>sizeof(XenolinuxSpawnSpec)</c> (184).</summary>
    public uint StructSize;
    /// <summary>Must equal <see cref="LinuxSyscall.ExpectedAbiVersion"/> (3).</summary>
    public uint AbiVersion;
    /// <summary>Spawn flags bitmask.</summary>
    public ulong Flags;
    /// <summary>Clone namespace/cgroup flags bitmask.</summary>
    public ulong CloneFlags;
    /// <summary>Child exit signal: 0 with <see cref="CloneFlags.AutoReap"/>, else <c>SIGCHLD = 17</c>.</summary>
    public int ExitSignal;
    /// <summary>Parent-death signal when <see cref="SpawnFlags.SetParentDeathSignal"/> is set.</summary>
    public int PDeathSignal;
    /// <summary>Cgroup v2 FD when <see cref="CloneFlags.IntoCgroup"/> is set, else <c>-1</c>.</summary>
    public int CgroupFd;
    /// <summary>Executable file or directory FD, or <c>AT_FDCWD</c> (<c>-100</c>).</summary>
    public int ExecDirOrFileFd;
    /// <summary>NUL-terminated UTF-8 path for <c>execveat(2)</c>.</summary>
    public byte* ExecPath;
    /// <summary>NULL-terminated array of NUL-terminated UTF-8 argument strings.</summary>
    public byte** Argv;
    /// <summary>NULL-terminated array of NUL-terminated UTF-8 environment strings.</summary>
    public byte** Envp;
    /// <summary>Mount namespace FD that the child joins with <c>setns(2)</c>, or <c>-1</c>.</summary>
    public int MountNamespaceFd;
    /// <summary>Landlock ruleset FD for <c>landlock_restrict_self(2)</c>, or <c>-1</c>.</summary>
    public int LandlockRulesetFd;
    /// <summary>Optional NUL-terminated UTF-8 path for <c>chdir(2)</c>, or <see langword="null"/>.</summary>
    public byte* WorkingDirectory;
    /// <summary>Pointer to <see cref="XenolinuxFdMap"/> array.</summary>
    public XenolinuxFdMap* FdMaps;
    /// <summary>Count of entries in <see cref="FdMaps"/>.</summary>
    public uint FdMapCount;
    /// <summary>Count of entries in <see cref="RLimits"/>.</summary>
    public uint RLimitCount;
    /// <summary>Pointer to <see cref="XenolinuxRLimitEntry"/> array.</summary>
    public XenolinuxRLimitEntry* RLimits;
    /// <summary>Target UID when <see cref="SpawnFlags.SetUidGid"/> is set.</summary>
    public uint Uid;
    /// <summary>Target GID when <see cref="SpawnFlags.SetUidGid"/> is set.</summary>
    public uint Gid;
    /// <summary>Optional <c>uid_map</c> payload pointer.</summary>
    public byte* UidMap;
    /// <summary>Byte length of <see cref="UidMap"/>.</summary>
    public ulong UidMapLen;
    /// <summary>Optional <c>gid_map</c> payload pointer.</summary>
    public byte* GidMap;
    /// <summary>Byte length of <see cref="GidMap"/>.</summary>
    public ulong GidMapLen;
    /// <summary>Bitmask of Linux capabilities to retain when <see cref="SpawnFlags.DropCapabilities"/> is set.</summary>
    public ulong KeepCapsMask;
    /// <summary>Pointer to <see cref="SockFilter"/> instructions.</summary>
    public void* SeccompInsns;
    /// <summary>Number of <see cref="SockFilter"/> instructions.</summary>
    public uint SeccompInsnCount;
    /// <summary>Flags passed to <c>seccomp(SECCOMP_SET_MODE_FILTER, ...)</c>.</summary>
    public uint SeccompFlags;
    /// <summary>Pointer to the supplementary group IDs when <see cref="SpawnFlags.DropSupplementaryGroups"/> is set.</summary>
    public uint* Groups;
    /// <summary>Count of entries in <see cref="Groups"/>.</summary>
    public uint GroupCount;
    /// <summary>Reserved (must be 0).</summary>
    public uint Reserved;
}

/// <summary>
/// Native ABI <c>xenolinux_spawn_result</c> (16 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct XenolinuxSpawnResult
{
    /// <summary>Spawned child PID on success, or <c>-1</c>.</summary>
    public int Pid;
    /// <summary>Spawned child pidfd on success, or <c>-1</c>.</summary>
    public int PidFd;
    /// <summary>Stage where failure occurred, or <see cref="SpawnStage.None"/> on success.</summary>
    public SpawnStage FailedStage;
    /// <summary>Positive Linux errno on failure, or <c>0</c> on success.</summary>
    public int ErrorNumber;
}

/// <summary>
/// Describes a file descriptor remapping into a spawned child process.
/// </summary>
/// <param name="Source">Source file descriptor (leased from the parent for the duration of spawn).</param>
/// <param name="TargetFd">Target numeric file descriptor slot in the child (<c>&gt;= 0</c>).</param>
/// <param name="KeepCloExec">If <see langword="true"/>, keeps <c>O_CLOEXEC</c> on the target slot; otherwise clears it for inheritance.</param>
public readonly record struct FdMapping(BorrowedFd Source, int TargetFd, bool KeepCloExec = false);

/// <summary>
/// Describes a resource limit to apply to a spawned child process via <c>prlimit64(2)</c>.
/// </summary>
/// <param name="Resource">The Linux resource identifier.</param>
/// <param name="SoftLimit">The soft limit (<c>rlim_cur</c>).</param>
/// <param name="HardLimit">The hard limit (<c>rlim_max</c>).</param>
public readonly record struct RLimitEntry(RLimitResource Resource, ulong SoftLimit, ulong HardLimit);

/// <summary>
/// Represents a single <c>/proc/&lt;pid&gt;/uid_map</c> or <c>gid_map</c> mapping line.
/// </summary>
/// <param name="InsideId">First ID inside the child user namespace.</param>
/// <param name="OutsideId">First corresponding ID in the parent user namespace.</param>
/// <param name="Length">Number of consecutive IDs mapped.</param>
public readonly record struct UidGidMap(uint InsideId, uint OutsideId, uint Length)
{
    /// <summary>Formats one or more mappings into the Linux kernel <c>uid_map</c>/<c>gid_map</c> wire syntax.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A range is empty, overflows or includes reserved ID -1.</exception>
    public static byte[] FormatEntries(ReadOnlySpan<UidGidMap> entries)
    {
        var sb = new StringBuilder(entries.Length * 24);
        foreach (var e in entries)
        {
            if (e.Length == 0 || (ulong)e.InsideId + e.Length > uint.MaxValue || (ulong)e.OutsideId + e.Length > uint.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(entries), "ID ranges must be nonempty and exclude the reserved ID -1.");
            sb.Append(e.InsideId.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(e.OutsideId.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(e.Length.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}

/// <summary>
/// Managed configuration for <see cref="LinuxSpawn.Spawn"/>.
/// </summary>
public sealed class SpawnOptions
{
    /// <summary>Gets or sets the executable path (UTF-8 string; empty when using <see cref="SpawnFlags.ExecEmptyPath"/>).</summary>
    public string ExecutablePath { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional executable file or directory FD (defaults to <see cref="BorrowedFd.AtFdCwd"/>).</summary>
    public BorrowedFd ExecutableDirOrFileFd { get; set; } = BorrowedFd.AtFdCwd;

    /// <summary>Gets or sets the argument vector (<c>argv</c>).</summary>
    public IReadOnlyList<string> Arguments { get; set; } = [];

    /// <summary>Gets or sets the explicit environment allowlist (<c>KEY=VALUE</c> entries).</summary>
    public IReadOnlyList<string> Environment { get; set; } = [];

    /// <summary>Gets or sets the spawn confinement flags.</summary>
    public SpawnFlags Flags { get; set; } =
        SpawnFlags.CloseOtherFds | SpawnFlags.SetNoNewPrivs | SpawnFlags.ResetSignals;

    /// <summary>Gets or sets the <c>clone3(2)</c> namespace/cgroup flags.</summary>
    public CloneFlags CloneFlags { get; set; } = CloneFlags.None;

    /// <summary>Gets or sets the parent-death signal when <see cref="SpawnFlags.SetParentDeathSignal"/> is enabled.</summary>
    public int ParentDeathSignal { get; set; } = 9;

    /// <summary>Gets or sets the cgroup v2 directory FD when <see cref="CloneFlags.IntoCgroup"/> is enabled.</summary>
    public BorrowedFd CgroupFd { get; set; } = BorrowedFd.Invalid;

    /// <summary>
    /// Gets or sets an optional mount namespace FD, for example from <see cref="FileSystem.OpenTreeFlags.Namespace"/>.
    /// Before dropping credentials, the child calls <c>setns(2)</c>, which resets its root and working directory.
    /// This does not change the object named by an explicit <see cref="ExecutableDirOrFileFd"/>.
    /// </summary>
    public BorrowedFd MountNamespaceFd { get; set; } = BorrowedFd.Invalid;

    /// <summary>
    /// Gets or sets an optional working directory. The child needs search permission to enter it with
    /// <c>chdir(2)</c> in its final mount namespace and with its final credentials.
    /// </summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>Gets or sets an optional Landlock ruleset FD applied via <c>landlock_restrict_self(2)</c>.</summary>
    public BorrowedFd LandlockRulesetFd { get; set; } = BorrowedFd.Invalid;

    /// <summary>Gets or sets the child file descriptor remappings.</summary>
    public IReadOnlyList<FdMapping> FdMappings { get; set; } = [];

    /// <summary>Gets or sets the resource limits applied in the child.</summary>
    public IReadOnlyList<RLimitEntry> RLimits { get; set; } = [];

    /// <summary>Gets or sets the target UID when <see cref="SpawnFlags.SetUidGid"/> is set.</summary>
    public uint Uid { get; set; }

    /// <summary>Gets or sets the target GID when <see cref="SpawnFlags.SetUidGid"/> is set.</summary>
    public uint Gid { get; set; }

    /// <summary>Gets or sets optional <c>uid_map</c> entries when <see cref="CloneFlags.NewUser"/> is set.</summary>
    public IReadOnlyList<UidGidMap> UidMappings { get; set; } = [];

    /// <summary>Gets or sets optional <c>gid_map</c> entries when <see cref="CloneFlags.NewUser"/> is set.</summary>
    public IReadOnlyList<UidGidMap> GidMappings { get; set; } = [];

    /// <summary>
    /// Gets or sets the supplementary groups of the child, at most 32. They replace the inherited ones, so they require
    /// <see cref="SpawnFlags.DropSupplementaryGroups"/>, and they exclude <see cref="SpawnFlags.WriteSetgroupsDeny"/>.
    /// </summary>
    public IReadOnlyList<uint> SupplementaryGroups { get; set; } = [];

    /// <summary>
    /// Gets or sets the 64-bit mask of the capabilities that the program has when <see cref="SpawnFlags.DropCapabilities"/> is set.
    /// The program then has exactly these in its effective, permitted, inheritable, bounding and ambient sets, also when it does
    /// not run as root. The spawn fails when the caller does not have all of them.
    /// </summary>
    public ulong KeepCapabilitiesMask { get; set; }

    /// <summary>Gets or sets an optional seccomp BPF filter installed immediately before <c>execveat</c>.</summary>
    public SeccompFilter? SeccompFilter { get; set; }

    /// <summary>Gets or sets flags passed to <c>seccomp(SECCOMP_SET_MODE_FILTER)</c>.</summary>
    public SeccompFilterFlags SeccompFlags { get; set; } = SeccompFilterFlags.None;
}

/// <summary>
/// Result of a <see cref="LinuxSpawn.Spawn"/> attempt, owning the child <see cref="PidFd"/> on success
/// or recording the exact <see cref="FailedStage"/> and <see cref="Error"/> on failure.
/// </summary>
public sealed class SpawnResult : IDisposable
{
    internal SpawnResult(int pid, OwnedFd? pidFd, SpawnStage failedStage, LinuxError error)
    {
        Pid = pid;
        PidFd = pidFd;
        FailedStage = failedStage;
        Error = error;
    }

    /// <summary>Gets a value indicating whether the child process was spawned and executed successfully.</summary>
    public bool IsSuccess => FailedStage == SpawnStage.None && Error == LinuxError.None && PidFd is not null;

    /// <summary>Gets the child PID on success, or <c>-1</c> on failure.</summary>
    public int Pid { get; }

    /// <summary>
    /// Gets the owned <see cref="OwnedFd"/> pidfd referencing the child on success, or <see langword="null"/> on failure.
    /// With <see cref="CloneFlags.PidFdAutoKill"/>, closing it kills the child, also when a finalizer closes it: keep it
    /// referenced as long as the child must run, and do not duplicate it or send it to another process.
    /// </summary>
    public OwnedFd? PidFd { get; }

    /// <summary>Gets the native spawn stage at which failure occurred.</summary>
    public SpawnStage FailedStage { get; }

    /// <summary>Gets the Linux error code on failure, or <see cref="LinuxError.None"/> on success.</summary>
    public LinuxError Error { get; }

    /// <summary>Disposes <see cref="PidFd"/> if present, which kills a child spawned with <see cref="CloneFlags.PidFdAutoKill"/>.</summary>
    public void Dispose() => PidFd?.Dispose();
}

/// <summary>
/// Managed entry point to the audited, allocation-free freestanding native launcher (<c>xenolinux_spawn</c>).
/// </summary>
public static unsafe class LinuxSpawn
{
    /// <summary>
    /// Marshals <paramref name="options"/> into native unmanaged buffers and invokes <c>xenolinux_spawn</c>.
    /// No managed code executes in the child process between <c>clone3(2)</c> and <c>execveat(2)</c>.
    /// </summary>
    /// <param name="options">Process spawn and confinement specification.</param>
    /// <returns>A <see cref="SpawnResult"/> containing the child PID/pidfd or structured stage + errno diagnostics.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An identity mapping has an invalid range.</exception>
    /// <remarks>Hold leases for every borrowed FD until return. Do not mutate options during this call.
    /// A child reports its exit with SIGCHLD, or to nobody with <see cref="CloneFlags.AutoReap"/>. PID namespaces require
    /// a separate reaper design.</remarks>
    public static SpawnResult Spawn(SpawnOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Arguments is null || options.Environment is null || options.FdMappings is null ||
            options.RLimits is null || options.UidMappings is null || options.GidMappings is null || options.SupplementaryGroups is null)
            return new SpawnResult(-1, null, SpawnStage.Validate, LinuxError.InvalidArgument);

        // Snapshot lists before allocating pointer/count pairs. Callers must not mutate
        // options during this call, and must hold leases for ALL borrowed descriptors.
        var fdMappings = options.FdMappings.ToArray();
        var rlimits = options.RLimits.ToArray();
        var uidMappings = options.UidMappings.ToArray();
        var gidMappings = options.GidMappings.ToArray();
        var groups = options.SupplementaryGroups.ToArray();
        var validation = Validate(options, fdMappings, rlimits, groups);
        if (validation != LinuxError.None)
            return new SpawnResult(-1, null, SpawnStage.Validate, validation);

        var allocations = new List<nint>();
        try
        {
            byte* execPathPtr = AllocUtf8Z(options.ExecutablePath, allowEmpty: (options.Flags & SpawnFlags.ExecEmptyPath) != 0, allocations, out var pathErr, isPath: true);
            if (pathErr != LinuxError.None)
            {
                return new SpawnResult(-1, null, SpawnStage.Validate, pathErr);
            }

            byte** argvPtr = AllocStringArray(options.Arguments, allocations, out var argvErr);
            if (argvErr != LinuxError.None)
            {
                return new SpawnResult(-1, null, SpawnStage.Validate, argvErr);
            }

            byte** envpPtr = AllocStringArray(options.Environment, allocations, out var envErr);
            if (envErr != LinuxError.None)
            {
                return new SpawnResult(-1, null, SpawnStage.Validate, envErr);
            }

            byte* workingDirectoryPtr = null;
            if (options.WorkingDirectory is not null)
            {
                workingDirectoryPtr = AllocUtf8Z(options.WorkingDirectory, allowEmpty: false, allocations, out var directoryErr, isPath: true);
                if (directoryErr != LinuxError.None)
                {
                    return new SpawnResult(-1, null, SpawnStage.Validate, directoryErr);
                }
            }

            XenolinuxFdMap* fdMapsPtr = null;
            if (fdMappings.Length > 0)
            {
                fdMapsPtr = (XenolinuxFdMap*)AllocBytes(checked((nuint)(fdMappings.Length * sizeof(XenolinuxFdMap))), allocations);
                for (int i = 0; i < fdMappings.Length; i++)
                {
                    var m = fdMappings[i];
                    fdMapsPtr[i] = new XenolinuxFdMap
                    {
                        SourceFd = m.Source.RawFd,
                        TargetFd = m.TargetFd,
                        Flags = m.KeepCloExec ? 1u : 0u,
                        Reserved = 0u,
                    };
                }
            }

            XenolinuxRLimitEntry* rlimitsPtr = null;
            if (rlimits.Length > 0)
            {
                rlimitsPtr = (XenolinuxRLimitEntry*)AllocBytes(checked((nuint)(rlimits.Length * sizeof(XenolinuxRLimitEntry))), allocations);
                for (int i = 0; i < rlimits.Length; i++)
                {
                    var rl = rlimits[i];
                    rlimitsPtr[i] = new XenolinuxRLimitEntry
                    {
                        Resource = (uint)rl.Resource,
                        Reserved = 0,
                        SoftLimit = rl.SoftLimit,
                        HardLimit = rl.HardLimit,
                    };
                }
            }

            byte* uidMapPtr = null;
            ulong uidMapLen = 0;
            if (uidMappings.Length > 0)
            {
                byte[] bytes = UidGidMap.FormatEntries(uidMappings);
                uidMapPtr = AllocBuffer(bytes, allocations);
                uidMapLen = (ulong)bytes.Length;
            }

            byte* gidMapPtr = null;
            ulong gidMapLen = 0;
            if (gidMappings.Length > 0)
            {
                byte[] bytes = UidGidMap.FormatEntries(gidMappings);
                gidMapPtr = AllocBuffer(bytes, allocations);
                gidMapLen = (ulong)bytes.Length;
            }

            SockFilter* seccompPtr = null;
            uint seccompCount = 0;
            if (options.SeccompFilter is { Count: > 0 } filter)
            {
                ReadOnlySpan<SockFilter> insns = filter.Instructions;
                seccompCount = (uint)insns.Length;
                seccompPtr = (SockFilter*)AllocBytes(checked((nuint)(insns.Length * sizeof(SockFilter))), allocations);
                insns.CopyTo(new Span<SockFilter>(seccompPtr, insns.Length));
            }

            uint* groupsPtr = null;
            if (groups.Length > 0)
            {
                groupsPtr = (uint*)AllocBytes((nuint)(groups.Length * sizeof(uint)), allocations);
                groups.CopyTo(new Span<uint>(groupsPtr, groups.Length));
            }

            var spec = new XenolinuxSpawnSpec
            {
                StructSize = (uint)sizeof(XenolinuxSpawnSpec),
                AbiVersion = LinuxSyscall.ExpectedAbiVersion,
                Flags = (ulong)options.Flags,
                CloneFlags = (ulong)options.CloneFlags,
                ExitSignal = (options.CloneFlags & CloneFlags.AutoReap) != 0 ? 0 : 17, // SIGCHLD
                PDeathSignal = options.ParentDeathSignal,
                CgroupFd = options.CgroupFd.RawFd,
                ExecDirOrFileFd = options.ExecutableDirOrFileFd.RawFd,
                ExecPath = execPathPtr,
                Argv = argvPtr,
                Envp = envpPtr,
                MountNamespaceFd = options.MountNamespaceFd.RawFd,
                LandlockRulesetFd = options.LandlockRulesetFd.RawFd,
                WorkingDirectory = workingDirectoryPtr,
                FdMaps = fdMapsPtr,
                FdMapCount = (uint)fdMappings.Length,
                RLimitCount = (uint)rlimits.Length,
                RLimits = rlimitsPtr,
                Uid = options.Uid,
                Gid = options.Gid,
                UidMap = uidMapPtr,
                UidMapLen = uidMapLen,
                GidMap = gidMapPtr,
                GidMapLen = gidMapLen,
                KeepCapsMask = options.KeepCapabilitiesMask,
                SeccompInsns = seccompPtr,
                SeccompInsnCount = seccompCount,
                SeccompFlags = (uint)options.SeccompFlags,
                Groups = groupsPtr,
                GroupCount = (uint)groups.Length,
            };

            XenolinuxSpawnResult result = default;
            int rc = LinuxSyscall.NativeSpawn(&spec, &result);
            if (rc == 0 && result.Pid > 0 && result.PidFd >= 0)
            {
                OwnedFd? pidFd = null;
                try
                {
                    pidFd = new OwnedFd(result.PidFd);
                    return new SpawnResult(result.Pid, pidFd, SpawnStage.None, LinuxError.None);
                }
                catch
                {
                    // Allocation failure must not abandon an unsupervised child.
                    try
                    {
                        var borrowed = new BorrowedFd(result.PidFd);
                        _ = PidFd.SendSignal(borrowed, 9);
                        if ((options.CloneFlags & CloneFlags.AutoReap) != 0)
                        {
                            _ = PidFd.WaitForReap(borrowed, TimeSpan.FromSeconds(3));
                        }
                        else
                        {
                            LinuxResult<SigInfo> waited;
                            do { waited = PidFd.WaitId(borrowed); } while (waited.Error == LinuxError.Interrupted);
                        }
                    }
                    finally
                    {
                        if (pidFd is null) _ = LinuxSyscall.CloseRaw(result.PidFd);
                        else pidFd.Dispose();
                    }
                    throw;
                }
            }

            int errCode = result.ErrorNumber > 0 ? result.ErrorNumber : (rc < 0 ? -rc : LinuxError.InvalidArgument.Code);
            SpawnStage stage = result.FailedStage != SpawnStage.None ? result.FailedStage : SpawnStage.Validate;
            return new SpawnResult(-1, null, stage, new LinuxError(errCode));
        }
        finally
        {
            for (int i = allocations.Count - 1; i >= 0; i--)
            {
                NativeMemory.Free((void*)allocations[i]);
            }
        }
    }

    private static LinuxError Validate(SpawnOptions options, ReadOnlySpan<FdMapping> mappings, ReadOnlySpan<RLimitEntry> limits, ReadOnlySpan<uint> groups)
    {
        const CloneFlags allowed = CloneFlags.PidFd | CloneFlags.ClearSigHand | CloneFlags.IntoCgroup |
            CloneFlags.NewMount | CloneFlags.NewCgroup | CloneFlags.NewUts | CloneFlags.NewIpc |
            CloneFlags.NewUser | CloneFlags.NewNet | CloneFlags.AutoReap | CloneFlags.NoNewPrivs | CloneFlags.PidFdAutoKill;
        if (((ulong)options.Flags & ~0x3FFUL) != 0 || (options.CloneFlags & ~allowed) != 0 ||
            ((uint)options.SeccompFlags & ~7u) != 0 ||
            mappings.Length > 256 || limits.Length > 32 || groups.Length > 32 || groups.Contains(uint.MaxValue) ||
            (groups.Length > 0 && (options.Flags & (SpawnFlags.DropSupplementaryGroups | SpawnFlags.WriteSetgroupsDeny)) != SpawnFlags.DropSupplementaryGroups) ||
            (options.CloneFlags & (CloneFlags.PidFdAutoKill | CloneFlags.AutoReap)) == CloneFlags.PidFdAutoKill ||
            ((options.Flags & SpawnFlags.SetParentDeathSignal) != 0 && options.ParentDeathSignal is < 1 or > 64) ||
            ((options.CloneFlags & CloneFlags.IntoCgroup) != 0 && !options.CgroupFd.IsValid) ||
            ((options.Flags & SpawnFlags.WriteSetgroupsDeny) != 0 && (options.CloneFlags & CloneFlags.NewUser) == 0) ||
            ((options.Flags & SpawnFlags.ExecEmptyPath) != 0 && (!options.ExecutableDirOrFileFd.IsValid || options.ExecutablePath != string.Empty)) ||
            ((options.Flags & SpawnFlags.SetUidGid) != 0 && (options.Uid == uint.MaxValue || options.Gid == uint.MaxValue)))
            return LinuxError.InvalidArgument;
        for (int i = 0; i < mappings.Length; i++)
        {
            if (!mappings[i].Source.IsValid || mappings[i].TargetFd is < 0 or > 65535)
                return LinuxError.BadFileDescriptor;
            for (int j = 0; j < i; j++)
                if (mappings[j].TargetFd == mappings[i].TargetFd) return LinuxError.InvalidArgument;
        }
        return LinuxError.None;
    }

    private static void* AllocBytes(nuint byteCount, List<nint> allocations)
    {
        void* ptr = NativeMemory.AllocZeroed(byteCount == 0 ? 1 : byteCount);
        try { allocations.Add((nint)ptr); }
        catch { NativeMemory.Free(ptr); throw; }
        return ptr;
    }

    private static byte* AllocBuffer(ReadOnlySpan<byte> data, List<nint> allocations)
    {
        byte* ptr = (byte*)AllocBytes((nuint)(data.Length + 1), allocations);
        data.CopyTo(new Span<byte>(ptr, data.Length));
        ptr[data.Length] = 0;
        return ptr;
    }

    private static byte* AllocUtf8Z(string value, bool allowEmpty, List<nint> allocations, out LinuxError error, bool isPath = false)
    {
        if (value is null || value.IndexOf('\0') >= 0)
        {
            error = LinuxError.InvalidArgument;
            return null;
        }

        if (value.Length == 0 && !allowEmpty)
        {
            error = LinuxError.InvalidArgument;
            return null;
        }

        if (isPath && Encoding.UTF8.GetByteCount(value) > LinuxPath.MaxPathContentBytes)
        {
            error = LinuxError.NameTooLong;
            return null;
        }
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        error = LinuxError.None;
        return AllocBuffer(bytes, allocations);
    }

    private static byte** AllocStringArray(IReadOnlyList<string> items, List<nint> allocations, out LinuxError error)
    {
        items = items.ToArray();
        byte** array = (byte**)AllocBytes(checked((nuint)((items.Count + 1) * sizeof(nint))), allocations);
        for (int i = 0; i < items.Count; i++)
        {
            byte* s = AllocUtf8Z(items[i], allowEmpty: true, allocations, out error);
            if (error != LinuxError.None)
            {
                return null;
            }

            array[i] = s;
        }

        array[items.Count] = null;
        error = LinuxError.None;
        return array;
    }
}
