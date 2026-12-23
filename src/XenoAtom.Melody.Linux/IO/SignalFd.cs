using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.IO;

/// <summary>
/// Kernel 64-bit signal mask (<c>sigset_t</c> at the raw Linux kernel syscall boundary: 8 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct KernelSigSet
{
    /// <summary>Bitmask where bit <c>(signo - 1)</c> corresponds to signal <c>signo</c> in <c>[1..64]</c>.</summary>
    public ulong Bits;

    /// <summary>Adds signal <paramref name="signalNumber"/> (<c>1..64</c>) to this signal set.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="signalNumber"/> is outside <c>[1..64]</c>.</exception>
    public void Add(int signalNumber)
    {
        if (signalNumber is < 1 or > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(signalNumber), "Linux signal number must be in [1..64].");
        }

        Bits |= 1UL << (signalNumber - 1);
    }

    /// <summary>Removes signal <paramref name="signalNumber"/> (<c>1..64</c>) from this signal set.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="signalNumber"/> is outside <c>[1..64]</c>.</exception>
    public void Remove(int signalNumber)
    {
        if (signalNumber is < 1 or > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(signalNumber), "Linux signal number must be in [1..64].");
        }

        Bits &= ~(1UL << (signalNumber - 1));
    }

    /// <summary>Checks whether <paramref name="signalNumber"/> is present in this signal set.</summary>
    public readonly bool Contains(int signalNumber) =>
        signalNumber is >= 1 and <= 64 && (Bits & (1UL << (signalNumber - 1))) != 0;
}

/// <summary>
/// Creation flags for <c>signalfd4(2)</c>.
/// </summary>
[Flags]
public enum SignalFdFlags : int
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Set <c>O_NONBLOCK</c> (<c>SFD_NONBLOCK</c>).</summary>
    NonBlocking = 0x800,
    /// <summary>Set <c>O_CLOEXEC</c> (<c>SFD_CLOEXEC</c>).</summary>
    CloExec = 0x80000,
}

/// <summary>
/// Linux kernel UAPI <c>struct signalfd_siginfo</c> (128 bytes, identical on <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct SignalFdSigInfo
{
    /// <summary>Signal number (<c>ssi_signo</c>).</summary>
    public uint SignalNumber;
    /// <summary>Error number (<c>ssi_errno</c>).</summary>
    public int ErrorNumber;
    /// <summary>Signal code (<c>ssi_code</c>).</summary>
    public int Code;
    /// <summary>Sender PID (<c>ssi_pid</c>).</summary>
    public uint Pid;
    /// <summary>Sender real UID (<c>ssi_uid</c>).</summary>
    public uint Uid;
    /// <summary>File descriptor for <c>SIGIO</c> (<c>ssi_fd</c>).</summary>
    public int Fd;
    /// <summary>Kernel timer ID (<c>ssi_tid</c>).</summary>
    public uint TimerId;
    /// <summary>Band event for <c>SIGIO</c> (<c>ssi_band</c>).</summary>
    public uint Band;
    /// <summary>POSIX timer overrun count (<c>ssi_overrun</c>).</summary>
    public uint Overrun;
    /// <summary>Trap number (<c>ssi_trapno</c>).</summary>
    public uint TrapNo;
    /// <summary>Child exit status or signal (<c>ssi_status</c>).</summary>
    public int Status;
    /// <summary>Integer sent by <c>sigqueue(3)</c> (<c>ssi_int</c>).</summary>
    public int IntValue;
    /// <summary>Pointer sent by <c>sigqueue(3)</c> (<c>ssi_ptr</c>).</summary>
    public ulong PtrValue;
    /// <summary>User CPU time consumed (<c>ssi_utime</c>).</summary>
    public ulong UserTime;
    /// <summary>System CPU time consumed (<c>ssi_stime</c>).</summary>
    public ulong SystemTime;
    /// <summary>Faulting address (<c>ssi_addr</c>).</summary>
    public ulong Address;
    /// <summary>Least significant bit of faulting address (<c>ssi_addr_lsb</c>).</summary>
    public ushort AddressLsb;
    private ushort _pad2;
    /// <summary>System call number for <c>SIGSYS</c> (<c>ssi_syscall</c>).</summary>
    public int Syscall;
    /// <summary>Call address for <c>SIGSYS</c> (<c>ssi_call_addr</c>).</summary>
    public ulong CallAddress;
    /// <summary>Audit architecture for <c>SIGSYS</c> (<c>ssi_arch</c>).</summary>
    public uint Arch;
    private fixed byte _pad[28];
}

/// <summary>
/// Linux <c>signalfd4(2)</c> wrappers.
/// </summary>
public static unsafe class SignalFd
{
    /// <summary>Creates a new signalfd monitoring <paramref name="mask"/> via <c>signalfd4(2)</c>.</summary>
    public static LinuxResult<OwnedFd> Create(KernelSigSet mask, SignalFdFlags flags = SignalFdFlags.CloExec)
    {
        nint raw = LinuxSyscall.Syscall4(LinuxSyscallId.SignalFd4, -1, (nint)(&mask), sizeof(KernelSigSet), (int)flags);
        return LinuxError.TryGetError(raw, out var err)
            ? err
            : LinuxResult<OwnedFd>.Success(new OwnedFd((int)raw));
    }

    /// <summary>Updates the monitored signal mask of an existing signalfd via <c>signalfd4(2)</c>.</summary>
    public static LinuxResult Update(BorrowedFd fd, KernelSigSet mask, SignalFdFlags flags = SignalFdFlags.None)
    {
        nint raw = LinuxSyscall.Syscall4(LinuxSyscallId.SignalFd4, fd.RawFd, (nint)(&mask), sizeof(KernelSigSet), (int)flags);
        return LinuxResult.FromRaw(raw);
    }

    /// <summary>Reads a single <see cref="SignalFdSigInfo"/> record from a signalfd.</summary>
    public static LinuxResult<SignalFdSigInfo> Read(BorrowedFd fd)
    {
        SignalFdSigInfo info = default;
        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.Read, fd.RawFd, (nint)(&info), sizeof(SignalFdSigInfo));
        if (LinuxError.TryGetError(raw, out var err))
        {
            return err;
        }

        return raw == sizeof(SignalFdSigInfo) ? LinuxResult<SignalFdSigInfo>.Success(info) : LinuxError.IOError;
    }
}
