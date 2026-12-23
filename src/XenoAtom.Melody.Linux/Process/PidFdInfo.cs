using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.Process;

/// <summary>
/// Field mask of <see cref="PidFdInfo"/> (<c>PIDFD_INFO_*</c>).
/// </summary>
[Flags]
public enum PidFdInfoMask : ulong
{
    /// <summary>No fields.</summary>
    None = 0,
    /// <summary>Process, thread group and parent IDs, returned while the process exists (<c>PIDFD_INFO_PID</c>).</summary>
    Pid = 1UL << 0,
    /// <summary>User and group IDs, returned while the process exists (<c>PIDFD_INFO_CREDS</c>).</summary>
    Credentials = 1UL << 1,
    /// <summary>Cgroup ID (<c>PIDFD_INFO_CGROUPID</c>).</summary>
    CgroupId = 1UL << 2,
    /// <summary>Exit status, returned on request once the process was reaped (<c>PIDFD_INFO_EXIT</c>).</summary>
    Exit = 1UL << 3,
    /// <summary>Core dump state, returned on request (<c>PIDFD_INFO_COREDUMP</c>).</summary>
    CoreDump = 1UL << 4,
    /// <summary>Fields the kernel knows, returned on request (<c>PIDFD_INFO_SUPPORTED_MASK</c>).</summary>
    SupportedMask = 1UL << 5,
    /// <summary>Signal of the core dump, returned with <see cref="CoreDump"/> (<c>PIDFD_INFO_COREDUMP_SIGNAL</c>).</summary>
    CoreDumpSignal = 1UL << 6,
    /// <summary>Signal code of the core dump, returned with <see cref="CoreDump"/> (<c>PIDFD_INFO_COREDUMP_CODE</c>).</summary>
    CoreDumpCode = 1UL << 7,
}

/// <summary>
/// Core dump state of a process (<c>PIDFD_COREDUMP*</c>), in <see cref="PidFdInfo.CoreDumpState"/>.
/// </summary>
[Flags]
public enum PidFdCoreDumpState : uint
{
    /// <summary>No state.</summary>
    None = 0,
    /// <summary>The process crashed and the kernel started its core dump (<c>PIDFD_COREDUMPED</c>).</summary>
    Dumped = 1U << 0,
    /// <summary>A crash of the process generates no core dump (<c>PIDFD_COREDUMP_SKIP</c>).</summary>
    Skip = 1U << 1,
    /// <summary>The core dump is done as the user of the process (<c>PIDFD_COREDUMP_USER</c>).</summary>
    User = 1U << 2,
    /// <summary>The core dump is done as root and only for root (<c>PIDFD_COREDUMP_ROOT</c>).</summary>
    Root = 1U << 3,
}

/// <summary>
/// Linux kernel UAPI <c>struct pidfd_info</c> of Linux 7.3 (88 bytes, identical on <c>x86_64</c> and <c>aarch64</c>).
/// A field is valid only when <see cref="Mask"/> has its bit.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct PidFdInfo
{
    /// <summary>Requested fields on input, returned fields on output (<c>mask</c>).</summary>
    public PidFdInfoMask Mask;
    /// <summary>Cgroup v2 ID (<c>cgroupid</c>).</summary>
    public ulong CgroupId;
    /// <summary>Process ID (<c>pid</c>).</summary>
    public uint Pid;
    /// <summary>Thread group ID (<c>tgid</c>).</summary>
    public uint Tgid;
    /// <summary>Parent process ID (<c>ppid</c>).</summary>
    public uint ParentPid;
    /// <summary>Real user ID (<c>ruid</c>).</summary>
    public uint RealUid;
    /// <summary>Real group ID (<c>rgid</c>).</summary>
    public uint RealGid;
    /// <summary>Effective user ID (<c>euid</c>).</summary>
    public uint EffectiveUid;
    /// <summary>Effective group ID (<c>egid</c>).</summary>
    public uint EffectiveGid;
    /// <summary>Saved user ID (<c>suid</c>).</summary>
    public uint SavedUid;
    /// <summary>Saved group ID (<c>sgid</c>).</summary>
    public uint SavedGid;
    /// <summary>Filesystem user ID (<c>fsuid</c>).</summary>
    public uint FileSystemUid;
    /// <summary>Filesystem group ID (<c>fsgid</c>).</summary>
    public uint FileSystemGid;
    /// <summary>Exit status in the encoding of <c>wait(2)</c> (<c>exit_code</c>).</summary>
    public ProcessExitStatus ExitStatus;
    /// <summary>Core dump state (<c>coredump_mask</c>).</summary>
    public PidFdCoreDumpState CoreDumpState;
    /// <summary>Signal that caused the core dump (<c>coredump_signal</c>).</summary>
    public uint CoreDumpSignal;
    /// <summary>Signal code of the core dump (<c>coredump_code</c>), the bits of a signed <c>si_code</c>.</summary>
    public uint CoreDumpCode;
    private uint _coreDumpPad;
    /// <summary>Fields the running kernel knows (<c>supported_mask</c>).</summary>
    public PidFdInfoMask Supported;
}

/// <summary>
/// How a process ended, in the encoding of <c>wait(2)</c>.
/// </summary>
/// <param name="RawStatus">The raw status: the exit code in bits 8 to 15, the terminating signal in bits 0 to 6, the core dump flag in bit 7.</param>
public readonly record struct ProcessExitStatus(int RawStatus)
{
    /// <summary>Gets the signal that ended the process, or 0 when it exited by itself.</summary>
    public int Signal => RawStatus & 0x7F;

    /// <summary>Gets a value indicating whether the process left a core dump.</summary>
    public bool CoreDumped => (RawStatus & 0x80) != 0;

    /// <summary>Gets the exit code of the process, or 128 plus <see cref="Signal"/> when a signal ended it.</summary>
    public int ExitCode => Signal == 0 ? (RawStatus >> 8) & 0xFF : 128 + Signal;

    /// <inheritdoc />
    public override string ToString() => Signal == 0 ? $"exit code {ExitCode}" : $"signal {Signal}";
}
